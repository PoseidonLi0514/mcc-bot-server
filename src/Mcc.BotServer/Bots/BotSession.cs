using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mcc.BotServer.Protocol;
using Umpk;
using Umpk.Client;
using Umpk.Client.Actions;
using Umpk.Client.Events;
using Umpk.Client.Snapshots;
using Umpk.Data.Java;
using Umpk.Game.Inventory;
using Umpk.Geometry;
using Umpk.Protocol.Java;

namespace Mcc.BotServer.Bots;

internal sealed record BotSpawnOptions
{
    public required string Name { get; init; }
    public required string ServerAddress { get; init; }
    public string? Version { get; init; }
    public bool AutoAcceptTpa { get; init; } = true;
    public bool AcceptTpahere { get; init; } = true;
    public IReadOnlyList<string> TpaAllowList { get; init; } = [];
    public IReadOnlyList<string>? TpahereAllowList { get; init; }
    public int TpaDelayMs { get; init; }
    public bool AutoReconnect { get; init; }
    public bool AutoRespawn { get; init; } = true;
}

/// <summary>
/// Manages one headless Minecraft bot inside the shared multi-bot daemon:
/// supervised <see cref="UmpkClient"/> connection, Carpet action pack, AutoTpAccept,
/// auto-respawn, player inventory, and open container (<c>/enderchest</c>) sessions.
/// </summary>
internal sealed class BotSession : IAsyncDisposable
{
    private readonly BotSpawnOptions _options;
    private readonly Func<int, SharedProtocolData> _getProtocolData;
    private readonly Action<JsonObject> _emitEvent;
    private readonly Action<string> _log;
    private readonly CarpetActionPack _actionPack;
    private readonly AutoTpAccept _autoTpAccept;
    private readonly UmpkClientSupervisor _supervisor;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _subGate = new();
    private readonly List<IDisposable> _sessionSubs = [];

    private Task? _startTask;
    private TaskCompletionSource<int>? _containerOpenedWaiter;
    private TaskCompletionSource<bool>? _containerContentWaiter;
    private int _waitingContentWindowId;
    private int _respawnInFlight;
    private string _lastRespawn = "none";
    private string _lastError = string.Empty;
    private bool _disposed;

    public string Name => _options.Name;
    public string ServerAddress => _options.ServerAddress;

    public BotSession(
        BotSpawnOptions options,
        Func<int, SharedProtocolData> getProtocolData,
        Action<JsonObject> emitEvent,
        Action<string> log)
    {
        _options = options;
        _getProtocolData = getProtocolData;
        _emitEvent = emitEvent;
        _log = log;

        var factory = new DelegateClientSessionFactory(CreateClientForAttemptAsync);
        var supOptions = new ClientSupervisorOptions
        {
            ReconnectPolicy = options.AutoReconnect
                ? new FixedReconnectPolicyProvider(new ReconnectPolicy
                {
                    MaxAttempts = -1,
                    InitialDelay = TimeSpan.FromSeconds(3),
                    BackoffFactor = 1.5,
                    MaxDelay = TimeSpan.FromSeconds(30),
                })
                : null,
            FollowServerTransfers = true,
        };

        _supervisor = new UmpkClientSupervisor(factory, supOptions);
        _supervisor.StatusChanged += OnSupervisorStatusChanged;
        _actionPack = new CarpetActionPack(() => _supervisor.Client, _getProtocolData);
        _autoTpAccept = new AutoTpAccept(
            new AutoTpAcceptConfig
            {
                Enabled = options.AutoAcceptTpa,
                AcceptTpahere = options.AcceptTpahere,
                AllowList = options.TpaAllowList,
                TpahereAllowList = options.TpahereAllowList,
                DelayMs = options.TpaDelayMs,
            },
            SendChatOrCommandAsync,
            msg => _log($"[{options.Name}] {msg}"));
    }

    public void UpdateTpaConfig(AutoTpAcceptConfig config)
    {
        _autoTpAccept.UpdateConfig(config);
    }

