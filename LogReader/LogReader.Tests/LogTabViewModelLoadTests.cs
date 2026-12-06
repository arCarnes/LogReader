namespace LogReader.Tests;

using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using LogReader.App.ViewModels;
using LogReader.Core;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

/// <summary>
/// Tests for LoadAsync cancellation/restart race (#1) and encoding change during load (#2).
/// </summary>
[Collection(nameof(ExclusiveTestCollection))]
public class LogTabViewModelLoadTests : IDisposable
{
    private readonly string _testRoot = Path.Combine(
        Path.GetTempPath(), $"WeezTailLoadTests_{Guid.NewGuid():N}");
    private readonly IDisposable _appPathsScope;

    public LogTabViewModelLoadTests()
    {
        _appPathsScope = AppPaths.BeginTestScope(
            rootPath: _testRoot,
            localCacheDirectory: Path.Combine(_testRoot, "Cache"));
    }

    public void Dispose()
    {
        _appPathsScope.Dispose();
        if (Directory.Exists(_testRoot))
            Directory.Delete(_testRoot, recursive: true);
    }

    // ─── Stub ─────────────────────────────────────────────────────────────────

    private sealed class GatedBuildStub : ILogReaderService
    {
        private int _callCount;
        private int _lastEncoding = (int)FileEncoding.Utf8;

        public int CallCount => Volatile.Read(ref _callCount);
        public FileEncoding LastEncoding => (FileEncoding)Volatile.Read(ref _lastEncoding);
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
        {
            var call = Interlocked.Increment(ref _callCount);
            Volatile.Write(ref _lastEncoding, (int)encoding);
            if (call == 1)
            {
                using var registration = ct.Register(() => FirstCancelled.TrySetResult());
                FirstStarted.TrySetResult();
                // Model a reader that finishes an obsolete build even after cancellation.
                await ReleaseFirst.Task;
            }
            else
            {
                SecondStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(ct);
            }

            var index = new LineIndex { FilePath = filePath, FileSize = call * 100 };
            for (var line = 0; line < call; line++)
                index.LineOffsets.Add(line * 100L);
            return index;
        }

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(existingIndex);

        public Task<IReadOnlyList<string>> ReadLinesAsync(string filePath, LineIndex index, int startLine, int count, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(Enumerable.Range(startLine, Math.Min(count, index.LineCount - startLine))
                .Select(line => $"build {index.LineCount}, line {line + 1}").ToArray());

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult($"build {index.LineCount}, line {lineNumber + 1}");
    }

    private sealed class BlockingViewportReadStub : ILogReaderService
    {
        private readonly TaskCompletionSource<bool> _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseRead = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => _readStarted.Task;

        public void ReleaseRead() => _releaseRead.TrySetResult(true);

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
        {
            var index = new LineIndex { FilePath = filePath, FileSize = 100 };
            index.LineOffsets.Add(0L);
            return Task.FromResult(index);
        }

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(existingIndex);

        public async Task<IReadOnlyList<string>> ReadLinesAsync(string filePath, LineIndex index, int startLine, int count, FileEncoding encoding, CancellationToken ct = default)
        {
            _readStarted.TrySetResult(true);
            await _releaseRead.Task.WaitAsync(ct);
            return new List<string> { "line 1" };
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult("line 1");
    }

    private sealed class TailAppendFailureStub : ILogReaderService
    {
        private bool _failOnTailRead;
        private bool _hasTailAppend;

