using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace Glowcam.Server;

/// <summary>
/// WebRTC signaling relay: a C# port of server.js with the same JSON protocol,
/// so public/js/*.js works unchanged against either server.
///
/// Client → server: hello, info, watch, unwatch, signal, control
/// Server → client: welcome, error, cameras, viewers, viewer-join, peer-left, signal, control
/// (see server.js for the full description of each message)
/// </summary>
public sealed class SignalingHub
{
    private const int MaxMessageBytes = 64 * 1024;
    private const int MaxNameLength = 40;

    private sealed class Client
    {
        public required string Id { get; init; }
        public required WebSocket Socket { get; init; }
        public string? Role;            // null until 'hello' succeeds
        public string Name = "";
        public JsonNode Info = new JsonObject();
        public string? Watching;        // viewer: id of the watched camera
        /// <summary>Outgoing messages, sent in order by one loop per client.</summary>
        public Channel<string> Outbox { get; } = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    }

    private readonly AppConfig _config;
    private readonly ConcurrentDictionary<string, Client> _clients = new();
    /// <summary>Guards pairing state (Role/Watching) across clients.</summary>
    private readonly Lock _gate = new();

    /// <summary>Raised (on a pool thread) when cameras/viewers connect, leave or change.</summary>
    public event Action? StateChanged;

    public SignalingHub(AppConfig config) => _config = config;

    /// <summary>Snapshot for the tray tooltip.</summary>
    public (int Cameras, int Viewers) Counts
    {
        get
        {
            lock (_gate)
                return (_clients.Values.Count(c => c.Role == "camera"), _clients.Values.Count(c => c.Role == "viewer"));
        }
    }

    // ─── Connection lifecycle ───────────────────────────────────────────────

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var client = new Client { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Socket = socket };
        _clients[client.Id] = client;

