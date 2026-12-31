namespace LogReader.Tests;

using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;

[Collection(nameof(ExclusiveTestCollection))]
public class LogTabViewModelTailViewportTests
{
    private sealed class RecordingAppendableLogReader : ILogReaderService
    {
        private readonly List<string> _lines;
        private readonly object _gate = new();
        private readonly List<(int StartLine, int Count)> _readLinesRequests = new();
        private int _readLineCallCount;

        public RecordingAppendableLogReader(IEnumerable<string> initialLines)
        {
            _lines = initialLines.ToList();
        }

        public IReadOnlyList<(int StartLine, int Count)> ReadLinesRequests
        {
            get { lock (_gate) return _readLinesRequests.ToArray(); }
        }

        public int ReadLineCallCount => Volatile.Read(ref _readLineCallCount);

        public void AppendLine(string line)
        {
            lock (_gate) _lines.Add(line);
        }

        public void ReplaceLines(IEnumerable<string> lines)
        {
            lock (_gate)
            {
                _lines.Clear();
                _lines.AddRange(lines);
            }
        }

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public Task<LineIndex> UpdateIndexAsync(
            string filePath,
            LineIndex existingIndex,
            FileEncoding encoding,
            FileChangeHint changeHint,
            CancellationToken ct = default)
        {
            var index = CreateIndex(filePath);
            index.ReplacesPriorGeneration = changeHint != FileChangeHint.None;
            return Task.FromResult(index);
        }

