namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;

internal static partial class UiWorkflowMeasurements
{
    private sealed record ScrollFrame(double ViewModelMilliseconds, double RenderedMilliseconds);

    private sealed record SelectionProjection(double Milliseconds, int OrdinalLookupsInStartingImplementation);

    private sealed record SustainedScrollTiming(ScrollFrame[] Forward, ScrollFrame[] Reverse, double ViewModelP95,
        double RenderedP95, int MembershipBoundariesCrossed, SelectionProjection[] Selection);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<Dictionary<string, SustainedScrollTiming>> MeasureSustainedScrollAsync(Window window,
        MainViewModel vm, LogTabViewModel tab, LargeLogFile fixture, int excludedOrdinal, bool append,
        Func<string, double, BaselineIoDiagnostics.Interval?> capture, CancellationToken ct)
    {
        var filter = vm.FilterPanel;
        var results = new Dictionary<string, SustainedScrollTiming>();
        // The original workflow leaves this inverse filter applied.
        var middle = fixture.Lines / 2;
        await SweepAsync("dense-mid-file", middle, stride: 1, steps: 24, append);
        var denseStart = fixture.DenseStart + 1;
        var tailSteps = Math.Min(80, fixture.Lines - denseStart - tab.ViewportLineCount - 1);
        if (tailSteps > 0)
            await SweepAsync("dense-long-rows", denseStart, stride: 1, tailSteps, append: false);

        Stage = "byte-sustained/sparse-filter";
        var stride = fixture.Lines < 10_000 ? 10 : 500;
        filter.IsRegex = true;
        filter.ExcludeMatches = false;
        // Fixture row witnesses are zero-based decimal numbers with a width of ten characters.
        filter.Query = stride == 10
            ? @"^(?:info café |properties UTF-8 café 🎫 )[0-9]{9}0"
            : @"^(?:info café |properties UTF-8 café 🎫 )[0-9]{7}(?:000|500)";
        await filter.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromMinutes(4), ct);
        if (!tab.IsFilterActive || tab.DisplayLineCount < 20)
            throw new IOException("The sparse fixture filter did not settle.");
        await SweepAsync("sparse-mid-file", middle / stride * stride + 1, stride,
            Math.Min(24, (fixture.Lines - 2 - middle) / stride - tab.ViewportLineCount - 1), append: false);
        return results;

        async Task SweepAsync(string name, int ordinal, int stride, int steps, bool append)
        {
            Stage = "byte-sustained/" + name + "/position";
            await tab.NavigateToLineAsync(ordinal).WaitAsync(TimeSpan.FromSeconds(20), ct);
            RequireOrdinal(ordinal);
            var selection = await MeasureSelectionProjectionAsync();
            capture(name + "-setup", 0);
            var firstOrdinal = ordinal;
            var forward = new ScrollFrame[steps];
            var reverse = new ScrollFrame[steps];
            for (var i = 0; i < steps; i++)
            {
                Stage = "byte-sustained/" + name + "/forward";
                ordinal = Next(ordinal, stride);
                forward[i] = await MeasureStepAsync(1, ordinal);
                if (append && i == steps / 2)
                {
                    capture(name + "-forward-before-append", forward.Take(i + 1).Sum(sample => sample.RenderedMilliseconds));
                    await AppendAndObserveAsync(ordinal);
                }
            }
            var afterAppend = append ? steps / 2 + 1 : 0;
            capture(name + "-forward", forward.Skip(afterAppend).Sum(sample => sample.RenderedMilliseconds));
            var boundaries = tab.ActiveByteFilterMap!.Blocks.Count(block => block.FirstOrdinal > firstOrdinal &&
                block.FirstOrdinal <= ordinal);
            for (var i = 0; i < steps; i++)
            {
                Stage = "byte-sustained/" + name + "/reverse";
                ordinal = Next(ordinal, -stride);
                reverse[i] = await MeasureStepAsync(-1, ordinal);
            }
            capture(name + "-reverse", reverse.Sum(sample => sample.RenderedMilliseconds));
            results.Add(name, new(forward, reverse,
                P95(forward.Concat(reverse).Select(sample => sample.ViewModelMilliseconds)),
                P95(forward.Concat(reverse).Select(sample => sample.RenderedMilliseconds)), boundaries, selection));
        }

