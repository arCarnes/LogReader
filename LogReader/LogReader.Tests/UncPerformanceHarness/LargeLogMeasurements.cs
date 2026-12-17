namespace LogReader.Tests.UncPerformance;

using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
        bool measureGestures = false, bool utf16Only = false, bool indexingOnly = false, bool measureScrollSteps = false,
        bool measureConcurrentIndexing = false)
    {
        InteractiveDesktop.RequireAvailable();
        manifestPath = FixtureStore.RequireLocalPath(manifestPath);
        output = FixtureStore.RequireLocalPath(output);
        if (File.Exists(output)) throw new InvalidOperationException("Reports cannot overwrite evidence.");
        var manifest = await LargeLogFixtures.ReadAsync(manifestPath, ct);
        if (manifest.SchemaVersion != LargeLogFixtures.NumberedRowsVersion)
            throw new InvalidOperationException("Large-log UI measurements require a freshly prepared fixture with numbered rows.");
        if (measureGestures && !measureScrollSteps && manifest.UncDirectory == null)
            throw new InvalidOperationException("The three-variant gesture comparison requires staged UNC fixtures.");
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        var root = Path.Combine(Path.GetDirectoryName(output)!, "LargeUi-" + Guid.NewGuid().ToString("N"));
        var files = manifest.Files.ToDictionary(file => file.Local.Label, StringComparer.Ordinal);
        var primeUnc = manifest.UncDirectory != null &&
            Environment.GetEnvironmentVariable("LOGREADER_BENCH_PRIME_UNC") == "1";
        var measureRenderedFrames = measureScrollSteps &&
            Environment.GetEnvironmentVariable("LOGREADER_BENCH_RENDER_FRAMES") == "1";
        var warmup = files[utf16Only ? LargeLogFixtures.Utf16 : LargeLogFixtures.Preview];
        await RunLargeScopeAsync("warmup", [warmup], false, false, root + "-warm", ct);
        var samples = new List<Sample>();
        var diagnostics = diagnostic ? new List<object>() : null;
        var gestures = measureGestures ? new List<ScrollGestureMeasurements.Gesture>() : null;
        var storageTargets = measureGestures && !measureScrollSteps ? new[] { true }
            : manifest.UncDirectory == null ? new[] { false } : new[] { true, false };
        foreach (var unc in storageTargets)
        {
            var storage = unc ? "unc" : "local";
            if (unc && primeUnc)
            {
                Stage = "prime-unc";
                IEnumerable<string> labels = utf16Only ? [LargeLogFixtures.Utf16, LargeLogFixtures.Utf16Be]
                    : measureConcurrentIndexing ? LargeLogFixtures.Batch[^2..]
                    : measureRenderedFrames ? [LargeLogFixtures.Batch[^1]]
                    : [.. LargeLogFixtures.Batch, LargeLogFixtures.Preview];
                if (!utf16Only && !measureConcurrentIndexing && !measureRenderedFrames && !indexingOnly)
                    labels = labels.Append(LargeLogFixtures.Single);
                foreach (var label in labels)
                {
                    var path = files[label].Unc?.Path ?? throw new InvalidOperationException("Missing staged UNC fixture.");
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await stream.CopyToAsync(Stream.Null, 1024 * 1024, ct);
                }
            }

            if (measureConcurrentIndexing)
            {
                var indexed = files[unc ? LargeLogFixtures.Batch[^1] : LargeLogFixtures.Single];
                var background = files[LargeLogFixtures.Batch[unc ? ^2 : ^1]];
                var scope = storage + "-scroll-with-indexing";
                samples.AddRange(await RunLargeScopeAsync(scope, [indexed], unc, false, root + "-" + scope, ct,
                    measureScrollSteps: true, concurrentIndexInput: background));
                continue;
            }

            if (utf16Only)
            {
                foreach (var encoding in new[] { LargeLogFixtures.Utf16, LargeLogFixtures.Utf16Be })
                {
                    var utf16Scope = storage + "-" + encoding;
                    samples.AddRange(await RunLargeScopeAsync(utf16Scope, [files[encoding]], unc, false,
                        root + "-" + utf16Scope, ct, diagnostics, holdIndexForPreview: true,
                        measureScrollSteps: measureScrollSteps, measureRenderedFrames: measureRenderedFrames));
                }
                continue;
            }
            var single = files[unc && indexingOnly ? LargeLogFixtures.Batch[^1] : LargeLogFixtures.Single];
            var preview = files[LargeLogFixtures.Preview];
            var batch = LargeLogFixtures.Batch.Select(label => files[label]).ToArray();
            var singleScope = storage + "-single";
            samples.AddRange(await RunLargeScopeAsync(singleScope, [single], unc, false, root + "-" + singleScope, ct,
                diagnostics, gestures, measureScrollSteps && measureGestures ? 3 : 10,
                measureScrollSteps: measureScrollSteps, measureRenderedFrames: measureRenderedFrames));
            if (measureRenderedFrames)
                continue;

            // The UNC contention scenario already loads a full batch and verifies every index.
            if (!unc || !indexingOnly)
            {
                var batchScope = storage + "-batch";
                samples.AddRange(await RunLargeScopeAsync(batchScope, batch, unc, false, root + "-" + batchScope, ct,
                    diagnostics, measureScrollSteps: measureScrollSteps, measureRenderedFrames: measureRenderedFrames));
            }
            var contentionScope = storage + "-contention";
            var contenders = unc ? batch : batch[..2];
            samples.AddRange(await RunLargeScopeAsync(contentionScope, [.. contenders, preview],
                unc, true, root + "-" + contentionScope, ct, diagnostics));
        }
        await LargeLogFixtures.VerifyAsync(manifest, false, ct);
        Stage = "large-report";
        await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(report, new
        {
            schemaVersion = 1, fixtureSchemaVersion = manifest.SchemaVersion,
            measurementRecipe = measureConcurrentIndexing ? "large-log-ui-scroll-with-indexing-v3"
                : measureRenderedFrames ? "large-log-ui-scroll-render-v1"
                : measureScrollSteps ? "large-log-ui-scroll-v1"
                : measureGestures ? "large-log-ui-gestures-v1" : "large-log-ui-v3",
            utf16Only, indexingOnly, measureRenderedFrames, utc = DateTime.UtcNow,
            cache = primeUnc ? "UNC fixtures read before measurement, local cache uncontrolled" : "warm/cache-uncontrolled",
            manifestHash = Hash(await File.ReadAllBytesAsync(manifestPath, ct)),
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
        List<ScrollGestureMeasurements.Gesture>? gestures = null, int dragCount = 10, bool holdIndexForPreview = false,
        bool measureScrollSteps = false, LargeLogFile? concurrentIndexInput = null, bool measureRenderedFrames = false)
    {
        Stage = label + "/setup";
        root = FixtureStore.RequireLocalPath(root);
        if (Directory.Exists(root)) throw new InvalidOperationException("Use a fresh UI state directory.");
        var files = inputs.Select(file => unc
            ? file.Unc ?? throw new InvalidOperationException("Missing staged UNC fixture.")
            : file.Local).ToArray();
        var concurrentFile = concurrentIndexInput == null ? null : unc
            ? concurrentIndexInput.Unc ?? throw new InvalidOperationException("Missing staged UNC fixture.")
            : concurrentIndexInput.Local;
        var result = new List<Sample>();
        await WpfTestHost.RunAsync(async hostToken =>
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, hostToken);
            var token = cancellation.Token;
            using var diagnostics = diagnosticReports != null ? new InteractiveIndexDiagnostics() : null;
            using var scope = AppPaths.BeginTestScope(rootPath: root, localCacheDirectory: Path.Combine(root, "Cache"));
            IEnumerable<string> blockedPaths = contend ? files.SkipLast(1).Select(file => file.Path)
                : concurrentFile == null ? [] : [concurrentFile.Path];
            var reader = new MeasuredReader(blockedPaths,
                contend || holdIndexForPreview ? files[^1].Path : null, concurrentFile?.Path);
            var repository = new JsonLogFileRepository();
            var groups = new JsonLogGroupRepository(repository);
            var entries = files.Select(file => new LogFileEntry
                { Id = file.Label, DisplayName = file.Label, FilePath = file.Path }).ToList();
            if (concurrentFile != null)
                entries.Add(new LogFileEntry { Id = concurrentFile.Label, DisplayName = concurrentFile.Label, FilePath = concurrentFile.Path });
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
            Task? concurrentLoad = null;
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
                WpfTestHost.ShowHidden(window, activate: false);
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
                        if (await reader.ReadLineAsync(tab.FilePath, index, line, tab.EffectiveEncoding, token) != LargeLogFixtures.GetDump(line))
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
                var scrolls = new List<(string Operation, int Line, long Started, long Settled, long? Rendered,
                    string[] Rows, long WorkingSet)>();
                ListBox? viewport = null;
                if (concurrentFile != null)
                {
                    Stage = label + "/await-background-index";
                    concurrentLoad = vm.OpenFilePathInScopeAsync(concurrentFile.Path, dashboard.Id, activateTab: false, ct: token);
                    await reader.AllWorkersReady.WaitAsync(TimeSpan.FromSeconds(30), token);
                    Stage = label + "/scroll-with-background-index";
                }

                await ScrollAsync("scroll-short", 30);
                await ScrollAsync("scroll-dump", expected.DenseStart + 30);
                if (measureScrollSteps && label != "warmup" && concurrentFile == null)
                {
                    var start = expected.DenseStart + 30;
                    for (var i = 1; i <= 10; i++)
                        await ScrollAsync($"dense-forward-{i}", start + i * 3);
                    for (var i = 1; i <= 5; i++)
                        await ScrollAsync($"dense-reverse-{i}", start + (10 - i) * 3);
                    await ScrollAsync("return-mixed", 12);
                    for (var i = 1; i <= 5; i++)
                        await ScrollAsync($"mixed-forward-{i}", 12 + i * 3);
                    for (var i = 1; i <= 5; i++)
                        await ScrollAsync($"mixed-reverse-{i}", 12 + (5 - i) * 3);
                    await ScrollAsync("reenter-dump", start);
                }
                if (gestures != null)
                {
                    Stage = label + "/indexed-gestures";
                    var measured = await ScrollGestureMeasurements.MeasureAsync(window, selected, expected.DenseStart,
                        dragCount, token, includeReversal: measureScrollSteps);
                    gestures.AddRange(measured.Select(gesture => gesture with { Fixture = label }));
                }

                if (concurrentLoad != null && concurrentFile != null && concurrentIndexInput != null)
                {
                    Stage = label + "/verify-background-index";
                    await concurrentLoad.WaitAsync(token);
                    var background = vm.Tabs.Single(tab => tab.FilePath == concurrentFile.Path);
                    var index = background.ActiveSession.DebugLineIndex
                        ?? throw new InvalidOperationException("The concurrent index was not published.");
                    if (!background.IsIndexReady || background.HasLoadError || index.FileSize != concurrentFile.Bytes ||
                        index.LineCount != concurrentIndexInput.Lines || IndexDigest(index) != concurrentIndexInput.OffsetDigest)
                        throw new InvalidOperationException("The concurrent index differs from generated offsets.");

                    Stage = label + "/verify-background-index-overlap";
                    if (!scrolls.Any(scroll => scroll.Rendered is { } rendered &&
                        reader.GetBackgroundIndexOverlap(scroll.Started, rendered) > 0))
                        throw new InvalidOperationException("No background indexing overlapped a scroll before its first frame.");

                    Stage = label + "/keyboard-and-horizontal";
                    var denseStart = expected.DenseStart + 30;
                    await ScrollAsync("page-down", denseStart + selected.ViewportLineCount, Key.PageDown);
                    await ScrollAsync("page-up", denseStart, Key.PageUp);
                    if (viewport == null || FindVisual<ScrollViewer>(viewport, _ => true) is not { } scroller)
                        throw new InvalidOperationException("The indexed viewport has no scroll viewer.");
                    if (scroller.ScrollableWidth <= 0)
                        throw new InvalidOperationException("The dump row did not establish horizontal extent.");
                    scroller.ScrollToRightEnd();
                    await WpfTestHost.FlushAsync();
                    if (scroller.HorizontalOffset <= 0 || Math.Abs(scroller.HorizontalOffset - scroller.ScrollableWidth) > 1)
                        throw new InvalidOperationException("Horizontal navigation did not reach the right edge.");
                    scroller.ScrollToLeftEnd();
                    await WpfTestHost.FlushAsync();
                    if (scroller.HorizontalOffset != 0 || selected.ViewportStartLine != denseStart)
                        throw new InvalidOperationException("Horizontal navigation did not restore the left edge.");
                }

                Stage = label + "/verify-scroll-content";
                var selectedIndex = selected.ActiveSession.DebugLineIndex!;
                foreach (var scroll in scrolls)
                {
                    // Read the reference after measuring so verification does not compete with scrolling or indexing.
                    var source = await reader.ReadLinesAsync(selected.FilePath, selectedIndex, scroll.Line,
                        scroll.Rows.Length, selected.EffectiveEncoding, token);
                    if (!scroll.Rows.SequenceEqual(source, StringComparer.Ordinal))
                        throw new InvalidOperationException($"Viewport text differs from the source for {scroll.Operation} at line {scroll.Line + 1}.");
                    var text = string.Join('\n', scroll.Rows);
                    AddScrollSample(scroll.Operation, scroll.Settled);
                    if (scroll.Rendered is { } rendered)
                        AddScrollSample("render-" + scroll.Operation, rendered);

                    void AddScrollSample(string operation, long ended) =>
                        Add(operation, Stopwatch.GetElapsedTime(scroll.Started, ended).TotalMilliseconds, scroll.Rows.Length,
                            text, backgroundIndexOverlapMilliseconds: reader.GetBackgroundIndexOverlap(scroll.Started, ended),
                            workingSetBytes: scroll.WorkingSet);
                }

                async Task ScrollAsync(string operation, int line, Key? key = null)
                {
                    var started = Stopwatch.GetTimestamp();
                    var firstRender = concurrentFile != null || measureRenderedFrames
                        ? new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                    void OnRender(object? sender, EventArgs args)
                    {
                        if (selected.ViewportStartLine != line || selected.ScrollPosition != line)
                            return;

                        viewport ??= FindVisual<ListBox>(window,
                            list => list.Name == "LogListBox" && ReferenceEquals(list.DataContext, selected));
                        if (viewport?.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem leading &&
                            leading.IsMeasureValid && leading.IsArrangeValid &&
                            selected.VisibleLines.FirstOrDefault() is { } row && ReferenceEquals(leading.DataContext, row) &&
                            string.Equals(GetDisplayedText(leading), row.Text, StringComparison.Ordinal))
                            firstRender?.TrySetResult(Stopwatch.GetTimestamp());
                    }

                    long settled;
                    long? rendered = null;
                    if (firstRender != null)
                        CompositionTarget.Rendering += OnRender;
                    try
                    {
                        if (key is { } pageKey)
                        {
                            if (firstRender == null || viewport == null || !LogViewportView.HandleKeyboardNavigation(viewport, vm, selected,
                                    pageKey, ModifierKeys.None))
                                throw new InvalidOperationException("The viewport did not handle page navigation.");
                            rendered = await firstRender.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                        }
                        else
                        {
                            if (concurrentFile != null && scrolls.Count == 0)
                                reader.ReleaseWorkers();
                            await selected.RequestScrollTo(line);
                        }
                        await WpfTestHost.FlushAsync();
                        settled = Stopwatch.GetTimestamp();
                        if (firstRender != null && rendered == null)
                            rendered = await firstRender.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    }
                    finally
                    {
                        if (firstRender != null)
                            CompositionTarget.Rendering -= OnRender;
                    }
                    viewport ??= FindIndexedViewport(window, selected);
                    scrolls.Add((operation, line, started, settled, rendered, VerifyDisplayedRows(viewport, selected, line),
                        PeakWorkingSet()));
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
                    targetLoad ?? Task.CompletedTask, concurrentLoad ?? Task.CompletedTask, vm.ShutdownTask)); }
                finally { window?.Close(); }
                if (tail.ActiveRegistrations != 0) throw new InvalidOperationException("Tail registrations leaked.");
                if (Directory.Exists(AppPaths.IndexDirectory) &&
                    Directory.EnumerateFiles(AppPaths.IndexDirectory, "idx_*.bin", SearchOption.AllDirectories).Any())
                    throw new InvalidOperationException("Index cache did not drain.");
                if (diagnostics != null)
                {
                    if (diagnostics.ActiveScanHandles != 0)
                        throw new InvalidOperationException("Interactive scan handles did not drain.");
                    diagnosticReports!.Add(new { fixture = label, indexing = diagnostics.Snapshot() });
                }
            }

            void Add(string operation, double milliseconds, long units, string exact, string? kind = null,
                double? backgroundIndexOverlapMilliseconds = null, long? workingSetBytes = null)
            {
                result.Add(new(label, operation, files.Length, files.Sum(file => file.Bytes), milliseconds, units,
                    Hash(Encoding.UTF8.GetBytes(exact)), workingSetBytes ?? PeakWorkingSet(), kind,
                    BackgroundIndexOverlapMilliseconds: backgroundIndexOverlapMilliseconds));
            }
        });
        return result;
    }

    private static long PeakWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        return process.PeakWorkingSet64;
    }

    internal static ListBox FindIndexedViewport(Window window, LogTabViewModel tab)
        => FindVisual<ListBox>(window, list => list.Name == "LogListBox" && ReferenceEquals(list.DataContext, tab))
            ?? throw new InvalidOperationException("The indexed viewport was not found.");

    internal static string[] VerifyDisplayedRows(ListBox viewport, LogTabViewModel tab, int start)
    {
        var rows = tab.VisibleLines;
        if (tab.ViewportStartLine != start || tab.ScrollPosition != start || rows.Count == 0 ||
            rows.Count != Math.Min(tab.ViewportLineCount, tab.TotalLines - start))
            throw new InvalidOperationException($"Expected the viewport to settle on line {start + 1} with a full page.");

        var text = new string[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.LineNumber != start + i + 1)
                throw new InvalidOperationException($"Unexpected source line at viewport position {i}.");

            text[i] = row.Text;
            var realized = viewport.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
            if (realized == null && i != 0)
                continue;
            if (realized == null || !ReferenceEquals(realized.DataContext, row))
                throw new InvalidOperationException($"The container for source line {row.LineNumber} is missing or stale.");

            if (!string.Equals(GetDisplayedText(realized), row.Text, StringComparison.Ordinal))
                throw new InvalidOperationException($"The presenter for source line {row.LineNumber} has stale text.");
        }
        return text;
    }

    // The same harness also runs against builds that only have the original TextBlock template.
    private static readonly Type? LongLinePresenter = typeof(LogViewportView).Assembly.GetType("LogReader.App.Controls.LongLogLineText");
    private static readonly System.Reflection.PropertyInfo? LongLineText = LongLinePresenter?.GetProperty("Text");

    private static string? GetDisplayedText(ListBoxItem container)
    {
        if (LongLinePresenter != null && FindVisual<Control>(container, control =>
                control.GetType() == LongLinePresenter && control.Visibility == Visibility.Visible) is { } presenter)
            return (string?)LongLineText?.GetValue(presenter);

        return FindVisual<TextBlock>(container, block => block.Name == "HighlightedLineText" &&
            block.Visibility == Visibility.Visible)?.Text;
    }

    private static T? FindVisual<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        if (root is T visual && match(visual))
            return visual;

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindVisual(VisualTreeHelper.GetChild(root, i), match) is { } found)
                return found;
        }
        return null;
    }

    private sealed class MeasuredReader(IEnumerable<string> blockedPaths, string? previewPath, string? backgroundPath)
        : ChunkedLogReaderService, IInteractiveLogReaderService
    {
        private readonly IInteractiveLogReaderService _reader = new ChunkedLogReaderService();
        private readonly HashSet<string> _blockedPaths = new(blockedPaths, StringComparer.OrdinalIgnoreCase);
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _previewPublished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentQueue<(long Start, long End)> _backgroundTurns = new();
        private int _blocked;
        private int _sawTruncatedDump;

        internal Task AllWorkersReady => _ready.Task;
        internal void ReleaseWorkers() => _release.TrySetResult();
        internal void AllowTargetScan() => _previewPublished.TrySetResult();
        internal bool SawTruncatedDump => Volatile.Read(ref _sawTruncatedDump) == 1;

        internal double? GetBackgroundIndexOverlap(long start, long end)
        {
            if (backgroundPath == null)
                return null;

            long elapsed = 0;
            foreach (var turn in _backgroundTurns)
                elapsed += Math.Max(0, Math.Min(end, turn.End) - Math.Max(start, turn.Start));
            return Stopwatch.GetElapsedTime(0, elapsed).TotalMilliseconds;
        }

        async Task<IInteractiveIndexBuild> IInteractiveLogReaderService.CreateIndexBuildAsync(
            string filePath, FileEncoding encoding, CancellationToken ct)
        {
            var build = await _reader.CreateIndexBuildAsync(filePath, encoding, ct);
            if (string.Equals(filePath, previewPath, StringComparison.OrdinalIgnoreCase))
                return new GatedBuild(build, this, waitsForPreview: true, measureOverlap: false);
            return _blockedPaths.Contains(filePath) ? new GatedBuild(build, this, waitsForPreview: false,
                measureOverlap: string.Equals(filePath, backgroundPath, StringComparison.OrdinalIgnoreCase)) : build;
        }

        async Task<RecentLogPreview> IInteractiveLogReaderService.ReadRecentPreviewAsync(
            string filePath, FileEncoding encoding, CancellationToken ct)
        {
            var preview = await _reader.ReadRecentPreviewAsync(filePath, encoding, ct);
            if (preview.Lines.Any(line => line.IsTruncated &&
                line.Text.Length == InteractiveLogLoadLimits.PreviewLineCharacters &&
                LargeLogFixtures.IsTruncatedDump(line.Text)))
                Interlocked.Exchange(ref _sawTruncatedDump, 1);
            return preview;
        }

        private sealed class GatedBuild(IInteractiveIndexBuild build, MeasuredReader owner, bool waitsForPreview, bool measureOverlap)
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
                var start = measureOverlap ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    return canReadLargeBlocks != null && AdvanceWithLargeReads != null
                        ? await AdvanceWithLargeReads(build, maximumBytes, shouldYield, canReadLargeBlocks, ct)
                        : await build.AdvanceAsync(maximumBytes, shouldYield, ct);
                }
                finally
                {
                    if (measureOverlap)
                        owner._backgroundTurns.Enqueue((start, Stopwatch.GetTimestamp()));
                }
            }
        }
    }
}
