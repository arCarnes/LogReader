namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LogReader.App.ViewModels;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;

internal static partial class UiWorkflowMeasurements
{
    private sealed record ByteWorkflowTiming(double[] ScrollSteps, double ScrollP95, double FullSearch,
        double SparseFilter, double DenseFilter);

    private static async Task<ByteWorkflowTiming> MeasureOpenedWorkflowsAsync(Window window, MainViewModel vm,
        LogTabViewModel tab, string witness, int totalLines, Func<string, double, BaselineIoDiagnostics.Interval?> capture, CancellationToken ct)
    {
        Stage = "byte-workflow/repeated-scroll";
        var timings = new double[12];
        var next = tab.VisibleLines[1].Text;
        if (witness == next)
            throw new IOException("The scroll witnesses must differ.");
        for (var index = 0; index < timings.Length; index++)
        {
            var forward = index % 2 == 0;
            var expected = forward ? next : witness;
            var frame = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = Stopwatch.StartNew();
            CompositionTarget.Rendering += Render;
            try
            {
                await tab.RequestScrollBy(forward ? 1 : -1).WaitAsync(TimeSpan.FromSeconds(20), ct);
                timings[index] = await frame.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            finally
            {
                CompositionTarget.Rendering -= Render;
            }

            void Render(object? sender, EventArgs e)
            {
                if (tab.VisibleLines.Count == 0 || tab.VisibleLines[0].Text != expected)
                    return;
                var viewport = FindIndexedViewport(window, tab);
                if (viewport.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem row &&
                    ReferenceEquals(row.DataContext, tab.VisibleLines[0]) && GetDisplayedText(row) == expected)
                    frame.TrySetResult(clock.Elapsed.TotalMilliseconds);
            }
        }
        var scrollP95 = timings.Order().ElementAt((int)Math.Ceiling(timings.Length * .95) - 1);
        capture("repeated-scroll", timings.Sum());

        Stage = "byte-workflow/full-search";
        var search = vm.SearchPanel;
        search.TargetMode = SearchFilterTargetMode.CurrentTab;
        search.SearchDataMode = SearchDataMode.DiskSnapshot;
        search.Query = ByteBaselineMeasurements.NoHitQuery;
        if (!search.ExecuteSearchCommand.CanExecute(null))
            throw new IOException("Search is unavailable on the opened viewport.");
        var timer = Stopwatch.StartNew();
        await search.ExecuteSearchCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromMinutes(4), ct);
        var searchMilliseconds = timer.Elapsed.TotalMilliseconds;
        var searchRead = capture("full-no-hit-search", searchMilliseconds);
        if (search.Results.Count != 0 || search.IsSearching)
            throw new IOException("The no-hit search did not settle with an empty result.");
        if (searchRead != null)
            RequireOneScan(searchRead, "byteSearchScan", "searchScan");

        var filter = vm.FilterPanel;
        filter.TargetMode = SearchFilterTargetMode.CurrentTab;
        filter.Query = witness[..40];
        var sparseFilter = await ApplyFilterAsync("sparse-filter", 1);
        filter.ExcludeMatches = true;
        var denseFilter = await ApplyFilterAsync("dense-inverse-filter", totalLines - 1);
        return new(timings, scrollP95, searchMilliseconds, sparseFilter, denseFilter);

        async Task<double> ApplyFilterAsync(string milestone, int expected)
        {
            Stage = "byte-workflow/" + milestone;
            if (!filter.ApplyFilterCommand.CanExecute(null))
                throw new IOException("Filter application is unavailable on the opened viewport.");
            timer.Restart();
            await filter.ApplyFilterCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromMinutes(4), ct);
            var elapsed = timer.Elapsed.TotalMilliseconds;
            if (!tab.IsFilterActive || tab.DisplayLineCount != expected)
                throw new IOException("The committed filter display count differs from its fixture oracle.");
            if (capture(milestone, elapsed) is { } reads)
                RequireOneScan(reads, "byteFilterScan", "filterScan");
            return elapsed;
        }

        void RequireOneScan(BaselineIoDiagnostics.Interval interval, string byteOperation, string indexedOperation)
        {
            var isByte = interval.Events.Any(item => item is { Count: 1 } && item.Operation == byteOperation + "Completed");
            var operation = isByte ? "bytePayload" : indexedOperation;
            var extent = tab.FileSizeBytes ?? throw new IOException("The benchmark did not capture the source extent.");
            var read = interval.Reads.Single(item => item.Operation == operation);
            var preamble = tab.EffectiveEncoding is FileEncoding.Utf16 or FileEncoding.Utf16Be ? 2 : 0;
            if (read.DistinctBytes < extent - preamble || read.RepeatBytes > 2 * 1024 * 1024 ||
                interval.Events.Any(item => item.Operation.EndsWith("IndexAttempt", StringComparison.Ordinal)))
                throw new IOException("The workflow did not perform one captured-extent scan plus bounded viewport reads.");
        }
    }
}