        async Task<SelectionProjection[]> MeasureSelectionProjectionAsync()
        {
            var viewport = FindIndexedViewport(window, tab);
            await WpfTestHost.FlushAsync();
            var rows = tab.VisibleLines.Take(6).ToArray();
            if (rows.Length < 6)
                throw new IOException("The filtered viewport cannot supply the selection witnesses.");

            var selection = new[]
            {
                await SelectAsync(rows[0], extend: false, toggle: false, [rows[0]]),
                await SelectAsync(rows[2], extend: false, toggle: true, [rows[0], rows[2]]),
                await SelectAsync(rows[5], extend: true, toggle: true, [rows[0], .. rows[2..6]])
            };
            tab.SelectByteRow(rows[0], extend: false, toggle: false);
            tab.SelectByteRow(rows[0], extend: false, toggle: true);
            await WpfTestHost.FlushAsync();
            return selection;

            async Task<SelectionProjection> SelectAsync(LogLineViewModel row, bool extend, bool toggle,
                LogLineViewModel[] expected)
            {
                // The starting projection calls FindRank once for each selected item and
                // each visible item with an ordinal while a selection is active.
                var oldLookups = viewport.SelectedItems.OfType<LogLineViewModel>().Count(item => item.DisplayLineNumber.HasValue) +
                    viewport.Items.OfType<LogLineViewModel>().Count(item => item.DisplayLineNumber.HasValue);
                var clock = Stopwatch.StartNew();
                if (!tab.SelectByteRow(row, extend, toggle))
                    throw new IOException("The selection witness did not belong to the applied window.");
                await WpfTestHost.FlushAsync();
                var elapsed = clock.Elapsed.TotalMilliseconds;
                var selected = viewport.SelectedItems.OfType<LogLineViewModel>().ToHashSet();
                if (!selected.SetEquals(expected))
                    throw new IOException("WPF projected a different filtered selection.");
                return new(elapsed, oldLookups);
            }
        }

        int Next(int ordinal, int step)
        {
            var next = ordinal + step;
            return filter.ExcludeMatches && next == excludedOrdinal ? next + step : next;
        }

        async Task<ScrollFrame> MeasureStepAsync(int delta, int ordinal)
        {
            var frame = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            CompositionTarget.Rendering += Observe;
            try
            {
                await tab.RequestScrollBy(delta).WaitAsync(TimeSpan.FromSeconds(20), ct);
                var viewModel = clock.Elapsed.TotalMilliseconds;
                RequireOrdinal(ordinal);
                return new(viewModel, await frame.Task.WaitAsync(TimeSpan.FromSeconds(20), ct));
            }
            finally { CompositionTarget.Rendering -= Observe; }

            void Observe(object? sender, EventArgs args)
            {
                if (HasRendered(ordinal))
                    frame.TrySetResult(clock.Elapsed.TotalMilliseconds);
            }
        }

        async Task AppendAndObserveAsync(int ordinal)
        {
            Stage = "byte-sustained/append";
            var bytes = EncodingHelper.GetEncoding(tab.EffectiveEncoding).GetBytes("\r\ncontrolled scroll append\r\n");
            var length = tab.FileSizeBytes!.Value + bytes.Length;
            var visible = tab.DisplayLineCount;
            var clock = Stopwatch.StartNew();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CompositionTarget.Rendering += Observe;
            try
            {
                await using (var writer = new FileStream(tab.FilePath, FileMode.Append, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, useAsync: true))
                    await writer.WriteAsync(bytes, ct);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(25), ct);
                capture("scroll-append", clock.Elapsed.TotalMilliseconds);
            }
            finally { CompositionTarget.Rendering -= Observe; }

            void Observe(object? sender, EventArgs args)
            {
                if (tab.FileSizeBytes == length && tab.DisplayLineCount == visible + 1 &&
                    tab.ActiveByteFilterMap?.EvaluatedEnd == length && HasRendered(ordinal))
                    ready.TrySetResult();
            }
        }

        bool HasRendered(int ordinal)
        {
            if (tab.VisibleLines.FirstOrDefault() is not { } row || !IsExpected(row, ordinal))
                return false;
            var viewport = FindIndexedViewport(window, tab);
            return viewport.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem container &&
                ReferenceEquals(container.DataContext, row) && GetDisplayedText(container) == row.Text;
        }

        void RequireOrdinal(int ordinal)
        {
            if (tab.VisibleLines.FirstOrDefault() is not { } row || !IsExpected(row, ordinal))
                throw new IOException("Sustained scrolling did not reach the expected numbered row.");
        }

        static bool IsExpected(LogLineViewModel row, int ordinal)
        {
            var digits = (ordinal - 1).ToString("D10", CultureInfo.InvariantCulture);
            return row.DisplayLineNumber == ordinal &&
                (row.Text.StartsWith("info café " + digits, StringComparison.Ordinal) ||
                 row.Text.StartsWith("properties UTF-8 café 🎫 " + digits, StringComparison.Ordinal));
        }

        static double P95(IEnumerable<double> samples)
        {
            var sorted = samples.Order().ToArray();
            return sorted[(int)Math.Ceiling(sorted.Length * .95) - 1];
        }
    }
}
