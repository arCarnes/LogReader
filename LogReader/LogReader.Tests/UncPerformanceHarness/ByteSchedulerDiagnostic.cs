namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Text.Json;
using LogReader.App.Services;
using LogReader.Core;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Infrastructure.Services;

internal static class ByteSchedulerDiagnostic
{
    internal static async Task RunAsync(string manifestPath, string storage, string reportPath, CancellationToken ct)
    {
        if (storage is not ("unc" or "local"))
            throw new ArgumentException("Select the UNC or local fixture slot.");

        var manifest = await LargeLogFixtures.ReadAsync(manifestPath, ct);
        var fixtures = manifest.Files.Select(pair => storage == "unc"
            ? pair.Unc ?? throw new IOException("Missing network fixture.")
            : pair.Local).ToArray();
        var paths = fixtures.Select(file => file.Path).ToArray();
        var local = manifest.Files[0].Local;
        var plan = AdaptiveParallelismPolicy.CreatePlan(AdaptiveParallelismOperation.DashboardLoad, paths);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var scheduler = new DashboardLoadScheduler();
        scheduler.SetForeground("foreground");
        var requests = paths.Select(path => scheduler.AcquireAsync(path, () => ["foreground"], preview: true,
            cancellation.Token)).ToArray();
        var active = requests.Count(task => task.IsCompletedSuccessfully);
        Task<DashboardLoadScheduler.Lease>? localForeground = null;
        double? localForegroundMilliseconds = null;
        try
        {
            if (active != plan.GlobalLimit || plan.Targets.Where((target, index) => target.Path != paths[index]).Any())
                throw new IOException("The selected paths did not produce the expected dashboard admission.");
            // A different root can proceed while all network permits are held.
            if (!string.Equals(Path.GetPathRoot(paths[0]), Path.GetPathRoot(local.Path), StringComparison.OrdinalIgnoreCase))
            {
                var clock = Stopwatch.StartNew();
                localForeground = scheduler.AcquireAsync(local.Path, () => ["foreground"], preview: true, cancellation.Token);
                if (!localForeground.IsCompletedSuccessfully)
                    throw new IOException("A foreground preview on an unrelated root was blocked.");
                localForegroundMilliseconds = clock.Elapsed.TotalMilliseconds;
            }
        }
        finally
        {
            await CancelAndReleaseAsync(cancellation, localForeground == null ? requests : [.. requests, localForeground]);
        }

        using var background = new DashboardLoadScheduler();
        using var backgroundCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var networkBackground = background.AcquireAsync(paths[0], () => ["network"], preview: true, backgroundCancellation.Token);
        var localBackground = background.AcquireAsync(local.Path, () => ["local"], preview: true, backgroundCancellation.Token);
        var localAdmittedAlongsideBackground = localBackground.IsCompletedSuccessfully;
        try
        {
            if (!networkBackground.IsCompletedSuccessfully)
                throw new IOException("The background fixture did not acquire its first permit.");
        }
        finally
        {
            await CancelAndReleaseAsync(backgroundCancellation, [networkBackground, localBackground]);
        }

        var contention = await ReadWithContentionAsync(fixtures, local, active, ct);
        var output = FixtureStore.RequireLocalPath(reportPath);
        await using var report = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
        await JsonSerializer.SerializeAsync(report, new
        {
            PathsReachedScheduler = paths.Length,
            Plan = plan.Groups.Select(group => new { Kind = group.Kind.ToString(), group.TargetCount, group.Limit }),
            AdmittedWhileHeld = active,
            QueuedWhileHeld = requests.Length - active,
            LocalForegroundMilliseconds = localForegroundMilliseconds,
            LocalAdmittedAlongsideBackground = localAdmittedAlongsideBackground,
            Contention = contention
        }, cancellationToken: ct);
    }

    private static async Task<ContentionSample> ReadWithContentionAsync(FixtureFile[] fixtures, FixtureFile local, int limit,
        CancellationToken ct)
    {
        using var scheduler = new DashboardLoadScheduler();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scheduler.SetForeground("foreground");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var admitted = 0;
        var competitors = fixtures.Select(file => ReadCompetitorAsync(file)).ToArray();
        Task<PayloadSample>? probe = null;
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            var clock = Stopwatch.StartNew();
            probe = ReadLocalAsync();
            start.TrySetResult();
            var samples = await Task.WhenAll(competitors).WaitAsync(TimeSpan.FromSeconds(30), ct);
            return new(clock.Elapsed.TotalMilliseconds, samples, await probe.WaitAsync(TimeSpan.FromSeconds(5), ct));
        }
        finally
        {
            cancellation.Cancel();
            start.TrySetResult();
            try { await Task.WhenAll(probe == null ? competitors : [.. competitors, probe]); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }

        async Task<PayloadSample> ReadCompetitorAsync(FixtureFile file)
        {
            using var lease = await scheduler.AcquireAsync(file.Path, () => ["foreground"], preview: false, cancellation.Token);
            if (Interlocked.Increment(ref admitted) == limit)
                ready.TrySetResult();
            await start.Task.WaitAsync(cancellation.Token);
            return await ReadPrefixAsync(file, cancellation.Token);
        }

        async Task<PayloadSample> ReadLocalAsync()
        {
            var clock = Stopwatch.StartNew();
            using var lease = await scheduler.AcquireAsync(local.Path, () => ["foreground"], preview: true, cancellation.Token);
            await start.Task.WaitAsync(cancellation.Token);
            var result = await ReadPrefixAsync(local, cancellation.Token);
            return result with { Milliseconds = clock.Elapsed.TotalMilliseconds };
        }
    }

    private static async Task<PayloadSample> ReadPrefixAsync(FixtureFile fixture, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        await using var source = await ByteLogFile.OpenAsync(fixture.Path, fixture.Encoding, 1, ct);
        if (source.Snapshot.RawLength != fixture.Bytes)
            throw new IOException("A scheduled fixture differs from its verified extent.");
        var length = Math.Min(source.Snapshot.DecodableEnd, 8 * LargeLogFixtures.MiB);
        var buffer = new byte[ByteWindowReader.PageBytes];
        var reads = 0;
        for (var position = 0L; position < length;)
        {
            var count = (int)Math.Min(buffer.Length, length - position);
            var read = await source.ReadAsync(buffer.AsMemory(0, count), position, ct);
            if (read == 0)
                throw new EndOfStreamException("A scheduled fixture ended inside its verified prefix.");
            position += read;
            reads++;
        }
        await source.ValidateAsync(ct);
        return new(fixture.Label, fixture.Bytes, length, reads, clock.Elapsed.TotalMilliseconds);
    }

    private static async Task CancelAndReleaseAsync(CancellationTokenSource cancellation, Task<DashboardLoadScheduler.Lease>[] requests)
    {
        cancellation.Cancel();
        foreach (var request in requests)
        {
            try { (await request.ConfigureAwait(false)).Dispose(); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    private sealed record PayloadSample(string Fixture, long Extent, long Bytes, int Reads, double Milliseconds);
    private sealed record ContentionSample(double NetworkBatchElapsed, PayloadSample[] Competitors, PayloadSample LocalProbe);
}