        public Task<IReadOnlyList<string>> ReadLinesAsync(
            string filePath,
            LineIndex index,
            int startLine,
            int count,
            FileEncoding encoding,
            CancellationToken ct = default)
        {
            lock (_gate)
            {
                _readLinesRequests.Add((startLine, count));
                return Task.FromResult<IReadOnlyList<string>>(_lines.Skip(Math.Max(0, startLine)).Take(count).ToArray());
            }
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
        {
            lock (_gate)
            {
                Interlocked.Increment(ref _readLineCallCount);
                return Task.FromResult(lineNumber >= 0 && lineNumber < _lines.Count ? _lines[lineNumber] : string.Empty);
            }
        }

        private LineIndex CreateIndex(string filePath)
        {
            int lineCount;
            lock (_gate) lineCount = _lines.Count;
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

    private sealed class SequencedViewportReadLogReader : ILogReaderService
    {
        private readonly int _lineCount;
        private readonly TaskCompletionSource<bool> _firstBlockedReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _secondBlockedReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseFirstBlockedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseSecondBlockedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _ignoreCancellationForFirstBlockedRead;
        private readonly bool _blockSecondRead;
        private readonly bool _registerCancellationAfterFirstBlockedRead;
        private int _activeReadLinesCallCount;
        private int _maxConcurrentReadLinesCallCount;
        private int _readLinesCallCount;

        public SequencedViewportReadLogReader(
            int lineCount = 200,
            bool ignoreCancellationForFirstBlockedRead = false,
            bool blockSecondRead = true,
            bool registerCancellationAfterFirstBlockedRead = false)
        {
            _lineCount = lineCount;
            _ignoreCancellationForFirstBlockedRead = ignoreCancellationForFirstBlockedRead;
            _blockSecondRead = blockSecondRead;
            _registerCancellationAfterFirstBlockedRead = registerCancellationAfterFirstBlockedRead;
        }

        public Task FirstBlockedReadStarted => _firstBlockedReadStarted.Task;

        public Task SecondBlockedReadStarted => _secondBlockedReadStarted.Task;

        public int ReadLinesCallCount => Volatile.Read(ref _readLinesCallCount);

        public int MaxConcurrentReadLinesCallCount => Volatile.Read(ref _maxConcurrentReadLinesCallCount);

        public void ReleaseFirstBlockedRead() => _releaseFirstBlockedRead.TrySetResult(true);

        public void ReleaseSecondBlockedRead() => _releaseSecondBlockedRead.TrySetResult(true);

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(existingIndex);

        public async Task<IReadOnlyList<string>> ReadLinesAsync(
            string filePath,
            LineIndex index,
            int startLine,
            int count,
            FileEncoding encoding,
            CancellationToken ct = default)
        {
            var callNumber = Interlocked.Increment(ref _readLinesCallCount);
            var activeCallCount = Interlocked.Increment(ref _activeReadLinesCallCount);
            UpdateMaxConcurrentReadLinesCallCount(activeCallCount);
            try
            {
                if (callNumber == 2)
                {
                    _firstBlockedReadStarted.TrySetResult(true);
                    if (_ignoreCancellationForFirstBlockedRead)
                        await _releaseFirstBlockedRead.Task;
                    else
                        await _releaseFirstBlockedRead.Task.WaitAsync(ct);

                    if (_registerCancellationAfterFirstBlockedRead)
                    {
                        using var registration = ct.Register(static () => { });
                    }
                }
                else if (callNumber == 3 && _blockSecondRead)
                {
                    _secondBlockedReadStarted.TrySetResult(true);
                    await _releaseSecondBlockedRead.Task.WaitAsync(ct);
                }

                var boundedStart = Math.Max(0, startLine);
                var boundedCount = Math.Max(0, Math.Min(count, _lineCount - boundedStart));
                return Enumerable.Range(boundedStart + 1, boundedCount)
                    .Select(lineNumber => $"Line {lineNumber}")
                    .ToList();
            }
            finally
            {
                Interlocked.Decrement(ref _activeReadLinesCallCount);
            }
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult($"Line {lineNumber + 1}");

        private LineIndex CreateIndex(string filePath)
        {
            var index = new LineIndex
            {
                FilePath = filePath,
                FileSize = _lineCount * 100
            };

            for (var i = 0; i < _lineCount; i++)
                index.LineOffsets.Add(i * 100L);

            return index;
        }

        private void UpdateMaxConcurrentReadLinesCallCount(int activeCallCount)
        {
            while (true)
            {
                var currentMaximum = MaxConcurrentReadLinesCallCount;
                if (activeCallCount <= currentMaximum)
                    return;

                if (Interlocked.CompareExchange(
                        ref _maxConcurrentReadLinesCallCount,
                        activeCallCount,
                        currentMaximum) == currentMaximum)
                {
                    return;
                }
            }
        }
    }

    private sealed class RetryableViewportFailureLogReader : ILogReaderService
    {
        private readonly int _lineCount;
        private bool _failNextTopRead;

        public RetryableViewportFailureLogReader(int lineCount = 200)
        {
            _lineCount = lineCount;
        }

        public void FailNextTopRead() => _failNextTopRead = true;

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(existingIndex);

        public Task<IReadOnlyList<string>> ReadLinesAsync(
            string filePath,
            LineIndex index,
            int startLine,
            int count,
            FileEncoding encoding,
            CancellationToken ct = default)
        {
            if (_failNextTopRead && startLine == 0)
            {
                _failNextTopRead = false;
                throw new IOException("simulated top-of-file read failure");
            }

            var boundedStart = Math.Max(0, startLine);
            var boundedCount = Math.Max(0, Math.Min(count, _lineCount - boundedStart));
            return Task.FromResult<IReadOnlyList<string>>(
                Enumerable.Range(boundedStart + 1, boundedCount)
                    .Select(lineNumber => $"Line {lineNumber}")
                    .ToList());
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult($"Line {lineNumber + 1}");

        private LineIndex CreateIndex(string filePath)
        {
            var index = new LineIndex
            {
                FilePath = filePath,
                FileSize = _lineCount * 100
            };

            for (var i = 0; i < _lineCount; i++)
                index.LineOffsets.Add(i * 100L);

            return index;
        }
    }

    private sealed class BlockingRestoreViewportAppendableLogReader : ILogReaderService
    {
        private readonly List<string> _lines;
        private readonly TaskCompletionSource<bool> _blockedRestoreReadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseBlockedRestoreRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _readLinesCallCount;

        public BlockingRestoreViewportAppendableLogReader(IEnumerable<string> initialLines)
        {
            _lines = initialLines.ToList();
        }

        public Task BlockedRestoreReadStarted => _blockedRestoreReadStarted.Task;

        public void ReleaseBlockedRestoreRead() => _releaseBlockedRestoreRead.TrySetResult(true);

        public void AppendLine(string line) => _lines.Add(line);

        public Task<LineIndex> BuildIndexAsync(string filePath, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public Task<LineIndex> UpdateIndexAsync(string filePath, LineIndex existingIndex, FileEncoding encoding, CancellationToken ct = default)
            => Task.FromResult(CreateIndex(filePath));

        public async Task<IReadOnlyList<string>> ReadLinesAsync(
            string filePath,
            LineIndex index,
            int startLine,
            int count,
            FileEncoding encoding,
            CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _readLinesCallCount) == 2)
            {
                _blockedRestoreReadStarted.TrySetResult(true);
                await _releaseBlockedRestoreRead.Task.WaitAsync(ct);
            }

            var boundedStart = Math.Max(0, startLine);
            var boundedCount = Math.Max(0, Math.Min(count, _lines.Count - boundedStart));
            var slice = _lines.Skip(boundedStart).Take(boundedCount).ToList();
            return slice;
        }

        public Task<string> ReadLineAsync(string filePath, LineIndex index, int lineNumber, FileEncoding encoding, CancellationToken ct = default)
        {
            if (lineNumber < 0 || lineNumber >= _lines.Count)
                return Task.FromResult(string.Empty);

            return Task.FromResult(_lines[lineNumber]);
        }

        private LineIndex CreateIndex(string filePath)
        {
            var index = new LineIndex
            {
                FilePath = filePath,
                FileSize = _lines.Count * 100
            };

            for (var i = 0; i < _lines.Count; i++)
                index.LineOffsets.Add(i * 100L);

            return index;
        }
    }

    [Fact]
    public async Task ResumeTailingWithCatchUp_AutoScroll_AppendsViewportInPlace()
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var reader = new RecordingAppendableLogReader(
                Enumerable.Range(1, 60).Select(i => $"Line {i}"));
            var tab = new LogTabViewModel(
                "tab-1",
                @"C:\test\file.log",
                reader,
                new StubFileTailService(),
                new FileEncodingDetectionService(),
                new AppSettings());

            await tab.LoadAsync();
            Assert.Equal(60, tab.TotalLines);
            Assert.Equal(50, tab.VisibleLines.Count);
            Assert.Equal(11, tab.VisibleLines.First().LineNumber);
            Assert.Equal(60, tab.VisibleLines.Last().LineNumber);

            var requestCountAfterLoad = reader.ReadLinesRequests.Count;

            reader.AppendLine("Line 61");
            tab.SuspendTailing();
            await tab.ResumeTailingWithCatchUpAsync(pollingIntervalMs: 250);

            Assert.Equal(61, tab.TotalLines);
            Assert.Equal(50, tab.VisibleLines.Count);
            Assert.Equal(12, tab.VisibleLines.First().LineNumber);
            Assert.Equal(61, tab.VisibleLines.Last().LineNumber);
            Assert.Equal(11, tab.ScrollPosition);
            Assert.Equal(-1, tab.NavigateToLineNumber);

            var resumeRequests = reader.ReadLinesRequests.Skip(requestCountAfterLoad).ToList();
            Assert.Contains(resumeRequests, request => request.StartLine == 60 && request.Count == 1);
            Assert.DoesNotContain(resumeRequests, request => request.StartLine == 11 && request.Count == 50);
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task BackgroundDashboard_ContentChanges_DeferViewportReadsUntilActivation(bool autoScroll, bool rotate)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var reader = new RecordingAppendableLogReader(Enumerable.Range(1, 60).Select(i => $"Line {i}"));
            var tail = new StubFileTailService();
            using var tab = new LogTabViewModel("background-viewport", @"C:\test\file.log", reader, tail,
                new FileEncodingDetectionService(), new AppSettings());
            await tab.LoadAsync();
            tab.AutoScrollEnabled = autoScroll;
            if (!autoScroll)
                await tab.LoadViewportAsync(3, 50);
            var viewportBefore = tab.VisibleLines.ToArray();
            var viewportStartBefore = tab.ViewportStartLine;
            tab.OnBecameHidden(suspendTailing: false);
            tab.SetTailingPolicy(30000, tailWhileHidden: true);
            await tab.ActiveSession.ResumeTailingWithCatchUpAsync(30000);
            var readsBefore = reader.ReadLinesRequests.Count;

            if (rotate)
            {
                reader.ReplaceLines(Enumerable.Range(1, 60).Select(i => $"Replacement {i}"));
                tail.RaiseFileRotated(tab.FilePath);
            }
            else
            {
                reader.AppendLine("Line 61");
                tail.RaiseLinesAppended(tab.FilePath);
            }
            await tab.ActiveSession.ResumeTailingWithCatchUpAsync(30000);

            Assert.Equal(rotate ? 60 : 61, tab.TotalLines);
            Assert.Equal(readsBefore, reader.ReadLinesRequests.Count);
            Assert.Equal(viewportBefore, tab.VisibleLines.ToArray());
            Assert.Equal(viewportStartBefore, tab.ViewportStartLine);

            tab.OnBecameVisible(resumeTailing: false);
            tab.SetTailingPolicy(250, tailWhileHidden: false);
            await tab.ActiveSession.ResumeTailingWithCatchUpAsync(250);
            var expectedStart = autoScroll ? tab.TotalLines - 50 : viewportStartBefore;
            var expectedFirstText = $"{(rotate ? "Replacement" : "Line")} {expectedStart + 1}";
            await WaitForAsync(() => tab.VisibleLines.FirstOrDefault()?.Text == expectedFirstText);
            Assert.Equal(expectedStart, tab.ViewportStartLine);
            Assert.True(reader.ReadLinesRequests.Count > readsBefore);
        });
    }