    public void Start()
    {
        if (!ServerEndpoint.TryParse(_options.ServerAddress, out ServerEndpoint? endpoint) || endpoint is null)
            throw new ArgumentException($"Invalid server address '{_options.ServerAddress}'.");

        EmitStatus("Connecting", $"Connecting to {endpoint}");
        _startTask = Task.Run(async () =>
        {
            try
            {
                await _supervisor.StartAsync(endpoint, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _log($"[{Name}] Connection failed: {ex.Message}");
                EmitStatus("Disconnected", ex.Message);
            }
        }, _cts.Token);
    }

    private async ValueTask<UmpkClient> CreateClientForAttemptAsync(SessionAttempt attempt, CancellationToken ct)
    {
        JavaVersion version = await ResolveVersionAsync(attempt.Endpoint, ct).ConfigureAwait(false);
        SharedProtocolData data = _getProtocolData(version.Version.Protocol);

        UmpkClient client = new UmpkClientBuilder()
            .UseVersion(version)
            .UseProfile(CreateOfflineProfile(_options.Name))
            .UseStaticRegistries(data.Registries)
            .UseBlockShapes(data.BlockShapes)
            .ConfigureFeatures(f =>
            {
                f.Terrain = true;
                f.Entities = true;
                f.Inventory = true;
                f.Physics = true;
                f.Pathfinding = false;
            })
            .ConfigureOptions(o =>
            {
                o.AutoKeepAlive = true;
                o.AutoSendPosition = true;
                o.ClientBrand = "vanilla";
            })
            .Build();

        AttachClientSubscriptions(client);
        return client;
    }

    private async Task<JavaVersion> ResolveVersionAsync(ServerEndpoint endpoint, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.Version)
            && JavaVersions.TryGetByName(_options.Version.Trim(), out JavaVersion? pinned)
            && pinned is not null)
        {
            return pinned;
        }

        var negotiator = new ServerVersionNegotiator();
        VersionNegotiation result = await negotiator.DetectAsync(
            endpoint,
            new JavaStatusOptions { Timeout = TimeSpan.FromSeconds(8) },
            ct).ConfigureAwait(false);

        if (result.Succeeded && result.Version is not null)
            return result.Version;

