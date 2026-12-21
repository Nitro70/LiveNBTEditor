using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiveNBT.Tests.Fakes;

/// <summary>
/// An in-process LiveNBT agent for end-to-end tests of the real <c>MainViewModel</c> and
/// <c>WsClient</c>: a raw TCP listener doing the WebSocket handshake, then the JSON protocol over
/// typed nodes. It can play a newer agent (hello fields, <c>info</c>, error codes, roots pushes,
/// <c>too_large</c>) or an older one (<see cref="Legacy"/>), switch worlds on the same port, refuse
/// connections, kick clients, and silently drop chosen keys like the game does.
/// </summary>
public sealed class FakeAgent : IAsyncDisposable
{
    private TcpListener? _listener;
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _clients = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();

    public int Port { get; private set; }
    public string Token { get; set; } = "fake-token";
    public string? Session { get; set; } = "aaaa0001";
    public string World { get; set; } = "World A";
    public string Minecraft { get; set; } = "26.4.1";
    public bool Legacy { get; set; }
    public int WatchBudget { get; set; } = 2000;

    /// <summary>Player name to their typed-node compound.</summary>
    public Dictionary<string, JsonNode> Players { get; } = [];
    public Dictionary<string, JsonNode> Offline { get; } = [];
    public List<string> Worlds { get; } = ["minecraft:overworld", "minecraft:the_nether", "minecraft:the_end"];
    /// <summary>Player paths whose set replies ok but changes nothing (an unknown key the game drops).</summary>
    public HashSet<string> DiscardPaths { get; } = [];
    /// <summary>Every (op, root, path) received, in order.</summary>
    public ConcurrentQueue<(string Op, string? Root, string? Path)> Received { get; } = new();

    public static FakeAgent Create(params string[] players)
    {
        var a = new FakeAgent();
        foreach (string p in players.Length == 0 ? ["Steve"] : players) a.Players[p] = MakePlayer(p);
        a.Start(0);
        return a;
    }

    public static JsonNode MakePlayer(string name) => JsonNode.Parse("""
        {"t":"compound","v":{
          "Health":{"t":"float","v":17.0},
          "XpLevel":{"t":"int","v":12},
          "foodLevel":{"t":"int","v":18},
          "Score":{"t":"int","v":240},
          "Name":{"t":"string","v":"NAME"},
          "Motion":{"t":"list","v":[{"t":"double","v":"0.0"},{"t":"double","v":"-0.0784"},{"t":"double","v":"0.0"}]},
          "abilities":{"t":"compound","v":{"mayfly":{"t":"byte","v":0},"flySpeed":{"t":"float","v":0.05}}},
          "Tags":{"t":"list","v":[{"t":"string","v":"builder"}]}
        }}
        """.Replace("NAME", name))!;

    /// <summary>Listen on a port (0 = any free one). Calling again after <see cref="StopListening"/> reuses the port.</summary>
    public void Start(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port == 0 ? Port : port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        TcpListener l = _listener;
        _ = Task.Run(() => AcceptLoop(l));
    }

    /// <summary>The world closed: refuse new connections (the port is free) and drop the live ones.</summary>
    public void StopListening()
    {
        try { _listener?.Stop(); } catch { }
        _listener = null;
        KickAll();
    }

    /// <summary>Close every client abruptly, like the integrated server shutting down.</summary>
    public void KickAll()
    {
        foreach (var ws in _clients.Keys) { try { ws.Abort(); } catch { } }
        _clients.Clear();
    }

    /// <summary>Open "another world" on the same port and token: new session, fresh players.</summary>
    public void SwitchWorld(string world, string? session)
    {
        lock (_gate)
        {
            World = world;
            Session = session;
            foreach (string name in Players.Keys.ToList()) Players[name] = MakePlayer(name);
        }
    }

    public async Task LeaveAsync(string name, bool push = true)
    {
        lock (_gate) { Offline[name] = Players[name]; Players.Remove(name); }
        if (push) await PushRootsAsync();
    }

    public async Task JoinAsync(string name, bool push = true)
    {
        lock (_gate) { Players[name] = Offline.Remove(name, out var n) ? n : MakePlayer(name); }
        if (push) await PushRootsAsync();
    }

    public async Task PushRootsAsync()
    {
        if (Legacy) return;
        string json = new JsonObject { ["op"] = "roots", ["value"] = RootsValue() }.ToJsonString();
        foreach (var ws in _clients.Keys) await SendAsync(ws, json);
    }

    public string? GetScalar(string player, string path)
    {
        lock (_gate) return Walk(Players[player], path)?["v"]?.ToString();
    }

    public void SetScalar(string player, string path, string type, JsonNode value)
    {
        lock (_gate)
        {
            var (parent, key) = Parent(Players[player], path);
            ((JsonObject)parent!["v"]!)[key] = new JsonObject { ["t"] = type, ["v"] = value };
        }
    }

