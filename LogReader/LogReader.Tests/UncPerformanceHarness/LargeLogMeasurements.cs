namespace LogReader.Tests.UncPerformance;

using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using LogReader.App.ViewModels;
using LogReader.App.Views;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Repositories;
using LogReader.Infrastructure.Services;

internal static partial class UiWorkflowMeasurements
{
    internal static async Task RunLargeAsync(string manifestPath, string output, bool diagnostic, CancellationToken ct,
        bool measureGestures = false)
    {
        InteractiveDesktop.RequireAvailable();
        manifestPath = FixtureStore.RequireLocalPath(manifestPath);
        output = FixtureStore.RequireLocalPath(output);
        if (File.Exists(output)) throw new InvalidOperationException("Reports cannot overwrite evidence.");
        var manifest = await LargeLogFixtures.ReadAsync(manifestPath, ct);
        if (measureGestures && manifest.UncDirectory == null)
            throw new InvalidOperationException("The three-variant gesture comparison requires staged UNC fixtures.");
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        var root = Path.Combine(Path.GetDirectoryName(output)!, "LargeUi-" + Guid.NewGuid().ToString("N"));
        var files = manifest.Files.ToDictionary(file => file.Local.Label, StringComparer.Ordinal);
        var single = files[LargeLogFixtures.Single];
        var preview = files[LargeLogFixtures.Preview];
        var batch = LargeLogFixtures.Batch.Select(label => files[label]).ToArray();
        await RunLargeScopeAsync("warmup", [preview], false, false, root + "-warm", ct);
        var samples = new List<Sample>();
        var diagnostics = diagnostic ? new List<object>() : null;
        var gestures = measureGestures ? new List<ScrollGestureMeasurements.Gesture>() : null;
        var storageTargets = measureGestures ? new[] { true }
            : manifest.UncDirectory == null ? new[] { false } : new[] { true, false };
        foreach (var unc in storageTargets)
        {
            var storage = unc ? "unc" : "local";
            var singleScope = storage + "-single";
            samples.AddRange(await RunLargeScopeAsync(singleScope, [single], unc, false, root + "-" + singleScope, ct,
                diagnostics, gestures));
            var batchScope = storage + "-batch";
            samples.AddRange(await RunLargeScopeAsync(batchScope, batch, unc, false, root + "-" + batchScope, ct, diagnostics));
            if (unc)
                samples.AddRange(await RunLargeScopeAsync("unc-contention", [.. batch, preview],
                    true, true, root + "-contention", ct, diagnostics));
        }
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        Stage = "large-report";
        await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(report, new
        {
            schemaVersion = 1, measurementRecipe = measureGestures ? "large-log-ui-gestures-v1" : "large-log-ui-v2", utc = DateTime.UtcNow,
            cache = "warm/cache-uncontrolled", manifestHash = Hash(await File.ReadAllBytesAsync(manifestPath, ct)),
            artifacts = new[] { typeof(MainViewModel).Assembly, typeof(ChunkedLogReaderService).Assembly,
                typeof(IInteractiveIndexBuild).Assembly, typeof(UiWorkflowMeasurements).Assembly }
                .Select(a => new { name = a.GetName().Name, sha256 = Hash(File.ReadAllBytes(a.Location)) }).ToArray(),
            desktopRequired = true, ownedWorkDrained = true,
            diagnosticsNote = diagnostic ? "Aggregate overlapping operation times. ScanTurn includes ResumeValidation, Read, and NewlineScan. Open may be inside ResumeValidation, and OffsetWriteAndMap may be inside NewlineScan." : null,
            diagnostics, samples, gestures
        }, FixtureStore.Json, ct);
    }

