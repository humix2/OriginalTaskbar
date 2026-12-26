using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace OriginalTaskbar.Fan;

internal sealed class FanPipeServer
{
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(1);

    private readonly Func<FanStatus> _getStatus;
    private readonly Action<FanMode> _setMode;
    private readonly Action<string> _log;

    public FanPipeServer(Func<FanStatus> getStatus, Action<FanMode> setMode, Action<string> log)
    {
        _getStatus = getStatus;
        _setMode = setMode;
        _log = log;
    }

    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreatePipe();
                // The one instance is reused, so the name never becomes free for another process.
                while (true)
                {
                    await pipe.WaitForConnectionAsync(stop);
                    try { await ServeAsync(pipe, stop); }
                    catch (Exception ex) when (!stop.IsCancellationRequested && ex is IOException or OperationCanceledException)
                    {
                        // Client went away or was too slow.
                    }
                    pipe.Disconnect();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log($"Pipe server failed, restarting it: {ex.Message}");
                try { await Task.Delay(5000, stop); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(ClientTimeout);

        var buffer = new byte[FanProtocol.MaxRequestLength];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(length), timeout.Token);
            if (read == 0) return;
            length += read;
            if (buffer[length - 1] == '\n') break;
        }

        switch (Encoding.ASCII.GetString(buffer, 0, length).TrimEnd('\r', '\n'))
        {
            case "status": break;
            case "mode auto": _setMode(FanMode.Auto); break;
            case "mode quiet": _setMode(FanMode.Quiet); break;
            case "mode standard": _setMode(FanMode.Standard); break;
            case "mode max": _setMode(FanMode.Max); break;
            default: return;
        }

        await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_getStatus()) + "\n"), timeout.Token);
        // Disconnecting discards unread data, so wait for the client to hang up first.
        while (await pipe.ReadAsync(buffer, timeout.Token) > 0) { }
    }

    private static NamedPipeServerStream CreatePipe()
    {
        var security = new PipeSecurity();
        void Rule(SecurityIdentifier sid, PipeAccessRights rights, AccessControlType type) =>
            security.AddAccessRule(new PipeAccessRule(sid, rights, type));

        Rule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny);
        Rule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow);
        Rule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow);

        return NamedPipeServerStreamAcl.Create(FanProtocol.PipeName, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
            FanProtocol.MaxResponseLength, FanProtocol.MaxResponseLength, security);
    }
}
