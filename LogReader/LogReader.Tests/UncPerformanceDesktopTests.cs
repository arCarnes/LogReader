namespace LogReader.Tests;

using System.IO;
using System.Text;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Tests.UncPerformance;

[Collection(nameof(ExclusiveTestCollection))]
public sealed class UncPerformanceDesktopTests
{
    [Fact]
    [Trait("Category", "InteractiveDesktop")]
    public async Task LargeLogWindow_NativeDragAndWheelRenderExactIndexedDestinations()
    {
        InteractiveDesktop.RequireAvailable();
        var root = Path.Combine(Path.GetTempPath(), "WeezTail-gesture-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var drained = false;
        try
        {
            const string label = "gesture-smoke";
            var path = Path.Combine(root, label + ".log");
            var expected = LargeLogFixtures.Generate(path, 8L * LargeLogFixtures.MiB, FileEncoding.Utf8, default);
            var file = await FixtureStore.CaptureLargeAsync(label, path, FileEncoding.Utf8, true, null, default);
            var fixture = new LargeLogFile(file, null, expected.Lines, expected.OffsetDigest, expected.DenseStart,
                expected.WitnessLines);
            var gestures = new List<ScrollGestureMeasurements.Gesture>();
            await UiWorkflowMeasurements.RunLargeScopeAsync("local-smoke", [fixture], false, false,
                Path.Combine(root, "State"), default, gestures: gestures, dragCount: 1, holdIndexForPreview: true);
            drained = true;

            Assert.Collection(gestures,
                drag =>
                {
                    Assert.Equal("thumb-drag", drag.Name);
                    Assert.Equal(100, drag.Inputs.Count(input => input.Kind == "move"));
                    Assert.Contains(drag.Frames, frame => frame.ViewportLine > 0 && frame.ViewportLine < drag.FinalLine);
                    Assert.Equal(drag.FinalLine, drag.Frames[^1].ViewportLine);
                },
                wheel => AssertWheel(wheel, "wheel-spaced"),
                wheel => AssertWheel(wheel, "wheel-rapid"));
        }
        finally { if (drained) Directory.Delete(root, true); }

        static void AssertWheel(ScrollGestureMeasurements.Gesture gesture, string name)
        {
            Assert.Equal(name, gesture.Name);
            Assert.Equal(10, gesture.Inputs.Count);
            if (name == "wheel-spaced")
                Assert.Equal(10, gesture.WheelEvents.Count);
            else
                Assert.InRange(gesture.WheelEvents.Count, 1, 10);
            Assert.Equal(gesture.FinalLine, gesture.Frames[^1].ViewportLine);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "InteractiveDesktop")]
    public async Task LargeLogWindow_PublishesPreviewAndPreservesFullDump(bool contend, bool indexDuringScroll)
    {
        InteractiveDesktop.RequireAvailable();
        var root = Path.Combine(Path.GetTempPath(), "WeezTail-large-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var drained = false;
        try
        {
            var fixtures = new List<LargeLogFile>();
            for (var i = 0; i < (contend ? 3 : indexDuringScroll ? 2 : 1); i++)
            {
                var label = $"long-dumps-{i}";
                var path = Path.Combine(root, label + ".log");
                var expected = LargeLogFixtures.Generate(path, 8L * LargeLogFixtures.MiB, FileEncoding.Utf8, default);
                var file = await FixtureStore.CaptureLargeAsync(label, path, FileEncoding.Utf8, true, null, default);
                fixtures.Add(new LargeLogFile(file, null, expected.Lines, expected.OffsetDigest, expected.DenseStart,
                    expected.WitnessLines));
            }
            var inputs = indexDuringScroll ? [fixtures[0]] : fixtures.ToArray();
            var samples = await UiWorkflowMeasurements.RunLargeScopeAsync("local-smoke", inputs, false, contend,
                Path.Combine(root, "State"), default, holdIndexForPreview: true, measureScrollSteps: !contend,
                concurrentIndexInput: indexDuringScroll ? fixtures[1] : null);
            drained = true;
            Assert.Equal(inputs.Sum(fixture => (long)fixture.Lines), samples.Single(sample => sample.Operation == "dashboard-load").Units);
            Assert.Equal("preview", samples.Single(sample => sample.Operation == "raw-preview").PublicationKind);
            if (!contend)
                Assert.True(samples.Single(sample => sample.Operation == "scroll-dump").Units > 0);
            if (indexDuringScroll)
            {
                Assert.Contains(samples, sample => sample.Operation is "render-scroll-short" or "render-scroll-dump" &&
                    sample.BackgroundIndexOverlapMilliseconds > 0);
                foreach (var operation in new[] { "scroll-short", "scroll-dump", "render-scroll-short", "render-scroll-dump" })
                {
                    var sample = samples.Single(sample => sample.Operation == operation);
                    Assert.InRange(Assert.IsType<double>(sample.BackgroundIndexOverlapMilliseconds), 0, sample.Milliseconds);
                }
                foreach (var operation in new[] { "page-down", "page-up", "render-page-down", "render-page-up" })
                    Assert.Equal(0d, samples.Single(sample => sample.Operation == operation).BackgroundIndexOverlapMilliseconds);
            }
        }
        finally { if (drained) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [Trait("Category", "InteractiveDesktop")]
    public async Task DashboardWindow_LoadsPublishesSearchesFiltersScrollsAndDrains(int count)
    {
        InteractiveDesktop.RequireAvailable();
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "WeezTail-ui-performance-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var drained = false;
        try
        {
            var files = new List<FixtureFile>();
            for (var file = 0; file < count; file++)
            {
                var path = Path.Combine(root, $"numbered-{file:D3}.log");
                await File.WriteAllTextAsync(path, string.Concat(Enumerable.Range(1, 250).Select(i =>
                    $"line {i:D3}{(i == 125 ? " needle" : string.Empty)}\n")), new UTF8Encoding(false));
                files.Add(await FixtureStore.CaptureAsync($"local-{file:D3}", path, FileEncoding.Utf8, true, default));
            }
            var samples = await UiWorkflowMeasurements.RunScopeAsync($"local-{count}", files.ToArray(), Path.Combine(root, "State"), default);
            drained = true;
            Assert.Equal(6, samples.Count);
            Assert.Equal(250 * count, samples.Single(s => s.Operation == "dashboard-load").Units);
            Assert.Equal(100 * count, samples.Single(s => s.Operation == "indexed-read-100").Units);
            Assert.Equal(count, samples.Single(s => s.Operation == "ui-search").Units);
            Assert.Equal(count, samples.Single(s => s.Operation == "ui-filter").Units);
        }
        finally { if (drained) Directory.Delete(root, recursive: true); }
    }
}