    internal static async Task<List<Sample>> RunLargeScopeAsync(string label, LargeLogFile[] inputs, bool unc,
        bool contend, string root, CancellationToken ct, List<object>? diagnosticReports = null,
        List<ScrollGestureMeasurements.Gesture>? gestures = null, int dragCount = 10, bool holdIndexForPreview = false)
    {
        Stage = label + "/setup";
        root = FixtureStore.RequireLocalPath(root);
        if (Directory.Exists(root)) throw new InvalidOperationException("Use a fresh UI state directory.");
        var files = inputs.Select(file => unc
            ? file.Unc ?? throw new InvalidOperationException("Missing staged UNC fixture.")
            : file.Local).ToArray();
        var result = new List<Sample>();
        await WpfTestHost.RunAsync(async hostToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, hostToken);
            var token = cancellation.Token;
            using var diagnostics = diagnosticReports != null ? new InteractiveIndexDiagnostics() : null;
            using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            var reader = new MeasuredReader(contend ? files.SkipLast(1).Select(file => file.Path) : [],
                contend || holdIndexForPreview ? files[^1].Path : null);
            var repository = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(repository);
            var entries = files.Select(file => new LogFileEntry
                { Id = file.Label, DisplayName = file.Label, FilePath = file.Path }).ToList();
            await JsonStore.SaveAsync("logfiles.json", new VersionedRepositoryEnvelope<List<LogFileEntry>>
                { SchemaVersion = 1, Data = entries });
            var dashboardFiles = contend ? files.SkipLast(1) : files;
            await groups.AddAsync(new LogGroup { Id = "large-log", Name = "Large log", FileIds = dashboardFiles.Select(f => f.Label).ToList() });
            using var tail = new RegistrationOnlyTailService();
            var vm = new MainViewModel(repository, groups, new JsonSettingsRepository(), reader, new SearchService(),
                tail, new FileEncodingDetectionService(), enableLifecycleTimer: false,
                fileDialogService: ForbiddenUiService.Instance, messageBoxService: ForbiddenUiService.Instance,
                bulkOpenPathsDialogService: ForbiddenUiService.Instance);
            Window? window = null;
            Task? load = null;
            Task? targetLoad = null;
            var clock = new Stopwatch();
            var selectionClock = new Stopwatch();
            var firstContent = new TaskCompletionSource<(double Time, string Kind)>(TaskCreationOptions.RunContinuationsAsynchronously);
            var rawPreview = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var target = new TaskCompletionSource<LogTabViewModel>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registrations = new List<(LogTabViewModel Tab, PropertyChangedEventHandler Changed, NotifyCollectionChangedEventHandler Visible)>();
            void Observe()
            {
                if (vm.SelectedTab is not { } tab || !clock.IsRunning ||
                    contend && (!selectionClock.IsRunning || tab.FilePath != files[^1].Path))
                    return;
                var milliseconds = (contend ? selectionClock : clock).Elapsed.TotalMilliseconds;
                if (tab.HasPreview)
                {
                    rawPreview.TrySetResult(milliseconds);
                    firstContent.TrySetResult((milliseconds, "preview"));
                    reader.AllowTargetScan();
                }
                else if (tab.IsIndexReady && tab.VisibleLines.Count > 0)
                    firstContent.TrySetResult((milliseconds, "indexed"));
            }
            void TabsChanged(object? sender, NotifyCollectionChangedEventArgs args)
            {
                if (args.NewItems == null) return;
                foreach (LogTabViewModel tab in args.NewItems)
                {
                    PropertyChangedEventHandler changed = (_, _) => Observe();
                    NotifyCollectionChangedEventHandler visible = (_, _) => Observe();
                    tab.PropertyChanged += changed;
                    tab.VisibleLines.CollectionChanged += visible;
                    registrations.Add((tab, changed, visible));
                    if (tab.FilePath == files[^1].Path)
                        target.TrySetResult(tab);
                }
            }
            PropertyChangedEventHandler selectionChanged = (_, _) => Observe();
            vm.Tabs.CollectionChanged += TabsChanged;
            vm.PropertyChanged += selectionChanged;
            try
            {
                await vm.InitializeAsync();
                window = new Window { Content = new LogViewportView { DataContext = vm }, Width = 900, Height = 650 };
                WpfTestHost.ShowHidden(window);
                window.UpdateLayout();
                Stage = label + "/dashboard-load";
                clock.Start();
                var dashboard = vm.Groups.Single();
                load = vm.HandleDashboardGroupInvokedAsync(dashboard);
                if (contend)
                {
                    Stage = label + "/await-contenders";
                    await reader.AllWorkersReady.WaitAsync(TimeSpan.FromSeconds(30), token);
                    Stage = label + "/open-preview-target";
                    targetLoad = vm.OpenFilePathInScopeAsync(files[^1].Path, dashboard.Id, activateTab: false, ct: token);
                    var tab = await target.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                    selectionClock.Start();
                    vm.SelectedTab = tab;
                    reader.ReleaseWorkers();
                }
                Stage = label + "/await-first-content";
                var content = await firstContent.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                Stage = label + "/await-index";
                await Task.WhenAll(load, targetLoad ?? Task.CompletedTask).WaitAsync(token);
                var loadMilliseconds = clock.Elapsed.TotalMilliseconds;
                clock.Stop();
                Stage = label + "/verify-preview";
                if (label != "warmup" && !rawPreview.Task.IsCompletedSuccessfully)
                    throw new InvalidOperationException("Expected an observed raw preview.");
                Stage = label + "/verify-index";
                if (vm.Tabs.Count != files.Length || vm.Tabs.Any(tab => !tab.IsIndexReady || tab.HasLoadError))
                    throw new InvalidOperationException("Dashboard index completion was incomplete.");
                var validatedDigests = new List<string>();
                for (var i = 0; i < files.Length; i++)
                {
                    var tab = vm.Tabs.Single(item => item.FilePath == files[i].Path);
                    var index = tab.ActiveSession.DebugLineIndex!;
                    var digest = IndexDigest(index);
                    if (index.FileSize != files[i].Bytes || index.LineCount != inputs[i].Lines || digest != inputs[i].OffsetDigest)
                        throw new InvalidOperationException("Index differs from generated offsets.");
                    validatedDigests.Add(digest);
                    foreach (var line in inputs[i].WitnessLines)
                        if (await reader.ReadLineAsync(tab.FilePath, index, line, tab.EffectiveEncoding, token) != LargeLogFixtures.Dump)
                            throw new InvalidOperationException("An indexed long line differs from the generated dump.");
                }
                if (!reader.SawTruncatedDump)
                    throw new InvalidOperationException("Preview did not flag a truncated property dump.");
                Add("dashboard-load", loadMilliseconds, inputs.Sum(file => (long)file.Lines), string.Join('|', validatedDigests));
                Add("first-content", content.Time, 1, "content", content.Kind);
                if (rawPreview.Task.IsCompletedSuccessfully)
                    Add("raw-preview", await rawPreview.Task, 1, "truncated-dump", "preview");
                if (contend) return;

                Stage = label + "/indexed-scroll";
                vm.GlobalAutoScrollEnabled = false;
                await vm.AutoScrollSyncTask;
                var selected = vm.SelectedTab ?? throw new InvalidOperationException("No selected tab.");
                var expected = inputs[Array.FindIndex(files, file => file.Path == selected.FilePath)];
                await ScrollAsync("scroll-short", 30, LargeLogFixtures.ShortLine);
                await ScrollAsync("scroll-dump", expected.DenseStart + 30, LargeLogFixtures.Dump);
                if (gestures != null)
                {
                    Stage = label + "/indexed-gestures";
                    gestures.AddRange(await ScrollGestureMeasurements.MeasureAsync(window, selected, expected.DenseStart, dragCount, token));
                }

                async Task ScrollAsync(string operation, int line, string expectedText)
                {
                    var started = Stopwatch.GetTimestamp();
                    await selected.RequestScrollTo(line);
                    await WpfTestHost.FlushAsync();
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    var visible = selected.VisibleLines.Select(row => row.Text).ToArray();
                    if (!visible.Contains(expectedText, StringComparer.Ordinal))
                        throw new InvalidOperationException("Expected full fixture text in the viewport.");
                    Add(operation, elapsed, visible.Length, string.Join('\n', visible));
                }
            }
            finally
            {
                reader.ReleaseWorkers();
                reader.AllowTargetScan();
                vm.Tabs.CollectionChanged -= TabsChanged;
                vm.PropertyChanged -= selectionChanged;
                foreach (var (tab, changed, visible) in registrations)
                {
                    tab.PropertyChanged -= changed;
                    tab.VisibleLines.CollectionChanged -= visible;
                }
                vm.Dispose();
                try { await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(load ?? Task.CompletedTask,
                    targetLoad ?? Task.CompletedTask, vm.ShutdownTask)); }
                finally { window?.Close(); }
                if (tail.ActiveRegistrations != 0) throw new InvalidOperationException("Tail registrations leaked.");
                if (diagnostics != null)
                {
                    if (diagnostics.ActiveScanHandles != 0)
                        throw new InvalidOperationException("Interactive scan handles did not drain.");
                    diagnosticReports!.Add(new { fixture = label, indexing = diagnostics.Snapshot() });
                }
            }

