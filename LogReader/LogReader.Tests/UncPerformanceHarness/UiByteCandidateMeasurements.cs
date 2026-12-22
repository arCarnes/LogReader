namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;

internal static partial class UiWorkflowMeasurements
{
    internal static async Task RunByteCandidateAsync(string manifest, string label, string siblingLabel, string output,
        bool measureAppend, CancellationToken ct)
    {
        InteractiveDesktop.RequireAvailable();
        Stage = "byte-candidate/verify-inputs";
        var primary = await ByteBaselineMeasurements.ReadInputsAsync(manifest, label, output, ct);
        var sibling = await ByteBaselineMeasurements.ReadInputsAsync(manifest, siblingLabel, output, ct);
        if (primary.Expected is not { WitnessLines.Length: >= 4 } matrix || primary.File.Encoding != FileEncoding.Utf8 ||
            !primary.NumberedRows || primary.File.Bytes <= 4L * 1024 * 1024 * 1024 || primary.File.Path == sibling.File.Path ||
            primary.File.Path.StartsWith(@"\\", StringComparison.Ordinal) != sibling.File.Path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ByteBaselineValidationException("Use the numbered near-5 GB UTF-8 fixture with a second fixture on the same storage type.");

        var source = primary.File.Path;
        var root = ByteBaselineMeasurements.NewStateDirectory(primary.Report);
        if (measureAppend && source.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ByteBaselineValidationException("The append diagnostic requires a local fixture to create its private copy.");
        var intervals = new List<BaselineIoDiagnostics.Interval>();
        double firstContent = 0, dashboardReady = 0, firstNavigation = 0;
        double? appendToFrame = null;
        long? navigationOffset = null;
        if (measureAppend)
            source = Path.Combine(root, "candidate-polling-copy.log");

        try
        {
            if (measureAppend)
            {
                Directory.CreateDirectory(root);
                File.Copy(primary.File.Path, source);
                await using var copy = File.OpenRead(source);
                if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(copy, ct)), primary.File.Sha256,
                    StringComparison.OrdinalIgnoreCase))
                    throw new ByteBaselineValidationException("The private polling copy differs from the frozen input.");
            }

            await RunDashboardAsync();
        }
        finally
        {
            if (measureAppend && File.Exists(source))
                File.Delete(source);
        }

        await primary.VerifyAsync(ct);
        await sibling.VerifyAsync(ct);
        Stage = "byte-candidate/report";
        await ByteBaselineMeasurements.WriteReportAsync(primary.Report, primary.File, "wpf-byte-candidate-dashboard-polling", manifest,
            typeof(UiWorkflowMeasurements).Assembly, new { firstContent, dashboardReady, firstNavigation, navigationOffset,
                SiblingBytes = sibling.File.Bytes, appendToFrame }, intervals, ct, typeof(MainViewModel).Assembly);

        Task RunDashboardAsync() => WpfTestHost.RunAsync(async hostToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, hostToken);
            var token = cancellation.Token;
            using var testPaths = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            var files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var settings = new JsonSettingsRepository();
            await JsonStore.SaveAsync("logfiles.json", new VersionedRepositoryEnvelope<List<LogFileEntry>>
            {
                SchemaVersion = 1, Data =
                [
                    new LogFileEntry { Id = "primary", DisplayName = "Primary", FilePath = source },
                    new LogFileEntry { Id = "sibling", DisplayName = "Sibling", FilePath = sibling.File.Path }
                ]
            });
            await groups.AddAsync(new LogGroup { Id = "candidate", Name = "Candidate", FileIds = ["primary", "sibling"] });

