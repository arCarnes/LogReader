namespace LogReader.App.Controls;

using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

/// <summary>Measures the whole row and draws the horizontal region near the scroll viewer.</summary>
public sealed class LongLogLineText : Control
{
    private const int SegmentLength = 1024;
    private const int MaximumSegmentLength = 2 * SegmentLength;
    private const int MaximumSegments = 256;
    private const double DrawingMargin = 256;
    private readonly record struct Segment(int Start, int Length, double Left, double Width, double Baseline);
    private readonly List<Segment> _segments = [];
    private ScrollViewer? _viewer;
    private double _width;
    private double _baseline;
    private double _drawingStart;
    private double _drawingEnd;
    private DrawingGroup? _drawing;

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(LongLogLineText), new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public LongLogLineText()
    {
        Loaded += (_, _) =>
        {
            AttachScrollViewer();
            InvalidateVisual();
        };
        Unloaded += (_, _) =>
        {
            if (_viewer != null)
                _viewer.ScrollChanged -= ScrollViewer_ScrollChanged;
            _viewer = null;
            _drawing = null;
        };
    }

    // Only split left-to-right log text. Let the usual TextBlock handle complex paragraphs.
    internal static bool CanSegment(string text)
    {
        if (text.Length < 2 * SegmentLength || text.Length >= SegmentLength * MaximumSegments)
            return false;

        var index = 0;
        while (index < text.Length)
        {
            var ascii = text.AsSpan(index).IndexOfAnyExceptInRange(' ', '~');
            if (ascii < 0)
                break;

            index += ascii;
            if (text[index] is >= '\u00C0' and <= '\u00FF')
            {
                index++;
                continue;
            }

            // Standalone emoji are neutral and never split across segments.
            if (!char.IsSurrogatePair(text, index) || char.ConvertToUtf32(text, index) is < 0x1F300 or > 0x1FAFF)
                return false;
            index += 2;
        }

        // A long token can have no safe cut. Keep those rows on the native text path.
        for (var start = 0; text.Length - start > MaximumSegmentLength;)
        {
            var end = FindBoundary(text, start);
            if (end - start > MaximumSegmentLength)
                return false;
            start = end;
        }

        return true;
    }

    protected override Size MeasureOverride(Size constraint)
    {
        _drawing = null;
        _segments.Clear();
        _width = 0;
        _baseline = 0;
        var descent = 0d;
        var text = Text ?? string.Empty;
        // The short path retains native typography for user-configurable fonts. Only
        // segment Consolas, where the permitted boundaries have no kerning or ligatures.
        var segmentText = FlowDirection == FlowDirection.LeftToRight &&
            string.Equals(FontFamily.Source, "Consolas", StringComparison.OrdinalIgnoreCase) && CanSegment(text);
        for (var start = 0; start < text.Length;)
        {
            var end = segmentText ? FindBoundary(text, start) : text.Length;
            var formatted = Format(text.Substring(start, end - start));
            var width = formatted.WidthIncludingTrailingWhitespace;
            _segments.Add(new Segment(start, end - start, _width, width, formatted.Baseline));
            _width += width;
            _baseline = Math.Max(_baseline, formatted.Baseline);
            descent = Math.Max(descent, formatted.Height - formatted.Baseline);
            start = end;
        }
        InvalidateVisual();
        return new Size(_width, _baseline + descent);
    }

    private static int FindBoundary(string text, int start)
    {
        var limit = Math.Min(text.Length - 1, start + MaximumSegmentLength);
        for (var end = start + SegmentLength; end <= limit; end++)
        {
            var before = text[end - 1];
            var after = text[end];
            if ((before == ' ' && after is >= '!' and <= '~') ||
                (before == after && before is >= 'a' and <= 'z' and not 'f'))
                return end;
        }

        return text.Length;
    }

    private FormattedText Format(string text)
        => new(text, Language.GetSpecificCulture(), FlowDirection, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            FontSize, Foreground, null, TextOptions.GetTextFormattingMode(this), VisualTreeHelper.GetDpi(this).PixelsPerDip);

    protected override void OnRender(DrawingContext drawingContext)
    {
        var (start, end) = GetVisibleRange();
        if (_drawing == null || start < _drawingStart || end > _drawingEnd)
        {
            _drawingStart = start - DrawingMargin;
            _drawingEnd = end + DrawingMargin;
            _drawing = new DrawingGroup();
            using var context = _drawing.Open();
            foreach (var segment in _segments)
            {
                if (segment.Left + segment.Width <= _drawingStart || segment.Left >= _drawingEnd)
                    continue;

                context.DrawText(Format(Text.Substring(segment.Start, segment.Length)),
                    new Point(segment.Left, _baseline - segment.Baseline));
            }
        }

        drawingContext.DrawDrawing(_drawing);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ForegroundProperty)
        {
            _drawing = null;
            InvalidateVisual();
        }
        else if (e.Property == FontFamilyProperty || e.Property == FontSizeProperty || e.Property == FontWeightProperty ||
                 e.Property == FontStyleProperty || e.Property == FontStretchProperty || e.Property == LanguageProperty ||
                 e.Property == FlowDirectionProperty || e.Property == TextOptions.TextFormattingModeProperty)
        {
            InvalidateMeasure();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateMeasure();
    }

    private void AttachScrollViewer()
    {
        if (_viewer != null)
            return;

        for (DependencyObject? parent = VisualTreeHelper.GetParent(this); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is not ScrollViewer viewer)
                continue;
            _viewer = viewer;
            viewer.ScrollChanged += ScrollViewer_ScrollChanged;
            break;
        }
    }

    private void ScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, _viewer) || (e.HorizontalChange == 0 && e.ViewportWidthChange == 0))
            return;

        var (start, end) = GetVisibleRange();
        if (start < _drawingStart || end > _drawingEnd)
            InvalidateVisual();
    }

    private (double Start, double End) GetVisibleRange()
    {
        if (_viewer is not { ViewportWidth: > 0 } viewer)
            return (0, Math.Min(_width, 1024));

        var start = -TranslatePoint(default, viewer).X;
        return (start, start + viewer.ViewportWidth);
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LogLineTextAutomationPeer(this);

    private sealed class LogLineTextAutomationPeer(LongLogLineText owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => owner.Text ?? string.Empty;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
    }
}
