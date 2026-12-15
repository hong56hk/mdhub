using System.Reflection;
using System.Reflection.Emit;
using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Controls;
using Mdhub.Text;

namespace Mdhub.Components;

// Item 33: Markdown source highlighting. The tokenizer (MarkdownHighlighter) memoizes per line, so an edit only
// re-tokenizes changed lines; the spans become TextLayout style overrides (same font family and size, so line
// heights and the caret, selection, current-line, find and gutter geometry are unchanged). Block decorations
// (fenced code background, quote bar) are drawn behind the text by MarkdownBlockOverlay.
public sealed class MarkdownTextPresenter : TextPresenter
{
    public static readonly StyledProperty<bool> HighlightMarkdownProperty = AvaloniaProperty.Register<MarkdownTextPresenter, bool>(nameof(HighlightMarkdown));
    public bool HighlightMarkdown { get => GetValue(HighlightMarkdownProperty); set => SetValue(HighlightMarkdownProperty, value); }
    public static readonly StyledProperty<string?> SourceLanguageProperty = AvaloniaProperty.Register<MarkdownTextPresenter, string?>(nameof(SourceLanguage));
    public string? SourceLanguage { get => GetValue(SourceLanguageProperty); set => SetValue(SourceLanguageProperty, value); }
    public static readonly StyledProperty<bool> StyleInlineCodeProperty = AvaloniaProperty.Register<MarkdownTextPresenter, bool>(nameof(StyleInlineCode), true);
    public bool StyleInlineCode { get => GetValue(StyleInlineCodeProperty); set => SetValue(StyleInlineCodeProperty, value); }

    /// <summary>The shared theme brush for a syntax colour (null for the editor's own foreground).</summary>
    public static IBrush? BrushFor(SyntaxColor color) => color == SyntaxColor.Default ? null : Mdhub.Services.ThemeService.Brush("Syntax" + color);
    public static IBrush InlineCodeBackground => Mdhub.Services.ThemeService.Brush("SyntaxInlineCodeBackground");

    private readonly MarkdownHighlighter _highlighter = new();
    private readonly CodeHighlighter.Tokenizer _sourceHighlighter = new();
    private readonly Dictionary<(SyntaxColor, SyntaxFont, bool), GenericTextRunProperties> _properties = [];
    private (FontFamily, double, FontFeatureCollection?) _propertiesKey;
    private string? _cachedText;
    private SyntaxResult _syntax = new([], []);

    /// <summary>The current tokens and block decorations (empty when highlighting is off).</summary>
    public SyntaxResult Syntax => HighlightMarkdown || SourceLanguage is not null ? _syntax : new([], []);
    public event EventHandler? SyntaxChanged;