            using var diagnostics = new BaselineIoDiagnostics([source, sibling.File.Path]);
            using var tail = new FileTailService();
            var reader = new ChunkedLogReaderService();
            var detector = new FileEncodingDetectionService();
            var workspace = new WorkspaceServicesFactory(files, groups, reader, tail, detector, WpfUiDispatcher.Instance,
                useByteNavigation: true);
            var vm = new MainViewModel(files, groups, settings, reader, new SearchService(), tail, detector,
                enableLifecycleTimer: false, fileDialogService: ForbiddenUiService.Instance, messageBoxService: ForbiddenUiService.Instance,
                settingsDialogService: ForbiddenUiService.Instance, bulkOpenPathsDialogService: ForbiddenUiService.Instance,
                settingsViewModelFactory: null, persistedStateRecoveryCoordinator: null, workspaceFactory: workspace,
                logAppearanceService: null, tabLifecycleScheduler: null, fileCatalogService: null, tabWorkspace: null, dashboardWorkspace: null);
            Window? window = null;
            Task? load = null;
            var clock = new Stopwatch();
            var expected = LargeLogFixtures.GetDump(matrix.WitnessLines[2]);
            try
            {
                Stage = "byte-candidate/open";
                await vm.InitializeAsync();
                vm.GlobalAutoScrollEnabled = false;
                window = new Window { Content = new LogViewportView { DataContext = vm }, Width = 900, Height = 650 };
                WpfTestHost.ShowHidden(window);
                window.UpdateLayout();
                clock.Start();
                using var openingFrame = new ViewportFrame(() => vm.SelectedTab, window, row => row.SourceBounds?.Start == 0);
                load = MeasureDashboardReadyAsync(vm.HandleDashboardGroupInvokedAsync(vm.Groups.Single()));
                await openingFrame.Completion.WaitAsync(TimeSpan.FromSeconds(20), token);
                firstContent = clock.Elapsed.TotalMilliseconds;
                Capture("first-content-frame");
                var tab = vm.SelectedTab ?? throw new ByteBaselineValidationException("The candidate dashboard did not select the primary tab.");
                if (tab.FilePath != source)
                    throw new ByteBaselineValidationException("The first displayed tab was not the primary fixture.");

                Stage = "byte-candidate/seek";
                using var sought = new ViewportFrame(() => vm.SelectedTab, window, row => row.Text == expected);
                var fraction = (int)Math.Round(2 * 1024 * 1024 * 1024m / primary.File.Bytes * LogViewportService.ByteScrollMaximum);
                await tab.RequestScrollTo(fraction).WaitAsync(TimeSpan.FromSeconds(15), token);
                await sought.Completion.WaitAsync(TimeSpan.FromSeconds(15), token);
                firstNavigation = clock.Elapsed.TotalMilliseconds;
                navigationOffset = tab.VisibleLines[0].SourceBounds?.Start;
                if (tab.VisibleLines[0].DisplayLineNumber.HasValue)
                    throw new ByteBaselineValidationException("An arbitrary seek assigned an unverified physical ordinal.");
                Capture("first-navigation-frame");
                await load.WaitAsync(TimeSpan.FromSeconds(20), token);
                var other = vm.Tabs.Single(member => !ReferenceEquals(member, tab));
                if (!other.IsOpenReady || other.VisibleLines.Count != 0 || vm.Groups.Single().LoadProgress.Phase != DashboardLoadPhase.Ready)
                    throw new ByteBaselineValidationException("The sibling must be readable without fetching viewport text.");

                Stage = "byte-candidate/page-and-copy";
                await tab.RequestScrollBy(tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(15), token);
                await tab.RequestScrollBy(-tab.ViewportLineCount).WaitAsync(TimeSpan.FromSeconds(15), token);
                if (tab.VisibleLines[0].Text != expected || !tab.SelectByteRow(tab.VisibleLines[0], extend: false, toggle: false))
                    throw new ByteBaselineValidationException("Page navigation did not return to the generated witness.");
                string? selected = null;
                await tab.CopySelectedLinesAsync(text => selected = text, token);
                if (selected != expected)
                    throw new ByteBaselineValidationException("Copy did not reproduce the generated 10,000-character line.");

                var recent = tab.CaptureRecentState();
                vm.SelectedTab = other;
                await other.SynchronizeViewportCapacityAsync().WaitAsync(TimeSpan.FromSeconds(15), token);
                vm.SelectedTab = tab;
                await tab.RequestScrollTo(0).WaitAsync(TimeSpan.FromSeconds(15), token);
                await tab.RestoreRecentStateAsync(recent, token).WaitAsync(TimeSpan.FromSeconds(15), token);
                if (tab.VisibleLines[0].SourceBounds?.Start != navigationOffset)
                    throw new ByteBaselineValidationException("Restoring the tab did not reproduce its saved byte anchor.");
                Capture("page-copy-switch-restore");

                Stage = "byte-candidate/idle";
                using var polls = CancellationTokenSource.CreateLinkedTokenSource(token);
                polls.CancelAfter(TimeSpan.FromSeconds(20));
                await diagnostics.WaitForEventsAsync("tailPollProbe", source, 3, polls.Token);
                if (Capture("three-idle-polls").Reads.Any(read => read.Bytes != 0))
                    throw new ByteBaselineValidationException("Stable idle polling read payload bytes.");

                if (measureAppend)
                {
                    Stage = "byte-candidate/append";
                    vm.GlobalAutoScrollEnabled = true;
                    await vm.AutoScrollSyncTask.WaitAsync(token);
                    Capture("follow-enabled");
                    const string marker = "weez-tail-byte-candidate-append";
                    var bytes = System.Text.Encoding.UTF8.GetBytes("\n" + marker + "\n");
                    using var appended = new ViewportFrame(() => vm.SelectedTab, window, row => row.Text == marker, last: true);
                    var appendClock = Stopwatch.StartNew();
                    await using (var writer = new FileStream(source, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                        await writer.WriteAsync(bytes, token);
                    await appended.Completion.WaitAsync(TimeSpan.FromSeconds(20), token);
                    appendToFrame = appendClock.Elapsed.TotalMilliseconds;
                    var reads = Capture("polled-append-rendered").Reads.Where(read => read.Operation == "bytePayload").ToArray();
                    if (tab.FileSizeBytes != primary.File.Bytes + bytes.Length || reads.Sum(read => read.Bytes) > 1024 * 1024 ||
                        reads.SelectMany(read => read.Ranges).Any(range => range.Start < primary.File.Bytes - 1024 * 1024))
                        throw new ByteBaselineValidationException("A real append read historical payload or published the wrong extent.");
                }

                if (vm.Tabs.Any(member => member.ActiveSession.DebugLineIndex != null) || intervals.SelectMany(x => x.Events).Any(x =>
                    x.Operation.StartsWith("interactiveIndex", StringComparison.Ordinal) || x.Operation == "indexBuildAttempt"))
                    throw new ByteBaselineValidationException("The candidate dashboard started a dense index.");
            }
            finally
            {
                vm.Dispose();
                try { await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(vm.ShutdownTask, load ?? Task.CompletedTask)); }
                finally
                {
                    tail.Dispose();
                    using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await WpfTestHost.DrainOwnedWorkAsync(diagnostics.WaitForIdleAsync(drain.Token));
                    window?.Close();
                }
                ByteBaselineMeasurements.RequireDrained(Capture("shutdown"));
            }

            BaselineIoDiagnostics.Interval Capture(string milestone)
            {
                var interval = diagnostics.TakeInterval(milestone, clock.Elapsed.TotalMilliseconds);
                intervals.Add(interval);
                return interval;
            }

            async Task MeasureDashboardReadyAsync(Task opening)
            {
                await opening;
                dashboardReady = clock.Elapsed.TotalMilliseconds;
            }
        });
    }

    private sealed class ViewportFrame : IDisposable
    {
        private readonly Func<LogTabViewModel?> _tab;
        private readonly Window _window;
        private readonly Func<LogLineViewModel, bool> _matches;
        private readonly bool _last;
        private readonly TaskCompletionSource _rendered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ViewportFrame(Func<LogTabViewModel?> tab, Window window, Func<LogLineViewModel, bool> matches, bool last = false)
        {
            (_tab, _window, _matches, _last) = (tab, window, matches, last);
            CompositionTarget.Rendering += Observe;
        }

        internal Task Completion => _rendered.Task;

        private void Observe(object? sender, EventArgs args)
        {
            if (_tab() is not { ShowViewportContent: true } tab || tab.VisibleLines.Count == 0)
                return;
            var position = _last ? tab.VisibleLines.Count - 1 : 0;
            var row = tab.VisibleLines[position];
            if (!_matches(row))
                return;
            var viewport = FindVisual<ListBox>(_window, list => list.Name == "LogListBox" && ReferenceEquals(list.DataContext, tab));
            if (viewport?.ItemContainerGenerator.ContainerFromIndex(position) is ListBoxItem item && ReferenceEquals(item.DataContext, row) &&
                GetDisplayedText(item) == row.Text)
            {
                _rendered.TrySetResult();
                Dispose();
            }
        }

        public void Dispose() => CompositionTarget.Rendering -= Observe;
    }
}
