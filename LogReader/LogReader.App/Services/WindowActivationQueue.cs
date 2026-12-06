namespace LogReader.App.Services;

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

internal sealed class WindowActivationQueue(Dispatcher dispatcher, Action<Window>? activate = null)
{
    private readonly object _gate = new();
    private Window? _window;
    private bool _pending;
    private bool _closing;
    private WindowState _restoreState;

    public bool TryRequestActivation()
    {
        lock (_gate)
        {
            if (_closing || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return false;

            if (_pending)
                return true;

            if (_window != null && dispatcher.InvokeAsync(ActivatePending).Status == DispatcherOperationStatus.Aborted)
                return false;
            _pending = true;
            return true;
        }
    }

    public void StopAccepting()
    {
        lock (_gate)
        {
            _closing = true;
            _pending = false;
        }
    }

    public void SetWindow(Window window)
    {
        dispatcher.VerifyAccess();
        TrackWindowState(window);
        window.StateChanged += (_, _) => TrackWindowState(window);
        lock (_gate)
        {
            _window = window;
            if (_pending)
                _ = dispatcher.InvokeAsync(ActivatePending);
        }
    }

    private void TrackWindowState(Window window)
    {
        if (window.WindowState != WindowState.Minimized)
            _restoreState = window.WindowState;
    }

    private void ActivatePending()
    {
        Window? window;
        lock (_gate)
        {
            if (!_pending)
                return;

            _pending = false;
            window = _window;
        }

        if (window is not { IsVisible: true })
            return;

        if (window.WindowState == WindowState.Minimized)
            window.SetCurrentValue(Window.WindowStateProperty, _restoreState);
        (activate ?? ActivateOrFlash)(window);
    }

    private static void ActivateOrFlash(Window window)
    {
        if (window.Activate())
            return;

        const uint flashTray = 2;
        const uint flashUntilForeground = 12;
        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Window = new WindowInteropHelper(window).Handle,
            Flags = flashTray | flashUntilForeground
        };
        FlashWindowEx(ref info);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);
}
