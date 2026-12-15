using Avalonia.Media;
using Avalonia.Platform.Storage;
using Mdhub.Models;
using Mdhub.Services;

using Mdhub.Localization;

namespace Mdhub.Views;

// Document workflows: file dialogs, duplicate tabs, saving, and unsaved-change decisions.
public partial class MainView
{
    private static FilePickerFileType TextFiles => new(Loc.T("TextAndMarkdown")) { Patterns = ["*.txt", "*.md", "*.markdown", "*.html", "*.htm"] };
    private NoteDocument AddDocument(string? path, string text, string? name = null, System.Text.Encoding? encoding = null)
    {
        if (name is null)
        {
            do { name = $"Untitled {++_untitled}.md"; }
            while (AllDocuments.Any(d => d.Path is null && d.UntitledName == name));
        }
        var document = new NoteDocument
        {
            Path = path, SavedText = text, UntitledName = name,
            Encoding = encoding ?? TextFileStore.DefaultEncoding
        };
        document.Buffer.SavedEncoding = document.Encoding;
        document.SetLoadedLineEnding(Mdhub.Text.LineEndings.Detect(text, LineEndingSettings.ForNewFile)); // item 68
        InitializeTextDocument(document, text);
        document.Buffer.ResetHistory();
        _documents.Add(document);
        TrackRecovery(document);
        FileTabs.SelectedDocument = document;
        if (path is null && GlobalSearch.IsVisible) GlobalSearch.Schedule();
        return document;
    }

    private void InitializeTextDocument(NoteDocument document, string text)
    {
        document.Editor.Text = text;
        // TextChanged for this initial load arrives after the handler below is attached (e.g. right after a
        // search hit opens the file): only a real change in the text may restart the global search.
        var searchedText = text;
        document.Editor.TextWrapping = _wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        document.Editor.ContextFlyout = null; // item 41: our menu adds Reveal in Side Bar to Cut/Copy/Paste/Select All
        document.Editor.ContextMenu = CreateEditorMenu(document);
        document.Editor.TextChanged += (_, _) =>
        {
            document.Refresh();
            if (document.IsDirty) _sessionNote = null;
            // Item 129: Avalonia posts the TextChanged for the initial load after this handler is attached. That
            // notification carries the text the document was loaded with, so it is not an edit: scheduling the
            // typing debounce for it cancelled the immediate RefreshNow of the tab switch and left the preview and
            // the status-bar counts stale for 450 ms after every open or new tab.
            var textChanged = document.Editor.Text != searchedText;
            searchedText = document.Editor.Text;
            if (textChanged)
                foreach (var pane in _panes.Where(p => p.Active == document)) pane.MdEditor.ScheduleRefresh();
            if (_active == document) { UpdateStatus(); ScheduleOutline(); }
            if (textChanged && GlobalSearch.IsVisible && !_busy) GlobalSearch.Schedule();
        };
        document.Editor.PropertyChanged += (_, e) =>
        {
            if (_active == document && (e.Property == Avalonia.Controls.TextBox.SelectionStartProperty || e.Property == Avalonia.Controls.TextBox.SelectionEndProperty || e.Property == Avalonia.Controls.TextBox.CaretIndexProperty))
                UpdateCaretStatus();
        };
        if (document.IsReadOnlyText) document.Editor.IsReadOnly = true;
        AttachLinkFollow(document);
    }

