using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.RegularExpressions;

namespace LiveNBT.App.Services;

/// <summary>The one thing a message offers to do about the problem.</summary>
public enum ErrorAction { None, FixToken, Reconnect, RefreshRoots, RefreshTree, CopyDiagnostics, OpenConnection }

/// <summary>A plain-language message, the action that fixes it, and the raw text for Details.</summary>
public sealed record FriendlyError(string Message, ErrorAction Action, string? Raw, string? Code)
{
    public string? ActionText => Action switch
    {
        ErrorAction.FixToken => "Fix token",
        ErrorAction.Reconnect => "Reconnect",
        ErrorAction.RefreshRoots => "Refresh list",
        ErrorAction.RefreshTree => "Refresh",
        ErrorAction.CopyDiagnostics => "Copy details",
        ErrorAction.OpenConnection => "Connection",
        _ => null,
    };
}

/// <summary>Why a connect attempt failed, which decides whether to keep retrying.</summary>
public enum ConnectFailure { Refused, Timeout, Auth, Closed, Cancelled, NotFound, Other }

/// <summary>A classified connect failure from <see cref="WsClient.ConnectAsync"/>.</summary>
public sealed class ConnectException(ConnectFailure kind, string message, string? code = null, Exception? inner = null)
    : Exception(message, inner)
{
    public ConnectFailure Kind { get; } = kind;
    /// <summary>The agent's error code for an auth failure (<c>bad_token</c>), when it sent one.</summary>
    public string? Code { get; } = code;
}

