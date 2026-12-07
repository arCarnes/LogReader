namespace LogReader.Tests;

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LogReader.App.Services;

[Collection(nameof(ExclusiveTestCollection))]
public sealed class RepeatLaunchDesktopTests
{
    private const int ShowMaximized = 3;
    private const int ShowMinimized = 6;

    [Theory]
    [InlineData("direct", false, false)]
    [InlineData("direct", true, false)]
    [InlineData("direct", true, true)]
    [InlineData("launcher", false, false)]
    [InlineData("launcher", true, false)]
    [InlineData("launcher", true, true)]
    [InlineData("shortcut", true, true)]
    [Trait("Category", "InteractiveDesktop")]
    public Task RepeatLaunch_ForegroundsThePrimaryAndRestoresItsWindow(string route, bool minimize, bool maximize)
        => WpfTestHost.RunAsync(async cancellationToken =>
        {
            InteractiveDesktop.RequireAvailable();
            if (Mutex.TryOpenExisting(SingleInstanceCoordinator.MutexName, out var running))
            {
                using (running)
                    Assert.Fail("Close the running WeezTail before running the desktop lane.");
            }

            await using var deployment = new Deployment();
            var primary = deployment.Start(deployment.PrimaryPath);
            var primaryWindow = IntPtr.Zero;
            await WaitForAsync(() =>
            {
                primary.Refresh();
                if (primary.MainWindowTitle != "WeezTail")
                    return false;
                primaryWindow = primary.MainWindowHandle;
                return primaryWindow != IntPtr.Zero;
            }, "the primary window", cancellationToken);

            if (maximize)
                await SetInitialWindowStateAsync(primaryWindow, ShowMaximized, IsZoomed, "the maximized window", cancellationToken);
            if (minimize)
                await SetInitialWindowStateAsync(primaryWindow, ShowMinimized, IsIconic, "the minimized window", cancellationToken);

            var launchTarget = route switch
            {
                "direct" => deployment.PrimaryPath,
                "launcher" => deployment.LauncherPath,
                "shortcut" => deployment.CreateShortcut(),
                _ => throw new ArgumentOutOfRangeException(nameof(route))
            };
            await BringLaunchingProcessToForegroundAsync(cancellationToken);
            Assert.NotEqual(primaryWindow, GetForegroundWindow());
            var duplicate = deployment.Start(launchTarget);

            await WaitForAsync(() => GetForegroundWindow() == primaryWindow && !IsIconic(primaryWindow) &&
                IsZoomed(primaryWindow) == maximize, "the restored primary window in the foreground", cancellationToken);
            await duplicate.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.Equal(0, duplicate.ExitCode);
            await WaitForAsync(() =>
            {
                using var payload = deployment.FindLauncherPayload();
                return payload == null;
            }, "the launcher payload to exit", cancellationToken);

            Assert.True(primary.CloseMainWindow());
            await primary.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        });

    private static Task SetInitialWindowStateAsync(IntPtr window, int command, Func<IntPtr, bool> isInState, string expected,
        CancellationToken cancellationToken)
        => WaitForAsync(() =>
        {
            if (isInState(window))
                return true;

            // The HWND is discoverable before WPF finishes its initial window placement.
            Assert.True(ShowWindowAsync(window, command), $"Could not request {expected}.");
            return false;
        }, expected, cancellationToken);

