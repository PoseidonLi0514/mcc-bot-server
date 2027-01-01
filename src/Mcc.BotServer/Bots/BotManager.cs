using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Umpk.Data.Java;
using Umpk.Game.Registries;

namespace Mcc.BotServer.Bots;

/// <summary>
/// Immutable per-protocol static game data shared across all bots in the single-process daemon.
/// </summary>
internal sealed record SharedProtocolData(
    int Protocol,
    RegistryAccess Registries,
    IBlockShapeSource BlockShapes,
    IBlockInteractionSource BlockInteractions,
    IEntityGeometrySource EntityGeometry);

/// <summary>
/// Multi-bot registry owning all live <see cref="BotSession"/> instances and the shared
/// per-protocol <see cref="JavaGameData"/> cache.
/// </summary>
internal sealed class BotManager : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, BotSession> _bots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<int, SharedProtocolData> _protocolCache = new();
    private readonly Action<JsonObject> _emitEvent;
    private readonly Action<string> _log;

    public BotManager(Action<JsonObject> emitEvent, Action<string> log)
    {
        _emitEvent = emitEvent;
        _log = log;
    }

    public int Count => _bots.Count;

    public SharedProtocolData GetProtocolData(int protocol)
    {
        return _protocolCache.GetOrAdd(protocol, static p => new SharedProtocolData(
            p,
            JavaGameData.Registries(p),
            JavaGameData.BlockShapes(p),
            JavaGameData.BlockInteractionData(p),
            JavaGameData.EntityGeometryData(p)));
    }

    public BotSession? TryGet(string name)
    {
        return _bots.TryGetValue(name.Trim(), out BotSession? session) ? session : null;
    }

    public BotSession Require(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Missing 'bot' name.");
        return TryGet(name) ?? throw new KeyNotFoundException($"Bot '{name}' is not running.");
    }

    public async Task<JsonObject> SpawnAsync(BotSpawnOptions options, CancellationToken ct)
    {
        string name = options.Name.Trim();
        if (name.Length is < 1 or > 16)
            throw new ArgumentException("Bot name must be 1..16 characters.");

        if (_bots.TryGetValue(name, out BotSession? existing))
        {
            return await existing.BuildStatusAsync(ct).ConfigureAwait(false);
        }

        var session = new BotSession(options with { Name = name }, GetProtocolData, _emitEvent, _log);
        if (!_bots.TryAdd(name, session))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            BotSession raceExisting = Require(name);
            return await raceExisting.BuildStatusAsync(ct).ConfigureAwait(false);
        }

        try
        {
            session.Start();
            _log($"[Daemon] Spawned bot '{name}' -> {options.ServerAddress}");
            return await session.BuildStatusAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _bots.TryRemove(name, out _);
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<bool> KillAsync(string name, string reason = "killed")
    {
        if (!_bots.TryRemove(name.Trim(), out BotSession? session))
            return false;

        await session.DisposeAsync().ConfigureAwait(false);
        _log($"[Daemon] Removed bot '{session.Name}' ({reason})");
        _emitEvent(new JsonObject
        {
            ["event"] = "bot_removed",
            ["bot"] = session.Name,
            ["reason"] = reason,
        });
        return true;
    }

    public async Task<int> KillAllAsync(string reason = "kill_all")
    {
        string[] names = [.. _bots.Keys];
        int removed = 0;
        foreach (string name in names)
        {
            if (await KillAsync(name, reason).ConfigureAwait(false))
                removed++;
        }
        return removed;
    }

    public int UpdateTpaConfigAll(AutoTpAcceptConfig config)
    {
        int updated = 0;
        foreach (BotSession session in _bots.Values)
        {
            session.UpdateTpaConfig(config);
            updated++;
        }
        return updated;
    }

    public async Task<JsonArray> ListStatusesAsync(CancellationToken ct)
    {
        var arr = new JsonArray();
        foreach (BotSession session in _bots.Values)
        {
            arr.Add((JsonNode)await session.BuildStatusAsync(ct).ConfigureAwait(false));
        }
        return arr;
    }

    public async ValueTask DisposeAsync()
    {
        await KillAllAsync("shutdown").ConfigureAwait(false);
    }
}
