using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace VideoLoop.Host;

/// <summary>
/// A tiny client for mpv's JSON control socket (mpv option --input-ipc-server). The conversation is plain text:
/// one JSON object per line. We send  {"command":["get_property","time-pos"],"request_id":7}  and mpv answers
/// {"request_id":7,"error":"success","data":12.34}. mpv also sends "event" lines at any time, which we skip.
///
/// Each call opens its own short connection. That is simpler than keeping one open, and it doubles as a test:
/// a player that cannot accept a new connection and answer is not healthy.
/// </summary>
internal static class MpvIpc
{
    /// <summary>The numbers on request lines; a reply is recognised by carrying the same number back.</summary>
    private static int _nextRequestId;

    /// <summary>
    /// Ask mpv for the value of a property, for example "time-pos" (seconds into the file). Returns null when mpv
    /// says there is no value yet (the property is "unavailable" while nothing is playing). Throws if mpv does not
    /// answer in time, so the caller can count a missed check.
    /// </summary>
    public static async Task<JsonElement?> GetPropertyAsync(string socketPath, string property, TimeSpan timeout, CancellationToken cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        cts.CancelAfter(timeout);

        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
        using var stream = new NetworkStream(socket, ownsSocket: false);

        int id = Interlocked.Increment(ref _nextRequestId);
        string request = JsonSerializer.Serialize(new { command = new[] { "get_property", property }, request_id = id });
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), cts.Token);

        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            string? line = await reader.ReadLineAsync(cts.Token);
            if (line == null)
            {
                throw new IOException("mpv closed the control socket without answering.");
            }

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            // Skip events and answers to other requests.
            if (!root.TryGetProperty("request_id", out var rid) || rid.GetInt32() != id)
            {
                continue;
            }

            string error = root.TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";
            if (error == "success")
            {
                return root.TryGetProperty("data", out var data) ? data.Clone() : null;
            }

            if (error == "property unavailable")
            {
                return null;
            }

            throw new InvalidOperationException($"mpv answered '{error}' for {property}.");
        }
    }

    /// <summary>Tell mpv to quit. It is polite and lets mpv give the screen and sound device back properly.</summary>
    public static async Task QuitAsync(string socketPath, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
        using var stream = new NetworkStream(socket, ownsSocket: false);
        await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"command\":[\"quit\"]}\n"), cts.Token);
    }
}
