namespace LogReader.Tests;

using System.ComponentModel;
using System.Collections.Concurrent;
using System.IO;
using LogReader.App.Services;
using LogReader.App.ViewModels;
using LogReader.Core.Interfaces;
using LogReader.Core.Models;
using LogReader.Infrastructure.Services;
using LogReader.Testing;

[Collection(nameof(ExclusiveTestCollection))]
public sealed class ByteTailTests
{
    [Fact]
    public Task OpeningShowsTheCapturedSnapshotDuringRegistrationAndCatchesGrowthWithoutAnEvent()
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-tail-registration-");
            var path = Path.Combine(directory.FullName, "fixture.log");
            var registrationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseRegistration = new ManualResetEventSlim();
            using var tail = new RegistrationTailService(path, "-continued\nnew", () =>
            {
                registrationStarted.TrySetResult();
                releaseRegistration.Wait(ct);
            });
            var reader = new StubLogReaderService();
            var detector = new FileEncodingDetectionService();
            var registry = new FileSessionRegistry(reader, tail, detector, useByteNavigation: true);
            try
            {
                await File.WriteAllTextAsync(path, "first\r\npartial", ct);
                using var tab = OpenTab(path, reader, tail, detector, registry);
                var opening = tab.LoadAsync();
                try
                {
                    await registrationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    await WaitForStateAsync(tab, () => tab.ShowViewportContent, ct);
                    Assert.False(opening.IsCompleted);
                    Assert.Equal(new[] { "first", "partial" }, tab.VisibleLines.Select(row => row.Text));
                }
                finally
                {
                    releaseRegistration.Set();
                    await WpfTestHost.DrainOwnedWorkAsync(opening);
                }
                Assert.Equal((long)"first\r\npartial".Length, tail.BaselineSize);
                Assert.Equal(new[] { "first", "partial-continued", "new" }, tab.VisibleLines.Select(row => row.Text));
                Assert.Equal(0, reader.BuildIndexCallCount);
            }
            finally
            {
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    [Fact]
    public Task RealPollingFollowsPartialWritesPreservesAManualAnchorAndResetsOnReplacement()
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-tail-poll-");
            var path = Path.Combine(directory.FullName, "fixture.log");
            using var diagnostics = new BaselineIoDiagnostics([path]);
            using var tail = new FileTailService();
            var reader = new StubLogReaderService();
            var detector = new FileEncodingDetectionService();
            var registry = new FileSessionRegistry(reader, tail, detector, useByteNavigation: true);
            try
            {
                var history = string.Concat(Enumerable.Repeat("historical log row\r\n", 4000));
                await File.WriteAllTextAsync(path, history + "part ", ct);
                await AppendAsync(path, new byte[] { 0xE2 }, ct);
                using var tab = OpenTab(path, reader, tail, detector, registry);
                await tab.LoadAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("part ", tab.VisibleLines[^1].Text);

                diagnostics.TakeInterval("open", 0);
                await diagnostics.WaitForEventsAsync("tailPollProbe", path, 3, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var idle = diagnostics.TakeInterval("idle", 0);
                Assert.Empty(idle.Reads);

                await AppendAsync(path, new byte[] { 0x82, 0xAC, (byte)'\r' }, ct);
                await WaitForStateAsync(tab, () => tab.VisibleLines.LastOrDefault()?.Text == "part €", ct);
                await AppendAsync(path, "\nnext"u8.ToArray(), ct);
                await WaitForStateAsync(tab, () => tab.VisibleLines.LastOrDefault()?.Text == "next", ct);
                Assert.Single(tab.VisibleLines, row => row.Text == "part €");
                Assert.DoesNotContain(tab.VisibleLines, row => row.Text.Length == 0);

                tab.AutoScrollEnabled = false;
                await tab.RequestScrollTo(0).WaitAsync(TimeSpan.FromSeconds(5), ct);
                var first = tab.VisibleLines[0];
                Assert.True(tab.SelectByteRow(first, extend: false, toggle: false));
                var expectedLength = tab.FileSizeBytes + "-last".Length;
                var hidden = false;
                tab.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(tab.IsViewportVisible) && !tab.IsViewportVisible)
                        hidden = true;
                };
                diagnostics.TakeInterval("manual", 0);
                await AppendAsync(path, "-last"u8.ToArray(), ct);
                await WaitForStateAsync(tab, () => tab.FileSizeBytes == expectedLength && tab.HasCopyableSelection, ct);
                Assert.Same(first, tab.VisibleLines[0]);
                Assert.False(hidden);
                var manual = diagnostics.TakeInterval("manual append", 0);
                Assert.DoesNotContain(manual.Reads, read => read.Operation == "bytePayload");

                tab.SuspendTailing();
                await AppendAsync(path, "\r\nwhile suspended"u8.ToArray(), ct);
                tab.AutoScrollEnabled = true;
                await tab.ActiveSession.ResumeTailingWithCatchUpAsync(250).WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal("while suspended", tab.VisibleLines[^1].Text);

                var generation = tab.CurrentGenerationToken;
                File.Move(path, Path.Combine(directory.FullName, "rolled.log"));
                await File.WriteAllTextAsync(path, history + history + "replacement", ct);
                await WaitForStateAsync(tab, () => tab.VisibleLines.LastOrDefault()?.Text == "replacement", ct);
                Assert.NotEqual(generation, tab.CurrentGenerationToken);
                Assert.False(tab.HasCopyableSelection);
                Assert.Equal(0, reader.BuildIndexCallCount);
            }
            finally
            {
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ReaderBehindMonitor_RecoversQuietFileWithoutAnotherWrite(bool sharedMonitor)
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-tail-lag-");
            var path = Path.Combine(directory.FullName, "fixture.log");
            var observedLength = 10L;
            using var tail = new FileTailService(_ => new(true, Volatile.Read(ref observedLength), null));
            var reader = new StubLogReaderService();
            var detector = new FileEncodingDetectionService();
            var registry = new FileSessionRegistry(reader, tail, detector, useByteNavigation: true);
            try
            {
                await File.WriteAllTextAsync(path, "first\npart", ct);
                using var tab = OpenTab(path, reader, tail, detector, registry);
                await tab.LoadAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (sharedMonitor)
                    tail.StartTailing(path, FileEncoding.Utf8);

                Volatile.Write(ref observedLength, 20);
                await WaitForStateAsync(tab, () => tab.IsAutomaticReloadPaused, ct);
                Assert.Equal(10, tab.FileSizeBytes);
                await AppendAsync(path, "ial\nthird\n"u8.ToArray(), ct);
                await WaitForStateAsync(tab, () => !tab.IsAutomaticReloadPaused && tab.ShowViewportContent, ct);
                Assert.Equal(20, tab.FileSizeBytes);
                Assert.Equal(new[] { "first", "partial", "third" }, tab.VisibleLines.Select(row => row.Text));

                await AppendAsync(path, "fourth\n"u8.ToArray(), ct);
                Volatile.Write(ref observedLength, 27);
                await WaitForStateAsync(tab, () => tab.VisibleLines.LastOrDefault()?.Text == "fourth", ct);
                Assert.Equal(27, tab.FileSizeBytes);
            }
            finally
            {
                tail.StopAll();
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    [Fact]
    public Task RecoveryRetriesUnpublishedGrowthAndIncludesWritesDuringDelivery()
        => WpfTestHost.RunAsync(async ct =>
        {
            var directory = Directory.CreateTempSubdirectory("WeezTail-byte-tail-recovery-");
            var path = Path.Combine(directory.FullName, "fixture.log");
            using var tail = new StubFileTailService();
            var reader = new StubLogReaderService();
            var detector = new FileEncodingDetectionService();
            var registry = new FileSessionRegistry(reader, tail, detector, useByteNavigation: true);
            var client = new DelayedFailingClient();
            try
            {
                await File.WriteAllTextAsync(path, "first\n", ct);
                using var tab = OpenTab(path, reader, tail, detector, registry);
                tab.ActiveSession.AttachClient(client);
                try
                {
                    await tab.LoadAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);
                    var original = tab.ActiveSession.ReadableSnapshot;
                    await AppendAsync(path, "second"u8.ToArray(), ct);
                    tail.RaiseLinesAppended(path);
                    await client.DeliveryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

                    await AppendAsync(path, "-newer\nthird"u8.ToArray(), ct);
                    var paused = WaitForStateAsync(tab, () => tab.IsAutomaticReloadPaused, ct);
                    client.FailDelivery.TrySetResult();
                    await paused;
                    await tab.ActiveSession.RetryAutomaticTailingAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

                    Assert.False(tab.IsAutomaticReloadPaused);
                    Assert.Equal(new[] { "first", "second-newer", "third" }, tab.VisibleLines.Select(row => row.Text));
                    var committed = Assert.Single(client.Delivered);
                    Assert.Equal(original, committed.Previous);
                    Assert.Equal(tab.ActiveSession.ReadableSnapshot, committed.Current);
                    Assert.False(committed.IsGenerationReset);
                    Assert.Equal(0, reader.BuildIndexCallCount);
                }
                finally
                {
                    client.FailDelivery.TrySetResult();
                    tab.ActiveSession.DetachClient(client);
                }
            }
            finally
            {
                registry.Dispose();
                await WpfTestHost.DrainOwnedWorkAsync(registry.ShutdownTask);
                directory.Delete(recursive: true);
            }
        });

    private static LogTabViewModel OpenTab(string path, StubLogReaderService reader, IFileTailService tail,
        FileEncodingDetectionService detector, FileSessionRegistry registry)
    {
        var tab = new LogTabViewModel("byte-tail", path, reader, tail, detector, new AppSettings(),
            skipInitialEncodingResolution: true, registry, FileEncoding.Utf8, scopeDashboardId: null, WpfUiDispatcher.Instance);
        tab.SetViewportSelected(true);
        return tab;
    }

    private static async Task AppendAsync(string path, byte[] content, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, useAsync: true);
        await stream.WriteAsync(content, ct);
    }

