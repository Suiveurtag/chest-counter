using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ChestCounter.Engine;

namespace ChestCounter.Host;

// Discord's local IPC connection lives with the host, not with the web interface.
internal sealed class DiscordPresence(ChestEngine engine) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private Task? _task;

    public void Start() => _task = Run(_stop.Token);

    private async Task Run(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var settings = engine.Discord;
                if (settings.Enabled && settings.ApplicationId.Length >= 15)
                {
                    await using var stream = await Connect(stop);
                    await Send(stream, 0, new { v = 1, client_id = settings.ApplicationId }, stop);
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    handshake.CancelAfter(TimeSpan.FromSeconds(5));
                    var ready = await Receive(stream, handshake.Token);
                    if (ready.Op != 1 || !ready.Json.Contains("\"READY\"", StringComparison.Ordinal)) throw new IOException("Discord handshake failed");
                    string? previous = null;
                    var incoming = Receive(stream, stop);
                    while (!stop.IsCancellationRequested)
                    {
                        settings = engine.Discord;
                        if (!settings.Enabled || settings.ApplicationId.Length < 15) break;
                        var activity = Activity(engine.GetOverlay(), settings, engine.Settings.Language);
                        var serialized = JsonSerializer.Serialize(activity);
                        if (serialized != previous)
                        {
                            await Send(stream, 1, new { cmd = "SET_ACTIVITY", args = new { pid = Environment.ProcessId, activity }, nonce = Guid.NewGuid().ToString() }, stop);
                            previous = serialized;
                        }
                        // Read responses and ping frames while periodically refreshing the activity.
                        if (await Task.WhenAny(incoming, Task.Delay(TimeSpan.FromSeconds(5), stop)) == incoming)
                        {
                            var frame = await incoming;
                            if (frame.Op == 2) throw new IOException("Discord closed the connection");
                            if (frame.Op == 3) await SendRaw(stream, 4, frame.Json, stop);
                            incoming = Receive(stream, stop);
                        }
                        if (settings.ApplicationId != engine.Discord.ApplicationId) break;
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or TimeoutException or JsonException or ObjectDisposedException) { }
            catch (Exception ex) { engine.Db.Log("warn", "discord", ex.Message, DateTime.UtcNow); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal static object Activity(OverlayData data, DiscordSettings settings, string language)
    {
        bool fr = language == "fr";
        var parts = new List<string>();
        if (settings.ShowPersonal) parts.Add(fr ? $"{data.Personal} coffres au total" : $"{data.Personal} total chests");
        if (settings.ShowSession) parts.Add(fr ? $"{data.Session} cette session" : $"{data.Session} this session");
        if (settings.ShowLastMatch && data.LastChests is int last) parts.Add(fr ? $"{last} dernière partie" : $"{last} last match");
        if (settings.ShowSquad && data.SquadName is { Length: > 0 } squad && data.SquadCombined is int count)
            parts.Add($"{squad}: {count}");
        var status = settings.ShowStatus ? (data.Live ? (fr ? "Partie en cours" : "Match in progress") : data.Reading ? (fr ? "Analyse du replay" : "Reading replay") : (fr ? "En attente d’une partie" : "Waiting for a match")) : null;
        var state = parts.Count > 0 ? string.Join(" · ", parts) : null;
        if (state?.Length > 128) state = state[..125] + "...";
        return new { details = status, state, assets = new { large_image = "chest", large_text = "Chest Counter" }, buttons = new[] { new { label = "GitHub", url = "https://github.com/Suiveurtag/chest-counter" } } };
    }

    private static async Task<Stream> Connect(CancellationToken stop)
    {
        for (int i = 0; i < 10; i++)
        {
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                try { await pipe.ConnectAsync(100, stop); return pipe; }
                catch (TimeoutException) { pipe.Dispose(); }
            }
            else
            {
                var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? Path.GetTempPath();
                foreach (var dir in new[] { runtime, Path.Combine(runtime, "app/com.discordapp.Discord"), Path.Combine(runtime, "snap.discord") })
                {
                    var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(Path.Combine(dir, $"discord-ipc-{i}")), stop); return new NetworkStream(socket, true); }
                    catch (SocketException) { socket.Dispose(); }
                }
            }
        }
        throw new IOException("Discord IPC unavailable");
    }

    private static Task Send(Stream stream, int op, object value, CancellationToken stop) => SendRaw(stream, op, JsonSerializer.Serialize(value), stop);
    private static async Task SendRaw(Stream stream, int op, string json, CancellationToken stop)
    {
        byte[] body = Encoding.UTF8.GetBytes(json), header = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(header, op);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), body.Length);
        await stream.WriteAsync(header, stop);
        await stream.WriteAsync(body, stop);
        await stream.FlushAsync(stop);
    }

    private static async Task<(int Op, string Json)> Receive(Stream stream, CancellationToken stop)
    {
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, stop);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (length is < 0 or > 1_000_000) throw new IOException("Invalid Discord IPC frame");
        byte[] body = new byte[length];
        await stream.ReadExactlyAsync(body, stop);
        return (BinaryPrimitives.ReadInt32LittleEndian(header), Encoding.UTF8.GetString(body));
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _task?.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}
