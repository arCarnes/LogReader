namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
    internal static async Task RunByteJumpTimingAsync(bool candidate, string manifestPath, string label, string output, CancellationToken ct,
        bool measureWorkflows = false, bool measureDiagnostics = false, bool measureAppends = false, bool measureContention = false,
        string? dashboardPeerManifest = null, bool measureLocalUnderNetworkContention = false, string? networkAppendDirectory = null,
        bool measureSustained = false, bool appendWhileScrolling = false)
    {
        InteractiveDesktop.RequireAvailable();
        Stage = "byte-jump-timing/input";
        var manifest = await LargeLogFixtures.ReadAsync(manifestPath, ct);
        var qualifier = label.Split(':', 2);
        if (qualifier.Length != 2 || qualifier[0] is not ("local" or "unc"))
            throw new ByteBaselineValidationException("Specify a local or UNC byte-matrix fixture.");
        var pair = manifest.Files.Single(item => item.Local.Label == qualifier[1]);
        var source = qualifier[0] == "local" ? pair.Local : pair.Unc ?? throw new IOException("Missing UNC control.");
        if (source.Bytes != pair.Local.Bytes || source.Sha256 != pair.Local.Sha256 || pair.WitnessLines.Length < 2 ||
            new FileInfo(source.Path).Length != source.Bytes ||
            manifest.SchemaVersion != LargeLogFixtures.NumberedRowsVersion)
            throw new ByteBaselineValidationException("Use a verified numbered fixture from the paired byte matrix.");
        var report = FixtureStore.RequireLocalPath(output);
        if (File.Exists(report))
            throw new IOException("Reports cannot overwrite evidence.");
        var root = ByteBaselineMeasurements.NewStateDirectory(report);
        if (networkAppendDirectory != null && (qualifier[0] != "unc" ||
            !source.Path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetPathRoot(networkAppendDirectory), Path.GetPathRoot(source.Path), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFullPath(networkAppendDirectory).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetDirectoryName(source.Path), StringComparison.OrdinalIgnoreCase) || !Directory.Exists(networkAppendDirectory)))
            throw new ByteBaselineValidationException("Use an existing disposable append directory on the fixture's UNC share.");
        if ((measureAppends || appendWhileScrolling) && qualifier[0] != "local" && networkAppendDirectory == null)
            throw new ByteBaselineValidationException("Network append timing requires a private UNC copy directory.");
        using var copy = measureAppends || appendWhileScrolling ? new AppendFixtureCopy(source.Path, networkAppendDirectory ?? root) : null;
        if (copy != null)
        {
            await using var stream = File.OpenRead(copy.Path);
            if (Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)) != source.Sha256)
                throw new IOException("The disposable append copy differs from the verified input.");
        }
        var (target, anchor) = GetJumpTarget(pair, source);
        var expected = LargeLogFixtures.GetDump(target);
        var preamble = source.Encoding is FileEncoding.Utf16 or FileEncoding.Utf16Be ? 2 : 0;
        var bytePosition = (int)Math.Round((decimal)(anchor - preamble) / (source.Bytes - preamble) * 1_000_000);

        if (measureLocalUnderNetworkContention && qualifier[0] != "local")
            throw new ByteBaselineValidationException("Use a local probe with the UNC or mapped contention fixtures.");
        var competitorSource = measureLocalUnderNetworkContention ? pair.Unc ?? throw new IOException("Missing network control.") : source;
        var peers = measureContention ? GetContendingFixtures(manifest, competitorSource,
            qualifier[0] == "unc" || measureLocalUnderNetworkContention) : [];
        var dashboardPeers = dashboardPeerManifest == null ? [] : await ReadDashboardPeersAsync(dashboardPeerManifest, source, ct);
        using var diagnostics = measureDiagnostics ? new BaselineIoDiagnostics([copy?.Path ?? source.Path,
            .. peers.Select(peer => peer.Path), .. dashboardPeers]) : null;
        var intervals = new List<BaselineIoDiagnostics.Interval>();
        ByteWorkflowTiming? workflows = null;
        PolledAppendTiming[]? appends = null;
        Dictionary<string, SustainedScrollTiming>? sustained = null;
        using var process = Process.GetCurrentProcess();
        var initialHandles = process.HandleCount;
        var firstContent = 0d;
        var navigationReady = 0d;
        var renderedJump = 0d;
        string? renderedRowsSha256 = null;
        var dashboardReady = 0d;
        int? searchesAtFirstContent = null;
        var duringHandles = 0;
        var peakWorkingSet = 0L;
        var privateBytes = 0L;
        await WpfTestHost.RunAsync(async hostToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, hostToken);
            var token = cancellation.Token;
            using var paths = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            var files = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(files);
            var settings = new JsonSettingsRepository();
            List<LogFileEntry> entries = [new() { Id = "timed", DisplayName = "Timed log", FilePath = copy?.Path ?? source.Path }];
            entries.AddRange(dashboardPeers.Select((path, index) => new LogFileEntry { Id = $"peer-{index}", DisplayName = $"Peer {index + 1}", FilePath = path }));
            await JsonStore.SaveAsync("logfiles.json", new VersionedRepositoryEnvelope<List<LogFileEntry>>
            {
                SchemaVersion = 1, Data = entries
            });
            await groups.AddAsync(new LogGroup { Id = "timed", Name = "Timed dashboard", FileIds = entries.Select(entry => entry.Id).ToList() });
            using var tail = new FileTailService();
            var reader = new ChunkedLogReaderService();
            var detector = new FileEncodingDetectionService();
            var vm = candidate ? CreateTimingCandidate(files, groups, settings, tail, reader, detector) :
                new MainViewModel(files, groups, settings, reader, new SearchService(), tail, detector, enableLifecycleTimer: false,
                    fileDialogService: ForbiddenUiService.Instance, messageBoxService: ForbiddenUiService.Instance,
                    settingsDialogService: ForbiddenUiService.Instance, bulkOpenPathsDialogService: ForbiddenUiService.Instance);
            Window? window = null;
            Task? load = null;
            Task? navigation = null;
            Task<ByteWorkflowTiming>? workflow = null;
            Task<PolledAppendTiming[]>? appendWorkflow = null;
            Task<Dictionary<string, SustainedScrollTiming>>? sustainedWorkflow = null;
            using var contentionLifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<SearchResult>[] competing = [];
            var clock = new Stopwatch();
            var eventPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = false;
            CompositionTarget.Rendering += OnRender;
            try
            {
                await vm.InitializeAsync();
                vm.GlobalAutoScrollEnabled = false;
                window = new Window { Content = new LogViewportView { DataContext = vm }, Width = 900, Height = 650 };
                WpfTestHost.ShowHidden(window);
                window.UpdateLayout();
                if (peers.Length > 0)
                {
                    Stage = "byte-jump-timing/competing-searches";
                    competing = peers.Select(peer => StartCompetingScan(peer, candidate, contentionLifetime.Token)).ToArray();
                    var operation = candidate ? "byteSearchScanAttempt" : "searchScanAttempt";
                    await Task.WhenAll(peers.Select(peer => diagnostics!.WaitForEventsAsync(operation, peer.Path, 1, token)))
                        .WaitAsync(TimeSpan.FromSeconds(20), token);
                    if (competing.Any(scan => scan.IsCompleted))
                        throw new IOException("The four competing searches did not overlap dashboard open.");
                    Capture("competing-searches-started", 0);
                }
                Stage = "byte-jump-timing/open-and-render";
                clock.Start();
                load = MeasureLoadAsync(vm.HandleDashboardGroupInvokedAsync(vm.Groups.Single()));
                await eventPending.Task.WaitAsync(TimeSpan.FromMinutes(4), token);
                var tab = vm.SelectedTab ?? throw new IOException("The timed dashboard did not select its file.");
                requested = true;
                navigation = tab.RequestScrollTo(candidate ? bytePosition : target);
                await rendered.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
                await Task.WhenAll(load, navigation).WaitAsync(TimeSpan.FromMinutes(4), token);
                if (vm.Tabs.Count != entries.Count || vm.Tabs.Any(member => member.HasLoadError))
                    throw new IOException("The timed dashboard did not settle all configured members successfully.");
                if (measureContention && searchesAtFirstContent == 0)
                    throw new IOException("The competing searches all completed before first content.");
                if (Capture("open-and-jump", renderedJump) is { } opened && candidate && dashboardPeers.Length > 0 &&
                    (opened.Reads.Any(read => read.Source > 0 && read.Operation == "bytePayload") ||
                    opened.Events.Any(entry => entry.Operation.EndsWith("IndexAttempt", StringComparison.Ordinal))))
                    throw new IOException("A nonselected member read payload or the dashboard started a dense index build.");
                if (measureWorkflows)
                {
                    workflow = MeasureOpenedWorkflowsAsync(window, vm, tab, expected, pair.Lines, candidate, Capture, token);
                    workflows = await workflow;
                }
                if (measureSustained)
                {
                    sustainedWorkflow = MeasureSustainedScrollAsync(window, vm, tab, pair, target + 1, appendWhileScrolling, Capture, token);
                    sustained = await sustainedWorkflow;
                }
                if (measureAppends)
                {
                    appendWorkflow = MeasurePolledAppendsAsync(window, vm, tab, source.Bytes, token);
                    appends = await appendWorkflow;
                    Capture("polled-appends", appends.Sum(sample => sample.Milliseconds));
                }
                process.Refresh();
                duringHandles = process.HandleCount;
                peakWorkingSet = process.PeakWorkingSet64;
                privateBytes = process.PrivateMemorySize64;
            }
            finally
            {
                CompositionTarget.Rendering -= OnRender;
                contentionLifetime.Cancel();
                vm.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(vm.ShutdownTask, load ?? Task.CompletedTask,
                    navigation ?? Task.CompletedTask, workflow ?? Task.CompletedTask, appendWorkflow ?? Task.CompletedTask,
                    sustainedWorkflow ?? Task.CompletedTask, DrainCompetingAsync(competing, contentionLifetime.Token)));
                window?.Close();
                tail.Dispose();
                if (Capture("shutdown", 0) is { } shutdown)
                    ByteBaselineMeasurements.RequireDrained(shutdown);
            }

            async Task MeasureLoadAsync(Task opening)
            {
                await opening;
                dashboardReady = clock.Elapsed.TotalMilliseconds;
            }

            void OnRender(object? sender, EventArgs e)
            {
                if (window == null || !clock.IsRunning || vm.SelectedTab is not { } tab || tab.HasLoadError)
                    return;
                if (firstContent == 0)
                {
                    var firstList = FindVisual<ListBox>(window, list => list.IsVisible && ReferenceEquals(list.DataContext, tab) &&
                        list.Name is "LogListBox" or "PreviewListBox");
                    if (firstList?.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem { IsVisible: true } first &&
                        ReferenceEquals(first.DataContext, firstList.Items[0]))
                    {
                        firstContent = clock.Elapsed.TotalMilliseconds;
                        if (measureContention)
                            searchesAtFirstContent = competing.Count(scan => !scan.IsCompleted);
                    }
                }
                if (firstContent != 0 && !eventPending.Task.IsCompleted && (candidate ? TimingCandidateReady(tab) : tab.IsIndexReady))
                {
                    navigationReady = clock.Elapsed.TotalMilliseconds;
                    eventPending.TrySetResult();
                }
                if (!requested || rendered.Task.IsCompleted || tab.VisibleLines.Count < 3 || tab.VisibleLines[0].Text != expected)
                    return;
                var viewport = FindIndexedViewport(window, tab);
                if (Enumerable.Range(0, 3).All(index => viewport.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem row &&
                    ReferenceEquals(row.DataContext, tab.VisibleLines[index]) && GetDisplayedText(row) == tab.VisibleLines[index].Text))
                {
                    renderedJump = clock.Elapsed.TotalMilliseconds;
                    renderedRowsSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                        string.Join('\n', tab.VisibleLines.Take(3).Select(row => row.Text)))));
                    rendered.TrySetResult();
                }
            }
        });

        process.Refresh();
        Stage = "byte-jump-timing/report";
        await ByteBaselineMeasurements.WriteReportAsync(report, source, candidate ? "byte-jump-timing-candidate" : "byte-jump-timing-baseline",
            manifestPath, typeof(UiWorkflowMeasurements).Assembly, new { firstContent, navigationReady, renderedJump, renderedRowsSha256, dashboardReady,
                TargetOrdinal = target + 1, InitialHandles = initialHandles, DuringHandles = duringHandles, ClosedHandles = process.HandleCount,
                PeakWorkingSetBytes = peakWorkingSet, PrivateBytes = privateBytes, workflows, sustained, appends, searchesAtFirstContent,
                competingFixtureBytes = peers.Select(peer => peer.Bytes).ToArray(), dashboardFiles = dashboardPeers.Length + 1 },
            intervals, ct, typeof(MainViewModel).Assembly);

        BaselineIoDiagnostics.Interval? Capture(string milestone, double milliseconds)
        {
            if (diagnostics == null)
                return null;
            var interval = diagnostics.TakeInterval(milestone, milliseconds);
            intervals.Add(interval);
            return interval;
        }
    }

    private static (int Ordinal, long Anchor) GetJumpTarget(LargeLogFile pair, FixtureFile source)
    {
        const long gibibyte = 1024L * 1024 * 1024;
        if (pair.WitnessLines.Length >= 4)
            return (pair.WitnessLines[2], 2 * gibibyte);
        if (source.Bytes > gibibyte)
        {
            var codec = EncodingHelper.GetEncoding(source.Encoding);
            var denseRows = pair.Lines - pair.DenseStart - 1;
            var dumpBytes = codec.GetByteCount(LargeLogFixtures.GetDump(pair.DenseStart) + "\r\n");
            var start = source.Bytes - checked((long)denseRows * dumpBytes + codec.GetByteCount(LargeLogFixtures.UnfinishedLine));
            return (pair.DenseStart, start + dumpBytes / 2);
        }
        return pair.WitnessLines.Length == 3
            ? (pair.WitnessLines[1], 4L * 1024 * 1024)
            : (pair.WitnessLines[0], 64L * 1024);
    }

    private static FixtureFile[] GetContendingFixtures(LargeLogManifest manifest, FixtureFile source, bool unc)
    {
        var root = Path.GetPathRoot(source.Path);
        var peers = manifest.Files.Select(pair => unc ? pair.Unc : pair.Local).OfType<FixtureFile>()
            .Where(peer => peer.Label != source.Label && string.Equals(Path.GetPathRoot(peer.Path), root, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(peer => peer.Bytes).Take(4).ToArray();
        if (peers.Length != 4 || peers.Any(peer => new FileInfo(peer.Path).Length != peer.Bytes))
            throw new IOException("Four unchanged peer fixtures on the same storage root are required for contention.");
        return peers;
    }

    private static async Task<string[]> ReadDashboardPeersAsync(string manifest, FixtureFile source, CancellationToken ct)
    {
        await using var stream = File.OpenRead(FixtureStore.RequireLocalPath(manifest));
        var paths = await JsonSerializer.DeserializeAsync<string[]>(stream, cancellationToken: ct);
        var root = Path.GetPathRoot(source.Path);
        if (paths == null || paths.Length is not (9 or 99) ||
            paths.Append(source.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != paths.Length + 1 ||
            paths.Any(path => !Path.IsPathFullyQualified(path) || !string.Equals(Path.GetPathRoot(path), root, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Use nine or 99 distinct peer fixtures on the same storage root.");
        return paths;
    }

    private static Task<SearchResult> StartCompetingScan(FixtureFile peer, bool candidate, CancellationToken ct)
    {
        var request = new SearchRequest { Query = ByteBaselineMeasurements.NoHitQuery };
        if (candidate)
            SelectByteSearch(request);
        return Task.Run(() => new SearchService().SearchFileAsync(peer.Path, request, peer.Encoding, ct), ct);
    }

    private static async Task DrainCompetingAsync(Task<SearchResult>[] scans, CancellationToken ct)
    {
        try { await Task.WhenAll(scans); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        foreach (var scan in scans.Where(scan => scan.IsCompletedSuccessfully))
        {
            var result = await scan;
            if (result.Error != null || result.Hits.Count != 0)
                throw new IOException("A competing no-hit search failed its fixture oracle.");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void SelectByteSearch(SearchRequest request) => request.UseByteLocations = true;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TimingCandidateReady(LogTabViewModel tab) => tab.IsOpenReady && tab.ShowViewportContent;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static MainViewModel CreateTimingCandidate(JsonLogFileRepository files, JsonLogGroupRepository groups,
        JsonSettingsRepository settings, FileTailService tail, ChunkedLogReaderService reader, FileEncodingDetectionService detector)
    {
        var workspace = new WorkspaceServicesFactory(files, groups, reader, tail, detector, WpfUiDispatcher.Instance, useByteNavigation: true);
        return new MainViewModel(files, groups, settings, reader, new SearchService(), tail, detector, enableLifecycleTimer: false,
            fileDialogService: ForbiddenUiService.Instance, messageBoxService: ForbiddenUiService.Instance,
            settingsDialogService: ForbiddenUiService.Instance, bulkOpenPathsDialogService: ForbiddenUiService.Instance,
            settingsViewModelFactory: null, persistedStateRecoveryCoordinator: null, workspaceFactory: workspace,
            logAppearanceService: null, tabLifecycleScheduler: null, fileCatalogService: null, tabWorkspace: null, dashboardWorkspace: null);
    }
}