    private async Task OpenAsync()
    {
        var files = await Host.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("OpenFilesTitle"), AllowMultiple = true, FileTypeFilter = [FilePickerFileTypes.All, TextFiles]
        });
        foreach (var file in files)
        {
            using (file) await OpenPathAsync(file.TryGetLocalPath() ?? throw new IOException(Loc.T("ChooseLocalFile")));
        }
    }

    // Session restore reopens tabs without reordering Open Recent.
    private bool _restoringTabs;
    private async Task OpenPathAsync(string path)
    {
        var recent = !_restoringTabs;
        path = Path.GetFullPath(path);
        var existing = _documents.FirstOrDefault(d => SamePath(d.Path, path));
        if (existing is not null) { FileTabs.SelectedDocument = existing; if (recent) RecentService.AddFile(path); return; }
        var shared = AllDocuments.FirstOrDefault(d => SamePath(d.Path, path));
        if (shared is not null) { AddDocumentView(shared); if (recent) RecentService.AddFile(path); return; }
        var kind = await Task.Run(() => FileSupport.Detect(path));
        if (kind == SupportedFileKind.Unsupported) { AddBinaryDocument(path, recent); return; }
        if (kind == SupportedFileKind.Image)
        {
            var bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(path);
                return new Avalonia.Media.Imaging.Bitmap(stream);
            });
            var imageDocument = new NoteDocument { Path = path, Image = bitmap };
            _documents.Add(imageDocument);
            FileTabs.SelectedDocument = imageDocument;
            if (recent) RecentService.AddFile(path);
            return;
        }
        if (kind == SupportedFileKind.Pdf)
        {
            var pdf = await Task.Run(() => PdfDocument.Open(path));
            var pdfDocument = new NoteDocument { Path = path, Pdf = pdf };
            _documents.Add(pdfDocument);
            FileTabs.SelectedDocument = pdfDocument;
            if (recent) RecentService.AddFile(path);
            return;
        }
        if (!await ConfirmLargeAsync(path)) return;
        (string Text, System.Text.Encoding Encoding) loaded;
        try { loaded = await TextFileStore.ReadAsync(path); }
        catch (System.Text.DecoderFallbackException) { AddBinaryDocument(path, recent); return; }
        if (!FileSupport.IsTextByExtension(path) && !FileSupport.IsText(loaded.Text)) { AddBinaryDocument(path, recent); return; }
        AddDocument(path, loaded.Text, encoding: loaded.Encoding);
        if (recent) RecentService.AddFile(path);
    }

    private static bool SamePath(string? a, string b) => string.Equals(a, b,
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // Test seam: headless UI tests replace the system save picker.
    internal Func<NoteDocument, Task<string?>>? SaveFilePickerOverride { get; set; }

    private async Task<bool> SaveAsync(NoteDocument document, bool saveAs)
    {
        if (document.IsImage) { UpdateStatus(Loc.T("ImagesViewOnly")); return true; }
        if (document.IsPdf) { UpdateStatus(Loc.T("PdfViewOnly")); return true; }
        if (document.IsBinary || document.IsReadOnlyText) return true;
        var path = document.Path;
        if (saveAs || path is null)
        {
            if (SaveFilePickerOverride is not null) path = await SaveFilePickerOverride(document);
            else
            {
                using var file = await Host.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = Loc.T("SaveNoteTitle"), SuggestedFileName = path is null ? document.UntitledName : Path.GetFileName(path),
                    DefaultExtension = document.IsMarkdown ? "md" : document.IsHtml ? "html" : "txt",
                    FileTypeChoices = [TextFiles, FilePickerFileTypes.All], ShowOverwritePrompt = true
                });
                if (file is null) return false;
                path = file.TryGetLocalPath() ?? throw new IOException(Loc.T("ChooseLocalFile"));
            }
            if (path is null) return false;
            if (AllDocuments.Any(d => d.Buffer != document.Buffer && SamePath(d.Path, path)))
                throw new IOException(Loc.T("AlreadyOpenSaveAs"));
        }
        if (!await EnsureEncodableAsync(document)) return false; // item 67
        var savedText = document.Text;
        var savedLineEnding = document.LineEnding;
        var savedEncoding = document.Encoding;
        await TextFileStore.WriteAsync(path, savedText, savedEncoding);
        var isNewPath = document.Path is null || !SamePath(document.Path, Path.GetFullPath(path));
        document.Path = path;
        document.SavedText = savedText;
        document.Buffer.SavedEncoding = savedEncoding;
        document.SavedLineEnding = savedLineEnding; // item 68
        document.Refresh();
        RefreshPaneDocuments();
        UpdateStatus(Loc.F("Saved", path));
        if (GlobalSearch.IsVisible) GlobalSearch.Schedule();
        MdEditor.RefreshNow();
        await FlushRecoveryAsync();
        if (isNewPath && FolderExplorer.Contains(path)) await FolderExplorer.RevealCreatedAsync(path);
        return true;
    }

    private async Task<bool> ConfirmCloseAsync(NoteDocument document)
    {
        if (!document.IsDirty) return true;
        ActivateDocumentPane(document);
        FileTabs.SelectedDocument = document;
        var answer = await DialogService.ShowAsync(Host, Loc.T("UnsavedTitle"), Loc.F("SaveChangesTo", document.Title.TrimStart('●', ' ')), "Save", "Discard", "Cancel");
        return answer == "Discard" || (answer == "Save" && await SaveAsync(document, false));
    }

    private async Task CloseDocumentAsync(NoteDocument document)
    {
        if (!AllDocuments.Any(d => d != document && d.Buffer == document.Buffer) && !await ConfirmCloseAsync(document)) return;
        RememberClosedTab(document);
        RemoveDocument(document);
        await FlushRecoveryAsync();
    }

    // Keep lightweight snapshots, never editor controls or disposed image bitmaps.
    private sealed record ClosedTab(string? Path, string Name, string Text, System.Text.Encoding Encoding, Mdhub.Text.LineEnding LineEnding, int Index);
    private readonly List<ClosedTab> _closedTabs = [];

    private void RememberClosedTab(NoteDocument document)
    {
        var index = _documents.IndexOf(document);
        if (index < 0) return;
        _closedTabs.Add(new(document.Path, document.UntitledName, document.Path is null ? document.Text : "", document.Encoding, document.LineEnding, index));
        if (_closedTabs.Count > 20) _closedTabs.RemoveAt(0);
    }

    private async Task ReopenClosedTabAsync()
    {
        if (_closedTabs.Count == 0) return;
        var tab = _closedTabs[^1];
        NoteDocument? document;
        if (tab.Path is { } path)
        {
            await OpenPathAsync(path);
            document = _documents.FirstOrDefault(d => SamePath(d.Path, path));
            if (document is null) return; // Opening a large file may have been cancelled.
        }
        else
        {
            document = AddDocument(null, tab.Text, tab.Name, tab.Encoding);
            document.SetLoadedLineEnding(tab.LineEnding);
        }
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        _documents.Move(_documents.IndexOf(document), Math.Min(tab.Index, _documents.Count - 1));
        FileTabs.SelectedDocument = document;
    }
}
