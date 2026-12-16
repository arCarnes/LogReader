namespace LogReader.Tests.UncPerformance;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using LogReader.App.ViewModels;
using LogReader.Core.Tests.UncPerformance;

internal static class ScrollGestureMeasurements
{
    internal sealed record InputSample(double Milliseconds, string Kind, int? CursorY = null, int? WheelDelta = null);
    internal sealed record Frame(double Milliseconds, double RenderingMilliseconds, int ThumbY, int RequestedLine, int ViewportLine);
    internal sealed record Gesture(string Name, int Iteration, int StartLine, int FinalLine, IReadOnlyList<InputSample> WheelEvents,
        IReadOnlyList<InputSample> Inputs, IReadOnlyList<Frame> Frames, string? Fixture = null);

    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint Wheel = 0x0800;
    private static readonly TimeSpan InputTimeout = TimeSpan.FromSeconds(10);
    private sealed class DesktopInputException(string message, Exception? inner = null) : Exception(message, inner);

    internal static async Task<IReadOnlyList<Gesture>> MeasureAsync(Window window, LogTabViewModel tab,
        int denseStart, int dragCount, CancellationToken ct, bool includeReversal = false)
    {
        InteractiveDesktop.RequireAvailable();
        ScrollBar bar;
        Track track;
        Thumb thumb;
        ListBox viewport;
        IntPtr handle;
        if (!GetCursorPos(out var savedCursor))
            throw new Win32Exception();
        try
        {
            var workArea = SystemParameters.WorkArea;
            window.Hide();
            window.Left = workArea.Left + Math.Max(0, (workArea.Width - window.ActualWidth) / 2);
            window.Top = workArea.Top + Math.Max(0, (workArea.Height - window.ActualHeight) / 2);
            window.Topmost = true;
            window.Show();
            window.Activate();
            window.UpdateLayout();
            await WpfTestHost.FlushAsync();
            viewport = UiWorkflowMeasurements.FindIndexedViewport(window, tab);
            bar = FindScrollBar(window);
            track = (Track)bar.Template.FindName("PART_Track", bar);
            thumb = track.Thumb;
            handle = new WindowInteropHelper(window).Handle;
            var gestures = new List<Gesture>();
            for (var i = 1; i <= dragCount; i++)
                gestures.Add(await RunWithInputRetryAsync("thumb-drag", i, 0, tab.MaxScrollPosition, wheelInterval: null));
            gestures.Add(await RunWithInputRetryAsync("wheel-spaced", 1, denseStart + 4, denseStart + 34, wheelInterval: 250));
            gestures.Add(await RunWithInputRetryAsync("wheel-rapid", 1, denseStart + 4, denseStart + 34, wheelInterval: 15));
            if (includeReversal)
                gestures.Add(await RunWithInputRetryAsync("wheel-reversal", 1, denseStart + 4, denseStart + 4, wheelInterval: 250));
            return gestures;
        }
        finally
        {
            window.Topmost = false;
            SetCursorPos(savedCursor.X, savedCursor.Y);
        }

        async Task<Gesture> RunWithInputRetryAsync(string name, int iteration, int start, int finish, int? wheelInterval)
        {
            try { return await RunAsync(name, iteration, start, finish, wheelInterval); }
            catch (DesktopInputException ex) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Retrying {name} {iteration} after native input failure: {ex.Message}");
                return await RunAsync(name, iteration, start, finish, wheelInterval);
            }
            catch (InvalidOperationException ex)
            {
                Console.Error.WriteLine($"{name} {iteration}: {ex.Message}");
                throw;
            }
        }

