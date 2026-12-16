namespace LogReader.Tests;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using LogReader.App.Controls;

public class LongLogLineTextTests
{
    [Fact]
    public async Task RowKeepsNativeTextBlockWhenReturningToShortText()
    {
        await WpfTestHost.RunAsync(() =>
        {
            var panel = new LogLinePanel();
            TextElement.SetFontFamily(panel, new FontFamily("Consolas"));
            panel.Children.Add(new TextBlock());
            var nativeText = new TextBlock();
            panel.Children.Add(nativeText);

            panel.LineText = new string('p', 3_000);
            Assert.Equal(Visibility.Collapsed, nativeText.Visibility);
            Assert.IsType<LongLogLineText>(panel.Children[2]);

            TextElement.SetFontFamily(panel, new FontFamily("Arial"));
            Assert.Equal(2, panel.Children.Count);
            Assert.Equal(Visibility.Visible, nativeText.Visibility);
            TextElement.SetFontFamily(panel, new FontFamily("Consolas"));
            Assert.IsType<LongLogLineText>(panel.Children[2]);

            panel.LineText = "short";
            Assert.Equal(2, panel.Children.Count);
            Assert.Same(nativeText, panel.Children[1]);
            Assert.Equal(Visibility.Visible, nativeText.Visibility);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ScrollViewerDoesNotRetainARowRemovedBeforeLoaded()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var panel = new StackPanel();
            var viewer = new ScrollViewer { Content = panel };
            var removed = RenderAndRemoveUnloadedRow(viewer, panel);

            viewer.UpdateLayout();
            await WpfTestHost.FlushAsync();
            GC.Collect();
            Assert.False(removed.IsAlive);
            GC.KeepAlive(viewer);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RenderAndRemoveUnloadedRow(ScrollViewer viewer, StackPanel panel)
    {
        var row = new LongLogLineText
        {
            FontFamily = new FontFamily("Consolas"),
            Foreground = Brushes.Black,
            Text = new string('p', 3_000)
        };
        panel.Children.Add(row);
        var size = new Size(400, 120);
        viewer.Measure(size);
        viewer.Arrange(new Rect(size));
        Assert.NotEmpty(DrawnGlyphs(row));
        Assert.False(row.IsLoaded);

        panel.Children.Remove(row);
        return new WeakReference(row);
    }

    [Fact]
    public async Task DrawsTheEndOfLongRowsAfterScrollingAndRecycling()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            const string firstSuffix = " final-property=first";
            const string secondSuffix = " final-property=second";
            var prefix = "properties café 🎫 " + new string('p', 10_000);
            var row = new LongLogLineText
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = Brushes.Black,
                Text = prefix + firstSuffix
            };
            var viewer = new ScrollViewer
            {
                Content = row,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Visible,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var window = new Window { Width = 400, Height = 120, Content = viewer };
            try
            {
                WpfTestHost.ShowHidden(window);
                window.UpdateLayout();
                await WpfTestHost.FlushAsync();
                var initialWidth = viewer.ExtentWidth;
                Assert.True(initialWidth > 60_000);
                var firstGlyphs = ReferenceGlyphs(row, firstSuffix);
                Assert.False(DrawnGlyphs(row).TakeLast(firstGlyphs.Length).SequenceEqual(firstGlyphs));

                viewer.ScrollToRightEnd();
                await WpfTestHost.FlushAsync();
                Assert.Equal(firstGlyphs, DrawnGlyphs(row).TakeLast(firstGlyphs.Length));

                row.Text = prefix + secondSuffix;
                window.UpdateLayout();
                await WpfTestHost.FlushAsync();
                viewer.ScrollToRightEnd();
                await WpfTestHost.FlushAsync();
                var secondGlyphs = ReferenceGlyphs(row, secondSuffix);
                Assert.Equal(secondGlyphs, DrawnGlyphs(row).TakeLast(secondGlyphs.Length));

                row.FontSize = 16;
                await WpfTestHost.FlushAsync();
                Assert.True(viewer.ExtentWidth > initialWidth * 1.3);
                viewer.ScrollToRightEnd();
                await WpfTestHost.FlushAsync();
                var resizedGlyphs = ReferenceGlyphs(row, secondSuffix);
                Assert.Equal(resizedGlyphs, DrawnGlyphs(row).TakeLast(resizedGlyphs.Length));
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData("a\tb")]
    [InlineData("e\u0301")]
    [InlineData("تعليق")]
    public void ContextSensitiveTextKeepsTheStandardTemplate(string text)
        => Assert.False(LongLogLineText.CanSegment(new string('p', 3_000) + text));

    [Fact]
    public void LongTokenWithoutSafeBoundariesKeepsTheStandardTemplate()
        => Assert.False(LongLogLineText.CanSegment(string.Concat(Enumerable.Repeat("ab", 3_000))));

    private static ushort[] ReferenceGlyphs(LongLogLineText row, string text)
    {
        var typeface = new Typeface(row.FontFamily, row.FontStyle, row.FontWeight, row.FontStretch);
        var format = new FormattedText(text, CultureInfo.GetCultureInfo("en-US"), FlowDirection.LeftToRight,
            typeface, row.FontSize, row.Foreground, VisualTreeHelper.GetDpi(row).PixelsPerDip);
        var drawing = new DrawingGroup();
        using (var context = drawing.Open())
            context.DrawText(format, new Point());
        var glyphs = GetGlyphs(drawing).ToArray();
        Assert.NotEmpty(glyphs);
        return glyphs;
    }

    private static IEnumerable<ushort> DrawnGlyphs(Visual visual)
        => GetGlyphs(VisualTreeHelper.GetDrawing(visual));

    private static IEnumerable<ushort> GetGlyphs(Drawing? drawing)
        => drawing switch
        {
            GlyphRunDrawing glyphs => glyphs.GlyphRun.GlyphIndices,
            DrawingGroup group => group.Children.SelectMany(GetGlyphs),
            _ => []
        };
}