    private static async Task WaitForStateAsync(LogTabViewModel tab, Func<bool> ready, CancellationToken ct)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (ready())
                changed.TrySetResult();
        }
        tab.PropertyChanged += OnChanged;
        try
        {
            if (!ready())
                await changed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            tab.PropertyChanged -= OnChanged;
        }
    }

    private sealed class RegistrationTailService(string path, string append, Action onRegister) : StubFileTailService, IFileTailBaselineService
    {
        private long _baselineSize = -1;

        internal long BaselineSize => Interlocked.Read(ref _baselineSize);

        void IFileTailBaselineService.StartTailing(string filePath, FileEncoding encoding, FileTailBaseline baseline, int pollingIntervalMs)
        {
            if (Interlocked.CompareExchange(ref _baselineSize, baseline.FileSize, -1) == -1)
            {
                onRegister();
                File.AppendAllText(path, append);
            }
            StartTailing(filePath, encoding, pollingIntervalMs);
        }
    }

    private sealed class DelayedFailingClient : IFileSessionClient
    {
        private int _attempts;
        internal TaskCompletionSource DeliveryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource FailDelivery { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ConcurrentQueue<ByteSnapshotAdvance> Delivered { get; } = new();
        public bool IsSessionClientDisposed => false;
        public bool IsSessionClientVisible => true;
        public Task HandleSessionContentAdvancedAsync(int previousTotalLines, int updatedLineCount, CancellationToken ct)
            => throw new InvalidOperationException("A byte tail session produced an index notification.");
        public Task HandleSessionReloadedAsync(CancellationToken ct)
            => throw new InvalidOperationException("A byte tail session produced an index reload.");
        public void SetStatusText(string statusText) { }

        public async Task HandleSessionByteContentChangedAsync(ByteSnapshotAdvance update, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
            {
                DeliveryStarted.TrySetResult();
                await FailDelivery.Task.WaitAsync(ct);
                throw new IOException("Injected publication failure.");
            }
            Delivered.Enqueue(update);
        }
    }
}