        var sender = SendLoopAsync(client);
        try
        {
            await ReceiveLoopAsync(client, context.RequestAborted);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // Connection dropped (phone locked, Wi-Fi lost…). Cleanup below.
        }
        finally
        {
            Remove(client);
            client.Outbox.Writer.TryComplete();
            await sender;
        }
    }

    private async Task ReceiveLoopAsync(Client client, CancellationToken cancel)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (client.Socket.State == WebSocketState.Open)
        {
            var result = await client.Socket.ReceiveAsync(buffer, cancel);
            if (result.MessageType == WebSocketMessageType.Close) break;

            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes)
            {
                await client.Socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "too big", cancel);
                break;
            }
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Text)
            {
                JsonNode? msg = null;
                try { msg = JsonNode.Parse(message.GetBuffer().AsSpan(0, (int)message.Length)); }
                catch (JsonException) { /* ignore malformed frames, like the Node server */ }
                if (msg is JsonObject obj) Handle(client, obj);
            }
            message.SetLength(0);
        }
    }

    private static async Task SendLoopAsync(Client client)
    {
        try
        {
            await foreach (var text in client.Outbox.Reader.ReadAllAsync())
            {
                if (client.Socket.State != WebSocketState.Open) break;
                await client.Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
            }
        }
        catch (WebSocketException) { /* peer gone */ }
    }

    private static void Send(Client client, object message) =>
        client.Outbox.Writer.TryWrite(message is JsonNode node ? node.ToJsonString() : JsonSerializer.Serialize(message));

    // ─── Messages ───────────────────────────────────────────────────────────

    private void Handle(Client client, JsonObject msg)
    {
        var type = Str(msg["type"]);
        if (type is null) return;

        bool changed = false;
        lock (_gate)
        {
            if (client.Role is null)
            {
                if (type == "hello") changed = HandleHello(client, msg);
            }
            else
            {
                changed = type switch
                {
                    "info" => HandleInfo(client, msg),
                    "watch" => HandleWatch(client, msg),
                    "unwatch" => HandleUnwatch(client),
                    "signal" => Relay(client, msg),
                    "control" => Control(client, msg),
                    _ => false, // unknown types ignored so older clients keep working
                };
            }
            if (changed) BroadcastStateLocked();
        }
        if (changed) StateChanged?.Invoke();
    }

    private bool HandleHello(Client client, JsonObject msg)
    {
        var role = Str(msg["role"]);
        if (role is not ("camera" or "viewer"))
        {
            Send(client, new { type = "error", code = "bad-role", message = "Unknown role." });
            _ = client.Socket.CloseAsync((WebSocketCloseStatus)4000, "bad role", CancellationToken.None);
            return false;
        }
        if (_config.Pin.Length > 0 && !PinMatches(Str(msg["pin"])))
        {
            Send(client, new { type = "error", code = "bad-pin", message = "Wrong or missing PIN." });
            _ = client.Socket.CloseAsync((WebSocketCloseStatus)4001, "bad pin", CancellationToken.None);
            return false;
        }

        client.Role = role;
        var name = Truncate(Str(msg["name"]) ?? "");
        client.Name = name.Length > 0 ? name : role == "camera" ? "Phone" : "Viewer";
        object[] ice = _config.Stun is null ? [] : [new { urls = _config.Stun }];
        Send(client, new { type = "welcome", id = client.Id, role, iceServers = ice });
        return true;
    }

    private static bool HandleInfo(Client client, JsonObject msg)
    {
        if (client.Role != "camera" || msg["info"] is not JsonObject info) return false;
        if (info.ToJsonString().Length > 2048) return false;
        client.Info = info.DeepClone();
        var name = Str(info["name"])?.Trim();
        if (!string.IsNullOrEmpty(name)) client.Name = Truncate(name);
        return true;
    }

    private bool HandleWatch(Client client, JsonObject msg)
    {
        if (client.Role != "viewer") return false;
        var cameraId = Str(msg["cameraId"]);
        if (cameraId is null || !_clients.TryGetValue(cameraId, out var camera) || camera.Role != "camera")
        {
            Send(client, new { type = "error", code = "no-camera", message = "That camera is not connected." });
            return false;
        }
        // Switching cameras releases the old one; re-watching the same one
        // makes it build a fresh connection.
        if (client.Watching is not null && client.Watching != camera.Id) StopWatchingLocked(client);
        client.Watching = camera.Id;
        Send(camera, new { type = "viewer-join", viewerId = client.Id });
        return true;
    }

    private bool HandleUnwatch(Client client)
    {
        if (client.Role != "viewer") return false;
        StopWatchingLocked(client);
        return true;
    }

    private bool Relay(Client client, JsonObject msg)
    {
        var to = Str(msg["to"]);
        if (to is null || !_clients.TryGetValue(to, out var peer) || !ArePaired(client, peer)) return false;
        if (msg["data"] is not JsonObject data) return false;
        Send(peer, new JsonObject { ["type"] = "signal", ["from"] = client.Id, ["data"] = data.DeepClone() });
        return false;
    }

    private bool Control(Client client, JsonObject msg)
    {
        if (client.Role != "viewer" || client.Watching is null) return false;
        if (!_clients.TryGetValue(client.Watching, out var camera) || msg["action"] is not JsonValue action) return false;
        Send(camera, new JsonObject
        {
            ["type"] = "control",
            ["from"] = client.Id,
            ["action"] = action.DeepClone(),
            ["value"] = msg["value"]?.DeepClone(),
        });
        return false;
    }

    // ─── Pairing helpers (call with _gate held) ─────────────────────────────

    private static bool ArePaired(Client a, Client b) =>
        (a.Role == "camera" && b.Role == "viewer" && b.Watching == a.Id) ||
        (a.Role == "viewer" && b.Role == "camera" && a.Watching == b.Id);

    private IEnumerable<Client> ViewersOf(string cameraId) =>
        _clients.Values.Where(c => c.Role == "viewer" && c.Watching == cameraId);

    private void StopWatchingLocked(Client viewer)
    {
        if (viewer.Watching is null) return;
        if (_clients.TryGetValue(viewer.Watching, out var camera)) Send(camera, new { type = "peer-left", id = viewer.Id });
        viewer.Watching = null;
    }

    private void BroadcastStateLocked()
    {
        var cameras = new JsonArray(_clients.Values
            .Where(c => c.Role == "camera")
            .Select(c => (JsonNode)new JsonObject
            {
                ["id"] = c.Id,
                ["name"] = c.Name,
                ["info"] = c.Info.DeepClone(),
                ["viewers"] = ViewersOf(c.Id).Count(),
            })
            .ToArray());
        var cameraList = new JsonObject { ["type"] = "cameras", ["cameras"] = cameras }.ToJsonString();

        foreach (var c in _clients.Values)
        {
            if (c.Role == "viewer") c.Outbox.Writer.TryWrite(cameraList);
            else if (c.Role == "camera") Send(c, new { type = "viewers", count = ViewersOf(c.Id).Count() });
        }
    }

    private void Remove(Client client)
    {
        lock (_gate)
        {
            if (!_clients.TryRemove(client.Id, out _)) return;
            if (client.Role == "camera")
            {
                foreach (var viewer in ViewersOf(client.Id).ToList())
                {
                    viewer.Watching = null;
                    Send(viewer, new { type = "peer-left", id = client.Id });
                }
            }
            else if (client.Role == "viewer")
            {
                StopWatchingLocked(client);
            }
            BroadcastStateLocked();
        }
        StateChanged?.Invoke();
    }

    private bool PinMatches(string? candidate)
    {
        // Hash both so the comparison is constant-time regardless of length.
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(candidate ?? ""));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(_config.Pin));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>A JSON value as a string, or null if it is missing or not a string.</summary>
    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    private static string Truncate(string s) => s.Length > MaxNameLength ? s[..MaxNameLength] : s;
}
