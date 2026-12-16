using System.Reflection;
using LogReader.Tests.UncPerformance;

try
{
    if (Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration != "Release")
        throw new InvalidOperationException("Measurements require a Release build.");
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(10));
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
            "For scheduler measurements, use ui-index-batches <64-kib|adaptive> <new-local-report>.");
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
    Console.Error.WriteLine("HResult: " + ex.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture));
    foreach (var frame in new System.Diagnostics.StackTrace(ex, false).GetFrames().Take(24))
    {
        var method = frame.GetMethod();
        Console.Error.WriteLine(method?.DeclaringType?.FullName + "." + method?.Name);
    }
    return 1;
}