    private static async Task BringLaunchingProcessToForegroundAsync(CancellationToken cancellationToken)
    {
        var window = new Window
        {
            Title = "WeezTail desktop test",
            Width = 300,
            Height = 150,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowActivated = false,
            ShowInTaskbar = false,
            Topmost = true
        };
        window.Show();
        var handle = new WindowInteropHelper(window).Handle;
        var point = window.PointToScreen(new Point(150, 80));
        Assert.True(GetCursorPos(out var originalCursor));
        try
        {
            Assert.True(SetCursorPos((int)point.X, (int)point.Y));
            // The click gives the launching process the same foreground eligibility as a user launch.
            Input[] click = [new() { Mouse = new MouseInput { Flags = 2 } }, new() { Mouse = new MouseInput { Flags = 4 } }];
            Assert.Equal(2u, SendInput(2, click, Marshal.SizeOf<Input>()));
            await WaitForAsync(() => GetForegroundWindow() == handle, "the launch window in the foreground", cancellationToken);
            window.Topmost = false;
        }
        finally
        {
            SetCursorPos(originalCursor.X, originalCursor.Y);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, string expected, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(10), $"Timed out waiting for {expected}.");
            await Task.Delay(25, cancellationToken);
        }
    }

    private sealed class Deployment : IAsyncDisposable
    {
        private readonly List<Process> _started = [];
        private readonly string _root = Path.Combine(Path.GetTempPath(), "WeezTail-activation-" + Guid.NewGuid().ToString("N"));
        private string PrimaryDirectory => Path.Combine(_root, "primary");
        private string LauncherDirectory => Path.Combine(_root, "launcher");
        private string LauncherRelease => Path.Combine(LauncherDirectory, "releases", "1.2.3");
        private string LauncherPayloadPath => Path.Combine(LauncherRelease, "WeezTail.exe");
        public string PrimaryPath => Path.Combine(PrimaryDirectory, "WeezTail.exe");
        public string LauncherPath => Path.Combine(LauncherDirectory, "WeezTail.Launcher.exe");

        public Deployment()
        {
            try
            {
                CopyApplication(PrimaryDirectory, """{"installMode":"Portable","storageMode":"ExeDirectory"}""");
                // Resolvable by the launcher. If the duplicate reaches storage, validation fails
                // before it can access the Windows user's real saved data.
                CopyApplication(LauncherRelease, """{"installMode":"Portable","storageMode":"LocalAppData","storageRootPath":42}""");
                File.WriteAllText(Path.Combine(LauncherDirectory, "current.json"), """{"version":"1.2.3"}""");
                foreach (var name in new[] { "WeezTail.Launcher.exe", "WeezTail.Launcher.dll",
                    "WeezTail.Launcher.deps.json", "WeezTail.Launcher.runtimeconfig.json", "LogReader.Launcher.dll" })
                {
                    File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(LauncherDirectory, name));
                }
            }
            catch
            {
                if (Directory.Exists(_root))
                    Directory.Delete(_root, recursive: true);
                throw;
            }
        }

        private static void CopyApplication(string destination, string configuration)
        {
            Directory.CreateDirectory(destination);
            foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
                File.Copy(path, Path.Combine(destination, Path.GetFileName(path)));
            foreach (var name in new[] { "WeezTail.exe", "WeezTail.deps.json", "WeezTail.runtimeconfig.json" })
                File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(destination, name));
            File.WriteAllText(Path.Combine(destination, "WeezTail.install.json"), configuration);
        }

        public string CreateShortcut()
        {
            var shortcut = Path.Combine(_root, "WeezTail.lnk");
            var relaunch = TaskbarRelaunchInfo.TryCreate(LauncherPath, LauncherRelease);
            Assert.NotNull(relaunch);
            ShellShortcut.Save(shortcut, relaunch);
            return shortcut;
        }

        public Process Start(string path)
        {
            var process = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
            }) ?? throw new InvalidOperationException($"No process was started for {path}.");
            _started.Add(process);
            _ = process.Handle;
            return process;
        }

        public Process? FindLauncherPayload()
        {
            Process? found = null;
            foreach (var process in Process.GetProcessesByName("WeezTail"))
            {
                try
                {
                    if (found == null && string.Equals(process.MainModule?.FileName, LauncherPayloadPath,
                        StringComparison.OrdinalIgnoreCase))
                        found = process;
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // Other instances can exit or belong to another Windows session.
                }
                finally
                {
                    if (found != process)
                        process.Dispose();
                }
            }
            return found;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var process in _started.AsEnumerable().Reverse())
            {
                using (process)
                    await StopAsync(process);
            }
            while (FindLauncherPayload() is { } payload)
            {
                using (payload)
                    await StopAsync(payload);
            }
            Directory.Delete(_root, recursive: true);
        }

        private static async Task StopAsync(Process process)
        {
            if (process.HasExited)
                return;

            if (process.CloseMainWindow())
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(deadline.Token);
                    return;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                }
            }

            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);
}