    // Item 57: code spans and fenced code use the editor gear's code font (only when it differs from the body font).
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Mdhub.Services.EditorFonts.Changed += OnEditorFontsChanged; Mdhub.Services.EditorMode.Changed += InvalidateVisual; Mdhub.Services.EditorBehavior.Changed += InvalidateTextLayout; }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Mdhub.Services.EditorFonts.Changed -= OnEditorFontsChanged; Mdhub.Services.EditorMode.Changed -= InvalidateVisual; Mdhub.Services.EditorBehavior.Changed -= InvalidateTextLayout; }
    // Item 66: in overwrite mode the caret is a block as wide as the next character (a space's width at a line end),
    // in presenter coordinates; CurrentLineOverlay paints it behind the text in the Accent color.
    public Rect? OverwriteCaret
    {
        get
        {
            if (!Mdhub.Services.EditorMode.Overwrite || SelectionStart != SelectionEnd || this.FindAncestorOfType<TextBox>() is not { IsKeyboardFocusWithin: true }) return null;
            var text = Text ?? "";
            var index = Math.Clamp(CaretIndex, 0, text.Length);
            var at = TextLayout.HitTestTextPosition(index);
            var width = index < text.Length && text[index] is not ('\r' or '\n') ? TextLayout.HitTestTextPosition(index + (char.IsSurrogatePair(text, index) ? 2 : 1)).X - at.X : 0;
            if (width <= 1 || at.Height <= 0) width = Math.Max(4, FontSize * 0.5);
            return new Rect(at.X, at.Y, width, at.Height);
        }
    }


    private void OnEditorFontsChanged() { _codeProperties.Clear(); _plainCode = null; InvalidateTextLayout(); }
    private readonly Dictionary<TextRunProperties, TextRunProperties> _codeProperties = new(ReferenceEqualityComparer.Instance);
    private FontFamily? _codeKey;
    private TextRunProperties CodeProps(TextRunProperties? p)
    {
        var family = Mdhub.Services.EditorFonts.CodeFamily;
        if (_codeKey != family) { _codeProperties.Clear(); _codeKey = family; }
        p ??= new GenericTextRunProperties(new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize, foregroundBrush: Foreground, fontFeatures: FontFeatures);
        if (_codeProperties.TryGetValue(p, out var code)) return code;
        return _codeProperties[p] = new GenericTextRunProperties(new Typeface(family, p.Typeface.Style, p.Typeface.Weight, p.Typeface.Stretch), p.FontRenderingEmSize,
            p.TextDecorations, p.ForegroundBrush, p.BackgroundBrush, fontFeatures: FontFeatures);
    }
    // Gaps inside fenced code (no syntax span). Kept across builds while the fonts stay the same, so the style
    // overrides compare equal and the run cache (item 130) is not invalidated at every code block.
    private TextRunProperties? _plainCode;
    private object? _plainCodeKey;
    private TextRunProperties PlainCode()
    {
        var key = (FontFamily, FontStyle, FontWeight, FontStretch, FontSize, Foreground, FontFeatures, Mdhub.Services.EditorFonts.CodeFamily);
        if (_plainCode is null || !Equals(key, _plainCodeKey)) { _plainCode = CodeProps(null); _plainCodeKey = key; }
        return _plainCode;
    }
    // Splits the sorted, non-overlapping overrides at code boundaries; code parts (and unstyled gaps in code) get the code font.
    private ValueSpan<TextRunProperties>[] WithCodeFont(List<ValueSpan<TextRunProperties>> styles, int length)
    {
        if (!Mdhub.Services.EditorFonts.SeparateCodeFont) return styles.ToArray();
        var code = new List<(int Start, int End)>();
        if (SourceLanguage is not null) code.Add((0, length));
        foreach (var block in _syntax.Blocks) if (block.Kind == SyntaxBlockKind.Code) code.Add((block.Start, Math.Min(block.End, length)));
        foreach (var span in _syntax.Spans) if (span.CodeBackground && StyleInlineCode) code.Add((span.Start, Math.Min(span.End, length)));
        if (code.Count == 0) return styles.ToArray();
        code.Sort((a, b) => a.Start.CompareTo(b.Start));
        var cuts = new SortedSet<int>();
        foreach (var s in styles) { cuts.Add(s.Start); cuts.Add(s.Start + s.Length); }
        foreach (var (a, b) in code) { cuts.Add(Math.Max(0, a)); cuts.Add(Math.Max(0, b)); }
        var result = new List<ValueSpan<TextRunProperties>>();
        int si = 0, ci = 0, prev = -1;
        foreach (var cut in cuts)
        {
            if (prev >= 0 && cut > prev)
            {
                while (si < styles.Count && styles[si].Start + styles[si].Length <= prev) si++;
                while (ci < code.Count && code[ci].End <= prev) ci++;
                var style = si < styles.Count && styles[si].Start <= prev ? styles[si].Value : null;
                var inCode = ci < code.Count && code[ci].Start <= prev;
                if (inCode) result.Add(new(prev, cut - prev, style is null ? PlainCode() : CodeProps(style)));
                else if (style is not null) result.Add(new(prev, cut - prev, style));
            }
            prev = cut;
        }
        return result.ToArray();
    }

    // Item 119: skip the stock TextLayout invalidation when the selection stays collapsed (caret move only).
    // TextPresenter.OnPropertyChanged always invalidates: it calls virtual InvalidateTextLayout when
    // SelectionForegroundBrush is set, otherwise the private InvalidateTextLayoutKeepCache. The editor's
    // brush is typically unset, so overriding InvalidateTextLayout cannot catch this path. For a skip we
    // call Control.OnPropertyChanged (TextPresenter's base) so listeners still run, then InvalidateVisual
    // for the caret, without disposing the layout or invalidating measure.
    // SelectionStart and SelectionEnd are often updated as a pair, so the first change can look like a
    // temporary range; the decision is finished at DispatcherPriority.Send once both have settled.
    static readonly Action<TextPresenter, AvaloniaPropertyChangedEventArgs> CallControlOnPropertyChanged = CreateControlOnPropertyChanged();

    static Action<TextPresenter, AvaloniaPropertyChangedEventArgs> CreateControlOnPropertyChanged()
    {
        var baseType = typeof(TextPresenter).BaseType
            ?? throw new InvalidOperationException("TextPresenter has no base type.");
        var method = baseType.GetMethod(nameof(OnPropertyChanged), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(AvaloniaPropertyChangedEventArgs)])
            ?? throw new InvalidOperationException(baseType.Name + ".OnPropertyChanged is missing.");
        var dm = new DynamicMethod("CallControlOnPropertyChanged", typeof(void),
            [typeof(TextPresenter), typeof(AvaloniaPropertyChangedEventArgs)], typeof(TextPresenter).Module, skipVisibility: true);
        var il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Action<TextPresenter, AvaloniaPropertyChangedEventArgs>>();
    }

    // The selection is part of the layout only as a foreground style (see StockSelectionStyles and CreateTextLayout).
    bool SelectionAffectsLayout => ShowSelectionHighlight && SelectionForegroundBrush is not null;

    bool _selectionBatchFromCollapsed;
    bool _selectionDecisionPosted;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == SelectionStartProperty || change.Property == SelectionEndProperty)
        {
            HandleSelectionIndexChanged(change);
            return;
        }
        base.OnPropertyChanged(change);
        if (change.Property == HighlightMarkdownProperty || change.Property == SourceLanguageProperty || change.Property == StyleInlineCodeProperty)
        { _cachedText = null; InvalidateTextLayout(); SyntaxChanged?.Invoke(this, EventArgs.Empty); }
    }

    void HandleSelectionIndexChanged(AvaloniaPropertyChangedEventArgs change)
    {
        var other = change.Property == SelectionStartProperty ? SelectionEnd : SelectionStart;
        var oldVal = change.GetOldValue<int>();
        var newVal = change.GetNewValue<int>();
        var wasEmpty = oldVal == other;
        var isEmpty = newVal == other;

        // Without a selection foreground brush the selection adds no text style, so the layout does not depend on it:
        // the selection rectangles are drawn in Render, which only needs InvalidateVisual. This keeps shift+arrow and
        // drag-select from rebuilding the whole document layout on every step.
        if (!SelectionAffectsLayout || (wasEmpty && isEmpty))
        {
            SkipStockSelectionInvalidation(change);
            return;
        }

        if (wasEmpty && !isEmpty)
        {
            // First half of a collapsed caret move (Start then End), or a real selection starting from a caret.
            _selectionBatchFromCollapsed = true;
            SkipStockSelectionInvalidation(change);
            if (!_selectionDecisionPosted)
            {
                _selectionDecisionPosted = true;
                Dispatcher.UIThread.Post(FinishSelectionLayoutDecision, DispatcherPriority.Send);
            }
            return;
        }

        if (_selectionBatchFromCollapsed && isEmpty)
        {
            // Second half of a collapsed caret move: transient range, now collapsed again.
            _selectionBatchFromCollapsed = false;
            SkipStockSelectionInvalidation(change);
            return;
        }

        // Real selection appeared, changed, or cleared (including non-empty to empty).
        _selectionBatchFromCollapsed = false;
        base.OnPropertyChanged(change);
    }

    void SkipStockSelectionInvalidation(AvaloniaPropertyChangedEventArgs change)
    {
        CallControlOnPropertyChanged(this, change);
        InvalidateVisual();
    }

    void FinishSelectionLayoutDecision()
    {
        _selectionDecisionPosted = false;
        if (!_selectionBatchFromCollapsed) return;
        _selectionBatchFromCollapsed = false;
        if (SelectionStart != SelectionEnd && SelectionAffectsLayout) InvalidateTextLayout();
        else InvalidateVisual();
    }

    private GenericTextRunProperties Props(SyntaxColor color, SyntaxFont font, bool codeBackground)
    {
        var key = (FontFamily, FontSize, FontFeatures);
        if (key != _propertiesKey) { _properties.Clear(); _propertiesKey = key; }
        if (_properties.TryGetValue((color, font, codeBackground), out var p)) return p;
        var typeface = new Typeface(FontFamily, font.HasFlag(SyntaxFont.Italic) ? FontStyle.Italic : FontStyle,
            font.HasFlag(SyntaxFont.Bold) ? FontWeight.Bold : FontWeight, FontStretch);
        p = new GenericTextRunProperties(typeface, FontSize,
            textDecorations: font.HasFlag(SyntaxFont.Strike) ? TextDecorations.Strikethrough : null,
            foregroundBrush: BrushFor(color) ?? Foreground,
            backgroundBrush: codeBackground ? InlineCodeBackground : null,
            fontFeatures: FontFeatures);
        return _properties[(color, font, codeBackground)] = p;
    }

    // Avalonia 12.1.4 TextPresenter stores the measure/arrange size in a private field; maxWidth/maxHeight treat zero as infinity.
    static readonly FieldInfo ConstraintField = typeof(TextPresenter).GetField("_constraint", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TextPresenter._constraint is missing.");
    static readonly FieldInfo TextLayoutField = typeof(TextPresenter).GetField("_textLayout", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TextPresenter._textLayout is missing.");
    static readonly MethodInfo EnsureCaretBoundsMethod = typeof(TextPresenter).GetMethod("EnsureCaretBounds", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TextPresenter.EnsureCaretBounds is missing.");

    // Avalonia.Utilities.MathUtilities is internal; this is the 12.1.4 IsZero used by CreateTextLayoutInternal.
    const double DoubleEpsilon = 2.2204460492503131e-016;
    static bool IsZero(double value) => Math.Abs(value) < 10.0 * DoubleEpsilon;

    (double MaxWidth, double MaxHeight) LayoutMaxSize()
    {
        var constraint = ConstraintField.GetValue(this) is Size size ? size : default;
        return MaxSizeFromConstraint(constraint);
    }

    static (double MaxWidth, double MaxHeight) MaxSizeFromConstraint(Size constraint) =>
        (IsZero(constraint.Width) ? double.PositiveInfinity : constraint.Width,
            IsZero(constraint.Height) ? double.PositiveInfinity : constraint.Height);

    // Avalonia 12.1.4 MathUtilities.AreClose (the class is internal).
    static bool AreClose(double value1, double value2)
    {
        if (value1 == value2) return true;
        var eps = (Math.Abs(value1) + Math.Abs(value2) + 10.0) * DoubleEpsilon;
        return Math.Abs(value1 - value2) < eps;
    }

    // A still-valid layout can be kept across MeasureOverride: wrap-off ignores width,
    // wrap-on needs an equivalent width, and a tighter height must not start clipping.
    bool CanReuseLayout(TextLayout layout, Size availableSize)
    {
        var (maxWidth, maxHeight) = MaxSizeFromConstraint(availableSize);
        if (TextWrapping != TextWrapping.NoWrap && !AreClose(layout.MaxWidth, maxWidth)) return false;
        if (AreClose(layout.MaxHeight, maxHeight)) return true;
        var clipped = !double.IsPositiveInfinity(layout.MaxHeight) && layout.Height >= layout.MaxHeight - 0.5;
        return !clipped && (double.IsPositiveInfinity(maxHeight) || layout.Height <= maxHeight);
    }

    // Item 121: stock MeasureOverride always disposes the layout. Reuse it when the new
    // constraint would produce the same line breaking; text/font/theme/highlighting/selection/wrap
    // still go through InvalidateTextLayout and force a rebuild.
    protected override Size MeasureOverride(Size availableSize)
    {
        if (TextLayoutField.GetValue(this) is TextLayout existing && !CanReuseLayout(existing, availableSize))
        {
            existing.Dispose();
            TextLayoutField.SetValue(this, null);
        }
        ConstraintField.SetValue(this, availableSize);
        InvalidateArrange();
        var layout = TextLayout;
        EnsureCaretBoundsMethod.Invoke(this, null);
        return new Size(layout.WidthIncludingTrailingWhitespace, layout.Height);
    }

    // Item 122: stock ArrangeOverride rebuilds whenever measure wrote a different width
    // (Infinity vs a finite arrange width with wrap off). Reuse the layout when the
    // arranged width would not change line breaking; still update _constraint like stock.
    protected override Size ArrangeOverride(Size finalSize)
    {
        var finalWidth = finalSize.Width;
        var textWidth = Math.Ceiling(TextLayout.WidthIncludingTrailingWhitespace);
        if (finalSize.Width < textWidth) finalSize = finalSize.WithWidth(textWidth);

        var constraint = ConstraintField.GetValue(this) is Size size ? size : default;
        if (!AreClose(constraint.Width, finalWidth))
        {
            var arranged = new Size(Math.Ceiling(finalWidth), double.PositiveInfinity);
            if (TextLayoutField.GetValue(this) is TextLayout existing && !CanReuseLayout(existing, arranged))
            {
                existing.Dispose();
                TextLayoutField.SetValue(this, null);
            }
            ConstraintField.SetValue(this, arranged);
            _ = TextLayout;
            EnsureCaretBoundsMethod.Invoke(this, null);
        }
        return finalSize;
    }

    // Item 130: shaped runs are kept in a TextRunCache across edits. The cache is keyed by the text index where each
    // paragraph (logical line) starts, so after an edit only entries from the first line whose text or styles changed
    // are dropped (InvalidateFrom); everything before it is reused instead of being shaped again. Anything that changes
    // how all text is shaped (font, size, foreground, spacing, direction, tab width) drops the whole cache.
    // Item 132: only without word wrap (see PrepareRunCache).
    // Item 116 shared a cache without this invalidation, so edited lines kept stale glyphs.
    private sealed class RunCacheSlot
    {
        public readonly TextRunCache Cache = new();
        public string? Text;
        public ValueSpan<TextRunProperties>[] Styles = [];
        public object? Key;
    }
    // The presenter's own (brushless) layout, and the coloured whole-text layout the minimap draws (item 133).
    private readonly RunCacheSlot _mainCache = new(), _coloredCache = new();
    private GenericTextRunProperties? _tabProps;
    private object? _tabPropsKey;

    /// <summary>Test hook: the text index the last layout build re-shaped from (0 = everything, -1 = nothing).</summary>
    public int LastReshapeFrom { get; private set; }

    private TextRunCache? PrepareRunCache(RunCacheSlot slot, string text, IReadOnlyList<ValueSpan<TextRunProperties>>? styles, bool tabbed, double tabWidth)
    {
        // With word wrap on, Avalonia 12.1.4 re-shapes each wrapped line's paragraph remainder through the cache, which
        // made a full re-shape several times slower than no cache in a narrow pane (80 KB file in the split preview
        // layout: about 650 ms instead of 70 ms). The cache is only used without wrapping.
        if (TextWrapping != TextWrapping.NoWrap)
        {
            if (slot.Text is not null) { slot.Cache.Invalidate(); slot.Text = null; slot.Styles = []; }
            if (slot == _mainCache) LastReshapeFrom = 0;
            return null;
        }
        var key = (FontFamily, FontStyle, FontWeight, FontStretch, FontSize, Foreground, FontFeatures, LineHeight, LetterSpacing,
            FlowDirection, TextAlignment, tabbed, tabWidth);
        var current = styles is null ? [] : styles as ValueSpan<TextRunProperties>[] ?? styles.ToArray();
        int from;
        if (slot.Text is null || !Equals(key, slot.Key))
        {
            slot.Cache.Invalidate();
            from = 0;
        }
        else
        {
            from = Math.Min(FirstTextChange(slot.Text, text), FirstStyleChange(slot.Styles, current));
            if (from < int.MaxValue)
            {
                // Back up to the start of the logical line: the paragraph holding the change is keyed by that index.
                from = Math.Min(from, text.Length);
                from = from == 0 ? 0 : text.AsSpan(0, from).LastIndexOfAny('\n', '\r') + 1;
                slot.Cache.InvalidateFrom(from);
            }
        }
        if (slot == _mainCache) LastReshapeFrom = from == int.MaxValue ? -1 : from;
        slot.Key = key;
        slot.Text = text;
        slot.Styles = current;
        return slot.Cache;
    }

    private static int FirstTextChange(string old, string text)
    {
        if (ReferenceEquals(old, text)) return int.MaxValue;
        var prefix = old.AsSpan().CommonPrefixLength(text);
        return prefix == old.Length && prefix == text.Length ? int.MaxValue : prefix;
    }

    // The first text index where the style overrides differ (same start, length and properties object).
    private static int FirstStyleChange(ValueSpan<TextRunProperties>[] old, ValueSpan<TextRunProperties>[] current)
    {
        var count = Math.Min(old.Length, current.Length);
        for (var i = 0; i < count; i++)
        {
            var a = old[i]; var b = current[i];
            if (a.Start != b.Start || a.Length != b.Length || !ReferenceEquals(a.Value, b.Value)) return Math.Min(a.Start, b.Start);
        }
        if (old.Length > count) return old[count].Start;
        if (current.Length > count) return current[count].Start;
        return int.MaxValue;
    }

    /// <summary>Test hook: build styled text through Avalonia's own text source (the pre-item-131 path).</summary>
    public static bool UseStockStyledSource { get; set; }

    // Same arguments as Avalonia 12.1.4 CreateTextLayoutInternal, with this presenter's TextRunCache.
    // Item 131: with style overrides, Avalonia's string-based text source looks up the overrides for each run with a
    // scan, which grows with the number of syntax spans; the presenter's own source (TabSource, used for tabs since
    // item 70) finds them by binary search and gives the same runs, so styled text always goes through it.
    TextLayout StockLayout(string text, IReadOnlyList<ValueSpan<TextRunProperties>>? styles)
    {
        if (styles is { Count: > 0 } && !UseStockStyledSource) return Tabbed(text, styles);
        var (maxWidth, maxHeight) = LayoutMaxSize();
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var cache = PrepareRunCache(_mainCache, text, styles, tabbed: false, tabWidth: 0);
        return new TextLayout(text, typeface, FontSize, Foreground, TextAlignment, TextWrapping, null, null,
            FlowDirection, maxWidth, maxHeight, LineHeight, LetterSpacing, 0, FontFeatures, styles, cache);
    }

    ValueSpan<TextRunProperties>[]? StockSelectionStyles()
    {
        var start = Math.Min(SelectionStart, SelectionEnd);
        var length = Math.Max(SelectionStart, SelectionEnd) - start;
        if (!ShowSelectionHighlight || length <= 0 || SelectionForegroundBrush is not { } brush) return null;
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        return [new ValueSpan<TextRunProperties>(start, length,
            new GenericTextRunProperties(typeface, FontSize, foregroundBrush: brush, fontFeatures: FontFeatures))];
    }

    // Test hook: how many text layouts this presenter has built.
    public int LayoutBuilds { get; private set; }

    // Item 118: build one layout from _constraint. Preedit still uses the stock path (combined text + underline).

    protected override TextLayout CreateTextLayout()
    {
        LayoutBuilds++;
        _layoutVersion++;
        _windowLayout?.Dispose(); _windowLayout = null;
        _coloredLayout?.Dispose(); _coloredLayout = null;
        _lineTops = null;
        if (!string.IsNullOrEmpty(PreeditText)) { _drawnByPresenter = true; return base.CreateTextLayout(); }
        var text = Text ?? "";
        var tabbed = text.Contains('\t');
        if (!HighlightMarkdown && SourceLanguage is null) return Finish(text, StockSelectionStyles(), tabbed);
        if (_cachedText != text) { _cachedText = text; _syntax = HighlightMarkdown ? _highlighter.Run(text) : _sourceHighlighter.Run(text, SourceLanguage); SyntaxChanged?.Invoke(this, EventArgs.Empty); }
        if (_syntax.Spans.Count == 0 && (_syntax.Blocks.Count == 0 || !Mdhub.Services.EditorFonts.SeparateCodeFont)) return Finish(text, StockSelectionStyles(), tabbed);
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var styles = new List<ValueSpan<TextRunProperties>>(_syntax.Spans.Count + 2);
        var selStart = Math.Min(SelectionStart, SelectionEnd);
        var selEnd = Math.Max(SelectionStart, SelectionEnd);
        var selection = ShowSelectionHighlight && selEnd > selStart && SelectionForegroundBrush is { } selectionBrush
            ? new GenericTextRunProperties(typeface, FontSize, foregroundBrush: selectionBrush, fontFeatures: FontFeatures) : null;
        if (selection is null) selEnd = selStart = -1;
        var selectionAdded = false;
        foreach (var span in _syntax.Spans)
        {
            if (span.Length <= 0 || span.Start >= text.Length) continue;
            var start = span.Start; var end = Math.Min(span.End, text.Length);
            var color = span.Color;
            if (!Mdhub.Services.EditorBehavior.Current.CodeSyntaxHighlighting && (color is >= SyntaxColor.CodeText and <= SyntaxColor.CodeAttribute || color == SyntaxColor.InlineCode)) color = SyntaxColor.Default;
            if (!StyleInlineCode && span.CodeBackground) color = SyntaxColor.Default;
            var props = Props(color, span.Font, span.CodeBackground && StyleInlineCode);
            // The selection colour takes precedence: cut syntax spans around it.
            if (selection is not null && start < selEnd && end > selStart)
            {
                if (start < selStart) styles.Add(new(start, selStart - start, props));
                if (!selectionAdded) { styles.Add(new(selStart, selEnd - selStart, selection)); selectionAdded = true; }
                if (end > selEnd) styles.Add(new(selEnd, end - selEnd, props));
                continue;
            }
            if (selection is not null && !selectionAdded && start >= selEnd) { styles.Add(new(selStart, selEnd - selStart, selection)); selectionAdded = true; }
            styles.Add(new(start, end - start, props));
        }
        if (selection is not null && !selectionAdded) styles.Add(new(selStart, selEnd - selStart, selection));
        return Finish(text, WithCodeFont(styles, text.Length), tabbed);
    }

    // ---- Item 133: draw only the visible lines ----
    // TextPresenter.Render (sealed) draws the whole TextLayout every frame: every keystroke, selection change and caret
    // blink re-recorded all ~4,000 lines of a 70 KB file, and every new layout created new glyph runs for all of them.
    // The presenter's layout now carries the same text, fonts and line breaks but no foreground brush, so drawing it
    // does nothing (ShapedTextRun.Draw returns early). VisibleTextLayer, on top of the presenter, draws a small
    // coloured layout of only the paragraphs in view, from the same text source, styles and width, so its glyphs and
    // lines are identical to the presenter's. Geometry (caret, hit testing, overlays, gutter) still uses TextLayout.

    /// <summary>Test hook: draw the whole coloured text through the presenter itself (the pre-item-133 behaviour).</summary>
    public static bool DrawAllText { get; set; }

    private int _layoutVersion;
    private string _drawText = "";
    private ValueSpan<TextRunProperties>[] _drawStyles = [];
    private bool _drawTabbed;
    private bool _drawnByPresenter = true;
    private TextLayout? _windowLayout;
    private (int Version, int Start, int End) _windowKey;
    private TextLayout? _coloredLayout;
    private double[]? _lineTops;
    private Dictionary<TextRunProperties, TextRunProperties> _hidden = new(ReferenceEqualityComparer.Instance);
    private GenericTextRunProperties? _hiddenDefault;
    private object? _hiddenDefaultKey;

    /// <summary>True when the text is drawn by VisibleTextLayer instead of by this presenter.</summary>
    public bool DrawsVisibleLinesOnly => !_drawnByPresenter;
    /// <summary>Changes whenever a new layout is built.</summary>
    public int LayoutVersion => _layoutVersion;
    /// <summary>The text the current layout was built from.</summary>
    public string LayoutText => _drawText;

    private TextLayout Finish(string text, IReadOnlyList<ValueSpan<TextRunProperties>>? styles, bool tabbed)
    {
        _drawText = text;
        _drawStyles = styles is null ? [] : styles as ValueSpan<TextRunProperties>[] ?? styles.ToArray();
        _drawTabbed = tabbed;
        _drawnByPresenter = DrawAllText;
        if (DrawAllText) return tabbed || (styles is { Count: > 0 } && !UseStockStyledSource) ? Tabbed(text, styles) : StockLayout(text, styles);
        // Same text source as the coloured layouts, with every run's brushes removed.
        var previous = _hidden;
        _hidden = new(ReferenceEqualityComparer.Instance);
        var hidden = new ValueSpan<TextRunProperties>[_drawStyles.Length];
        for (var i = 0; i < hidden.Length; i++)
        {
            var span = _drawStyles[i];
            if (!_hidden.TryGetValue(span.Value, out var h) && !previous.TryGetValue(span.Value, out h)) h = Hidden(span.Value);
            _hidden[span.Value] = h;
            hidden[i] = new(span.Start, span.Length, h);
        }
        return Tabbed(text, hidden, visible: false);
    }

    private static GenericTextRunProperties Hidden(TextRunProperties p) =>
        new(p.Typeface, p.FontRenderingEmSize, textDecorations: null, foregroundBrush: null, backgroundBrush: null,
            baselineAlignment: p.BaselineAlignment, cultureInfo: p.CultureInfo, fontFeatures: p.FontFeatures);

    /// <summary>A coloured layout of text [start, end) of the current layout, laid out exactly like it. start must be a paragraph start.</summary>
    public TextLayout WindowLayout(int start, int end)
    {
        _ = TextLayout;
        start = Math.Clamp(start, 0, _drawText.Length);
        end = Math.Clamp(end, start, _drawText.Length);
        if (_windowLayout is not null && _windowKey == (_layoutVersion, start, end)) return _windowLayout;
        _windowLayout?.Dispose();
        _windowLayout = BuildColored(start, end);
        _windowKey = (_layoutVersion, start, end);
        return _windowLayout;
    }

    /// <summary>The whole text, coloured (for the minimap and tests). Built on demand and kept until the next layout.</summary>
    public TextLayout ColoredTextLayout
    {
        get
        {
            var layout = TextLayout;
            if (_drawnByPresenter) return layout;
            return _coloredLayout ??= BuildColored(0, _drawText.Length, whole: true);
        }
    }

    private TextLayout BuildColored(int start, int end, bool whole = false)
    {
        var text = start == 0 && end == _drawText.Length ? _drawText : _drawText[start..end];
        var styles = new List<ValueSpan<TextRunProperties>>();
        // First style that ends after start (the styles are sorted and disjoint).
        int lo = 0, hi = _drawStyles.Length;
        while (lo < hi) { var mid = (lo + hi) >>> 1; if (_drawStyles[mid].Start + _drawStyles[mid].Length <= start) lo = mid + 1; else hi = mid; }
        for (var i = lo; i < _drawStyles.Length && _drawStyles[i].Start < end; i++)
        {
            var s = _drawStyles[i];
            var a = Math.Max(s.Start, start); var b = Math.Min(s.Start + s.Length, end);
            if (b > a) styles.Add(new(a - start, b - a, s.Value));
        }
        // The whole coloured text keeps its own run cache, so a minimap refresh after an edit re-shapes only from the edit.
        return Tabbed(text, styles, visible: true, useCache: whole, unlimitedHeight: true, coloredCache: whole);
    }

    /// <summary>The top of each line of TextLayout, plus the total height at the end.</summary>
    public double[] LineTops()
    {
        var lines = TextLayout.TextLines;
        if (_lineTops is { } tops && tops.Length == lines.Count + 1) return tops;
        tops = new double[lines.Count + 1];
        for (var i = 0; i < lines.Count; i++) tops[i + 1] = tops[i] + lines[i].Height;
        return _lineTops = tops;
    }

    /// <summary>Where RenderInternal draws the layout (TextPresenter offsets it only for Center/Bottom alignment).</summary>
    public double LayoutTop
    {
        get
        {
            var height = TextLayout.Height;
            if (Bounds.Height >= height) return 0;
            return VerticalAlignment switch { Avalonia.Layout.VerticalAlignment.Center => (Bounds.Height - height) / 2, Avalonia.Layout.VerticalAlignment.Bottom => Bounds.Height - height, _ => 0 };
        }
    }

    static readonly FieldInfo CaretBlinkField = typeof(TextPresenter).GetField("_caretBlink", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TextPresenter._caretBlink is missing.");
    static readonly MethodInfo CaretPointsMethod = typeof(TextPresenter).GetMethod("GetCaretPoints", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("TextPresenter.GetCaretPoints is missing.");

    /// <summary>The caret line as TextPresenter.Render draws it, or null while it is hidden (blink off, selection).</summary>
    public (Point Top, Point Bottom, IImmutableBrush Brush)? CaretLine()
    {
        if (SelectionStart != SelectionEnd || CaretBlinkField.GetValue(this) is not true) return null;
        var brush = CaretBrush?.ToImmutable();
        if (brush is null)
        {
            // Same fallback as TextPresenter.Render: the inverted background, else opaque black (not a theme colour).
            if ((Background as ISolidColorBrush)?.Color is { } c) brush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(new Color(255, (byte)~c.R, (byte)~c.G, (byte)~c.B));
            else brush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(0xFF000000);
        }
        var (a, b) = ((Point, Point))CaretPointsMethod.Invoke(this, null)!;
        return (a, b, brush);
    }

    // Item 70: a tab character is TabSize spaces wide (the gear's tab size). Same text, styles and wrapping as the
    // regular layout, built through a paragraph whose incremental tab is TabSize space widths.
    public double TabWidth
    {
        get
        {
            var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
            using var space = new TextLayout(" ", typeface, FontSize, null);
            return space.WidthIncludingTrailingWhitespace * Mdhub.Services.EditorBehavior.Current.TabSize;
        }
    }

    private TextLayout Tabbed(string text, IReadOnlyList<ValueSpan<TextRunProperties>>? styles, bool visible = true, bool useCache = true, bool unlimitedHeight = false, bool coloredCache = false)
    {
        var (maxWidth, maxHeight) = LayoutMaxSize();
        if (unlimitedHeight) maxHeight = double.PositiveInfinity;
        var tabWidth = TabWidth;
        var cache = useCache ? PrepareRunCache(coloredCache ? _coloredCache : _mainCache, text, styles, tabbed: true, tabWidth) : null;
        // One default-properties object while the font and foreground stay the same, so cached runs and new runs share it.
        var propsKey = (FontFamily, FontStyle, FontWeight, FontStretch, FontSize, Foreground, FontFeatures);
        if (_tabProps is null || !Equals(propsKey, _tabPropsKey))
        {
            _tabProps = new GenericTextRunProperties(new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), FontSize,
                foregroundBrush: Foreground, fontFeatures: FontFeatures);
            _tabPropsKey = propsKey;
        }
        TextRunProperties props = _tabProps;
        if (!visible)
        {
            var hiddenKey = (propsKey, tabWidth);
            if (_hiddenDefault is null || !Equals(hiddenKey, _hiddenDefaultKey)) { _hiddenDefault = Hidden(_tabProps); _hiddenDefaultKey = hiddenKey; }
            props = _hiddenDefault;
        }
        var paragraph = new TabParagraph(FlowDirection, TextAlignment, TextWrapping, LineHeight, LetterSpacing, props, tabWidth);
        return new TextLayout(new TabSource(text, props, styles), paragraph, TextTrimming.None, maxWidth, maxHeight, 0, cache);
    }

    private sealed class TabParagraph(FlowDirection flow, TextAlignment alignment, TextWrapping wrapping, double lineHeight, double letterSpacing, TextRunProperties props, double tab) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => flow;
        public override TextAlignment TextAlignment => alignment;
        public override double LineHeight => lineHeight;
        public override bool FirstLineInParagraph => true;
        public override TextRunProperties DefaultTextRunProperties => props;
        public override TextWrapping TextWrapping => wrapping;
        public override double Indent => 0;
        public override double DefaultIncrementalTab => tab;
        public override double LetterSpacing => letterSpacing;
    }

    // When the styles are sorted by Start and do not overlap (the usual case), the style at an index is found by binary
    // search. The old linear scan per run made a tab-containing document quadratic in the number of syntax spans.
    // Anything else keeps the original first-match scan, so the result is the same either way.
    private sealed class TabSource(string text, TextRunProperties props, IReadOnlyList<ValueSpan<TextRunProperties>>? styles) : ITextSource
    {
        private readonly bool _sorted = IsSortedAndDisjoint(styles);

        private static bool IsSortedAndDisjoint(IReadOnlyList<ValueSpan<TextRunProperties>>? styles)
        {
            if (styles is null) return true;
            for (var i = 1; i < styles.Count; i++)
                if (styles[i].Start < styles[i - 1].Start + styles[i - 1].Length) return false;
            return true;
        }

        public TextRun? GetTextRun(int index)
        {
            // Like Avalonia's own string source: no end-of-paragraph run, so the last line's Length counts only real text.
            if (index >= text.Length) return null;
            var run = props; var length = text.Length - index;
            if (styles is not null && !_sorted)
            {
                foreach (var s in styles)
                {
                    if (s.Start <= index && index < s.Start + s.Length) { run = s.Value; length = Math.Min(length, s.Start + s.Length - index); break; }
                    if (s.Start > index) length = Math.Min(length, s.Start - index);
                }
            }
            else if (styles is { Count: > 0 })
            {
                // Last style starting at or before index.
                int lo = 0, hi = styles.Count - 1, at = -1;
                while (lo <= hi)
                {
                    var mid = (lo + hi) >>> 1;
                    if (styles[mid].Start <= index) { at = mid; lo = mid + 1; } else hi = mid - 1;
                }
                if (at >= 0 && index < styles[at].Start + styles[at].Length)
                {
                    run = styles[at].Value;
                    length = Math.Min(length, styles[at].Start + styles[at].Length - index);
                }
                else if (at + 1 < styles.Count) length = Math.Min(length, styles[at + 1].Start - index);
            }
            return new TextCharacters(text.AsMemory(index, length), run);
        }
    }
}
