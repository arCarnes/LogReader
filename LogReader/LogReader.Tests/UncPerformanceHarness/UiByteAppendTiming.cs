namespace LogReader.Tests.UncPerformance;

using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LogReader.App.ViewModels;
using LogReader.Core;

internal static partial class UiWorkflowMeasurements
{
    private sealed record PolledAppendTiming(int AddedBytes, double Milliseconds);

    private static async Task<PolledAppendTiming[]> MeasurePolledAppendsAsync(Window window, MainViewModel vm,
        LogTabViewModel tab, long length, CancellationToken ct)
    {
        Stage = "byte-append-timing/follow";
        vm.GlobalAutoScrollEnabled = true;
        await vm.AutoScrollSyncTask.WaitAsync(TimeSpan.FromSeconds(20), ct);
        var codec = EncodingHelper.GetEncoding(tab.EffectiveEncoding);
        var results = new PolledAppendTiming[3];
        for (var i = 0; i < results.Length; i++)
        {
            Stage = "byte-append-timing/append-and-render";
            var marker = $"paired polling witness {i + 1}";
            var bytes = codec.GetBytes((i == 0 ? "\n" : string.Empty) + marker + "\n");
            length = checked(length + bytes.Length);
            var shown = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new Stopwatch();
            CompositionTarget.Rendering += Render;
            try
            {
                clock.Start();
                await using (var writer = new FileStream(tab.FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096, useAsync: true))
                    await writer.WriteAsync(bytes, ct);
                results[i] = new(bytes.Length, await shown.Task.WaitAsync(TimeSpan.FromSeconds(20), ct));
            }
            finally
            {
                CompositionTarget.Rendering -= Render;
            }

            void Render(object? sender, EventArgs args)
            {
                if (!clock.IsRunning || tab.FileSizeBytes != length || tab.VisibleLines.Count == 0 || tab.VisibleLines[^1].Text != marker)
                    return;
                var viewport = FindIndexedViewport(window, tab);
                if (viewport.ItemContainerGenerator.ContainerFromIndex(tab.VisibleLines.Count - 1) is ListBoxItem row &&
                    ReferenceEquals(row.DataContext, tab.VisibleLines[^1]) && GetDisplayedText(row) == marker)
                    shown.TrySetResult(clock.Elapsed.TotalMilliseconds);
            }
        }
        return results;
    }

    private sealed class AppendFixtureCopy : IDisposable
    {
        internal AppendFixtureCopy(string source, string directory)
        {
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, $"private-polling-{Guid.NewGuid():N}.log");
            File.Copy(source, Path);
        }

        internal string Path { get; }

        public void Dispose() => File.Delete(Path);
    }
}
