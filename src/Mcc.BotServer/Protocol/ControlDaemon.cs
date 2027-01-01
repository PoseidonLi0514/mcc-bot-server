using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcc.BotServer.Bots;

namespace Mcc.BotServer.Protocol;

internal sealed record ControlDaemonConfig
{
    public int Port { get; init; } = 25590;
    public string Token { get; init; } = string.Empty;
}

/// <summary>
/// Loopback-only JSON-lines TCP server hosting multiple headless Minecraft bots in one process.
/// </summary>
internal sealed class ControlDaemon : IAsyncDisposable
{
    private sealed class ClientConnection(TcpClient tcp) : IDisposable
    {
        public TcpClient Tcp { get; } = tcp;
        public StreamWriter Writer { get; } = new(tcp.GetStream(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public bool Authenticated { get; set; }

        public async Task SendLineAsync(string json, CancellationToken ct)
        {
            await WriteLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Writer.WriteLineAsync(json.AsMemory(), ct).ConfigureAwait(false);
            }
            finally
            {
                WriteLock.Release();
            }
        }

        public void Dispose()
        {
            Writer.Dispose();
            Tcp.Dispose();
            WriteLock.Dispose();
        }
    }

    private readonly ControlDaemonConfig _config;
    private readonly Action _requestShutdown;
    private readonly Action<string> _log;
    private readonly BotManager _bots;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _clientsGate = new();
    private readonly List<ClientConnection> _connections = [];

    private TcpListener? _listener;
    private Task? _acceptTask;
    private bool _disposed;

    public int BoundPort { get; private set; }
    public BotManager Bots => _bots;

    public ControlDaemon(ControlDaemonConfig config, Action requestShutdown, Action<string> log)
    {
        _config = config;
        _requestShutdown = requestShutdown;
        _log = log;
        _bots = new BotManager(BroadcastEvent, log);
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _config.Port);
        _listener.Start();
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _log($"[BotServer] Listening on 127.0.0.1:{BoundPort}");
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch { continue; }

            tcp.NoDelay = true;
            var conn = new ClientConnection(tcp)
            {
                Authenticated = string.IsNullOrEmpty(_config.Token),
            };

            lock (_clientsGate)
            {
                if (_disposed)
                {
                    conn.Dispose();
                    break;
                }
                _connections.Add(conn);
            }