            void Add(string operation, double milliseconds, long units, string exact, string? kind = null)
            {
                using var process = Process.GetCurrentProcess();
                result.Add(new(label, operation, files.Length, files.Sum(file => file.Bytes), milliseconds, units,
                    Hash(Encoding.UTF8.GetBytes(exact)), process.PeakWorkingSet64, kind));
            }
        });
        return result;
    }

    private sealed class MeasuredReader(IEnumerable<string> blockedPaths, string? previewPath)
        : ChunkedLogReaderService, IInteractiveLogReaderService
    {
        private readonly IInteractiveLogReaderService _reader = new ChunkedLogReaderService();
        private readonly HashSet<string> _blockedPaths = new(blockedPaths, StringComparer.OrdinalIgnoreCase);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _previewPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _blocked;
        private int _sawTruncatedDump;

        internal Task AllWorkersReady => _ready.Task;
        internal void ReleaseWorkers() => _release.TrySetResult();
        internal void AllowTargetScan() => _previewPublished.TrySetResult();
        internal bool SawTruncatedDump => Volatile.Read(ref _sawTruncatedDump) == 1;

        async Task<IInteractiveIndexBuild> IInteractiveLogReaderService.CreateIndexBuildAsync(
            string filePath, FileEncoding encoding, CancellationToken ct)
        {
            var build = await _reader.CreateIndexBuildAsync(filePath, encoding, ct);
            if (string.Equals(filePath, previewPath, StringComparison.OrdinalIgnoreCase))
                return new GatedBuild(build, this, waitsForPreview: true);
            return _blockedPaths.Contains(filePath) ? new GatedBuild(build, this, waitsForPreview: false) : build;
        }

        async Task<RecentLogPreview> IInteractiveLogReaderService.ReadRecentPreviewAsync(
            string filePath, FileEncoding encoding, CancellationToken ct)
        {
            var preview = await _reader.ReadRecentPreviewAsync(filePath, encoding, ct);
            if (preview.Lines.Any(line => line.IsTruncated &&
                line.Text.Length == InteractiveLogLoadLimits.PreviewLineCharacters &&
                LargeLogFixtures.Dump.StartsWith(line.Text, StringComparison.Ordinal)))
                Interlocked.Exchange(ref _sawTruncatedDump, 1);
            return preview;
        }

        private sealed class GatedBuild(IInteractiveIndexBuild build, MeasuredReader owner, bool waitsForPreview)
            : IInteractiveIndexBuild
        {
            private bool _signaled;
            public InteractiveIndexProgress Progress => build.Progress;
            public bool CanResume => build.CanResume;
            public LineIndex TakeCompletedIndex() => build.TakeCompletedIndex();
            public ValueTask SuspendAsync() => build.SuspendAsync();
            public ValueTask DisposeAsync() => build.DisposeAsync();

            // The same harness binary runs with stock and experimental reader assemblies.
            private static readonly Func<IInteractiveIndexBuild, int, Func<bool>, Func<bool>, CancellationToken, ValueTask<bool>>?
                AdvanceWithLargeReads = typeof(IInteractiveIndexBuild).GetMethod(nameof(AdvanceAsync),
                    [typeof(int), typeof(Func<bool>), typeof(Func<bool>), typeof(CancellationToken)])?
                    .CreateDelegate<Func<IInteractiveIndexBuild, int, Func<bool>, Func<bool>, CancellationToken, ValueTask<bool>>>();

            public ValueTask<bool> AdvanceAsync(int maximumBytes, Func<bool> shouldYield, CancellationToken ct)
                => AdvanceCoreAsync(maximumBytes, shouldYield, null, ct);

            public ValueTask<bool> AdvanceAsync(int maximumBytes, Func<bool> shouldYield, Func<bool> canReadLargeBlocks,
                CancellationToken ct) => AdvanceCoreAsync(maximumBytes, shouldYield, canReadLargeBlocks, ct);

            private async ValueTask<bool> AdvanceCoreAsync(int maximumBytes, Func<bool> shouldYield,
                Func<bool>? canReadLargeBlocks, CancellationToken ct)
            {
                if (!_signaled)
                {
                    _signaled = true;
                    if (waitsForPreview)
                        await owner._previewPublished.Task.WaitAsync(ct);
                    else
                    {
                        if (Interlocked.Increment(ref owner._blocked) == owner._blockedPaths.Count)
                            owner._ready.TrySetResult();
                        await owner._release.Task.WaitAsync(ct);
                    }
                }
                return canReadLargeBlocks != null && AdvanceWithLargeReads != null
                    ? await AdvanceWithLargeReads(build, maximumBytes, shouldYield, canReadLargeBlocks, ct)
                    : await build.AdvanceAsync(maximumBytes, shouldYield, ct);
            }
        }
    }
}