    public int Count(string op) => Received.Count(r => r.Op == op);

    // ================= server =================

    private async Task AcceptLoop(TcpListener listener)
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => Serve(tcp));
        }
    }

    private async Task Serve(TcpClient tcp)
    {
        using var _ = tcp;
        NetworkStream stream = tcp.GetStream();
        string request = await ReadHeaders(stream);
        Match key = Regex.Match(request, @"Sec-WebSocket-Key:\s*(\S+)", RegexOptions.IgnoreCase);
        if (!key.Success) return;
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Groups[1].Value + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] response = Encoding.ASCII.GetBytes(
            "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n");
        await stream.WriteAsync(response);
        using WebSocket ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        _clients[ws] = new SemaphoreSlim(1, 1);
        var hello = new JsonObject { ["op"] = "hello", ["protocol"] = 1, ["authRequired"] = true };
        if (!Legacy)
        {
            hello["agent"] = "0.7.0";
            hello["minecraft"] = Minecraft;
            hello["side"] = "client";
            if (Session is not null) hello["session"] = Session;
        }
        await SendAsync(ws, hello.ToJsonString());
        bool authed = false;
        var buffer = new byte[1 << 16];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer, _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
                JsonNode req = JsonNode.Parse(ms.ToArray())!;
                string reply = Handle(req, ref authed);
                await SendAsync(ws, reply);
                if (req["op"]?.GetValue<string>() == "watch" && JsonNode.Parse(reply)?["ok"]?.GetValue<bool>() == true)
                {
                    string? root = req["root"]?.GetValue<string>(), path = req["path"]?.GetValue<string>();
                    JsonNode? cur;
                    lock (_gate) cur = TryRoot(root) is { } n ? Walk(n, path ?? "")?.DeepClone() : null;
                    await SendAsync(ws, new JsonObject { ["op"] = "update", ["root"] = root, ["path"] = path, ["value"] = cur }.ToJsonString());
                }
            }
        }
        catch { /* client gone or kicked */ }
        finally { _clients.TryRemove(ws, out SemaphoreSlim? _); }
    }

    private static async Task<string> ReadHeaders(NetworkStream stream)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (!sb.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            int n = await stream.ReadAsync(one);
            if (n == 0) break;
            sb.Append((char)one[0]);
        }
        return sb.ToString();
    }

    private async Task SendAsync(WebSocket ws, string json)
    {
        if (!_clients.TryGetValue(ws, out var gate)) gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        try { await ws.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, CancellationToken.None); }
        catch { }
        finally { gate.Release(); }
    }

    private JsonObject RootsValue()
    {
        lock (_gate)
            return new JsonObject
            {
                ["players"] = new JsonArray(Players.Keys.Select(k => (JsonNode)k).ToArray()),
                ["worlds"] = new JsonArray(Worlds.Select(k => (JsonNode)k).ToArray()),
            };
    }

    private string Handle(JsonNode req, ref bool authed)
    {
        long? id = req["id"]?.GetValue<long>();
        string op = req["op"]?.GetValue<string>() ?? "";
        string? root = req["root"]?.GetValue<string>();
        string path = req["path"]?.GetValue<string>() ?? "";
        JsonNode? value = req["value"];
        Received.Enqueue((op, root, path));

        JsonObject Ok(JsonNode? v = null)
        {
            var m = new JsonObject { ["id"] = id, ["ok"] = true };
            if (v is not null) m["value"] = v;
            return m;
        }
        JsonObject Err(string text, string code)
        {
            var m = new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = text };
            if (!Legacy) m["code"] = code;
            return m;
        }

        lock (_gate)
        {
            if (op == "auth")
            {
                authed = req["token"]?.GetValue<string>() == Token;
                return (authed ? Ok() : Err("bad token", "bad_token")).ToJsonString();
            }
            if (!authed) return Err("not authenticated", "not_authenticated").ToJsonString();
            switch (op)
            {
                case "info" when !Legacy:
                    return Ok(new JsonObject
                    {
                        ["world"] = World, ["session"] = Session, ["agent"] = "0.7.0", ["minecraft"] = Minecraft,
                        ["side"] = "client", ["players"] = Players.Count, ["maxPlayers"] = 8, ["paused"] = false,
                    }).ToJsonString();
                case "roots": return Ok(RootsValue()).ToJsonString();
                case "registry": return Ok(new JsonObject { ["items"] = new JsonArray(), ["enchantments"] = new JsonArray() }).ToJsonString();
                case "unwatch": return Ok().ToJsonString();
            }
            JsonNode? rootNode = TryRoot(root);
            if (rootNode is null)
            {
                string name = root?[(root.IndexOf(':') + 1)..] ?? "";
                return (Offline.ContainsKey(name) ? Err($"player not online: {name}", "player_offline") : Err($"no such root: {root}", "no_such_root")).ToJsonString();
            }
            switch (op)
            {
                case "get":
                    return Walk(rootNode, path) is { } hit ? Ok(hit.DeepClone()).ToJsonString() : Err($"no such path: {path}", "no_such_path").ToJsonString();
                case "set":
                {
                    if (DiscardPaths.Contains(path)) return Ok().ToJsonString();
                    var (parent, key) = Parent(rootNode, path);
                    if (parent is null) return Err($"no such path: {path}", "no_such_path").ToJsonString();
                    if (parent["t"]!.GetValue<string>() == "list")
                    {
                        var arr = (JsonArray)parent["v"]!;
                        int i = int.Parse(key);
                        if (i == arr.Count) arr.Add(value!.DeepClone()); else arr[i] = value!.DeepClone();
                    }
                    else ((JsonObject)parent["v"]!)[key] = value!.DeepClone();
                    return Ok().ToJsonString();
                }
                case "add":
                {
                    if (Walk(rootNode, path) is { } target && target["t"]!.GetValue<string>() == "list")
                    {
                        ((JsonArray)target["v"]!).Add(value!.DeepClone());
                        return Ok().ToJsonString();
                    }
                    var (parent, key) = Parent(rootNode, path);
                    if (parent is null) return Err($"no such path: {path}", "no_such_path").ToJsonString();
                    var obj = (JsonObject)parent["v"]!;
                    if (obj.ContainsKey(key)) return Err($"key exists: {path}", "bad_value").ToJsonString();
                    obj[key] = value!.DeepClone();
                    return Ok().ToJsonString();
                }
                case "delete":
                {
                    var (parent, key) = Parent(rootNode, path);
                    if (parent is null || Walk(rootNode, path) is null) return Err($"no such path: {path}", "no_such_path").ToJsonString();
                    if (parent["t"]!.GetValue<string>() == "list") ((JsonArray)parent["v"]!).RemoveAt(int.Parse(key));
                    else ((JsonObject)parent["v"]!).Remove(key);
                    return Ok().ToJsonString();
                }
                case "watch":
                {
                    JsonNode? target = Walk(rootNode, path);
                    if (target is null) return Err($"no such path: {path}", "no_such_path").ToJsonString();
                    if (!Legacy && CountNodes(target) > WatchBudget)
                        return Err($"{path} is too big to watch live", "too_large").ToJsonString();
                    return Ok().ToJsonString();
                }
            }
            return Err($"unknown op: {op}", "unsupported").ToJsonString();
        }
    }

    private JsonNode? TryRoot(string? root)
    {
        if (root is null) return null;
        if (root.StartsWith("player:", StringComparison.Ordinal) && Players.TryGetValue(root[7..], out var p)) return p;
        return null;
    }

    private static readonly Regex Seg = new(@"([^.\[\]]+)|\[(\d+)\]");

    private static List<string> Segments(string path) =>
        Seg.Matches(path).Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToList();

    private static JsonNode? Walk(JsonNode node, string path)
    {
        JsonNode? cur = node;
        foreach (string s in Segments(path))
        {
            if (cur is null) return null;
            string t = cur["t"]!.GetValue<string>();
            if (t == "compound") cur = ((JsonObject)cur["v"]!)[s];
            else if (t == "list" && int.TryParse(s, out int i) && i < ((JsonArray)cur["v"]!).Count) cur = ((JsonArray)cur["v"]!)[i];
            else return null;
        }
        return cur;
    }

    private static (JsonNode? Parent, string Key) Parent(JsonNode root, string path)
    {
        var segs = Segments(path);
        if (segs.Count == 0) return (null, "");
        string parentPath = string.Join(".", segs.Take(segs.Count - 1));
        // list indexes are re-joined as dotted names; Walk accepts both shapes for this fake
        return (Walk(root, parentPath), segs[^1]);
    }

    private static int CountNodes(JsonNode n)
    {
        int c = 1;
        if (n["v"] is JsonObject o) foreach (var (_, v) in o) c += v is null ? 0 : CountNodes(v);
        else if (n["v"] is JsonArray a) foreach (var v in a) c += v is JsonObject ? CountNodes(v) : 1;
        return c;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        StopListening();
        await Task.Delay(50);
    }
}

/// <summary>Accepts TCP connections and never answers: a firewall that drops the handshake (A22).</summary>
public sealed class SilentListener : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _held = [];
    public int Port { get; }

    public SilentListener()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try { lock (_held) _held.Add(_listener.AcceptTcpClient()); }
                catch { return; }
                await Task.Yield();
            }
        });
    }

    public void Dispose()
    {
        try { _listener.Stop(); } catch { }
        lock (_held) foreach (var c in _held) c.Dispose();
    }
}