            _ = Task.Run(() => HandleConnectionAsync(conn, ct), ct);
        }
    }

    private async Task HandleConnectionAsync(ClientConnection conn, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(conn.Tcp.GetStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                    break;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                await ProcessRequestLineAsync(conn, line, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            lock (_clientsGate)
            {
                _connections.Remove(conn);
            }
            conn.Dispose();
        }
    }

    private async Task ProcessRequestLineAsync(ClientConnection conn, string line, CancellationToken ct)
    {
        JsonObject? req;
        try
        {
            req = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException ex)
        {
            await SendErrorAsync(conn, null, $"Invalid JSON: {ex.Message}", ct).ConfigureAwait(false);
            return;
        }

        if (req is null)
        {
            await SendErrorAsync(conn, null, "Request must be a JSON object.", ct).ConfigureAwait(false);
            return;
        }

        JsonNode? id = req["id"]?.DeepClone();
        string op = req["op"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? string.Empty;

        if (!conn.Authenticated)
        {
            string provided = req["token"]?.GetValue<string>() ?? string.Empty;
            if (!string.Equals(provided, _config.Token, StringComparison.Ordinal))
            {
                await SendErrorAsync(conn, id, "Unauthorized.", ct).ConfigureAwait(false);
                return;
            }

            conn.Authenticated = true;
            if (op == "auth")
            {
                await SendOkAsync(conn, id, new JsonObject
                {
                    ["authenticated"] = true,
                    ["mode"] = "daemon",
                    ["botCount"] = _bots.Count,
                }, ct).ConfigureAwait(false);
                return;
            }
        }
        else if (!string.IsNullOrEmpty(_config.Token) && req["token"] is JsonNode reqToken)
        {
            if (!string.Equals(reqToken.GetValue<string>(), _config.Token, StringComparison.Ordinal))
            {
                await SendErrorAsync(conn, id, "Unauthorized.", ct).ConfigureAwait(false);
                return;
            }
        }

        try
        {
            JsonObject data = await ExecuteOperationAsync(op, req, ct).ConfigureAwait(false);
            await SendOkAsync(conn, id, data, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SendErrorAsync(conn, id, ex.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task<JsonObject> ExecuteOperationAsync(string op, JsonObject req, CancellationToken ct)
    {
        switch (op)
        {
            case "ping":
                return new JsonObject
                {
                    ["pong"] = true,
                    ["mode"] = "daemon",
                    ["botCount"] = _bots.Count,
                };

            case "auth":
                return new JsonObject
                {
                    ["authenticated"] = true,
                    ["mode"] = "daemon",
                    ["botCount"] = _bots.Count,
                };

            case "list_bots":
                return new JsonObject
                {
                    ["bots"] = await _bots.ListStatusesAsync(ct).ConfigureAwait(false),
                };

            case "spawn_bot":
            {
                string botName = req["bot"]?.GetValue<string>()?.Trim()
                    ?? throw new ArgumentException("Missing 'bot'.");
                string server = req["server"]?.GetValue<string>()?.Trim()
                    ?? throw new ArgumentException("Missing 'server'.");
                string? version = req["version"]?.GetValue<string>()?.Trim();
                bool autoAcceptTpa = req["autoAcceptTpa"]?.GetValue<bool>() ?? true;
                bool acceptTpahere = req["acceptTpahere"]?.GetValue<bool>() ?? autoAcceptTpa;
                int tpaDelayMs = Math.Clamp(req["tpaDelayMs"]?.GetValue<int>() ?? 0, 0, 60_000);
                bool autoReconnect = req["autoReconnect"]?.GetValue<bool>() ?? false;
                bool autoRespawn = req["autoRespawn"]?.GetValue<bool>() ?? true;

                var allowList = ReadStringArray(req["tpaAllowList"]);
                IReadOnlyList<string>? tpahereAllowList = req["tpahereAllowList"] is JsonArray
                    ? ReadStringArray(req["tpahereAllowList"])
                    : null;

                var spawnOpts = new BotSpawnOptions
                {
                    Name = botName,
                    ServerAddress = server,
                    Version = version,
                    AutoAcceptTpa = autoAcceptTpa,
                    AcceptTpahere = acceptTpahere,
                    TpaAllowList = allowList,
                    TpahereAllowList = tpahereAllowList,
                    TpaDelayMs = tpaDelayMs,
                    AutoReconnect = autoReconnect,
                    AutoRespawn = autoRespawn,
                };

                return await _bots.SpawnAsync(spawnOpts, ct).ConfigureAwait(false);
            }

            case "set_tpa_config":
            {
                bool autoAcceptTpa = req["autoAcceptTpa"]?.GetValue<bool>() ?? true;
                bool acceptTpahere = req["acceptTpahere"]?.GetValue<bool>() ?? autoAcceptTpa;
                int tpaDelayMs = Math.Clamp(req["tpaDelayMs"]?.GetValue<int>() ?? 0, 0, 60_000);
                var allowList = ReadStringArray(req["tpaAllowList"]);
                IReadOnlyList<string>? tpahereAllowList = req["tpahereAllowList"] is JsonArray
                    ? ReadStringArray(req["tpahereAllowList"])
                    : null;

                var cfg = new AutoTpAcceptConfig
                {
                    Enabled = autoAcceptTpa,
                    AcceptTpahere = acceptTpahere,
                    AllowList = allowList,
                    TpahereAllowList = tpahereAllowList,
                    DelayMs = tpaDelayMs,
                };

                string? targetBot = req["bot"]?.GetValue<string>()?.Trim();
                int updatedCount;
                if (!string.IsNullOrEmpty(targetBot))
                {
                    _bots.Require(targetBot).UpdateTpaConfig(cfg);
                    updatedCount = 1;
                }
                else
                {
                    updatedCount = _bots.UpdateTpaConfigAll(cfg);
                }

                return new JsonObject { ["updatedCount"] = updatedCount };
            }

            case "kill_bot":
            {
                string botName = req["bot"]?.GetValue<string>()?.Trim()
                    ?? throw new ArgumentException("Missing 'bot'.");
                bool killed = await _bots.KillAsync(botName).ConfigureAwait(false);
                return new JsonObject { ["bot"] = botName, ["killed"] = killed };
            }

            case "kill_all":
            {
                int count = await _bots.KillAllAsync().ConfigureAwait(false);
                return new JsonObject { ["killedCount"] = count };
            }

            case "shutdown":
            case "quit":
            {
                string? targetBot = req["bot"]?.GetValue<string>()?.Trim();
                if (!string.IsNullOrEmpty(targetBot) && op == "quit")
                {
                    bool killed = await _bots.KillAsync(targetBot, "quit").ConfigureAwait(false);
                    return new JsonObject { ["bot"] = targetBot, ["killed"] = killed };
                }

                _ = Task.Run(_requestShutdown);
                return new JsonObject { ["quitting"] = true };
            }

            default:
            {
                string botName = req["bot"]?.GetValue<string>()?.Trim() ?? string.Empty;
                BotSession session = _bots.Require(botName);
                return await session.ExecuteOpAsync(op, req, ct).ConfigureAwait(false);
            }
        }
    }

    private void BroadcastEvent(JsonObject evt)
    {
        string json = evt.ToJsonString();
        ClientConnection[] targets;
        lock (_clientsGate)
        {
            if (_disposed || _connections.Count == 0)
                return;
            targets = _connections.Where(c => c.Authenticated).ToArray();
        }

        foreach (ClientConnection conn in targets)
        {
            _ = Task.Run(async () =>
            {
                try { await conn.SendLineAsync(json, _cts.Token).ConfigureAwait(false); }
                catch { }
            });
        }
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var list = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? elem in arr)
            {
                string? item = elem?.GetValue<string>()?.Trim();
                if (!string.IsNullOrEmpty(item))
                    list.Add(item);
            }
        }
        return list;
    }

    private static Task SendOkAsync(ClientConnection conn, JsonNode? id, JsonObject data, CancellationToken ct)
    {
        var obj = new JsonObject
        {
            ["id"] = id,
            ["ok"] = true,
            ["data"] = data,
        };
        return conn.SendLineAsync(obj.ToJsonString(), ct);
    }

    private static Task SendErrorAsync(ClientConnection conn, JsonNode? id, string error, CancellationToken ct)
    {
        var obj = new JsonObject
        {
            ["id"] = id,
            ["ok"] = false,
            ["error"] = error,
        };
        return conn.SendLineAsync(obj.ToJsonString(), ct);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_clientsGate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        await _bots.DisposeAsync().ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); }
            catch { }
        }

        ClientConnection[] remaining;
        lock (_clientsGate)
        {
            remaining = [.. _connections];
            _connections.Clear();
        }

        foreach (ClientConnection conn in remaining)
            conn.Dispose();

        _cts.Dispose();
    }
}
