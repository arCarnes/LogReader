namespace LogReader.Tests.UncPerformance;

using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;

internal static partial class UiWorkflowMeasurements
{
    private const string AppendMarker = "weez-tail-byte-baseline-append";

    internal static async Task RunByteBaselineAsync(string manifest, string label, string output, CancellationToken ct)
    {
        InteractiveDesktop.RequireAvailable();
        var inputs = await ByteBaselineMeasurements.ReadInputsAsync(manifest, label, output, ct);
        var file = inputs.File;
        var report = inputs.Report;
        var root = ByteBaselineMeasurements.NewStateDirectory(report);
        var local = !file.Path.StartsWith(@"\\", StringComparison.Ordinal);
        var source = file.Path;
        if (local)
        {
            Directory.CreateDirectory(root);
            source = Path.Combine(root, "polling-fixture.log");
            File.Copy(file.Path, source);
            await using var copy = File.OpenRead(source);
            if (Convert.ToHexString(await SHA256.HashDataAsync(copy, ct)) != file.Sha256.ToUpperInvariant())
                throw new IOException("The private polling fixture differs from the input.");
        }

        var intervals = new List<BaselineIoDiagnostics.Interval>();
        double? previewPublicationMilliseconds = null;
        double? firstContentFrameMilliseconds = null;
        string? firstContentFrameKind = null;
        double? firstNavigationFrameMilliseconds = null;
        double? searchReadyMilliseconds = null;
        double? appendToFrameMilliseconds = null;
        int? navigationLine = null;
        int physicalLines = 0;
        await WpfTestHost.RunAsync(async hostToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, hostToken);
            var token = cancellation.Token;
            using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            var files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var settings = new JsonSettingsRepository();
            await settings.SaveAsync(new AppSettings { MaxSearchResultsPerFile = 0 });
            await JsonStore.SaveAsync("logfiles.json", new VersionedRepositoryEnvelope<List<LogFileEntry>>
            {
                SchemaVersion = 1, Data = [new LogFileEntry { Id = "fixture", DisplayName = "Fixture", FilePath = source }]
            });
            await groups.AddAsync(new LogGroup { Id = "baseline", Name = "Baseline", FileIds = ["fixture"] });

            using var diagnostics = new BaselineIoDiagnostics([source]);
            using var tail = new FileTailService();
            var reader = new ChunkedLogReaderService();
            var vm = new MainViewModel(files, groups, settings, reader, new SearchService(), tail,
                new FileEncodingDetectionService(), enableLifecycleTimer: false,
                fileDialogService: ForbiddenUiService.Instance, messageBoxService: ForbiddenUiService.Instance,
                settingsDialogService: ForbiddenUiService.Instance, bulkOpenPathsDialogService: ForbiddenUiService.Instance);
            Window? window = null;
            Task? load = null;
            Task? navigation = null;
            Task? search = null;
            var clock = new Stopwatch();
            var appendClock = new Stopwatch();
            var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var navigationFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var appendFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            LogTabViewModel? observed = null;
            int? target = null;
            var waitForAppend = false;
            vm.PropertyChanged += ObserveSelection;
            vm.SearchPanel.PropertyChanged += ObserveReadiness;
            CompositionTarget.Rendering += ObserveFrame;
            try
            {
                Stage = "byte-baseline/initialize";
                await vm.InitializeAsync();
                window = new Window { Content = new LogViewportView { DataContext = vm }, Width = 900, Height = 650 };
                WpfTestHost.ShowHidden(window);
                window.UpdateLayout();
                Capture("initialization");

                Stage = "byte-baseline/dashboard-open";
                clock.Start();
                load = vm.HandleDashboardGroupInvokedAsync(vm.Groups.Single());
                var operationTimeout = file.Bytes >= 1024L * 1024 * 1024 ? TimeSpan.FromMinutes(4) : TimeSpan.FromMinutes(2);
                await load.WaitAsync(operationTimeout, token);
                ObserveReadiness(null, null);
                var tab = vm.SelectedTab ?? throw new IOException("The dashboard did not select its fixture.");
                var index = tab.ActiveSession.DebugLineIndex;
                if (!tab.IsIndexReady || tab.HasLoadError || index == null || !searchReadyMilliseconds.HasValue)
                    throw new IOException("The dashboard did not open or enable search.");
                var extent = index.FileSize;
                physicalLines = tab.TotalLines;
                await firstFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                Capture("dashboard-open-settled");
                if (!intervals.SelectMany(interval => interval.Events).Any(entry => entry.Operation == "interactiveIndexCompleted") ||
                    intervals.SelectMany(interval => interval.Reads).Where(read => read.Operation == "interactiveIndexScan")
                        .Sum(read => read.Bytes) == 0)
                    throw new IOException("The diagnostic did not detect the dashboard index build.");

                Stage = "byte-baseline/navigation";
                vm.GlobalAutoScrollEnabled = false;
                await vm.AutoScrollSyncTask.WaitAsync(token);
                target = Math.Min(physicalLines / 2, Math.Max(0, physicalLines - tab.ViewportLineCount));
                navigationLine = target + 1;
                navigation = tab.RequestScrollTo(target.Value);
                await navigation.WaitAsync(TimeSpan.FromSeconds(15), token);
                await navigationFrame.Task.WaitAsync(TimeSpan.FromSeconds(10), token);

                Stage = "byte-baseline/search";
                vm.SearchPanel.Query = ByteBaselineMeasurements.NoHitQuery;
                vm.SearchPanel.TargetMode = SearchFilterTargetMode.CurrentTab;
                vm.SearchPanel.SearchDataMode = SearchDataMode.DiskSnapshot;
                search = vm.SearchPanel.ExecuteSearchCommand.ExecuteAsync(null);
                await search.WaitAsync(operationTimeout, token);
                if (vm.SearchPanel.Results.Count != 0)
                    throw new IOException("The fixture returned results for the no-hit query.");
                ByteBaselineMeasurements.RequireFullSearch(Capture("full-no-hit-search"), extent);

                if (inputs.Expected != null)
                {
                    var verified = await tab.ActiveSession.WithLineIndexLeaseAsync((current, _, innerToken) =>
                        ByteBaselineMeasurements.VerifyGeneratedIndexAsync(reader, inputs.Expected, file with { Path = source },
                            current, inputs.NumberedRows, innerToken), token);
                    if (!verified)
                        throw new IOException("The source index retired before the fixture oracle could run.");
                    Capture("fixture-oracle");
                }

                Stage = "byte-baseline/idle-polling";
                vm.GlobalAutoScrollEnabled = true;
                await vm.AutoScrollSyncTask.WaitAsync(token);
                Capture("follow-enabled");
                using (var polling = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    polling.CancelAfter(TimeSpan.FromSeconds(15));
                    await diagnostics.WaitForEventsAsync("tailPollProbe", source, 3, polling.Token);
                }
                var idle = Capture("three-idle-polls");
                if (idle.Reads.Any(read => read.Bytes != 0) || idle.Events.Any(entry => entry.Operation == "indexUpdateAttempt"))
                    throw new IOException("Stable idle polls unexpectedly triggered payload reads or an index update.");

                if (local)
                {
                    Stage = "byte-baseline/append";
                    var bytes = EncodingHelper.GetEncoding(tab.EffectiveEncoding).GetBytes("\n" + AppendMarker + "\n");
                    waitForAppend = true;
                    appendClock.Start();
                    await using (var writer = new FileStream(source, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                        await writer.WriteAsync(bytes, token);
                    await appendFrame.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                    var appended = Capture("polled-append-rendered");
                    if (tab.FileSizeBytes != file.Bytes + bytes.Length ||
                        appended.Reads.Where(read => read.Operation == "indexAppendScan").Sum(read => read.Bytes) != bytes.Length ||
                        appended.Events.Any(entry => entry.Operation.EndsWith("IndexAttempt", StringComparison.Ordinal)))
                        throw new IOException("The real poll did not publish the expected incremental index update.");
                }
            }
            finally
            {
                CompositionTarget.Rendering -= ObserveFrame;
                vm.PropertyChanged -= ObserveSelection;
                vm.SearchPanel.PropertyChanged -= ObserveReadiness;
                if (observed != null)
                    observed.PropertyChanged -= ObservePreview;
                vm.Dispose();
                try
                {
                    await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(load ?? Task.CompletedTask, navigation ?? Task.CompletedTask,
                        search ?? Task.CompletedTask, vm.ShutdownTask));
                }
                finally
                {
                    tail.Dispose();
                    using var drain = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await WpfTestHost.DrainOwnedWorkAsync(diagnostics.WaitForIdleAsync(drain.Token));
                    window?.Close();
                    if (local)
                        File.Delete(source);
                }
                ByteBaselineMeasurements.RequireDrained(Capture("shutdown"));
            }

            void ObserveSelection(object? sender, PropertyChangedEventArgs args)
            {
                if (args.PropertyName != nameof(MainViewModel.SelectedTab) || ReferenceEquals(observed, vm.SelectedTab))
                    return;
                if (observed != null)
                    observed.PropertyChanged -= ObservePreview;
                observed = vm.SelectedTab;
                if (observed != null)
                    observed.PropertyChanged += ObservePreview;
                ObservePreview(null, null);
                ObserveReadiness(null, null);
            }

            void ObservePreview(object? sender, PropertyChangedEventArgs? args)
            {
                if (!clock.IsRunning || previewPublicationMilliseconds.HasValue || observed?.HasPreview != true)
                    return;
                previewPublicationMilliseconds = clock.Elapsed.TotalMilliseconds;
                Capture("preview-published");
            }

            void ObserveReadiness(object? sender, PropertyChangedEventArgs? args)
            {
                if (clock.IsRunning && !searchReadyMilliseconds.HasValue && vm.SelectedTab?.IsIndexReady == true &&
                    vm.SearchPanel.AreExecutionControlsEnabled)
                {
                    searchReadyMilliseconds = clock.Elapsed.TotalMilliseconds;
                    Capture("search-ready");
                }
            }

            void ObserveFrame(object? sender, EventArgs args)
            {
                if (window == null || !clock.IsRunning || vm.SelectedTab is not { } tab)
                    return;
                if (!firstFrame.Task.IsCompleted)
                {
                    var list = FindVisual<ListBox>(window, item => item.IsVisible && ReferenceEquals(item.DataContext, tab) &&
                        item.Name is "LogListBox" or "PreviewListBox");
                    if (list != null && Enumerable.Range(0, list.Items.Count).Any(position =>
                        list.ItemContainerGenerator.ContainerFromIndex(position) is ListBoxItem { IsVisible: true } row &&
                        ReferenceEquals(row.DataContext, list.Items[position])))
                    {
                        firstContentFrameMilliseconds = clock.Elapsed.TotalMilliseconds;
                        firstContentFrameKind = list.Name == "PreviewListBox" ? "preview" : "indexed";
                        Capture("first-content-frame");
                        firstFrame.TrySetResult();
                    }
                }
                if (target is { } start && !navigationFrame.Task.IsCompleted && tab.ViewportStartLine == start &&
                    tab.ScrollPosition == start && tab.VisibleLines.Count > 0)
                {
                    var viewport = FindIndexedViewport(window, tab);
                    // The first container can update while its neighbors still belong to the previous window.
                    var neighbors = Math.Min(3, tab.VisibleLines.Count);
                    if (Enumerable.Range(0, neighbors).All(position =>
                        tab.VisibleLines[position].LineNumber == start + position + 1 &&
                        viewport.ItemContainerGenerator.ContainerFromIndex(position) is ListBoxItem item &&
                        ReferenceEquals(item.DataContext, tab.VisibleLines[position]) &&
                        GetDisplayedText(item) == tab.VisibleLines[position].Text))
                    {
                        firstNavigationFrameMilliseconds = clock.Elapsed.TotalMilliseconds;
                        Capture("first-navigation-frame");
                        navigationFrame.TrySetResult();
                    }
                }
                if (waitForAppend && !appendFrame.Task.IsCompleted && tab.VisibleLines.LastOrDefault()?.Text == AppendMarker)
                {
                    var viewport = FindIndexedViewport(window, tab);
                    if (viewport.ItemContainerGenerator.ContainerFromIndex(tab.VisibleLines.Count - 1) is ListBoxItem last &&
                        GetDisplayedText(last) == AppendMarker)
                    {
                        appendToFrameMilliseconds = appendClock.Elapsed.TotalMilliseconds;
                        appendFrame.TrySetResult();
                    }
                }
            }

            BaselineIoDiagnostics.Interval Capture(string milestone)
            {
                var interval = diagnostics.TakeInterval(milestone, clock.Elapsed.TotalMilliseconds);
                intervals.Add(interval);
                return interval;
            }
        });
        await inputs.VerifyAsync(ct);
        Stage = "byte-baseline/report";
        await ByteBaselineMeasurements.WriteReportAsync(report, file, "wpf-byte-baseline-real-polling", manifest,
            typeof(UiWorkflowMeasurements).Assembly, new { previewPublicationMilliseconds, firstContentFrameMilliseconds, firstContentFrameKind,
                searchReadyMilliseconds, firstNavigationFrameMilliseconds, navigationLine, physicalLines, appendToFrameMilliseconds },
            intervals, ct, typeof(MainViewModel).Assembly);
    }
}
