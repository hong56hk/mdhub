using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Mdhub.Components;

// Item 133: draws the editor text for the paragraphs in view (plus a margin above and below), on top of the
// MarkdownTextPresenter whose own layout is drawn without brushes. Sits in the same panel as the presenter, so it
// scrolls with it; it re-renders only when the text, selection or caret changes, or when scrolling leaves the
// drawn window. It also draws the caret, so the caret stays above the text as TextPresenter draws it.
public sealed class VisibleTextLayer : Control
{
    private MarkdownTextPresenter? _presenter;
    private ScrollViewer? _scroll;
    private readonly DispatcherTimer _blinkPoll = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private bool _lastBlink;
    // The presenter y range [top, bottom) the last render drew, and the layout version it drew.
    private (double Top, double Bottom, int Version) _drawn = (0, -1, -1);

    /// <summary>Test hook: the text range [start, end) the last render drew (empty when nothing was drawn).</summary>
    public (int Start, int End) DrawnRange { get; private set; }
    /// <summary>Test hook: how many times this layer has rendered.</summary>
    public int Renders { get; private set; }

    public VisibleTextLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
        _blinkPoll.Tick += (_, _) =>
        {
            if (_presenter is null) return;
            var blink = _presenter.CaretLine() is not null;
            if (blink != _lastBlink) InvalidateVisual();
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Hook();
        _blinkPoll.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _blinkPoll.Stop();
        Unhook();
    }

    private void Hook()
    {
        if (_presenter is not null) return;
        _presenter = (Parent as Panel)?.Children.OfType<MarkdownTextPresenter>().FirstOrDefault();
        _scroll = this.FindAncestorOfType<ScrollViewer>();
        if (_presenter is null) return;
        _presenter.PropertyChanged += OnPresenterProperty;
        _presenter.LayoutUpdated += OnPresenterLayout;
        if (_scroll is not null) _scroll.ScrollChanged += OnScroll;
    }

    private void Unhook()
    {
        if (_presenter is not null) { _presenter.PropertyChanged -= OnPresenterProperty; _presenter.LayoutUpdated -= OnPresenterLayout; }
        if (_scroll is not null) _scroll.ScrollChanged -= OnScroll;
        _presenter = null;
        _scroll = null;
    }

    private void OnPresenterProperty(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.TextProperty || e.Property == TextPresenter.SelectionStartProperty
            || e.Property == TextPresenter.SelectionEndProperty || e.Property == TextPresenter.CaretIndexProperty
            || e.Property == TextPresenter.PreeditTextProperty || e.Property == TextPresenter.CaretBrushProperty
            || e.Property == TextPresenter.SelectionForegroundBrushProperty)
            InvalidateVisual();
    }

    private void OnPresenterLayout(object? sender, EventArgs e)
    {
        if (_presenter is { } p && p.LayoutVersion != _drawn.Version) InvalidateVisual();
    }

    private void OnScroll(object? sender, ScrollChangedEventArgs e)
    {
        if (Viewport() is not { } view || view.Top < _drawn.Top || view.Bottom > _drawn.Bottom) InvalidateVisual();
    }

    // The visible part of the presenter, in presenter coordinates.
    private (double Top, double Bottom)? Viewport()
    {
        if (_presenter is null) return null;
        if (_scroll?.Presenter is Visual viewport && viewport.Bounds.Height > 0 && viewport.TranslatePoint(default, _presenter) is { } top)
            return (top.Y, top.Y + viewport.Bounds.Height);
        return (0, _presenter.Bounds.Height);
    }

    public override void Render(DrawingContext context)
    {
        Hook();
        Renders++;
        DrawnRange = default;
        var p = _presenter;
        _lastBlink = false;
        if (p is null) return;
        var layout = p.TextLayout;
        if (!p.DrawsVisibleLinesOnly || layout.TextLines.Count == 0) { _drawn = (0, -1, p.LayoutVersion); return; }
        if (p.TranslatePoint(default, this) is not { } origin) return;

        var lines = layout.TextLines;
        var tops = p.LineTops();
        var text = p.LayoutText;
        var y0 = p.LayoutTop;
        var (viewTop, viewBottom) = Viewport() ?? (0, p.Bounds.Height);
        // Draw a viewport of margin above and below, so ordinary scrolling does not need a re-render.
        var margin = Math.Max(200, viewBottom - viewTop);
        var wantTop = viewTop - margin - y0;
        var wantBottom = viewBottom + margin - y0;
        var first = LineAt(tops, wantTop);
        var last = LineAt(tops, wantBottom);
        // Start and end on paragraph boundaries, where the coloured layout breaks lines exactly like the presenter's.
        while (first > 0 && !StartsParagraph(text, lines[first].FirstTextSourceIndex)) first--;
        while (last + 1 < lines.Count && !StartsParagraph(text, lines[last + 1].FirstTextSourceIndex)) last++;
        var start = lines[first].FirstTextSourceIndex;
        var end = Math.Min(text.Length, lines[last].FirstTextSourceIndex + lines[last].Length);
        var window = p.WindowLayout(start, end);
        window.Draw(context, new Point(origin.X, origin.Y + y0 + tops[first]));
        DrawnRange = (start, end);
        _drawn = (y0 + tops[first], y0 + tops[last + 1], p.LayoutVersion);

        if (p.CaretLine() is { } caret)
        {
            _lastBlink = true;
            context.DrawLine(new Avalonia.Media.Immutable.ImmutablePen(caret.Brush), caret.Top + origin, caret.Bottom + origin);
        }
    }

    private static bool StartsParagraph(string text, int index) =>
        index <= 0 || index > text.Length || text[index - 1] is '\n' or '\r';

    // The line containing y (clamped to the first and last line).
    private static int LineAt(double[] tops, double y)
    {
        var count = tops.Length - 1;
        int lo = 0, hi = count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >>> 1;
            if (tops[mid] <= y) lo = mid; else hi = mid - 1;
        }
        return Math.Clamp(lo, 0, Math.Max(0, count - 1));
    }
}
