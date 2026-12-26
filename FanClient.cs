using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using OriginalTaskbar.Fan;

namespace OriginalTaskbar;

// Talks to FanService over its named pipe. The bar itself never touches the hardware.
internal static class FanClient
{
    public static Task<FanStatus?> GetStatusAsync() => RequestAsync("status");

    public static async Task<FanStatus?> SetModeAsync(FanMode mode)
    {
        // The service handles one client at a time, so a click can collide with a status poll.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (await RequestAsync("mode " + mode.ToString().ToLowerInvariant()) is { } status) return status;
            await Task.Delay(100);
        }
        return null;
    }

    // Returns null when the service isn't installed, isn't running or is busy.
    private static Task<FanStatus?> RequestAsync(string request) => Task.Run(async () =>
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var pipe = new NamedPipeClientStream(".", FanProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            // Zero timeout = a single attempt. With a longer one .NET spins while the pipe is missing.
            pipe.Connect(0);
            await pipe.WriteAsync(Encoding.ASCII.GetBytes(request + "\n"), timeout.Token);

            var buffer = new byte[FanProtocol.MaxResponseLength];
            var length = 0;
            while (length < buffer.Length)
            {
                var read = await pipe.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
                if (buffer[length - 1] == '\n') break;
            }
            return JsonSerializer.Deserialize<FanStatus>(buffer.AsSpan(0, length));
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException
                                       or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    });
}
