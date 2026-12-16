namespace LogReader.Tests.UncPerformance;

using System.IO;
using System.Security.Cryptography;
using LogReader.App.Services;
using LogReader.Core.Tests.UncPerformance;

internal static class ScheduledIndexBatchMeasurements
{
    internal static async Task RunAsync(string output, bool adaptive, CancellationToken ct)
    {
        using var scheduler = new DashboardLoadScheduler();
        string[] foreground = ["index-batches"];
        scheduler.SetForeground(foreground[0]);
        var assembly = await File.ReadAllBytesAsync(typeof(DashboardLoadScheduler).Assembly.Location, ct);
        var schedulerHash = Convert.ToHexString(SHA256.HashData(assembly));
        await IndexBatchMeasurements.RunAsync(output, ct, path =>
        {
            if (!DashboardLoadScheduler.IsFixedLocalPath(path))
                throw new InvalidOperationException("Scheduled index measurements require a fixed local drive.");

            return async (build, bytes, token) =>
            {
                using var lease = await scheduler.AcquireAsync(path, () => foreground, preview: false, token, adaptive);
                var complete = await build.AdvanceAsync(bytes, lease.ShouldYield, lease.CanReadLargeBlocks, token);
                if (!complete)
                    await build.SuspendAsync();
                return complete;
            };
        }, adaptive ? "dashboard adaptive" : "dashboard 64 KiB", schedulerHash);
    }
}
