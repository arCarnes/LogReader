namespace LogReader.App.Services;

using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

internal sealed class InstanceActivationPipe : IDisposable
{
    private static readonly TimeSpan AcknowledgementTimeout = TimeSpan.FromSeconds(2);
    private const byte Activate = 1;
    private const byte Acknowledged = 2;

    private readonly SecurityIdentifier _user;
    private readonly uint _sessionId;
    private readonly string _pipeName;
    private readonly TimeProvider _timeProvider;
    private readonly CancellationTokenSource _stop = new();
    private Task? _listener;

    public InstanceActivationPipe(string namePrefix, TimeProvider? timeProvider = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        _user = identity.User ?? throw new InvalidOperationException("The current Windows user has no SID.");
        using var process = Process.GetCurrentProcess();
        _sessionId = (uint)process.SessionId;
        _pipeName = $"{namePrefix}.Activate.{_user.Value}.{_sessionId}";
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    internal string PipeName => _pipeName;

    public void StartListening(Func<bool> tryRequestActivation)
        => _listener = ListenAsync(CreateServer(), tryRequestActivation, _stop.Token);

    internal NamedPipeServerStream CreateServer()
    {
        var security = new PipeSecurity();
        security.SetOwner(_user);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(_user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_pipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    public async Task<bool> RequestActivationAsync()
    {
        using var timeout = new CancellationTokenSource(AcknowledgementTimeout, _timeProvider);
        try
        {
            if (await ExchangeRequestAsync(timeout.Token).ConfigureAwait(false) && !timeout.IsCancellationRequested)
                return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A shutting-down or incompatible primary may close the pipe before acknowledging.
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return false;
        }

        // All unacknowledged requests use the same deadline, including early disconnects.
        await Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return false;
    }

    private async Task<bool> ExchangeRequestAsync(CancellationToken cancellationToken)
    {
        using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
        if (client.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) != _user ||
            !GetNamedPipeServerSessionId(client.SafePipeHandle, out var sessionId) || sessionId != _sessionId ||
            !GetNamedPipeServerProcessId(client.SafePipeHandle, out var processId))
        {
            return false;
        }

        // Only a process with foreground permission can pass it to the primary.
        AllowSetForegroundWindow(processId);
        var message = new byte[] { Activate };
        await client.WriteAsync(message, cancellationToken).ConfigureAwait(false);
        return await client.ReadAsync(message, cancellationToken).ConfigureAwait(false) == 1 &&
            message[0] == Acknowledged;
    }

    internal async Task ListenAsync(NamedPipeServerStream server, Func<bool> tryRequestActivation, CancellationToken stopToken)
    {
        const int clientClosedBeforeAccept = unchecked((int)0x800700E8); // ERROR_NO_DATA
        try
        {
            var message = new byte[1];
            while (!stopToken.IsCancellationRequested)
            {
                try
                {
                    await server.WaitForConnectionAsync(stopToken).ConfigureAwait(false);
                }
                catch (IOException ex) when (ex.HResult == clientClosedBeforeAccept)
                {
                    // The stream never reached Connected, so Disconnect() is unavailable.
                    server.Dispose();
                    server = CreateServer();
                    continue;
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                deadline.CancelAfter(AcknowledgementTimeout);
                try
                {
                    if (GetNamedPipeClientSessionId(server.SafePipeHandle, out var sessionId) &&
                        sessionId == _sessionId &&
                        await server.ReadAsync(message, deadline.Token).ConfigureAwait(false) == 1 &&
                        message[0] == Activate && !deadline.IsCancellationRequested && tryRequestActivation())
                    {
                        message[0] = Acknowledged;
                        await server.WriteAsync(message, deadline.Token).ConfigureAwait(false);
                        // Disconnecting first can discard the acknowledgement. Let the client close.
                        await server.ReadAsync(message, deadline.Token).ConfigureAwait(false);
                    }
                }
                catch (IOException)
                {
                    // The client disconnected before completing the exchange.
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested)
                {
                }
                finally
                {
                    server.Disconnect();
                }
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
        {
        }
        catch (IOException ex)
        {
            Trace.TraceWarning("The WeezTail activation listener stopped (HRESULT 0x{0:X8}).", ex.HResult);
        }
        finally
        {
            server.Dispose();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener?.GetAwaiter().GetResult();
        _stop.Dispose();
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