        async Task<Gesture> RunAsync(string name, int iteration, int start, int finish, int? wheelInterval)
        {
            await tab.RequestScrollTo(start).WaitAsync(InputTimeout, ct);
            await WpfTestHost.FlushAsync();
            if (tab.ViewportStartLine != start || !tab.IsIndexReady || !bar.IsVisible || thumb.ActualHeight <= 0)
                throw new InvalidOperationException("The gesture did not start at an indexed, visible scrollbar.");

            var center = ThumbCenter(thumb);
            var target = track.PointToScreen(new Point(track.ActualWidth / 2, track.ActualHeight));
            // Travel slightly beyond the usable thumb range, inside the lower scrollbar button.
            var dragEnd = target.Y - (thumb.PointToScreen(new Point(0, thumb.ActualHeight)).Y - center.Y) + 12;
            var wheelTarget = track.PointToScreen(new Point(-100, track.ActualHeight / 2));
            var inputTarget = wheelInterval.HasValue ? wheelTarget : center;
            MoveIntoWindow(inputTarget, handle);
            var origin = Stopwatch.GetTimestamp();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var frames = new List<Frame>();
            var wheelEvents = new List<InputSample>();
            var finishArmed = false;
            DragStartedEventHandler onStart = (_, _) => started.TrySetResult();
            MouseWheelEventHandler onWheel = (_, e) => wheelEvents.Add(new(Elapsed(), "routed-wheel", WheelDelta: e.Delta));
            void OnFrame(object? sender, EventArgs args)
            {
                var renderingTime = ((RenderingEventArgs)args).RenderingTime.TotalMilliseconds;
                var frame = new Frame(Elapsed(), renderingTime, (int)Math.Round(ThumbCenter(thumb).Y), tab.ScrollPosition, tab.ViewportStartLine);
                if (frames.Count > 0 && frames[^1].RenderingMilliseconds == renderingTime)
                    frames[^1] = frame;
                else
                    frames.Add(frame);
                firstFrame.TrySetResult();
                if (finishArmed && !thumb.IsDragging && tab.ViewportStartLine == finish && tab.ScrollPosition == finish)
                    rendered.TrySetResult();
            }

            thumb.DragStarted += onStart;
            window.AddHandler(Mouse.PreviewMouseWheelEvent, onWheel, handledEventsToo: true);
            CompositionTarget.Rendering += OnFrame;
            try
            {
                await firstFrame.Task.WaitAsync(InputTimeout, ct);
                var inputs = await Task.Run(DriveInputAsync, ct);
                if (wheelInterval.HasValue)
                {
                    await WpfTestHost.FlushAsync();
                    if (wheelEvents.Count is 0 or > 10 || (wheelInterval == 250 && wheelEvents.Count != 10))
                        throw new DesktopInputException($"{name} received {wheelEvents.Count} of ten expected wheel inputs.");
                    // Windows can combine a burst before WPF routes it. Each routed event moves three rows.
                    finish = start + wheelEvents.Sum(wheel => wheel.WheelDelta > 0 ? -3 : 3);
                }
                finishArmed = true;
                try { await rendered.Task.WaitAsync(InputTimeout, ct); }
                catch (TimeoutException ex)
                {
                    if (thumb.IsDragging)
                    {
                        thumb.CancelDrag();
                        throw new DesktopInputException("The scrollbar still held drag capture after mouse release.", ex);
                    }
                    throw new InvalidOperationException($"{name} did not render position {finish}. " +
                        $"Last requested {tab.ScrollPosition}, shown {tab.ViewportStartLine}, wheel inputs {wheelEvents.Count}.", ex);
                }
                var rows = UiWorkflowMeasurements.VerifyDisplayedRows(viewport, tab, finish);
                for (var i = 0; i < rows.Length; i++)
                {
                    var line = finish + i;
                    var expected = line == tab.TotalLines - 1 ? LargeLogFixtures.UnfinishedLine : LargeLogFixtures.GetDump(line);
                    if (rows[i] != expected)
                        throw new InvalidOperationException($"The gesture displayed incorrect fixture text on line {line + 1}.");
                }
                return new(name, iteration, start, finish, wheelEvents, inputs, frames);
            }
            finally
            {
                CompositionTarget.Rendering -= OnFrame;
                window.RemoveHandler(Mouse.PreviewMouseWheelEvent, onWheel);
                thumb.DragStarted -= onStart;
            }

            double Elapsed() => Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

            async Task<List<InputSample>> DriveInputAsync()
            {
                var inputs = new List<InputSample>();
                if (wheelInterval is int interval)
                {
                    for (var step = 0; step < 10; step++)
                    {
                        ct.ThrowIfCancellationRequested();
                        EnsureWindowAtCursor(handle);
                        var delta = name == "wheel-reversal" && step >= 5 ? 120 : -120;
                        inputs.Add(new(Elapsed(), "wheel", WheelDelta: delta));
                        SendMouse(Wheel, delta);
                        if (step < 9) await Task.Delay(interval, ct).ConfigureAwait(false);
                    }
                    return inputs;
                }

                EnsureWindowAtCursor(handle);
                inputs.Add(new(Elapsed(), "down"));
                SendMouse(LeftDown);
                try
                {
                    try { await started.Task.WaitAsync(InputTimeout, ct).ConfigureAwait(false); }
                    catch (TimeoutException ex) { throw new DesktopInputException("WPF did not start the thumb drag.", ex); }
                    const int steps = 100;
                    for (var step = 1; step <= steps; step++)
                    {
                        await Task.Delay(15, ct).ConfigureAwait(false);
                        var y = (int)Math.Round(center.Y + (dragEnd - center.Y) * step / steps);
                        inputs.Add(new(Elapsed(), "move", y));
                        if (!SetCursorPos((int)Math.Round(center.X), y))
                            throw new Win32Exception();
                    }
                    await Task.Delay(15, ct).ConfigureAwait(false);
                }
                finally
                {
                    inputs.Add(new(Elapsed(), "up"));
                    SendMouse(LeftUp);
                }
                return inputs;
            }
        }
    }

    private static Point ThumbCenter(Thumb thumb)
        => thumb.PointToScreen(new Point(thumb.ActualWidth / 2, thumb.ActualHeight / 2));

    private static ScrollBar FindScrollBar(DependencyObject root)
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var node))
        {
            if (node is ScrollBar { Name: "VerticalScrollBar" } bar)
                return bar;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                pending.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException("The desktop benchmark requires the indexed log scrollbar.");
    }

    private static void MoveIntoWindow(Point screenPoint, IntPtr handle)
    {
        if (!SetCursorPos((int)Math.Round(screenPoint.X), (int)Math.Round(screenPoint.Y)))
            throw new Win32Exception();
        EnsureWindowAtCursor(handle);
    }

    private static void EnsureWindowAtCursor(IntPtr handle)
    {
        if (!GetCursorPos(out var cursor))
            throw new Win32Exception();
        if (GetAncestor(WindowFromPoint(cursor), 2 /* GA_ROOT */) != handle)
        {
            GetWindowRect(handle, out var bounds);
            throw new DesktopInputException($"The benchmark window must be unobstructed on the input desktop. " +
                $"Cursor ({cursor.X}, {cursor.Y}), window ({bounds.Left}, {bounds.Top})â€“({bounds.Right}, {bounds.Bottom}).");
        }
    }

    private static void SendMouse(uint flags, int data = 0)
    {
        var input = new MouseInputEvent { Mouse = new MouseInput { Flags = flags, Data = data } };
        if (SendInput(1, ref input, Marshal.SizeOf<MouseInputEvent>()) != 1)
            throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public int Data;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputEvent { public uint Type; public MouseInput Mouse; }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out ScreenRect bounds);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, ref MouseInputEvent input, int inputSize);
}