/// <summary>
/// Maps agent error codes (newer agents) and the raw texts older agents and .NET produce to one
/// plain sentence plus an action. The raw text is kept for the Details / diagnostics view.
/// </summary>
public static class FriendlyErrors
{
    private static readonly Regex PlayerOffline = new(@"player (?:not online|is offline|offline)[: ]+(\S+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A failed reply: code first, then known texts, then the agent's own words.</summary>
    public static FriendlyError FromReply(string? code, string? error)
    {
        string raw = error ?? "";
        code ??= CodeFromText(raw);
        return code switch
        {
            "bad_token" => new("This game uses a different access key. Click Fix token to update it.", ErrorAction.FixToken, raw, code),
            "not_authenticated" => new("LiveNBT lost its sign-in with the game. Reconnecting fixes it.", ErrorAction.Reconnect, raw, code),
            "player_offline" => new($"{PlayerName(raw) ?? "That player"} is not in the game right now.", ErrorAction.RefreshRoots, raw, code),
            "no_such_root" => new("That player or world is not in the game any more.", ErrorAction.RefreshRoots, raw, code),
            "no_such_path" => new("That tag is not there any more. The game may have removed it; the tree refreshes by itself.", ErrorAction.RefreshTree, raw, code),
            "read_only" => new("This value is read-only. Minecraft does not let it be changed here.", ErrorAction.None, raw, code),
            "unsupported" => new("The LiveNBT agent in this game does not support that yet. Updating the agent adds it.", ErrorAction.None, raw, code),
            "too_large" => new("That is too big to watch live. Watch a smaller part of it, for example one value.", ErrorAction.None, raw, code),
            "busy" => new("Minecraft is busy (loading or saving). Try again in a moment.", ErrorAction.None, raw, code),
            "bad_value" => new(raw.Length > 0 ? $"Minecraft refused that value: {Sentence(raw)}" : "Minecraft refused that value.", ErrorAction.None, raw, code),
            "internal" => new("Something went wrong inside the game's LiveNBT agent. Copy the details for a bug report.", ErrorAction.CopyDiagnostics, raw, code),
            _ => new(raw.Length > 0 ? Sentence(raw) : "The game refused that.", ErrorAction.None, raw, code),
        };
    }

    /// <summary>A thrown exception from a request or a connect attempt.</summary>
    public static FriendlyError FromException(Exception e)
    {
        string raw = e.Message;
        if (e is ConnectException ce)
        {
            return ce.Kind switch
            {
                ConnectFailure.Auth => FromReply(ce.Code ?? "bad_token", raw),
                ConnectFailure.Refused => new("Minecraft is not accepting connections yet. Open a world, or check the game was started with LiveNBT.", ErrorAction.None, raw, null),
                ConnectFailure.Timeout => new("Minecraft did not answer in time. Check the address and port, and that a firewall is not blocking it.", ErrorAction.Reconnect, raw, null),
                ConnectFailure.NotFound => new("That server address could not be found. Check the host name in the profile.", ErrorAction.OpenConnection, raw, null),
                ConnectFailure.Cancelled => new("Connecting was cancelled.", ErrorAction.None, raw, null),
                ConnectFailure.Closed => new("The game closed the connection while signing in. It may be switching worlds; LiveNBT tries again.", ErrorAction.Reconnect, raw, null),
                _ => new(Sentence(raw), ErrorAction.Reconnect, raw, null),
            };
        }
        if (e is TimeoutException)
            return new("Minecraft did not answer in time. If the game is paused or loading, wait a moment and try again.", ErrorAction.None, raw, null);
        if (e is InvalidOperationException && raw is "not connected" or "disposed" or "connection lost" or "closed by server")
            return new("Not connected to the game right now. It reconnects by itself when it can.", ErrorAction.Reconnect, raw, null);
        return new(Sentence(raw), ErrorAction.None, raw, null);
    }

    /// <summary>Classify a low-level connect exception (socket, WebSocket handshake).</summary>
    public static ConnectFailure Classify(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is SocketException se)
                return se.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused => ConnectFailure.Refused,
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => ConnectFailure.NotFound,
                    SocketError.TimedOut => ConnectFailure.Timeout,
                    _ => ConnectFailure.Other,
                };
            if (x is WebSocketException { WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely }) return ConnectFailure.Closed;
        }
        string m = e.Message;
        if (m.Contains("actively refused", StringComparison.OrdinalIgnoreCase) || m.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase))
            return ConnectFailure.Refused;
        return ConnectFailure.Other;
    }

    /// <summary>The code an older agent's text corresponds to, or null.</summary>
    public static string? CodeFromText(string text)
    {
        if (text.Length == 0) return null;
        string t = text.ToLowerInvariant();
        if (t.Contains("bad token")) return "bad_token";
        if (t.Contains("not authenticated")) return "not_authenticated";
        if (PlayerOffline.IsMatch(text)) return "player_offline";
        if (t.StartsWith("no such root")) return "no_such_root";
        if (t.StartsWith("no such path") || t.Contains("no such path:")) return "no_such_path";
        if (t.Contains("not editable") || t.Contains("not supported on world roots") || t.Contains("read-only") || t.Contains("read only"))
            return "read_only";
        if (t.StartsWith("unknown op")) return "unsupported";
        return null;
    }

    /// <summary>Hint for typed values the parser refused: a decimal comma, an out-of-range number.</summary>
    public static string ParseHint(LiveNBT.Protocol.NbtType type, string input, string parserError)
    {
        string trimmed = input.Trim();
        if (type is LiveNBT.Protocol.NbtType.Float or LiveNBT.Protocol.NbtType.Double && trimmed.Contains(',')
            && double.TryParse(trimmed.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _))
            return $"Use a dot for decimals, for example {trimmed.Replace(',', '.')}";
        return type switch
        {
            LiveNBT.Protocol.NbtType.Byte => "A byte is a whole number from -128 to 127 (or true / false).",
            LiveNBT.Protocol.NbtType.Short => "A short is a whole number from -32768 to 32767.",
            LiveNBT.Protocol.NbtType.Int => "An int is a whole number from -2147483648 to 2147483647.",
            LiveNBT.Protocol.NbtType.Long => "A long is a whole number from -9223372036854775808 to 9223372036854775807.",
            LiveNBT.Protocol.NbtType.Float => "A float is a number like 1.5 (dot for decimals).",
            LiveNBT.Protocol.NbtType.Double => "A double is a number like 1.5 (dot for decimals).",
            _ => Sentence(parserError),
        };
    }

    private static string? PlayerName(string raw) => PlayerOffline.Match(raw) is { Success: true } m ? m.Groups[1].Value.TrimEnd('.', ',') : null;

    /// <summary>Capitalised, with a full stop: the agent's text read as a sentence.</summary>
    public static string Sentence(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0) return raw;
        raw = char.ToUpperInvariant(raw[0]) + raw[1..];
        return raw.EndsWith('.') || raw.EndsWith('!') || raw.EndsWith('?') ? raw : raw + ".";
    }
}