        throw new InvalidOperationException(
            $"Failed to negotiate server protocol version for {endpoint}: {result.Failure} {result.Fault?.Message}".Trim());
    }

    private void AttachClientSubscriptions(UmpkClient client)
    {
        lock (_subGate)
        {
            DisposeSessionSubscriptionsLocked();
            if (_disposed)
                return;

            _sessionSubs.Add(client.Events.Subscribe<ChatMessageReceived>(msg => _autoTpAccept.HandleMessage(msg)));

            _sessionSubs.Add(client.Events.Subscribe<Died>(_evt =>
            {
                if (_options.AutoRespawn)
                    _ = TryAutoRespawnAsync(client, "died");
            }));

            _sessionSubs.Add(client.Events.Subscribe<HealthChanged>(e =>
            {
                _actionPack.NotifyFoodChanged(e.Food);
                if (e.Health <= 0f && _options.AutoRespawn)
                    _ = TryAutoRespawnAsync(client, "health_zero");
            }));

            _sessionSubs.Add(client.Events.Subscribe<Respawned>(_evt =>
            {
                _ = _actionPack.OnSessionResetAsync();
                _lastRespawn = "respawned";
                _log($"[{Name}] Respawned.");
            }));

            _sessionSubs.Add(client.Events.Subscribe<ContainerOpened>(e =>
            {
                TaskCompletionSource<int>? waiter;
                lock (_subGate)
                {
                    waiter = _containerOpenedWaiter;
                    _waitingContentWindowId = e.WindowId;
                }
                waiter?.TrySetResult(e.WindowId);

                _emitEvent(new JsonObject
                {
                    ["event"] = "container_opened",
                    ["bot"] = Name,
                    ["windowId"] = e.WindowId,
                });
            }));

            _sessionSubs.Add(client.Events.Subscribe<ContainerContentChanged>(e =>
            {
                TaskCompletionSource<bool>? contentWaiter = null;
                lock (_subGate)
                {
                    if (_containerContentWaiter is not null && e.WindowId == _waitingContentWindowId)
                        contentWaiter = _containerContentWaiter;
                }
                contentWaiter?.TrySetResult(true);
            }));

            _sessionSubs.Add(client.Events.Subscribe<ContainerClosed>(e =>
            {
                _emitEvent(new JsonObject
                {
                    ["event"] = "container_closed",
                    ["bot"] = Name,
                    ["windowId"] = e.WindowId,
                });
            }));
        }
    }

    private void DisposeSessionSubscriptionsLocked()
    {
        foreach (IDisposable sub in _sessionSubs)
        {
            try { sub.Dispose(); }
            catch { }
        }
        _sessionSubs.Clear();
    }

    private void OnSupervisorStatusChanged(object? sender, ClientStatusChangedEventArgs e)
    {
        string detail = e.Current == ClientStatus.Disconnected && _supervisor.LastDisconnect is { } d
            ? (d.Message?.ToPlainText() ?? d.Fault?.Message ?? d.Reason.ToString())
            : string.Empty;

        if (!string.IsNullOrEmpty(detail))
            _lastError = detail;

        if (e.Current != ClientStatus.Playing)
            _ = _actionPack.OnSessionResetAsync();

        EmitStatus(e.Current.ToString(), detail);
    }

    private void EmitStatus(string state, string detail = "")
    {
        var evt = new JsonObject
        {
            ["event"] = "status",
            ["bot"] = Name,
            ["state"] = state,
            ["username"] = _supervisor.Client?.Session?.Profile.Name ?? Name,
        };
        if (!string.IsNullOrEmpty(detail))
            evt["detail"] = detail;

        _emitEvent(evt);
    }

    private async Task TryAutoRespawnAsync(UmpkClient client, string reason)
    {
        if (Interlocked.CompareExchange(ref _respawnInFlight, 1, 0) != 0)
            return;

        try
        {
            await _actionPack.OnSessionResetAsync().ConfigureAwait(false);

            for (int attempt = 1; attempt <= 3 && !_cts.IsCancellationRequested; attempt++)
            {
                await Task.Delay(attempt == 1 ? 500 : 1500, _cts.Token).ConfigureAwait(false);
                if (client.Status != ClientStatus.Playing)
                    return;

                try
                {
                    RespawnOutcome outcome = await client.Actions.Session.RespawnAsync(_cts.Token).ConfigureAwait(false);
                    _lastRespawn = $"{outcome}({reason})";
                    _log($"[{Name}] Auto-respawn ({reason}, #{attempt}): {outcome}");
                    if (outcome is RespawnOutcome.Confirmed or RespawnOutcome.NotDead)
                        return;
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _lastRespawn = $"error:{ex.GetType().Name}";
                    _log($"[{Name}] Auto-respawn ({reason}, #{attempt}) failed: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref _respawnInFlight, 0);
        }
    }

    private UmpkClient RequirePlayingClient()
    {
        UmpkClient? client = _supervisor.Client;
        if (client is null || client.Status != ClientStatus.Playing)
            throw new InvalidOperationException($"Bot '{Name}' is not in Playing state (current: {_supervisor.Status}).");
        return client;
    }

    private async Task SendChatOrCommandAsync(string message, CancellationToken ct)
    {
        UmpkClient client = RequirePlayingClient();
        await client.Actions.Chat.SendAsync(message, ct).ConfigureAwait(false);
    }

    public async Task<JsonObject> BuildStatusAsync(CancellationToken ct)
    {
        UmpkClient? client = _supervisor.Client;
        var data = new JsonObject
        {
            ["bot"] = Name,
            ["server"] = ServerAddress,
            ["status"] = _supervisor.Status.ToString(),
            ["username"] = client?.Session?.Profile.Name ?? Name,
            ["attackMode"] = _actionPack.AttackMode,
            ["useMode"] = _actionPack.UseMode,
            ["lastAttack"] = _actionPack.LastAttack,
            ["lastUse"] = _actionPack.LastUse,
            ["lastRespawn"] = _lastRespawn,
            ["lastError"] = _lastError,
        };

        if (client is null || client.Status != ClientStatus.Playing)
        {
            data["hasSpawned"] = false;
            return data;
        }

        try
        {
            SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
            data["hasSpawned"] = self.HasSpawned;
            data["health"] = self.Health;
            data["food"] = self.Food;
            data["gameMode"] = self.GameMode.ToString();
            data["x"] = self.Position.X;
            data["y"] = self.Position.Y;
            data["z"] = self.Position.Z;
            data["yaw"] = self.Yaw;
            data["pitch"] = self.Pitch;
            data["heldSlot"] = self.HeldSlot;
            data["sneaking"] = self.Sneaking;

            (string dimension, int openWindowId, string openTitle) = await client.InvokeAsync(c =>
            {
                string dim = c.State.HasWorld ? c.State.World.Dimension.DimensionName.ToString() : string.Empty;
                int winId = c.State.Inventory.HasOpenContainer ? c.State.Inventory.OpenWindowId : 0;
                string title = c.State.Inventory.HasOpenContainer
                    ? (c.State.Inventory.OpenContainerTitle?.ToPlainText() ?? string.Empty)
                    : string.Empty;
                return (dim, winId, title);
            }, ct).ConfigureAwait(false);

            data["dimension"] = dimension;
            data["openContainerWindowId"] = openWindowId;
            data["openContainerTitle"] = openTitle;
        }
        catch
        {
            data["hasSpawned"] = false;
        }

        return data;
    }

    public async Task<JsonObject> ExecuteOpAsync(string op, JsonObject req, CancellationToken ct)
    {
        switch (op)
        {
            case "status":
                return await BuildStatusAsync(ct).ConfigureAwait(false);

            case "inventory":
            {
                UmpkClient client = RequirePlayingClient();
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_click":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                await client.Actions.Inventory.ClickAsync(new ClickAction.Pickup(slot, button), ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_pickup_all":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                await client.Actions.Inventory.ClickAsync(new ClickAction.PickupAll(slot, button), ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_drag":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                List<int> targetSlots = ParseSlotArray(req["slots"]);
                int? maxStack = req["maxStackSize"]?.GetValue<int>();
                PlayerInventorySnapshot snap = await client.Snapshots.PlayerInventoryAsync(ct).ConfigureAwait(false);
                List<ClickAction.Pickup> steps = InventoryDragPlanner.PlanDragClicks(
                    snap.Slots, snap.Cursor, button, targetSlots, isPlayerInventory: true, maxStackOverride: maxStack);
                foreach (ClickAction.Pickup step in steps)
                {
                    await client.Actions.Inventory.ClickAsync(step, ct).ConfigureAwait(false);
                }
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_quick_move":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                await client.Actions.Inventory.QuickMoveAsync(slot, ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_swap_hotbar":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                int hotbar = req["hotbar"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'hotbar'.");
                if (hotbar is not ((>= 0 and <= 8) or 40))
                    throw new ArgumentOutOfRangeException(nameof(hotbar), "Hotbar index must be 0..8 or 40 (offhand).");
                await client.Actions.Inventory.ClickAsync(new ClickAction.Swap(slot, hotbar), ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_drop":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                bool whole = req["whole"]?.GetValue<bool>() ?? false;
                await client.Actions.Inventory.ClickAsync(new ClickAction.Throw(slot, whole), ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_select_slot":
            {
                UmpkClient client = RequirePlayingClient();
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                if (slot is < 0 or > 8)
                    throw new ArgumentOutOfRangeException(nameof(slot), "Hotbar slot must be 0..8.");
                await client.Actions.Inventory.SelectHeldSlotAsync(slot, ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "inv_swap_hands":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
                int heldWireSlot = 36 + Math.Clamp(self.HeldSlot, 0, 8);
                await client.Actions.Inventory.ClickAsync(new ClickAction.Swap(heldWireSlot, 40), ct).ConfigureAwait(false);
                return await BuildInventoryResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_open":
            {
                UmpkClient client = RequirePlayingClient();
                string command = req["command"]?.GetValue<string>()?.Trim() ?? "/enderchest";
                if (string.IsNullOrEmpty(command))
                    command = "/enderchest";
                if (!command.StartsWith('/'))
                    command = "/" + command;
                bool forceReopen = req["forceReopen"]?.GetValue<bool>() ?? false;
                int timeoutMs = Math.Clamp(req["timeoutMs"]?.GetValue<int>() ?? 3500, 500, 15_000);
                return await OpenContainerByCommandAsync(client, command, forceReopen, timeoutMs, ct).ConfigureAwait(false);
            }

            case "container_snapshot":
            {
                UmpkClient client = RequirePlayingClient();
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_click":
            {
                UmpkClient client = RequirePlayingClient();
                await RequireOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                await client.Actions.Inventory.ClickAsync(new ClickAction.Pickup(slot, button), ct).ConfigureAwait(false);
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_pickup_all":
            {
                UmpkClient client = RequirePlayingClient();
                await RequireOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                await client.Actions.Inventory.ClickAsync(new ClickAction.PickupAll(slot, button), ct).ConfigureAwait(false);
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_drag":
            {
                UmpkClient client = RequirePlayingClient();
                OpenContainerSnapshot open = await RequireOpenContainerSnapshotAsync(client, ct).ConfigureAwait(false);
                string buttonRaw = req["button"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "left";
                MouseButton button = buttonRaw == "right" ? MouseButton.Right : MouseButton.Left;
                List<int> targetSlots = ParseSlotArray(req["slots"]);
                int? maxStack = req["maxStackSize"]?.GetValue<int>();
                List<ClickAction.Pickup> steps = InventoryDragPlanner.PlanDragClicks(
                    open.Slots, open.Cursor, button, targetSlots, isPlayerInventory: false, maxStackOverride: maxStack);
                foreach (ClickAction.Pickup step in steps)
                {
                    await client.Actions.Inventory.ClickAsync(step, ct).ConfigureAwait(false);
                }
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_quick_move":
            {
                UmpkClient client = RequirePlayingClient();
                await RequireOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                await client.Actions.Inventory.QuickMoveAsync(slot, ct).ConfigureAwait(false);
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_swap_hotbar":
            {
                UmpkClient client = RequirePlayingClient();
                await RequireOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                int hotbar = req["hotbar"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'hotbar'.");
                if (hotbar is not ((>= 0 and <= 8) or 40))
                    throw new ArgumentOutOfRangeException(nameof(hotbar), "Hotbar index must be 0..8 or 40.");
                await client.Actions.Inventory.ClickAsync(new ClickAction.Swap(slot, hotbar), ct).ConfigureAwait(false);
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_drop":
            {
                UmpkClient client = RequirePlayingClient();
                await RequireOpenContainerAsync(client, ct).ConfigureAwait(false);
                int slot = req["slot"]?.GetValue<int>() ?? throw new ArgumentException("Missing 'slot'.");
                bool whole = req["whole"]?.GetValue<bool>() ?? false;
                await client.Actions.Inventory.ClickAsync(new ClickAction.Throw(slot, whole), ct).ConfigureAwait(false);
                return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
            }

            case "container_close":
            {
                UmpkClient client = RequirePlayingClient();
                await EnsureNoOpenContainerAsync(client, ct).ConfigureAwait(false);
                return new JsonObject { ["closed"] = true };
            }

            case "look":
            {
                UmpkClient client = RequirePlayingClient();
                float yaw = (float)(req["yaw"]?.GetValue<double>() ?? throw new ArgumentException("Missing 'yaw'."));
                float pitch = Math.Clamp((float)(req["pitch"]?.GetValue<double>() ?? throw new ArgumentException("Missing 'pitch'.")), -90f, 90f);
                await client.Actions.Movement.SetRotationAsync(yaw, pitch, ct).ConfigureAwait(false);
                return new JsonObject { ["yaw"] = yaw, ["pitch"] = pitch };
            }

            case "look_dir":
            {
                UmpkClient client = RequirePlayingClient();
                string dir = req["direction"]?.GetValue<string>()?.Trim().ToLowerInvariant()
                    ?? throw new ArgumentException("Missing 'direction'.");
                SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
                (float yaw, float pitch) = dir switch
                {
                    "north" => (180f, 0f),
                    "south" => (0f, 0f),
                    "east" => (-90f, 0f),
                    "west" => (90f, 0f),
                    "up" => (self.Yaw, -90f),
                    "down" => (self.Yaw, 90f),
                    _ => throw new ArgumentException($"Unknown direction '{dir}'. Use north, south, east, west, up, or down."),
                };
                await client.Actions.Movement.SetRotationAsync(yaw, pitch, ct).ConfigureAwait(false);
                return new JsonObject { ["direction"] = dir, ["yaw"] = yaw, ["pitch"] = pitch };
            }

            case "look_at":
            {
                UmpkClient client = RequirePlayingClient();
                double x = req["x"]?.GetValue<double>() ?? throw new ArgumentException("Missing 'x'.");
                double y = req["y"]?.GetValue<double>() ?? throw new ArgumentException("Missing 'y'.");
                double z = req["z"]?.GetValue<double>() ?? throw new ArgumentException("Missing 'z'.");
                await client.Actions.Movement.LookAtAsync(new Vec3d(x, y, z), ct).ConfigureAwait(false);
                return new JsonObject { ["x"] = x, ["y"] = y, ["z"] = z };
            }

            case "look_entity":
            {
                UmpkClient client = RequirePlayingClient();
                string? typeFilter = req["type"]?.GetValue<string>()?.Trim();
                double radius = Math.Clamp(req["radius"]?.GetValue<double>() ?? 6.0, 1.0, 32.0);
                var hit = await _actionPack.FindNearestEntityForLookAsync(client, typeFilter, radius, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException(string.IsNullOrEmpty(typeFilter)
                        ? $"No matching entity found within {radius:0.#} blocks."
                        : $"No '{typeFilter}' found within {radius:0.#} blocks.");

                await client.Actions.Movement.LookAtAsync(hit.AimPoint, ct).ConfigureAwait(false);
                return new JsonObject
                {
                    ["entityId"] = hit.EntityId,
                    ["typeId"] = hit.TypeId,
                    ["x"] = hit.AimPoint.X,
                    ["y"] = hit.AimPoint.Y,
                    ["z"] = hit.AimPoint.Z,
                };
            }

            case "attack":
            {
                string mode = req["mode"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "once";
                int intervalTicks = Math.Clamp(req["intervalTicks"]?.GetValue<int>() ?? 12, 1, 1200);
                int offsetTicks = Math.Clamp(req["offsetTicks"]?.GetValue<int>() ?? 0, 0, 1200);
                await _actionPack.SetAttackAsync(mode, intervalTicks, offsetTicks, ct).ConfigureAwait(false);
                return new JsonObject { ["attackMode"] = _actionPack.AttackMode, ["lastAttack"] = _actionPack.LastAttack };
            }

            case "use":
            {
                string mode = req["mode"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "once";
                int intervalTicks = Math.Clamp(req["intervalTicks"]?.GetValue<int>() ?? 1, 1, 1200);
                int offsetTicks = Math.Clamp(req["offsetTicks"]?.GetValue<int>() ?? 0, 0, 1200);
                await _actionPack.SetUseAsync(mode, intervalTicks, offsetTicks, ct).ConfigureAwait(false);
                return new JsonObject { ["useMode"] = _actionPack.UseMode, ["lastUse"] = _actionPack.LastUse };
            }

            case "sneak":
            {
                UmpkClient client = RequirePlayingClient();
                SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
                bool next = req["enabled"]?.GetValue<bool>() ?? !self.Sneaking;
                await client.Actions.Movement.SetSneakingAsync(next, ct).ConfigureAwait(false);
                return new JsonObject { ["sneaking"] = next };
            }

            case "stop_all":
            {
                await _actionPack.StopAllAsync().ConfigureAwait(false);
                if (_supervisor.Client is { Status: ClientStatus.Playing } playing)
                {
                    try
                    {
                        SelfSnapshot self = await playing.Snapshots.SelfAsync(ct).ConfigureAwait(false);
                        if (self.Sneaking)
                            await playing.Actions.Movement.SetSneakingAsync(false, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
                return new JsonObject
                {
                    ["attackMode"] = _actionPack.AttackMode,
                    ["useMode"] = _actionPack.UseMode,
                    ["sneaking"] = false,
                };
            }

            case "cmd":
            {
                UmpkClient client = RequirePlayingClient();
                string command = req["command"]?.GetValue<string>() ?? throw new ArgumentException("Missing 'command'.");
                await client.Actions.Chat.SendAsync(command, ct).ConfigureAwait(false);
                return new JsonObject { ["command"] = command };
            }

            default:
                throw new ArgumentException($"Unknown bot op '{op}'.");
        }
    }

    private async Task<JsonObject> OpenContainerByCommandAsync(
        UmpkClient client,
        string command,
        bool forceReopen,
        int timeoutMs,
        CancellationToken ct)
    {
        OpenContainerSnapshot? existing = await client.Snapshots.OpenContainerAsync(ct).ConfigureAwait(false);
        if (existing is not null && !forceReopen)
            return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);

        if (existing is not null)
        {
            await client.Actions.Inventory.CloseAsync(ct).ConfigureAwait(false);
            await Task.Delay(80, ct).ConfigureAwait(false);
        }

        var openedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var contentTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_subGate)
        {
            _containerOpenedWaiter = openedTcs;
            _containerContentWaiter = contentTcs;
            _waitingContentWindowId = -1;
        }

        try
        {
            await client.Actions.Chat.SendAsync(command, ct).ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeoutMs);

            try
            {
                await openedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for server to open container after '{command}'.");
            }

            // Wait briefly for the server's initial ContainerSetContent packet so slot items are populated.
            try
            {
                await contentTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(450), ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            return await BuildContainerResponseAsync(client, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_subGate)
            {
                if (ReferenceEquals(_containerOpenedWaiter, openedTcs))
                    _containerOpenedWaiter = null;
                if (ReferenceEquals(_containerContentWaiter, contentTcs))
                    _containerContentWaiter = null;
            }
        }
    }

    private static async Task EnsureNoOpenContainerAsync(UmpkClient client, CancellationToken ct)
    {
        OpenContainerSnapshot? open = await client.Snapshots.OpenContainerAsync(ct).ConfigureAwait(false);
        if (open is not null)
        {
            await client.Actions.Inventory.CloseAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task RequireOpenContainerAsync(UmpkClient client, CancellationToken ct)
    {
        _ = await RequireOpenContainerSnapshotAsync(client, ct).ConfigureAwait(false);
    }

    private static async Task<OpenContainerSnapshot> RequireOpenContainerSnapshotAsync(UmpkClient client, CancellationToken ct)
    {
        OpenContainerSnapshot? open = await client.Snapshots.OpenContainerAsync(ct).ConfigureAwait(false);
        if (open is null)
            throw new InvalidOperationException("No container is currently open on this bot.");
        return open;
    }

    private static List<int> ParseSlotArray(JsonNode? node)
    {
        var result = new List<int>();
        if (node is JsonArray arr)
        {
            foreach (JsonNode? elem in arr)
            {
                if (elem is not null)
                    result.Add(elem.GetValue<int>());
            }
        }
        return result;
    }

    private async Task<JsonObject> BuildInventoryResponseAsync(UmpkClient client, CancellationToken ct)
    {
        PlayerInventorySnapshot snap = await client.Snapshots.PlayerInventoryAsync(ct).ConfigureAwait(false);
        SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
        return JsonSerialization.SerializePlayerInventory(snap, _actionPack.AttackMode, _actionPack.UseMode, self.Sneaking);
    }

    private async Task<JsonObject> BuildContainerResponseAsync(UmpkClient client, CancellationToken ct)
    {
        OpenContainerSnapshot? snap = await client.Snapshots.OpenContainerAsync(ct).ConfigureAwait(false);
        SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
        return JsonSerialization.SerializeOpenContainer(snap, self.HeldSlot, _actionPack.AttackMode, _actionPack.UseMode, self.Sneaking);
    }

    internal static GameProfile CreateOfflineProfile(string username)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30); // Version 3 (MD5 name-based)
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // IETF RFC 4122 variant
        var uuid = new Guid(hash, bigEndian: true);
        return new GameProfile(uuid, username);
    }

    public async ValueTask DisposeAsync()
    {
        lock (_subGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            DisposeSessionSubscriptionsLocked();
        }

        _supervisor.StatusChanged -= OnSupervisorStatusChanged;
        await _actionPack.DisposeAsync().ConfigureAwait(false);
        await _autoTpAccept.DisposeAsync().ConfigureAwait(false);
        await _cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await _supervisor.StopAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        if (_startTask is not null)
        {
            try { await _startTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }

        await _supervisor.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