        public void FailNextTailRead()
        {
            _failOnTailRead = true;
            _hasTailAppend = true;
        }

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath, lineCount: 60));

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath, lineCount: _hasTailAppend ? 61 : 60));

        public Task<IReadOnlyList<string>> ReadLinesAsync(
            string filePath,
            LineIndex index,
            int startLine,
            int count,
            FileEncoding encoding,
            CancellationToken ct = default)
        {
            if (_failOnTailRead && startLine >= 60)
                throw new IOException("tail append read failed");

            var lines = Enumerable.Range(startLine + 1, Math.Max(0, count))
                .Select(lineNumber => $"Line {lineNumber}")
                .ToList();
            return Task.FromResult<IReadOnlyList<string>>(lines);
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult($"Line {lineNumber + 1}");

        private static LineIndex CreateIndex(string filePath, int lineCount)
        {
            var index = new LineIndex
            {
                FilePath = filePath,
                FileSize = lineCount * 100
            };

            for (var i = 0; i < lineCount; i++)
                index.LineOffsets.Add(i * 100L);

            return index;
        }
    }

    private sealed class RotationReloadFailureStub : ILogReaderService
    {
        private bool _failUpdate;

        public void FailReload() => _failUpdate = true;

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
        {
            var index = new LineIndex
            {
                FilePath = filePath,
                FileSize = 100
            };
            index.LineOffsets.Add(0L);
            return Task.FromResult(index);
        }

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(existingIndex);

        public Task<LineIndex> UpdateIndexAsync(
            string filePath,
            LineIndex existingIndex,
            FileEncoding encoding,
            FileChangeHint changeHint,
            CancellationToken ct = default)
            => _failUpdate
                ? Task.FromException<LineIndex>(new IOException("rotation reload failed"))
                : Task.FromResult(existingIndex);

        public Task<IReadOnlyList<string>> ReadLinesAsync(string filePath, LineIndex index, int startLine, int count, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(new List<string> { "line 1" });

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult("line 1");
    }

    private LogTabViewModel CreateTab(ILogReaderService stub) =>
        new("test-id", Path.Combine(_testRoot, "file.log"), stub, new StubFileTailService(), new FileEncodingDetectionService(), new AppSettings());

    // ─── #1 Load cancellation race ────────────────────────────────────────────

    [Fact]
    public Task LoadAsync_CalledTwice_SecondCancelsFirst_NoErrorStatus()
        => RunOverlappingLoadsAsync(completeSupersededFirst: false, tab =>
        {
            Assert.DoesNotContain("Error", tab.StatusText);
            Assert.True(tab.TotalLines > 0);
        });

    [Fact]
    public Task LoadAsync_CalledTwice_IsLoadingFalseAfterCompletion()
        => RunOverlappingLoadsAsync(completeSupersededFirst: true, tab => Assert.False(tab.IsLoading));

    [Fact]
    public Task LoadAsync_CalledTwice_OnlyFinalResultKept()
        => RunOverlappingLoadsAsync(completeSupersededFirst: false, tab =>
        {
            Assert.False(tab.IsLoading);
            Assert.Equal(2, tab.TotalLines);
            Assert.Equal(new[] { "build 2, line 1", "build 2, line 2" }, tab.VisibleLines.Select(line => line.Text));
        });

    private Task RunOverlappingLoadsAsync(bool completeSupersededFirst, Action<LogTabViewModel> verify)
        => WpfTestHost.RunAsync(async () =>
        {
            var stub = new GatedBuildStub();
            var tab = CreateTab(stub);
            var session = tab.ActiveSession;
            Task first = Task.CompletedTask, second = Task.CompletedTask;
            try
            {
                first = tab.LoadAsync();
                await stub.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                second = tab.LoadAsync();
                await stub.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await stub.FirstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(first.IsCompleted);
                if (completeSupersededFirst)
                {
                    stub.ReleaseFirst.TrySetResult();
                    await first.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(tab.IsLoading);
                }

                stub.ReleaseSecond.TrySetResult();
                await second.WaitAsync(TimeSpan.FromSeconds(5));
                stub.ReleaseFirst.TrySetResult();
                await first.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(2, stub.CallCount);
                verify(tab);
            }
            finally
            {
                stub.ReleaseFirst.TrySetResult();
                stub.ReleaseSecond.TrySetResult();
                tab.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(first, second, session.ShutdownTask));
            }
        });

    // ─── #2 Encoding change during initial load ───────────────────────────────

    [Fact]
    public Task OnEncodingChanged_WhileLoading_RestartsWithNewEncoding()
        => WpfTestHost.RunAsync(async () =>
        {
            var stub = new GatedBuildStub();
            var tab = CreateTab(stub);
            var initialSession = tab.ActiveSession;
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnViewportChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
            {
                if (tab.VisibleLines.Count == 2)
                    published.TrySetResult();
            }

            tab.VisibleLines.CollectionChanged += OnViewportChanged;
            Task initial = Task.CompletedTask;
            try
            {
                initial = tab.LoadAsync();
                await stub.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                tab.Encoding = FileEncoding.Utf16;
                await stub.SecondStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await stub.FirstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stub.ReleaseSecond.TrySetResult();
                await published.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stub.ReleaseFirst.TrySetResult();
                await initial.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.DoesNotContain("Error", tab.StatusText);
                Assert.Equal(2, stub.CallCount);
                Assert.Equal(FileEncoding.Utf16, stub.LastEncoding);
                Assert.Equal(2, tab.TotalLines);
            }
            finally
            {
                tab.VisibleLines.CollectionChanged -= OnViewportChanged;
                stub.ReleaseFirst.TrySetResult();
                stub.ReleaseSecond.TrySetResult();
                var activeSession = tab.ActiveSession;
                tab.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(initial, initialSession.ShutdownTask, activeSession.ShutdownTask));
            }
        });

    [Fact]
    public Task OnEncodingChanged_BeforeAnyLoad_IsIgnored()
        => WpfTestHost.RunAsync(async () =>
        {
            var stub = new StubLogReaderService();
            using var tab = CreateTab(stub);

            tab.Encoding = FileEncoding.Utf16;
            await WpfTestHost.FlushAsync();

            Assert.Equal(0, stub.BuildIndexCallCount);
            Assert.False(tab.IsLoading);
        });

    [Fact]
    public async Task EncodingDisplayLabel_AutoMode_ShowsResolvedUtf8BeforeAndAfterLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"logreader-display-utf8-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "line 1\nline 2\n", new UTF8Encoding(false));

        try
        {
            var tab = new LogTabViewModel("test-id", path, new StubLogReaderService(), new StubFileTailService(), new FileEncodingDetectionService(), new AppSettings());

            Assert.Equal("Auto (UTF-8)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);

            await tab.LoadAsync();

            Assert.Equal("Auto (UTF-8)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task EncodingDisplayLabel_SwitchingBetweenAutoAndManual_UpdatesText()
    {
        var path = Path.Combine(Path.GetTempPath(), $"logreader-display-switch-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "line 1\nline 2\n", new UTF8Encoding(false));

        try
        {
            var tab = new LogTabViewModel("test-id", path, new StubLogReaderService(), new StubFileTailService(), new FileEncodingDetectionService(), new AppSettings());

            tab.Encoding = FileEncoding.Utf16;
            Assert.Equal("UTF-16", tab.SelectedEncodingDisplayLabel);

            tab.Encoding = FileEncoding.Auto;
            Assert.Equal("Auto (UTF-8)", tab.SelectedEncodingDisplayLabel);

            await tab.LoadAsync();

            Assert.Equal("Auto (UTF-8)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task EncodingDisplayLabel_AutoMode_ShowsResolvedUtf16()
    {
        var path = Path.Combine(Path.GetTempPath(), $"logreader-display-utf16-{Guid.NewGuid():N}.log");
        await File.WriteAllBytesAsync(path, Encoding.Unicode.GetBytes("line 1\nline 2\n"));

        try
        {
            var tab = new LogTabViewModel("test-id", path, new StubLogReaderService(), new StubFileTailService(), new FileEncodingDetectionService(), new AppSettings());

            tab.Encoding = FileEncoding.Auto;

            Assert.Equal("Auto (UTF-16)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-16)", tab.EncodingOptions[0].Label);

            await tab.LoadAsync();

            Assert.Equal("Auto (UTF-16)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-16)", tab.EncodingOptions[0].Label);
            Assert.Equal(FileEncoding.Utf16, tab.EffectiveEncoding);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public Task Dispose_DuringInFlightViewportRead_DoesNotBlock() => WpfTestHost.RunAsync(async () =>
    {
        var stub = new BlockingViewportReadStub();
        var tab = CreateTab(stub);
        var session = tab.ActiveSession;
        var loadTask = tab.LoadAsync();
        Task disposeTask = Task.CompletedTask;
        try
        {
            await stub.ReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
            disposeTask = Task.Run(tab.Dispose);
            var completedQuickly = await Task.WhenAny(disposeTask, Task.Delay(500)) == disposeTask;

            Assert.True(completedQuickly, "Dispose blocked while viewport read was in-flight.");
        }
        finally
        {
            stub.ReleaseRead();
            tab.Dispose();
            await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(loadTask, disposeTask, session.ShutdownTask));
        }
    });

    [Fact]
    public async Task Dispose_SchedulesLineIndexCleanup_WhenLockIsTemporarilyHeld()
    {
        var tab = CreateTab(new StubLogReaderService());
        await tab.LoadAsync();

        var session = tab.ActiveSession;
        var lineIndexLock = session.DebugLineIndexLock;
        await lineIndexLock.WaitAsync();

        Task? disposeTask;
        try
        {
            var stopwatch = Stopwatch.StartNew();
            tab.Dispose();
            stopwatch.Stop();

            disposeTask = session.DebugLineIndexDisposeTask;
            Assert.NotNull(disposeTask);
            Assert.False(disposeTask!.IsCompleted);
            Assert.InRange(stopwatch.ElapsedMilliseconds, 0, 500);
        }
        finally
        {
            if (lineIndexLock.CurrentCount == 0)
                lineIndexLock.Release();
        }

        await disposeTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(session.DebugLineIndex);
    }

    [Fact]
    public Task BeginShutdown_CancelsLoad_PreventsTailResume_AndSuppressesTailErrors()
        => WpfTestHost.RunAsync(async () =>
        {
            var stub = new GatedBuildStub();
            var tailService = new StubFileTailService();
            var tab = new LogTabViewModel("test-id", Path.Combine(_testRoot, "file.log"), stub, tailService, new FileEncodingDetectionService(), new AppSettings());
            var session = tab.ActiveSession;
            var load = tab.LoadAsync();
            try
            {
                await stub.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var stopwatch = Stopwatch.StartNew();
                tab.BeginShutdown();
                await stub.FirstCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
                stub.ReleaseFirst.TrySetResult();
                await load.WaitAsync(TimeSpan.FromSeconds(5));
                stopwatch.Stop();

                tab.StatusText = "Closing";
                tab.ApplyVisibleTailingMode(pollingIntervalMs: 250);
                tailService.RaiseTailError(tab.FilePath, "ignored after shutdown");
                await WpfTestHost.FlushAsync();

                Assert.True(tab.IsShuttingDown);
                Assert.False(tab.IsLoading);
                Assert.True(tab.IsSuspended);
                Assert.Equal(0, tailService.StartCallCount);
                Assert.Equal("Closing", tab.StatusText);
                Assert.InRange(stopwatch.ElapsedMilliseconds, 0, 500);
            }
            finally
            {
                stub.ReleaseFirst.TrySetResult();
                tab.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(Task.WhenAll(load, session.ShutdownTask));
            }
        });

    [Fact]
    public async Task TailErrorEvent_SetsSuspendedStatus()
    {
        var tailService = new StubFileTailService();
        var tab = new LogTabViewModel("test-id", @"C:\test\file.log", new StubLogReaderService(), tailService, new FileEncodingDetectionService(), new AppSettings());

        tailService.RaiseTailError(tab.FilePath, "simulated tail failure");
        await WaitForAsync(() => tab.StatusText == "Tailing stopped: simulated tail failure");

        Assert.True(tab.IsSuspended);
        Assert.Equal("Tailing stopped: simulated tail failure", tab.StatusText);
    }

    [Fact]
    public async Task FileAvailability_MissingThenAvailable_PublishesPersistentTabState()
    {
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel(
            "test-id",
            @"C:\test\file.log",
            new StubLogReaderService(),
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: false, sequence: 1);
        await WaitForAsync(() => tab.IsFileMissing);

        tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: true, sequence: 2);
        await WaitForAsync(() => !tab.IsFileMissing);
    }

    [Fact]
    public async Task FileAvailability_OlderCallbackCannotOverwriteRecovery()
    {
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel(
            "test-id",
            @"C:\test\file.log",
            new StubLogReaderService(),
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: false, sequence: 10);
        await WaitForAsync(() => tab.IsFileMissing);
        tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: true, sequence: 11);
        tailService.RaiseFileAvailabilityChanged(tab.FilePath, isAvailable: false, sequence: 9);
        await WaitForAsync(() => !tab.IsFileMissing);
        await Task.Delay(50);

        Assert.False(tab.IsFileMissing);
    }

    [Fact]
    public async Task LoadAsync_TimestampMetadataUnavailable_StillOpensReadableFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"weeztail-metadata-load-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "first\nsecond\n");

        try
        {
            var reader = new ChunkedLogReaderService(_ => throw new IOException("Metadata unavailable."));
            using var tab = new LogTabViewModel(
                "test-id",
                path,
                reader,
                new StubFileTailService(),
                new FileEncodingDetectionService(),
                new AppSettings());

            await tab.LoadAsync();

            Assert.False(tab.HasLoadError, tab.StatusText);
            Assert.Equal(2, tab.TotalLines);
            Assert.Equal(new[] { "first", "second" }, tab.VisibleLines.Select(line => line.Text));
            Assert.NotNull(tab.ActiveSession.DebugLineIndex);
            Assert.Equal(default, tab.ActiveSession.DebugLineIndex!.LastWriteTimeUtc);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LinesAppended_FinalTimestampMetadataFailure_PublishesAppendedLine()
    {
        var path = Path.Combine(Path.GetTempPath(), $"weeztail-metadata-tail-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "first\n");

        try
        {
            var stableTimestamp = File.GetLastWriteTimeUtc(path);
            var metadataFailureArmed = 0;
            var metadataCallsAfterArm = 0;
            var reader = new ChunkedLogReaderService(_ =>
            {
                if (Volatile.Read(ref metadataFailureArmed) != 0 &&
                    Interlocked.Increment(ref metadataCallsAfterArm) == 2)
                {
                    throw new IOException("Metadata unavailable.");
                }

                return stableTimestamp;
            });
            var tailService = new StubFileTailService();
            using var tab = new LogTabViewModel(
                "test-id",
                path,
                reader,
                tailService,
                new FileEncodingDetectionService(),
                new AppSettings());
            await tab.LoadAsync();
            Volatile.Write(ref metadataFailureArmed, 1);

            await File.AppendAllTextAsync(path, "second\n");
            tailService.RaiseLinesAppended(path);
            await WaitForAsync(() =>
                tab.TotalLines == 2 &&
                tab.VisibleLines.LastOrDefault()?.Text == "second");

            Assert.Equal(2, metadataCallsAfterArm);
            Assert.False(tab.HasLoadError);
            Assert.DoesNotContain("Tail error", tab.StatusText, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(tab.ActiveSession.DebugLineIndex);
            Assert.Equal(default, tab.ActiveSession.DebugLineIndex!.LastWriteTimeUtc);
            Assert.Equal(0, tab.SearchContentVersion);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LinesAppended_WhenPathWasReplaced_UsesReloadSemantics()
    {
        var path = Path.Combine(Path.GetTempPath(), $"weeztail-replacement-tail-{Guid.NewGuid():N}.log");
        var retiredPath = path + ".old";
        await File.WriteAllTextAsync(path, "old first\nold second\n");

        try
        {
            var tailService = new StubFileTailService();
            using var tab = new LogTabViewModel(
                "test-id",
                path,
                new ChunkedLogReaderService(),
                tailService,
                new FileEncodingDetectionService(),
                new AppSettings());
            await tab.LoadAsync();
            var refreshTokenBeforeReplacement = tab.ViewportRefreshToken;

            File.Move(path, retiredPath);
            await File.WriteAllTextAsync(path, "replacement first\nreplacement second\nreplacement third\n");
            tailService.RaiseLinesAppended(path);

            await WaitForAsync(() =>
                tab.SearchContentVersion == 1 &&
                tab.TotalLines == 3 &&
                tab.ViewportRefreshToken > refreshTokenBeforeReplacement &&
                tab.VisibleLines.LastOrDefault()?.Text == "replacement third");

            Assert.Equal(
                new[] { "replacement first", "replacement second", "replacement third" },
                tab.VisibleLines.Select(line => line.Text).ToArray());
            Assert.False(tab.HasLoadError);
        }
        finally
        {
            File.Delete(path);
            File.Delete(retiredPath);
        }
    }

    [Fact]
    public async Task LinesAppended_WhenViewportRefreshFails_SchedulesRecoveryAndPreservesFailure()
    {
        var reader = new TailAppendFailureStub();
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel("test-id", @"C:\test\file.log", reader, tailService, new FileEncodingDetectionService(), new AppSettings());
        await tab.LoadAsync();
        reader.FailNextTailRead();
        tailService.RaiseLinesAppended(tab.FilePath);
        await WaitForAsync(() => tab.IsAutomaticReloadPaused && tab.AutomaticReloadFailureDetail != null);
        Assert.Contains("tail append read failed", tab.AutomaticReloadFailureDetail, StringComparison.Ordinal);
        Assert.Contains("Retrying automatically", tab.DisplayStatusText, StringComparison.Ordinal);
        Assert.DoesNotContain(tab.FilePath, tailService.ActiveFiles);
    }

    [Fact]
    public async Task FileRotated_WhenIoUpdateFails_SchedulesRecoveryAndPreservesFailure()
    {
        var reader = new RotationReloadFailureStub();
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel("test-id", @"C:\test\file.log", reader, tailService, new FileEncodingDetectionService(), new AppSettings());
        await tab.LoadAsync();

        reader.FailReload();
        tailService.RaiseFileRotated(tab.FilePath);

        await WaitForAsync(() => tab.IsAutomaticReloadPaused && tab.AutomaticReloadFailureDetail != null);
        Assert.False(tab.HasLoadError);
        Assert.True(tab.IsSuspended);
        Assert.DoesNotContain(tab.FilePath, tailService.ActiveFiles);
        Assert.Contains("rotation reload failed", tab.DisplayStatusText, StringComparison.Ordinal);
        Assert.Contains("Retrying automatically", tab.DisplayStatusText, StringComparison.Ordinal);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var timeoutAt = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow >= timeoutAt)
                throw new TimeoutException("Condition was not met within the allotted time.");

            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task EncodingDisplayLabel_ManualSelection_DoesNotOverwriteAutoOptionLabel()
    {
        var path = Path.Combine(Path.GetTempPath(), $"logreader-display-manual-auto-{Guid.NewGuid():N}.log");
        await File.WriteAllTextAsync(path, "line 1\nline 2\n", new UTF8Encoding(false));

        try
        {
            var tab = new LogTabViewModel("test-id", path, new StubLogReaderService(), new StubFileTailService(), new FileEncodingDetectionService(), new AppSettings());
            await tab.LoadAsync();

            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);

            tab.Encoding = FileEncoding.Ansi;

            Assert.Equal("ANSI", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);

            tab.Encoding = FileEncoding.Auto;

            Assert.Equal("Auto (UTF-8)", tab.SelectedEncodingDisplayLabel);
            Assert.Equal("Auto (UTF-8)", tab.EncodingOptions[0].Label);
        }
        finally
        {
            if (File.Exists(path))
                File.Delete(path);
        }
    }
}
