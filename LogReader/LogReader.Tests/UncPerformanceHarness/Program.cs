using System.Reflection;
using LogReader.Core.Tests.UncPerformance;
using LogReader.Tests.UncPerformance;

try
{
    if (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration != "Release")
        throw new InvalidOperationException("Measurements require a Release build.");
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
    if (args.Length == 4 && args[0] == "ui-byte-baseline")
    {
        await UiWorkflowMeasurements.RunByteBaselineAsync(args[1], args[2], args[3], cancellation.Token);
        return 0;
    }
    if (args.Length == 5 && args[0] is "ui-byte-candidate" or "ui-byte-candidate-append")
    {
        await UiWorkflowMeasurements.RunByteCandidateAsync(args[1], args[2], args[3], args[4],
            args[0] == "ui-byte-candidate-append", cancellation.Token);
        return 0;
    }
    if (args.Length == 5 && args[0] is "ui-byte-jump-timing" or "ui-byte-workflow-timing" or "ui-byte-workflow-diagnostic"
        or "ui-byte-append-timing" or "ui-byte-contention" or "ui-byte-contention-local-probe" &&
        args[1] is "baseline" or "candidate")
    {
        await UiWorkflowMeasurements.RunByteJumpTimingAsync(args[1] == "candidate", args[2], args[3], args[4], cancellation.Token,
            measureWorkflows: args[0] is "ui-byte-workflow-timing" or "ui-byte-workflow-diagnostic",
            measureDiagnostics: args[0] is "ui-byte-workflow-diagnostic" or "ui-byte-contention" or "ui-byte-contention-local-probe"
                or "ui-byte-append-timing",
            measureAppends: args[0] == "ui-byte-append-timing",
            measureContention: args[0] is "ui-byte-contention" or "ui-byte-contention-local-probe",
            measureLocalUnderNetworkContention: args[0] == "ui-byte-contention-local-probe");
        return 0;
    }
    if (args.Length == 5 && args[0] is "ui-byte-sustained-scroll" or "ui-byte-sustained-append" && args[1] == "candidate")
    {
        await UiWorkflowMeasurements.RunByteJumpTimingAsync(true, args[2], args[3], args[4], cancellation.Token,
            measureWorkflows: true, measureDiagnostics: true, measureSustained: true,
            appendWhileScrolling: args[0] == "ui-byte-sustained-append");
        return 0;
    }
    if (args.Length == 6 && args[0] == "ui-byte-unc-append-timing" && args[1] == "candidate")
    {
        await UiWorkflowMeasurements.RunByteJumpTimingAsync(true, args[2], args[3], args[4], cancellation.Token,
            measureDiagnostics: true, measureAppends: true, networkAppendDirectory: args[5]);
        return 0;
    }
    if (args.Length == 4 && args[0] == "ui-byte-scheduler-diagnostic")
    {
        await ByteSchedulerDiagnostic.RunAsync(args[1], args[2], args[3], cancellation.Token);
        return 0;
    }
    if (args.Length == 6 && args[0] == "ui-byte-dashboard-scale" && args[1] is "baseline" or "candidate")
    {
        await UiWorkflowMeasurements.RunByteJumpTimingAsync(args[1] == "candidate", args[2], args[3], args[5], cancellation.Token,
            measureDiagnostics: true, dashboardPeerManifest: args[4]);
        return 0;
    }
    if (args.Length == 3 && args[0] == "ui-index-batches" && args[1] is "64-kib" or "adaptive")
    {
        await ScheduledIndexBatchMeasurements.RunAsync(args[2], args[1] == "adaptive", cancellation.Token);
        return 0;
    }
    if (args.Length != 3 || args[0] is not ("ui-sample" or "ui-large-sample" or "ui-large-diagnostic" or "ui-large-gestures"
        or "ui-utf16-sample" or "ui-index-sample" or "ui-scroll-sample" or "ui-scroll-utf16" or
        "ui-scroll-gestures" or "ui-scroll-with-indexing" or "ui-scroll-diagnostic"))
        throw new ArgumentException("Use ui-sample, ui-large-sample, ui-large-diagnostic, ui-large-gestures, " +
            "ui-utf16-sample, ui-index-sample, ui-scroll-sample, ui-scroll-utf16, ui-scroll-gestures, " +
            "ui-scroll-diagnostic, or ui-scroll-with-indexing with <private-manifest> <new-local-report>. " +
            "For scheduler measurements, use ui-index-batches <64-kib|adaptive> <new-local-report>. " +
            "For read diagnostics, use ui-byte-baseline <private-manifest> <fixture-label> <new-local-report>. " +
            "For a candidate dashboard, use ui-byte-candidate <private-manifest> <fixture-label> <sibling-label> <new-local-report>. " +
            "Use ui-byte-candidate-append with the same arguments to measure polling on a private local copy.");
    if (args[0] != "ui-sample")
        await UiWorkflowMeasurements.RunLargeAsync(args[1], args[2],
            args[0] is "ui-large-diagnostic" or "ui-scroll-diagnostic", cancellation.Token,
            measureGestures: args[0] is "ui-large-gestures" or "ui-scroll-gestures",
            utf16Only: args[0] is "ui-utf16-sample" or "ui-scroll-utf16",
            indexingOnly: args[0] is "ui-index-sample" or "ui-scroll-sample" or "ui-scroll-gestures" or "ui-scroll-diagnostic",
            measureScrollSteps: args[0] is "ui-scroll-sample" or "ui-scroll-utf16" or "ui-scroll-gestures" or "ui-scroll-diagnostic",
            measureConcurrentIndexing: args[0] == "ui-scroll-with-indexing");
    else
        await UiWorkflowMeasurements.RunAsync(args[1], args[2], cancellation.Token);
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine("UI measurement failed: " + ex.GetType().Name + " at " + UiWorkflowMeasurements.Stage);
    if (ex is ByteBaselineValidationException)
        Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine("HResult: " + ex.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
    foreach (var frame in new System.Diagnostics.StackTrace(ex, false).GetFrames().Take(24))
    {
        var method = frame.GetMethod();
        Console.Error.WriteLine(method?.DeclaringType?.FullName + "." + method?.Name);
    }
    return 1;
}
