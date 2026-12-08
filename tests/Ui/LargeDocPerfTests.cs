using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mdhub;
using Mdhub.Components;
using Mdhub.Models;
using Mdhub.Services;
using Mdhub.Views;

// Stage 1 performance work on large documents: typing and shift-selection in a ~70 KB Markdown file,
// with and without tab characters. Correctness and layout-build counts are asserted; timings are printed
// (headless timings vary by machine, so they are not asserted).
internal static class LargeDocPerfTests
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public static void Run()
    {
        AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
        EditorBehavior.Import(null);
        SessionManager.Enabled = false;
        void Pump() { using var t = new CancellationTokenSource(50); Dispatcher.UIThread.MainLoop(t.Token); }
        void Settle() { for (var i = 0; i < 12; i++) Pump(); }
        void Wait(Task t)
        {
            var end = DateTime.UtcNow.AddSeconds(60);
            while (!t.IsCompleted && DateTime.UtcNow < end) Pump();
            t.GetAwaiter().GetResult();
            Pump(); Pump();
        }
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); Console.WriteLine("PASS: " + name); }

        var plain = Scenario(Check, Pump, Settle, Wait, tabs: false);
        var tabbed = Scenario(Check, Pump, Settle, Wait, tabs: true);
        // The tab path builds its runs through its own text source; the styling must match the stock path.
        Check(plain.Count > 0 && plain.SequenceEqual(tabbed),
            "a document with tabs gets the same syntax styling as one without (" + string.Join(", ", tabbed) + ")");
        OwnSourceMatchesStock(Check, wrap: false);
        OwnSourceMatchesStock(Check, wrap: true);
        CacheMatchesFreshLayout(Check, wrap: false);
        CacheMatchesFreshLayout(Check, wrap: true);
        Console.WriteLine("All large-document performance tests passed.");
    }

    static List<string> Scenario(Action<bool, string> Check, Action Pump, Action Settle, Action<Task> Wait, bool tabs)
    {
        var label = tabs ? "70 KB with tabs" : "70 KB";
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mdhub-perf-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var w = new MainWindow { Width = 1280, Height = 800 };
        try
        {
            var file = Path.Combine(root, "big.md");
            File.WriteAllText(file, GenerateMarkdown(70 * 1024, tabs));
            w.Show(); Pump(); Pump();
            var v = w.GetVisualDescendants().OfType<MainView>().Single();
            Wait((Task)typeof(MainView).GetMethod("LoadRootAsync", Flags)!.Invoke(v, [root])!);
            Wait((Task)typeof(MainView).GetMethod("OpenPathAsync", Flags)!.Invoke(v, [file])!);
            Settle();
            typeof(MainView).GetMethod("RequestAction", Flags)!.Invoke(v, [WorkspaceAction.EditorOnly]);
            Dispatcher.UIThread.RunJobs(); Settle();

            var box = ActiveEditor(v) ?? throw new Exception("no editor");
            var presenter = box.GetVisualDescendants().OfType<MarkdownTextPresenter>().Single();
            box.Focus();
            var before = box.Text ?? "";
            var caret = before.Length / 2;
            box.CaretIndex = box.SelectionStart = box.SelectionEnd = caret;
            Dispatcher.UIThread.RunJobs(); w.UpdateLayout(); Pump();

            // Typing: one key = press + text input + release + a layout pass, like a frame.
            const string typed = "performance";
            var clock = Stopwatch.StartNew();
            foreach (var ch in typed)
            {
                var s = ch.ToString();
                var key = Enum.Parse<Key>(char.ToUpperInvariant(ch).ToString());
                w.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, s);
                w.KeyTextInput(s);
                w.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, s);
                Dispatcher.UIThread.RunJobs();
                w.UpdateLayout();
            }
            var perKey = clock.Elapsed.TotalMilliseconds / typed.Length;
            Check(box.Text == before.Insert(caret, typed), "typing inserts the exact text (" + label + ")");
            var text = box.Text!;

            // Shift+Right extends a selection; with no selection foreground brush the layout must not be rebuilt.
            Pump();
            var builds = presenter.LayoutBuilds;
            const int steps = 20;
            clock.Restart();
            for (var i = 0; i < steps; i++)
            {
                w.KeyPress(Key.Right, RawInputModifiers.Shift, PhysicalKey.None, null);
                w.KeyRelease(Key.Right, RawInputModifiers.Shift, PhysicalKey.None, null);
                Dispatcher.UIThread.RunJobs();
                w.UpdateLayout();
            }
            var perSelect = clock.Elapsed.TotalMilliseconds / steps;
            Check(Math.Abs(box.SelectionEnd - box.SelectionStart) == steps, "shift+right selects " + steps + " characters (" + label + ")");
            var selectBuilds = presenter.LayoutBuilds - builds;
            if (presenter.SelectionForegroundBrush is null)
                Check(selectBuilds == 0, "extending a selection does not rebuild the text layout (" + label + ", builds=" + selectBuilds + ")");
            Check(box.Text == text, "selecting does not change the text (" + label + ")");

            var styling = StylingSamples(presenter, text);
            Console.WriteLine($"TIMING ({label}, {text.Length / 1024} KB, {presenter.TextLayout.TextLines.Count} lines): " +
                $"type {perKey:F1} ms/key, shift-select {perSelect:F1} ms/step (layout builds {selectBuilds})");
            return styling;
        }
        finally
        {
            w.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    // Item 130: the presenter keeps shaped runs across edits. After each kind of edit its layout must be identical to
    // one built from scratch for the same text (line breaks, widths, glyphs and run styling).
    static void CacheMatchesFreshLayout(Action<bool, string> Check, bool wrap)
    {
        var label = wrap ? "wrap on" : "wrap off";
        var (window, document, presenter) = Open(GenerateMarkdown(24 * 1024, tabs: false), wrap, null);
        try
        {
            var editor = document.Editor;
            void Edit(string name, Func<string, string> change, bool expectPartial)
            {
                editor.Text = change(editor.Text ?? "");
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var from = presenter.LastReshapeFrom;
                var (freshWindow, _, fresh) = Open(editor.Text!, wrap, editor.FontSize);
                try
                {
                    var a = Signature(presenter); var b = Signature(fresh);
                    var diff = Enumerable.Range(0, Math.Min(a.Count, b.Count)).FirstOrDefault(i => a[i] != b[i], -1);
                    Check(a.Count == b.Count && diff < 0,
                        "after " + name + " the cached layout matches a fresh one (" + label + ", lines " + a.Count + "/" + b.Count
                        + (diff >= 0 ? ", first difference at line " + diff + ": " + a[diff] + " vs " + b[diff] : "") + ")");
                    // Item 132: the run cache is used only without word wrap.
                    if (expectPartial && !wrap) Check(from > 0, "after " + name + " only the text from the edited line on is re-shaped (" + label + ", from " + from + ")");
                    if (wrap) Check(from == 0, "after " + name + " with word wrap everything is shaped without the cache (" + label + ")");
                }
                finally { freshWindow.Close(); }
            }
            var middle = (editor.Text ?? "").Length / 2;
            Edit("typing in the middle", t => t.Insert(t.IndexOf('\n', middle) , " typed **bold** `code`"), expectPartial: true);
            Edit("typing at the end", t => t + "\nlast line with *italic*", expectPartial: true);
            Edit("joining two lines", t => t.Remove(t.IndexOf('\n', middle), 1), expectPartial: true);
            Edit("opening a code fence that restyles everything below", t => t.Insert(t.IndexOf('\n', middle) + 1, "```\n"), expectPartial: true);
            Edit("closing it again", t => t.Remove(t.IndexOf("```\n", t.IndexOf('\n', middle), StringComparison.Ordinal), 4), expectPartial: true);
            Edit("typing at the start", t => "Start " + t, expectPartial: false);
            Edit("adding a tab character", t => t.Insert(t.IndexOf('\n', middle) + 1, "\tindented"), expectPartial: false);
            Edit("typing after the tab", t => t.Insert(t.IndexOf('\n', middle + 100) , " more"), expectPartial: true);
            Edit("removing the tab", t => t.Replace("\tindented", ""), expectPartial: false);
            editor.FontSize += 2;
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Check(presenter.LastReshapeFrom == 0, "a font size change re-shapes everything (" + label + ")");
            Edit("typing after a font change", t => t.Insert(t.IndexOf('\n', middle), "x"), expectPartial: true);
        }
        finally { window.Close(); }

        (Window, NoteDocument, MarkdownTextPresenter) Open(string text, bool wrapText, double? fontSize)
        {
            var document = new NoteDocument { Path = "cache.md" };
            if (fontSize is { } size) document.Editor.FontSize = size;
            document.Editor.Text = text;
            document.Editor.TextWrapping = wrapText ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap;
            document.Refresh();
            var view = new TextEditor(); view.ShowDocument(document);
            var window = new Window { Content = view, Width = 900, Height = 650 };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            return (window, document, document.Editor.GetVisualDescendants().OfType<MarkdownTextPresenter>().Single());
        }
    }

    // Item 131: styled text goes through the presenter's own text source; it must give exactly the layout that
    // Avalonia's string-based source gives.
    static void OwnSourceMatchesStock(Action<bool, string> Check, bool wrap)
    {
        OwnSourceMatchesStock(Check, wrap, GenerateMarkdown(24 * 1024, tabs: false) + "Trailing *line* with `code` and **bold**", "no final newline");
        OwnSourceMatchesStock(Check, wrap, GenerateMarkdown(8 * 1024, tabs: false), "final newline");
        OwnSourceMatchesStock(Check, wrap, "*one* styled line", "one line");
        OwnSourceMatchesStock(Check, wrap, "**bold**\r\nCRLF `code`\r\n\r\n", "CRLF");
    }

    static void OwnSourceMatchesStock(Action<bool, string> Check, bool wrap, string text, string kind)
    {
        var label = (wrap ? "wrap on" : "wrap off") + ", " + kind;
        List<string> Build(bool stock)
        {
            MarkdownTextPresenter.UseStockStyledSource = stock;
            var document = new NoteDocument { Path = "source.md" };
            document.Editor.Text = text;
            document.Editor.TextWrapping = wrap ? Avalonia.Media.TextWrapping.Wrap : Avalonia.Media.TextWrapping.NoWrap;
            document.Refresh();
            var view = new TextEditor(); view.ShowDocument(document);
            var window = new Window { Content = view, Width = 900, Height = 650 };
            try
            {
                window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                return Signature(document.Editor.GetVisualDescendants().OfType<MarkdownTextPresenter>().Single());
            }
            finally { window.Close(); MarkdownTextPresenter.UseStockStyledSource = false; }
        }
        var stock = Build(true); var own = Build(false);
        var diff = Enumerable.Range(0, Math.Min(stock.Count, own.Count)).FirstOrDefault(i => stock[i] != own[i], -1);
        Check(stock.Count == own.Count && diff < 0, "styled text laid out through the presenter's source matches Avalonia's (" + label + ", lines "
            + own.Count + "/" + stock.Count + (diff >= 0 ? ", first difference at line " + diff + ": " + own[diff] + " vs " + stock[diff] : "") + ")");
    }

    // One string per text line: position, width and every run's length, style and glyphs.
    static List<string> Signature(MarkdownTextPresenter presenter)
    {
        var result = new List<string>();
        foreach (var line in presenter.TextLayout.TextLines)
        {
            var sb = new StringBuilder();
            sb.Append(line.FirstTextSourceIndex).Append('+').Append(line.Length).Append(" w=").Append(Math.Round(line.WidthIncludingTrailingWhitespace, 2));
            foreach (var run in line.TextRuns)
            {
                sb.Append(" [").Append(run.Length);
                if (run.Properties is { } p)
                    sb.Append(' ').Append((p.ForegroundBrush as Avalonia.Media.ISolidColorBrush)?.Color).Append('/').Append(p.Typeface.Weight)
                        .Append('/').Append(p.Typeface.Style).Append('/').Append(p.Typeface.FontFamily.Name)
                        .Append('/').Append((p.BackgroundBrush as Avalonia.Media.ISolidColorBrush)?.Color);
                if (run is Avalonia.Media.TextFormatting.ShapedTextRun shaped)
                    foreach (var g in shaped.GlyphRun.GlyphInfos) sb.Append(' ').Append(g.GlyphIndex).Append(':').Append(Math.Round(g.GlyphAdvance, 2));
                sb.Append(']');
            }
            result.Add(sb.ToString());
        }
        return result;
    }

    // The run properties (colour, weight, style, family) at known Markdown constructs in the last section of the text.
    static List<string> StylingSamples(MarkdownTextPresenter presenter, string text)
    {
        var result = new List<string>();
        var last = text.LastIndexOf("## Section", StringComparison.Ordinal);
        foreach (var marker in new[] { "## Section", "**bold**", "*italic*", "`inline code`", "[link]", "Console.WriteLine", "> a quoted", "| --- |", "plain words" })
        {
            var at = text.IndexOf(marker, last, StringComparison.Ordinal);
            if (at < 0) { result.Add(marker + ":missing"); continue; }
            var index = at + 1;
            var layout = presenter.TextLayout;
            var line = layout.TextLines[layout.GetLineIndexFromCharacterIndex(index, false)];
            var position = line.FirstTextSourceIndex;
            var found = marker + ":none";
            foreach (var run in line.TextRuns)
            {
                if (index >= position && index < position + run.Length && run.Properties is { } p)
                {
                    found = marker + ":" + (p.ForegroundBrush as Avalonia.Media.ISolidColorBrush)?.Color + "/" + p.Typeface.Weight + "/" + p.Typeface.Style
                        + "/" + p.Typeface.FontFamily.Name + "/" + ((p.BackgroundBrush as Avalonia.Media.ISolidColorBrush)?.Color.ToString() ?? "-");
                    break;
                }
                position += run.Length;
            }
            result.Add(found);
        }
        return result;
    }

    static TextBox? ActiveEditor(MainView view) =>
        ((NoteDocument?)typeof(MainView).GetProperty("ActiveDocument", Flags)?.GetValue(view)
         ?? (NoteDocument?)typeof(MainView).GetField("_active", Flags)?.GetValue(view))?.Editor;

    static string GenerateMarkdown(int targetBytes, bool tabs)
    {
        var sb = new StringBuilder(targetBytes + 2048);
        var n = 0;
        var indent = tabs ? "\t" : "    ";
        while (sb.Length < targetBytes)
        {
            n++;
            sb.Append("## Section ").Append(n).Append("\n\n");
            sb.Append("Some **bold** and *italic* text with `inline code`, a [link](https://example.com/").Append(n)
                .Append(") and plain words that make the paragraph a realistic length for notes.\n\n");
            sb.Append("- item one\n- item two with `code`\n  - nested item\n\n");
            sb.Append("```csharp\nvoid Example").Append(n).Append("()\n{\n").Append(indent).Append("Console.WriteLine(\"hello\");\n")
                .Append(indent).Append("var x = ").Append(n).Append(";\n}\n```\n\n");
            sb.Append("> a quoted line\n\n| A | B |\n| --- | --- |\n| ").Append(n).Append(" | value |\n\n");
        }
        return sb.ToString();
    }
}