    [Theory]
    [InlineData(true, 60, false)]
    [InlineData(false, 60, false)]
    [InlineData(false, 55, false)]
    [InlineData(true, 60, true)]
    [InlineData(false, 60, true)]
    public async Task BackgroundDashboard_RotationThenAppend_ActivationReadsOnlyReplacementLines(
        bool autoScroll, int replacementLineCount, bool withForeground)
    {
        await WpfTestHost.RunAsync(async () =>
        {
            var reader = new RecordingAppendableLogReader(Enumerable.Range(1, 60).Select(i => $"Old {i}"));
            var tail = new StubFileTailService();
            var detection = new StubEncodingDetectionService();
            var registry = new FileSessionRegistry(reader, tail, detection);
            try
            {
                using var tab = new LogTabViewModel("background-rotation", @"C:\test\rotation.log", reader, tail,
                    detection, new AppSettings(), false, registry, FileEncoding.Utf8, "background",
                    TestUiDispatcher.Current);
                using var foreground = withForeground
                    ? new LogTabViewModel("foreground-rotation", tab.FilePath, reader, tail,
                        detection, new AppSettings(), false, registry, FileEncoding.Utf8, "foreground",
                        TestUiDispatcher.Current)
                    : null;
                await tab.LoadAsync();
                if (foreground != null)
                {
                    await foreground.LoadAsync();
                    Assert.NotSame(tab.ActiveSession, foreground.ActiveSession);
                }
                tab.AutoScrollEnabled = autoScroll;
                if (!autoScroll)
                    await tab.LoadViewportAsync(10, 50);
                var viewportBefore = tab.VisibleLines.ToArray();
                tab.OnBecameHidden(suspendTailing: false);
                tab.SetTailingPolicy(30000, tailWhileHidden: true);
                await tab.ActiveSession.ResumeTailingWithCatchUpAsync(30000);
                var readsBefore = reader.ReadLinesRequests.Count;

                reader.ReplaceLines(Enumerable.Range(1, replacementLineCount).Select(i => $"Replacement {i}"));
                tail.RaiseFileRotated(tab.FilePath);
                await tab.ActiveSession.ResumeTailingWithCatchUpAsync(30000);
                if (foreground != null)
                    await foreground.ActiveSession.ResumeTailingWithCatchUpAsync(250);
                reader.AppendLine($"Replacement {replacementLineCount + 1}");
                tail.RaiseLinesAppended(tab.FilePath);
                await tab.ActiveSession.ResumeTailingWithCatchUpAsync(30000);

                Assert.Equal(replacementLineCount + 1, tab.TotalLines);
                Assert.Equal(viewportBefore, tab.VisibleLines.ToArray());
                if (foreground == null)
                    Assert.Equal(readsBefore, reader.ReadLinesRequests.Count);
                else
                {
                    await foreground.ActiveSession.ResumeTailingWithCatchUpAsync(250);
                    Assert.Equal(replacementLineCount + 1, foreground.TotalLines);
                    Assert.Equal($"Replacement {replacementLineCount + 1}", foreground.VisibleLines.Last().Text);
                }

                var activated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                tab.VisibleLines.CollectionChanged += (_, _) => activated.TrySetResult();
                var activationReadsBefore = reader.ReadLinesRequests.Count;
                tab.OnBecameVisible(resumeTailing: false);
                await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));

                var expectedStart = Math.Min(10, tab.TotalLines - 50);
                if (autoScroll)
                    expectedStart = tab.TotalLines - 50;
                Assert.Equal(expectedStart, tab.ViewportStartLine);
                Assert.Equal(Enumerable.Range(expectedStart + 1, 50).Select(i => $"Replacement {i}"),
                    tab.VisibleLines.Select(line => line.Text));
                Assert.Contains(reader.ReadLinesRequests.Skip(activationReadsBefore),
                    request => request.StartLine == expectedStart && request.Count == 50);
            }
            finally
            {
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
            }
        });
    }

    [Fact]
    public async Task RestoreFilterSnapshotAsync_WhenTailAppendsDuringInitialFilteredReload_FallsBackToFullReload()
    {
        var reader = new BlockingRestoreViewportAppendableLogReader(new[]
        {
            "INFO startup",
            "ERROR first",
            "INFO heartbeat",
            "ERROR second"
        });
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel(
            "tab-restore",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();

        var restoreTask = tab.RestoreFilterSnapshotAsync(new LogFilterSession.FilterSnapshot
        {
            MatchingLineNumbers = new[] { 2, 4 },
            StatusText = "Filter active: 2 matching lines.",
            FilterRequest = new SearchRequest
            {
                Query = "ERROR",
                FilePaths = new List<string> { tab.FilePath },
                SourceMode = SearchRequestSourceMode.SnapshotAndTail
            },
            HasSeenParseableTimestamp = false
        });

        await reader.BlockedRestoreReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        reader.AppendLine("ERROR third");
        tailService.RaiseLinesAppended(tab.FilePath);
        reader.ReleaseBlockedRestoreRead();

        await restoreTask;

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 5 || tab.FilteredLineCount != 3 || !tab.VisibleLines.Select(line => line.LineNumber).SequenceEqual(new[] { 2, 4, 5 })) &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(5, tab.TotalLines);
        Assert.True(tab.IsFilterActive);
        Assert.Equal(3, tab.FilteredLineCount);
        Assert.Equal(new[] { 2, 4, 5 }, tab.VisibleLines.Select(line => line.LineNumber).ToArray());
        Assert.Equal(new[] { "ERROR first", "ERROR second", "ERROR third" }, tab.VisibleLines.Select(line => line.Text).ToArray());
    }

    [Fact]
    public async Task LinesAppended_AutoScroll_UpdatesViewportWithoutChangingNavigateTarget()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        var tailService = new StubFileTailService();
        var tab = new LogTabViewModel(
            "tab-append",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(-1, tab.NavigateToLineNumber);

        reader.AppendLine("Line 61");
        tailService.RaiseLinesAppended(tab.FilePath);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 61 || tab.ScrollPosition != 11 || tab.VisibleLines.LastOrDefault()?.LineNumber != 61) &&
               DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(61, tab.TotalLines);
        Assert.Equal(12, tab.VisibleLines.First().LineNumber);
        Assert.Equal(61, tab.VisibleLines.Last().LineNumber);
        Assert.Equal(11, tab.ScrollPosition);
        Assert.Equal(-1, tab.NavigateToLineNumber);
    }

    [Fact]
    public async Task LinesAppended_AutoScroll_ReadsOnlyDisplayedTailRangeForLargeAppend()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        var tailService = new StubFileTailService();
        var tab = new LogTabViewModel(
            "tab-large-append",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        var requestCountAfterLoad = reader.ReadLinesRequests.Count;

        for (var i = 61; i <= 260; i++)
            reader.AppendLine($"Line {i}");

        tailService.RaiseLinesAppended(tab.FilePath);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 260 || tab.VisibleLines.FirstOrDefault()?.LineNumber != 211 || tab.VisibleLines.LastOrDefault()?.LineNumber != 260) &&
               DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(260, tab.TotalLines);
        Assert.Equal(211, tab.VisibleLines.First().LineNumber);
        Assert.Equal(260, tab.VisibleLines.Last().LineNumber);
        Assert.Contains((210, 50), reader.ReadLinesRequests.Skip(requestCountAfterLoad));
        Assert.DoesNotContain((60, 200), reader.ReadLinesRequests.Skip(requestCountAfterLoad));
    }

    [Fact]
    public async Task LinesAppended_AutoScroll_DoesNotShrinkStableHorizontalContentWidth()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        var tailService = new StubFileTailService();
        var tab = new LogTabViewModel(
            "tab-horizontal-width",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        tab.GrowHorizontalContentMinWidth(500);

        reader.AppendLine("short");
        tailService.RaiseLinesAppended(tab.FilePath);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 61 || tab.VisibleLines.LastOrDefault()?.LineNumber != 61) &&
               DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(500, tab.HorizontalContentMinWidth);
    }

    [Fact]
    public async Task FileRotated_SelectedTabReload_RaisesViewportRefreshToken()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        var tailService = new StubFileTailService();
        using var tab = new LogTabViewModel(
            "tab-rotated",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        var refreshTokenBeforeRotation = tab.ViewportRefreshToken;

        reader.ReplaceLines(Enumerable.Range(1, 75).Select(i => $"Rotated {i}"));
        tailService.RaiseFileRotated(tab.FilePath);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 75 ||
                tab.ViewportRefreshToken <= refreshTokenBeforeRotation ||
                tab.VisibleLines.LastOrDefault()?.Text != "Rotated 75") &&
               DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(75, tab.TotalLines);
        Assert.True(tab.ViewportRefreshToken > refreshTokenBeforeRotation);
        Assert.NotEmpty(tab.VisibleLines);
        Assert.Equal(50, tab.VisibleLines.Count);
        Assert.Equal("Rotated 26", tab.VisibleLines.First().Text);
        Assert.Equal("Rotated 75", tab.VisibleLines.Last().Text);
    }

    [Fact]
    public async Task ScrollBarProperties_WhenAutoScrollEnabled_StayPinnedWhileTrueViewportMoves()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 60).Select(i => $"Line {i}"));
        var tailService = new StubFileTailService();
        var tab = new LogTabViewModel(
            "tab-scrollbar",
            @"C:\test\file.log",
            reader,
            tailService,
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();

        Assert.True(tab.AutoScrollEnabled);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(tab.ViewportLineCount, tab.ScrollBarViewportSize);

        reader.AppendLine("Line 61");
        tailService.RaiseLinesAppended(tab.FilePath);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while ((tab.TotalLines != 61 || tab.ScrollPosition != 11 || tab.VisibleLines.LastOrDefault()?.LineNumber != 61) &&
               DateTime.UtcNow < deadline)
            await Task.Delay(25);

        Assert.Equal(11, tab.ScrollPosition);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(tab.ViewportLineCount, tab.ScrollBarViewportSize);

        tab.AutoScrollEnabled = false;

        Assert.Equal(tab.ScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(tab.ViewportLineCount, tab.ScrollBarViewportSize);
    }

    [Fact]
    public async Task AutoScrollEnabled_ThumbWaitsForBottomViewportToBeApplied()
    {
        var reader = new SequencedViewportReadLogReader();
        using var tab = new LogTabViewModel(
            "tab-scrollbar-pending-bottom",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new StubEncodingDetectionService(),
            new AppSettings());
        await tab.LoadAsync();
        tab.AutoScrollEnabled = false;
        reader.ReleaseFirstBlockedRead();
        await tab.JumpToTopCommand.ExecuteAsync(null);

        tab.AutoScrollEnabled = true;
        var bottomTask = tab.MoveViewportToBottomAsync();
        await reader.SecondBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Equal(1, tab.VisibleLines.First().LineNumber);
            Assert.Equal(0, tab.ScrollBarValue);
        }
        finally
        {
            reader.ReleaseSecondBlockedRead();
            await bottomTask.WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
    }

    [Fact]
    public void ScrollBarProperties_WhenAutoScrollModeChanges_PublishOnlyValue()
    {
        var tab = new LogTabViewModel(
            "tab-scrollbar-notifications",
            @"C:\test\file.log",
            new StubLogReaderService(),
            new StubFileTailService(),
            new StubEncodingDetectionService(),
            new AppSettings())
        {
            AutoScrollEnabled = false
        };
        var changedProperties = new List<string?>();
        tab.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        tab.AutoScrollEnabled = true;

        Assert.Equal(
            [nameof(LogTabViewModel.ScrollBarValue)],
            changedProperties.Where(propertyName => propertyName?.StartsWith("ScrollBar", StringComparison.Ordinal) == true));
    }

    [Fact]
    public async Task UpdateViewportLineCount_AutoScrollEnabled_GrowingViewportKeepsBottomPinned()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-resize-grow",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();

        tab.UpdateViewportLineCount(80);

        await WaitForAsync(() =>
            tab.ViewportLineCount == 80 &&
            tab.ScrollPosition == 120 &&
            tab.VisibleLines.FirstOrDefault()?.LineNumber == 121 &&
            tab.VisibleLines.LastOrDefault()?.LineNumber == 200);

        Assert.True(tab.AutoScrollEnabled);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(tab.ViewportLineCount, tab.ScrollBarViewportSize);
    }

    [Fact]
    public async Task UpdateViewportLineCount_AutoScrollEnabled_ShrinkingViewportKeepsBottomPinned()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-resize-shrink",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();

        tab.UpdateViewportLineCount(30);

        await WaitForAsync(() =>
            tab.ViewportLineCount == 30 &&
            tab.ScrollPosition == 170 &&
            tab.VisibleLines.FirstOrDefault()?.LineNumber == 171 &&
            tab.VisibleLines.LastOrDefault()?.LineNumber == 200);

        Assert.True(tab.AutoScrollEnabled);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(tab.ViewportLineCount, tab.ScrollBarViewportSize);
    }

    [Fact]
    public async Task UpdateViewportLineCount_AutoScrollEnabled_FilteredViewportKeepsLastMatchPinned()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-resize-filter",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        await tab.ApplyFilterAsync(
            matchingLineNumbers: Enumerable.Range(101, 80).ToArray(),
            statusText: "Filter active: 80 matching lines.");

        tab.UpdateViewportLineCount(60);

        await WaitForAsync(() =>
            tab.ViewportLineCount == 60 &&
            tab.ScrollPosition == 20 &&
            tab.VisibleLines.FirstOrDefault()?.LineNumber == 121 &&
            tab.VisibleLines.LastOrDefault()?.LineNumber == 180);

        Assert.True(tab.AutoScrollEnabled);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollPosition);
    }

    [Fact]
    public async Task UpdateViewportLineCount_AutoScrollDisabled_PreservesCurrentViewportStart()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-resize-manual",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        tab.AutoScrollEnabled = false;
        await tab.LoadViewportAsync(40, tab.ViewportLineCount);

        tab.UpdateViewportLineCount(80);

        await WaitForAsync(() =>
            tab.ViewportLineCount == 80 &&
            tab.ScrollPosition == 40 &&
            tab.VisibleLines.FirstOrDefault()?.LineNumber == 41 &&
            tab.VisibleLines.LastOrDefault()?.LineNumber == 120);

        Assert.False(tab.AutoScrollEnabled);
        Assert.Equal(40, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
        Assert.Equal(80, tab.ScrollBarViewportSize);
    }

    [Fact]
    public async Task LoadViewportAsync_WhenOlderRequestFinishesLast_KeepsNewerViewport()
    {
        var reader = new SequencedViewportReadLogReader();
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);

        var olderViewportTask = tab.LoadViewportAsync(0, 50);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var newerViewportTask = tab.LoadViewportAsync(100, 50);
        await reader.SecondBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        reader.ReleaseSecondBlockedRead();
        var newerApplied = await newerViewportTask;

        reader.ReleaseFirstBlockedRead();
        var olderApplied = await olderViewportTask;

        Assert.True(newerApplied);
        Assert.False(olderApplied);
        Assert.Equal(101, tab.VisibleLines.First().LineNumber);
        Assert.Equal(150, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task LoadViewportAsync_CanceledReadIgnoresCancellation_DoesNotApplyStaleViewport()
    {
        var reader = new SequencedViewportReadLogReader(ignoreCancellationForFirstBlockedRead: true);
        var tab = new LogTabViewModel(
            "tab-canceled-read",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);

        using var cts = new CancellationTokenSource();
        var staleViewportTask = tab.LoadViewportAsync(0, 50, cts.Token);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        cts.Cancel();
        reader.ReleaseFirstBlockedRead();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => staleViewportTask);
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task ApplyFilterAsync_SamePositionNavigationDuringRead_DoesNotDiscardFilteredViewport()
    {
        var reader = new SequencedViewportReadLogReader(lineCount: 50);
        var tab = new LogTabViewModel(
            "tab-filter-same-position",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(1, tab.VisibleLines.First().LineNumber);
        Assert.Equal(50, tab.VisibleLines.Last().LineNumber);

        var matchingLineNumbers = Enumerable.Range(2, 19).ToArray();
        var applyFilterTask = tab.ApplyFilterAsync(
            matchingLineNumbers,
            "Filter active: 19 matching lines.");
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(await tab.MoveViewportToBottomAsync());
        reader.ReleaseFirstBlockedRead();
        await applyFilterTask;

        Assert.True(tab.IsFilterActive);
        Assert.Equal(matchingLineNumbers, tab.VisibleLines.Select(line => line.LineNumber).ToArray());
    }

    [Fact]
    public async Task ScrollPosition_RapidManualChanges_CancelsStaleViewportAndAppliesLatest()
    {
        var reader = new SequencedViewportReadLogReader();
        var tab = new LogTabViewModel(
            "tab-rapid-scroll",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);

        tab.AutoScrollEnabled = false;
        var firstDrainTask = tab.RequestScrollTo(0);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var latestDrainTask = tab.RequestScrollTo(100);
        Assert.Same(firstDrainTask, latestDrainTask);
        await reader.SecondBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        reader.ReleaseSecondBlockedRead();
        await latestDrainTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(100, tab.ScrollPosition);
        Assert.Equal(101, tab.VisibleLines.First().LineNumber);
        Assert.Equal(150, tab.VisibleLines.Last().LineNumber);
        Assert.Equal(-1, tab.NavigateToLineNumber);
    }

    [Fact]
    public async Task ScrollRequest_ToCommittedPosition_CancelsOlderInFlightRead()
    {
        var reader = new SequencedViewportReadLogReader(ignoreCancellationForFirstBlockedRead: true);
        var tab = new LogTabViewModel(
            "tab-return-to-current",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(150, tab.ScrollPosition);

        tab.AutoScrollEnabled = false;
        var firstDrainTask = tab.RequestScrollTo(0);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var latestDrainTask = tab.RequestScrollTo(150);
        Assert.Same(firstDrainTask, latestDrainTask);
        reader.ReleaseFirstBlockedRead();
        await latestDrainTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(150, tab.ScrollPosition);
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task ScrollRequest_InFlightManualRead_DoesNotOverrideEnabledAutoScroll()
    {
        var reader = new SequencedViewportReadLogReader(ignoreCancellationForFirstBlockedRead: true);
        var tab = new LogTabViewModel(
            "tab-auto-scroll-race",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());
        await tab.LoadAsync();

        tab.AutoScrollEnabled = false;
        var drainTask = tab.RequestScrollTo(25);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        tab.AutoScrollEnabled = true;
        Assert.Equal(tab.ViewportStartLine, tab.ScrollBarValue);
        await tab.MoveViewportToBottomAsync();
        reader.ReleaseFirstBlockedRead();
        await drainTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(tab.MaxScrollPosition, tab.ScrollPosition);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarValue);
        Assert.Equal(tab.MaxScrollPosition, tab.ScrollBarMaximum);
    }

    [Fact]
    public async Task ScrollRequest_BurstCoalescesToLatestPositionWithoutOverlappingReads()
    {
        var reader = new SequencedViewportReadLogReader(
            ignoreCancellationForFirstBlockedRead: true,
            registerCancellationAfterFirstBlockedRead: true);
        var tab = new LogTabViewModel(
            "tab-scroll-burst",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        tab.AutoScrollEnabled = false;

        var drainTask = tab.RequestScrollTo(0);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));

        foreach (var startLine in new[] { 20, 40, 60, 80, 100 })
            Assert.Same(drainTask, tab.RequestScrollTo(startLine));

        Assert.Equal(2, reader.ReadLinesCallCount);
        Assert.Equal(1, reader.MaxConcurrentReadLinesCallCount);

        reader.ReleaseFirstBlockedRead();
        await reader.SecondBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, reader.ReadLinesCallCount);
        Assert.Equal(1, reader.MaxConcurrentReadLinesCallCount);

        reader.ReleaseSecondBlockedRead();
        await drainTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, reader.ReadLinesCallCount);
        Assert.Equal(1, reader.MaxConcurrentReadLinesCallCount);
        Assert.Equal(100, tab.ScrollPosition);
        Assert.Equal(101, tab.VisibleLines.First().LineNumber);
        Assert.Equal(150, tab.VisibleLines.Last().LineNumber);
        Assert.False(tab.StatusText.StartsWith("Read error:", StringComparison.Ordinal), tab.StatusText);
    }

    [Fact]
    public async Task DirectNavigation_ClearsQueuedManualScrollBeforeItCanOverride()
    {
        var reader = new SequencedViewportReadLogReader(
            ignoreCancellationForFirstBlockedRead: true,
            blockSecondRead: false);
        var tab = new LogTabViewModel(
            "tab-direct-navigation-wins",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        tab.AutoScrollEnabled = false;

        var drainTask = tab.RequestScrollTo(0);
        await reader.FirstBlockedReadStarted.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(drainTask, tab.RequestScrollTo(100));

        Assert.True(await tab.MoveViewportToBottomAsync());
        reader.ReleaseFirstBlockedRead();
        await drainTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, reader.ReadLinesCallCount);
        Assert.Equal(150, tab.ScrollPosition);
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task LoadViewportAsync_SmallForwardScroll_ReusesViewportAndReadsOnlyDelta()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        await tab.LoadViewportAsync(120, 50);
        var requestCountAfterBaseline = reader.ReadLinesRequests.Count;

        var applied = await tab.LoadViewportAsync(123, 50);

        Assert.True(applied);
        var scrollRequests = reader.ReadLinesRequests.Skip(requestCountAfterBaseline).ToList();
        Assert.Single(scrollRequests);
        Assert.Equal((170, 3), scrollRequests[0]);
        Assert.Equal(124, tab.VisibleLines.First().LineNumber);
        Assert.Equal(173, tab.VisibleLines.Last().LineNumber);
        Assert.Equal("Line 124", tab.VisibleLines.First().Text);
        Assert.Equal("Line 173", tab.VisibleLines.Last().Text);
    }

    [Fact]
    public async Task LoadViewportAsync_SmallBackwardScroll_ReusesViewportAndReadsOnlyDelta()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        await tab.LoadViewportAsync(120, 50);
        var requestCountAfterBaseline = reader.ReadLinesRequests.Count;

        var applied = await tab.LoadViewportAsync(117, 50);

        Assert.True(applied);
        var scrollRequests = reader.ReadLinesRequests.Skip(requestCountAfterBaseline).ToList();
        Assert.Single(scrollRequests);
        Assert.Equal((117, 3), scrollRequests[0]);
        Assert.Equal(118, tab.VisibleLines.First().LineNumber);
        Assert.Equal(167, tab.VisibleLines.Last().LineNumber);
        Assert.Equal("Line 118", tab.VisibleLines.First().Text);
        Assert.Equal("Line 167", tab.VisibleLines.Last().Text);
    }

    [Fact]
    public async Task LoadViewportAsync_FilteredSmallForwardScroll_ReusesViewportAndReadsOnlyDelta()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        await tab.ApplyFilterAsync(
            matchingLineNumbers: Enumerable.Range(101, 80).ToArray(),
            statusText: "Filter active: 80 matching lines.");
        await tab.LoadViewportAsync(20, 50);
        var requestCountAfterBaseline = reader.ReadLinesRequests.Count;

        var applied = await tab.LoadViewportAsync(23, 50);

        Assert.True(applied);
        var scrollRequests = reader.ReadLinesRequests.Skip(requestCountAfterBaseline).ToList();
        Assert.Single(scrollRequests);
        Assert.Equal((170, 3), scrollRequests[0]);
        Assert.Equal(124, tab.VisibleLines.First().LineNumber);
        Assert.Equal(173, tab.VisibleLines.Last().LineNumber);
        Assert.Equal("Line 124", tab.VisibleLines.First().Text);
        Assert.Equal("Line 173", tab.VisibleLines.Last().Text);
    }

    [Fact]
    public async Task LoadViewportAsync_FilteredSmallBackwardScroll_ReusesViewportAndReadsOnlyDelta()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 200).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        await tab.ApplyFilterAsync(
            matchingLineNumbers: Enumerable.Range(101, 80).ToArray(),
            statusText: "Filter active: 80 matching lines.");
        await tab.LoadViewportAsync(20, 50);
        var requestCountAfterBaseline = reader.ReadLinesRequests.Count;

        var applied = await tab.LoadViewportAsync(17, 50);

        Assert.True(applied);
        var scrollRequests = reader.ReadLinesRequests.Skip(requestCountAfterBaseline).ToList();
        Assert.Single(scrollRequests);
        Assert.Equal((117, 3), scrollRequests[0]);
        Assert.Equal(118, tab.VisibleLines.First().LineNumber);
        Assert.Equal(167, tab.VisibleLines.Last().LineNumber);
        Assert.Equal("Line 118", tab.VisibleLines.First().Text);
        Assert.Equal("Line 167", tab.VisibleLines.Last().Text);
    }

    [Fact]
    public async Task JumpToTop_AfterFailedViewportAttempt_CanRetrySameRange()
    {
        var reader = new RetryableViewportFailureLogReader();
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);

        reader.FailNextTopRead();
        await tab.JumpToTopCommand.ExecuteAsync(null);

        Assert.Contains("Read error:", tab.StatusText, StringComparison.Ordinal);
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);

        await tab.JumpToTopCommand.ExecuteAsync(null);

        Assert.Equal(1, tab.VisibleLines.First().LineNumber);
        Assert.Equal(50, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task ApplyFilterAsync_BatchesFilteredViewportReadsIntoContiguousRanges()
    {
        var reader = new RecordingAppendableLogReader(
            Enumerable.Range(1, 20).Select(i => $"Line {i}"));
        var tab = new LogTabViewModel(
            "tab-1",
            @"C:\test\file.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings());

        await tab.LoadAsync();
        var requestCountAfterLoad = reader.ReadLinesRequests.Count;

        await tab.ApplyFilterAsync(
            matchingLineNumbers: new[] { 2, 3, 4, 10, 11, 20 },
            statusText: "Filter active: 6 matching lines.");

        var filterRequests = reader.ReadLinesRequests.Skip(requestCountAfterLoad).ToList();
        Assert.Equal(0, reader.ReadLineCallCount);
        Assert.Equal(3, filterRequests.Count);
        Assert.Equal((1, 3), filterRequests[0]);
        Assert.Equal((9, 2), filterRequests[1]);
        Assert.Equal((19, 1), filterRequests[2]);
        Assert.Equal(new[] { 2, 3, 4, 10, 11, 20 }, tab.VisibleLines.Select(line => line.LineNumber).ToArray());
    }

    [Fact]
    public void LogViewportCapacity_RejectsInvalidCountsAndNotifiesRealChanges()
    {
        var capacity = new LogViewportCapacity();
        var changeCount = 0;
        capacity.Changed += (_, _) => changeCount++;

        Assert.Equal(50, capacity.LineCount);
        Assert.False(capacity.UpdateLineCount(0));
        Assert.False(capacity.UpdateLineCount(50));
        Assert.True(capacity.UpdateLineCount(80));
        Assert.Equal(80, capacity.LineCount);
        Assert.Equal(1, changeCount);
    }

    [Fact]
    public async Task SharedViewportCapacity_ChangesAllTabMetricsWithoutReloadingInactiveTab()
    {
        var capacity = new LogViewportCapacity();
        var firstReader = CreateRecordingReader();
        var secondReader = CreateRecordingReader();
        var firstTab = CreateTab("shared-capacity-first", firstReader, capacity);
        var secondTab = CreateTab("shared-capacity-second", secondReader, capacity);

        await firstTab.LoadAsync();
        await secondTab.LoadAsync();
        var secondTabRequestCount = secondReader.ReadLinesRequests.Count;

        firstTab.UpdateViewportLineCount(80);

        Assert.Equal(80, firstTab.ViewportLineCount);
        Assert.Equal(80, secondTab.ViewportLineCount);
        Assert.Equal(50, secondTab.VisibleLines.Count);
        Assert.Equal(secondTabRequestCount, secondReader.ReadLinesRequests.Count);
        await WaitForAsync(() => firstTab.VisibleLines.Count == 80);
    }

    [Fact]
    public async Task SynchronizeViewportCapacityAsync_GrowingViewportReloadsInactiveTabOnActivation()
    {
        var capacity = new LogViewportCapacity();
        var tab = CreateTab("shared-capacity-grow", CreateRecordingReader(), capacity);
        await tab.LoadAsync();
        capacity.UpdateLineCount(80);

        var applied = await tab.SynchronizeViewportCapacityAsync();

        Assert.True(applied);
        Assert.Equal(80, tab.VisibleLines.Count);
        Assert.Equal(121, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task HiddenViewportCapacityChange_DefersReadsUntilActivation()
    {
        var capacity = new LogViewportCapacity();
        var reader = CreateRecordingReader();
        using var tab = CreateTab("hidden-capacity", reader, capacity);
        await tab.LoadAsync();
        tab.OnBecameHidden();
        var readsBefore = reader.ReadLinesRequests.Count;
        capacity.UpdateLineCount(80);

        Assert.False(await tab.SynchronizeViewportCapacityAsync());
        Assert.Equal(readsBefore, reader.ReadLinesRequests.Count);
        Assert.Equal(50, tab.VisibleLines.Count);

        tab.OnBecameVisible();
        await WaitForAsync(() => tab.VisibleLines.Count == 80);
        Assert.Equal(121, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
    }

    [Fact]
    public async Task SynchronizeViewportCapacityAsync_ShrinkingAutoScrollViewportTrimsBeforeReload()
    {
        var capacity = new LogViewportCapacity();
        var tab = CreateTab("shared-capacity-shrink", CreateRecordingReader(), capacity);
        await tab.LoadAsync();
        capacity.UpdateLineCount(30);

        var synchronization = tab.SynchronizeViewportCapacityAsync();

        Assert.Equal(30, tab.VisibleLines.Count);
        Assert.Equal(171, tab.VisibleLines.First().LineNumber);
        Assert.Equal(200, tab.VisibleLines.Last().LineNumber);
        Assert.Equal(170, tab.ScrollPosition);
        Assert.True(await synchronization);
    }

    [Fact]
    public async Task SynchronizeViewportCapacityAsync_ShrinkingManualViewportPreservesStartAndTrimsEnd()
    {
        var capacity = new LogViewportCapacity();
        var tab = CreateTab("shared-capacity-manual", CreateRecordingReader(), capacity);
        await tab.LoadAsync();
        tab.AutoScrollEnabled = false;
        await tab.LoadViewportAsync(40, tab.ViewportLineCount);
        capacity.UpdateLineCount(30);

        var synchronization = tab.SynchronizeViewportCapacityAsync();

        Assert.Equal(30, tab.VisibleLines.Count);
        Assert.Equal(41, tab.VisibleLines.First().LineNumber);
        Assert.Equal(70, tab.VisibleLines.Last().LineNumber);
        Assert.Equal(40, tab.ScrollPosition);
        Assert.True(await synchronization);
    }

    [Fact]
    public async Task SynchronizeViewportCapacityAsync_ShrinkingFilteredViewportKeepsLastMatchPinned()
    {
        var capacity = new LogViewportCapacity();
        var tab = CreateTab("shared-capacity-filtered", CreateRecordingReader(), capacity);
        await tab.LoadAsync();
        await tab.ApplyFilterAsync(
            matchingLineNumbers: Enumerable.Range(101, 80).ToArray(),
            statusText: "Filter active: 80 matching lines.");
        capacity.UpdateLineCount(30);

        var synchronization = tab.SynchronizeViewportCapacityAsync();

        Assert.Equal(30, tab.VisibleLines.Count);
        Assert.Equal(151, tab.VisibleLines.First().LineNumber);
        Assert.Equal(180, tab.VisibleLines.Last().LineNumber);
        Assert.Equal(50, tab.ScrollPosition);
        Assert.True(await synchronization);
    }

    private static RecordingAppendableLogReader CreateRecordingReader()
        => new(Enumerable.Range(1, 200).Select(i => $"Line {i}"));

    private static LogTabViewModel CreateTab(
        string id,
        RecordingAppendableLogReader reader,
        LogViewportCapacity capacity)
    {
        return new LogTabViewModel(
            id,
            $@"C:\test\{id}.log",
            reader,
            new StubFileTailService(),
            new FileEncodingDetectionService(),
            new AppSettings(),
            skipInitialEncodingResolution: false,
            sessionRegistry: null,
            initialEncoding: FileEncoding.Auto,
            scopeDashboardId: null,
            uiDispatcher: TestUiDispatcher.Current,
            viewportCapacity: capacity);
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

}
