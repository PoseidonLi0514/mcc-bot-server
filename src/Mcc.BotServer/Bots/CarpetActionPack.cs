using Umpk;
using Umpk.Client;
using Umpk.Client.Actions;
using Umpk.Client.Snapshots;
using Umpk.Data.Java;
using Umpk.Game.Entities;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Game.Players;
using Umpk.Game.Registries;
using Umpk.Game.World;
using Umpk.Geometry;

namespace Mcc.BotServer.Bots;

/// <summary>
/// Carpet-aligned (<c>carpet.helpers.EntityPlayerActionPack</c> + <c>carpet.script.utils.Tracer</c>)
/// action tick controller for <c>use</c> and <c>attack</c>, with exact entity AABB raycasting,
/// block interaction awareness, and 20 TPS scheduling.
/// </summary>
internal sealed class CarpetActionPack : IAsyncDisposable
{
    internal const double SurvivalBlockReach = 4.5;
    internal const double SurvivalEntityAttackReach = 3.0;
    internal const double CreativeReach = 5.0;
    internal const int ItemUseCooldownAfterSuccess = 3; // Exact Carpet EntityPlayerActionPack itemUseCooldown = 3
    internal const int BlockBreakDelayTicks = 5;        // Exact Carpet blockHitDelay = 5
    private static readonly TimeSpan TickDuration = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan DefaultUseHoldDuration = TimeSpan.FromMilliseconds(1850);

    internal sealed class ActionState
    {
        public int Limit { get; init; } = -1;
        public int Interval { get; init; } = 1;
        public int Offset { get; init; }
        public bool IsContinuous { get; init; }
        public string Label { get; init; } = "once";
        public int Count { get; set; }
        public int Next { get; set; } = 1;
        public bool Done { get; set; }

        public static ActionState Once() => new() { Limit = 1, Interval = 1, Offset = 0, IsContinuous = false, Label = "once", Next = 1 };
        public static ActionState Continuous() => new() { Limit = -1, Interval = 1, Offset = 0, IsContinuous = true, Label = "continuous", Next = 1 };
        public static ActionState Every(int interval, int offset = 0)
        {
            int clamped = Math.Clamp(interval, 1, 1200);
            int clampedOffset = Math.Clamp(offset, 0, 1200);
            return new ActionState
            {
                Limit = -1,
                Interval = clamped,
                Offset = clampedOffset,
                IsContinuous = false,
                Label = clampedOffset > 0 ? $"interval:{clamped}+{clampedOffset}" : $"interval:{clamped}",
                Next = clamped + clampedOffset,
            };
        }
    }

    internal enum TargetKind { Miss, Block, Entity }

    internal readonly record struct RayTarget(
        TargetKind Kind,
        BlockHitResult BlockHit,
        string BlockId,
        int EntityId,
        string EntityTypeId,
        double Distance,
        Vec3d HitPoint);

    internal readonly record struct CandidateEntity(
        int Id,
        string TypeId,
        Aabb Bounds,
        Vec3d Center);

    private readonly Func<UmpkClient?> _getClient;
    private readonly Func<int, SharedProtocolData> _getProtocolData;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private ActionState? _useAction;
    private ActionState? _attackAction;

    private int _itemUseCooldownTicks;
    private int _blockHitDelayTicks;
    private DateTimeOffset _useHoldUntil = DateTimeOffset.MinValue;
    private bool _useHoldBlocksAttack;
    private string _useHoldLabel = string.Empty;

    private CancellationTokenSource? _digCts;
    private Task? _digTask;
    private BlockPos? _digTarget;
    private int _blockBrokenFlag;

    public string AttackMode { get; private set; } = "stopped";
    public string UseMode { get; private set; } = "stopped";
    public string LastAttack { get; private set; } = "idle";
    public string LastUse { get; private set; } = "idle";

    public CarpetActionPack(Func<UmpkClient?> getClient, Func<int, SharedProtocolData> getProtocolData)
    {
        _getClient = getClient;
        _getProtocolData = getProtocolData;
    }

    /// <summary>Called when hunger drops so an idle full-hunger hold breaks immediately for offhand eating.</summary>
    public void NotifyFoodChanged(int food)
    {
        if (food < 20 && !_useHoldBlocksAttack && _useHoldUntil > DateTimeOffset.UtcNow)
        {
            _useHoldUntil = DateTimeOffset.MinValue;
        }
    }

    public async Task SetAttackAsync(string mode, int intervalTicks, int offsetTicks, CancellationToken ct)
    {
        await SetActionAsync(isAttack: true, mode, intervalTicks, offsetTicks, ct).ConfigureAwait(false);
    }

    public async Task SetUseAsync(string mode, int intervalTicks, int offsetTicks, CancellationToken ct)
    {
        await SetActionAsync(isAttack: false, mode, intervalTicks, offsetTicks, ct).ConfigureAwait(false);
    }

    public async Task StopAllAsync()
    {
        await StopActionAsync(isAttack: true).ConfigureAwait(false);
        await StopActionAsync(isAttack: false).ConfigureAwait(false);
    }

    public async Task OnSessionResetAsync()
    {
        InactiveUse();
        await InactiveAttackAsync().ConfigureAwait(false);
    }

    private async Task SetActionAsync(bool isAttack, string mode, int intervalTicks, int offsetTicks, CancellationToken ct)
    {
        string normalized = mode.Trim().ToLowerInvariant();
        if (normalized == "stop")
        {
            await StopActionAsync(isAttack).ConfigureAwait(false);
            return;
        }

        if (normalized == "once")
        {
            await StopActionAsync(isAttack).ConfigureAwait(false);
            var once = ActionState.Once();
            if (isAttack)
                await ExecuteAttackAsync(once, ct).ConfigureAwait(false);
            else
                await ExecuteUseAsync(once, ct).ConfigureAwait(false);
            return;
        }

        ActionState next = normalized switch
        {
            "continuous" => ActionState.Continuous(),
            "interval" => ActionState.Every(intervalTicks, offsetTicks),
            _ => throw new ArgumentException($"Unknown mode '{mode}'. Use once, continuous, interval, or stop."),
        };

        // Start firing immediately on first tick for interval when offset == 0 (responsive UX matching old behavior).
        if (normalized == "interval" && offsetTicks == 0)
            next.Next = 1;

        await StopActionAsync(isAttack).ConfigureAwait(false);

        lock (_gate)
        {
            if (_disposeCts.IsCancellationRequested)
                return;

            if (isAttack)
            {
                _attackAction = next;
                AttackMode = next.Label;
            }
            else
            {
                _useAction = next;
                UseMode = next.Label;
            }

            if (_loopTask is null)
            {
                _loopCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                CancellationToken token = _loopCts.Token;
                _loopTask = Task.Run(() => RunLoopAsync(token), token);
            }
        }
    }

    private async Task StopActionAsync(bool isAttack)
    {
        CancellationTokenSource? loopCtsToStop = null;
        Task? loopTaskToStop = null;

        lock (_gate)
        {
            if (isAttack)
            {
                _attackAction = null;
                AttackMode = "stopped";
            }
            else
            {
                _useAction = null;
                UseMode = "stopped";
            }

            if (_attackAction is null && _useAction is null && _loopTask is not null)
            {
                loopCtsToStop = _loopCts;
                loopTaskToStop = _loopTask;
                _loopCts = null;
                _loopTask = null;
            }
        }

        if (isAttack)
            await InactiveAttackAsync().ConfigureAwait(false);
        else
            InactiveUse();

        if (loopCtsToStop is not null)
        {
            await loopCtsToStop.CancelAsync().ConfigureAwait(false);
            if (loopTaskToStop is not null)
            {
                try { await loopTaskToStop.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            loopCtsToStop.Dispose();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TickDuration);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await TickOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Transient session state errors while reconnecting are ignored cleanly.
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Exact Carpet <c>EntityPlayerActionPack.onUpdate()</c> tick sequence:
    /// 1. Tick USE first.
    /// 2. Tick ATTACK only if USE did not return true.
    /// 3. If ATTACK returned true and USE returned false, retry USE once in the same tick.
    /// </summary>
    internal async Task TickOnceAsync(CancellationToken ct)
    {
        ActionState? useAction;
        ActionState? attackAction;
        lock (_gate)
        {
            if (_useAction is { Done: true })
            {
                _useAction = null;
                UseMode = "stopped";
            }
            if (_attackAction is { Done: true })
            {
                _attackAction = null;
                AttackMode = "stopped";
            }

            useAction = _useAction;
            attackAction = _attackAction;
        }

        bool? useStatus = null;
        if (useAction is not null)
        {
            useAction.Next--;
            if (useAction.Next <= 0)
            {
                if (useAction.Interval == 1 && !useAction.IsContinuous)
                    InactiveUse();

                if (IsCurrentAction(isAttack: false, useAction))
                {
                    useStatus = await ExecuteUseAsync(useAction, ct).ConfigureAwait(false);
                    if (IsCurrentAction(isAttack: false, useAction))
                    {
                        useAction.Count++;
                        if (useAction.Limit > 0 && useAction.Count >= useAction.Limit)
                        {
                            InactiveUse();
                            useAction.Done = true;
                        }
                        else
                        {
                            useAction.Next = useAction.Interval;
                        }
                    }
                }
            }
            else
            {
                InactiveUse();
            }
        }

        bool? attackStatus = null;
        if (attackAction is not null && useStatus != true)
        {
            attackAction.Next--;
            if (attackAction.Next <= 0)
            {
                if (attackAction.Interval == 1 && !attackAction.IsContinuous)
                    await InactiveAttackAsync().ConfigureAwait(false);

                if (IsCurrentAction(isAttack: true, attackAction))
                {
                    attackStatus = await ExecuteAttackAsync(attackAction, ct).ConfigureAwait(false);
                    if (IsCurrentAction(isAttack: true, attackAction))
                    {
                        attackAction.Count++;
                        if (attackAction.Limit > 0 && attackAction.Count >= attackAction.Limit)
                        {
                            await InactiveAttackAsync().ConfigureAwait(false);
                            attackAction.Done = true;
                        }
                        else
                        {
                            attackAction.Next = attackAction.Interval;
                        }
                    }
                }
            }
            else
            {
                await InactiveAttackAsync().ConfigureAwait(false);
            }
        }

        // Carpet lines 269-279: retry USE after successful ATTACK and unsuccessful USE.
        if (attackStatus == true && useStatus == false && useAction is not null && !useAction.Done && IsCurrentAction(isAttack: false, useAction))
        {
            await ExecuteUseAsync(useAction, ct).ConfigureAwait(false);
            useAction.Count++;
            if (useAction.Limit > 0 && useAction.Count >= useAction.Limit)
            {
                InactiveUse();
                useAction.Done = true;
            }
        }
    }

    private bool IsCurrentAction(bool isAttack, ActionState expected)
    {
        lock (_gate)
        {
            return isAttack ? ReferenceEquals(_attackAction, expected) : ReferenceEquals(_useAction, expected);
        }
    }

    private async Task<bool> ExecuteAttackAsync(ActionState action, CancellationToken ct)
    {
        UmpkClient? client = _getClient();
        if (client is null || client.Status != ClientStatus.Playing)
            return false;

        SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
        if (!self.HasSpawned || self.IsSpectator)
            return false;

        bool creative = self.GameMode == GameMode.Creative;
        double reach = creative ? CreativeReach : SurvivalBlockReach;
        double entityAttackReach = creative ? CreativeReach : SurvivalEntityAttackReach;

        RayTarget target = await TraceTargetAsync(client, self, reach, ct).ConfigureAwait(false);

        if (target.Kind == TargetKind.Entity)
        {
            await InactiveAttackAsync().ConfigureAwait(false);

            // Carpet EntityPlayerActionPack.ActionType.ATTACK line 437:
            // continuous attack holds left-click for mining blocks and does NOT attack entities.
            if (action.IsContinuous)
            {
                LastAttack = $"hold_skip_entity:{target.EntityTypeId}#{target.EntityId}";
                return true;
            }

            if (IsAttackableEntityType(target.EntityTypeId) && target.Distance <= entityAttackReach + 0.15)
            {
                await client.Actions.Interaction.AttackEntityAsync(target.EntityId, ct).ConfigureAwait(false);
                await client.Actions.Interaction.SwingAsync(Hand.Main, ct).ConfigureAwait(false);
                LastAttack = $"hit:{target.EntityTypeId}#{target.EntityId}";
                return true;
            }

            await client.Actions.Interaction.SwingAsync(Hand.Main, ct).ConfigureAwait(false);
            LastAttack = $"out_of_range:{target.EntityTypeId}#{target.EntityId}({target.Distance:0.0}m)";
            return false;
        }

        if (target.Kind == TargetKind.Block)
        {
            if (_blockHitDelayTicks > 0)
            {
                _blockHitDelayTicks--;
                LastAttack = $"block_delay({_blockHitDelayTicks})";
                return false;
            }

            if (Interlocked.Exchange(ref _blockBrokenFlag, 0) == 1)
            {
                return true;
            }

            BlockPos pos = target.BlockHit.BlockPos;
            bool alreadyDiggingSame;
            lock (_gate)
            {
                alreadyDiggingSame = _digTarget is { } cur && cur.Equals(pos) && _digTask is { IsCompleted: false };
            }

            if (!alreadyDiggingSame)
            {
                await InactiveAttackAsync().ConfigureAwait(false);
                var digCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                Task digTask = Task.Run(async () =>
                {
                    try
                    {
                        DigOutcome outcome = await client.Actions.Interaction
                            .DigBlockInViewVerifiedAsync(pos, reach, confirmationWindow: TimeSpan.FromMilliseconds(250), digCts.Token)
                            .ConfigureAwait(false);
                        _blockHitDelayTicks = BlockBreakDelayTicks;
                        Interlocked.Exchange(ref _blockBrokenFlag, 1);
                        LastAttack = $"dig_done:{target.BlockId}({outcome})";
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        LastAttack = $"dig_err:{ex.GetType().Name}";
                    }
                }, digCts.Token);

                lock (_gate)
                {
                    _digCts = digCts;
                    _digTask = digTask;
                    _digTarget = pos;
                }

                // For single-shot ("attack once") on a non-instant block, give one tick of dig start then stop cleanly.
                if (action.Limit == 1 && !creative)
                {
                    await Task.Delay(55, ct).ConfigureAwait(false);
                    await InactiveAttackAsync().ConfigureAwait(false);
                }
            }

            await client.Actions.Interaction.SwingAsync(Hand.Main, ct).ConfigureAwait(false);
            LastAttack = $"dig:{target.BlockId}@{pos.X},{pos.Y},{pos.Z}";
            return Interlocked.Exchange(ref _blockBrokenFlag, 0) == 1;
        }

        await InactiveAttackAsync().ConfigureAwait(false);
        if (!action.IsContinuous)
        {
            await client.Actions.Interaction.SwingAsync(Hand.Main, ct).ConfigureAwait(false);
            LastAttack = "swing:air";
        }
        else
        {
            LastAttack = "hold:miss";
        }
        return false;
    }

    private async Task<bool> ExecuteUseAsync(ActionState action, CancellationToken ct)
    {
        if (_itemUseCooldownTicks > 0)
        {
            _itemUseCooldownTicks--;
            LastUse = $"cooldown({_itemUseCooldownTicks})";
            return true;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (action.IsContinuous && now < _useHoldUntil)
        {
            LastUse = $"holding:{_useHoldLabel}";
            return _useHoldBlocksAttack;
        }

        UmpkClient? client = _getClient();
        if (client is null || client.Status != ClientStatus.Playing)
            return false;

        SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
        if (!self.HasSpawned || self.IsSpectator)
            return false;

        PlayerInventorySnapshot inv = await client.Snapshots.PlayerInventoryAsync(ct).ConfigureAwait(false);
        ItemStack mainhand = inv.HeldItem;
        ItemStack offhand = inv.Slots.Count > 45 ? inv.Slots[45] : ItemStack.Empty;

        bool creative = self.GameMode == GameMode.Creative;
        double reach = creative ? CreativeReach : SurvivalBlockReach;
        RayTarget target = await TraceTargetAsync(client, self, reach, ct).ConfigureAwait(false);

        int protocol = client.Session?.Version.Version.Protocol ?? 777;
        IBlockInteractionSource blockInteraction = _getProtocolData(protocol).BlockInteractions;
        bool isOnce = action.Limit == 1;
        bool attackActive;
        lock (_gate) attackActive = _attackAction is not null;

        // Exact Carpet USE loop: iterate mainhand then offhand.
        foreach (Hand hand in new[] { Hand.Main, Hand.Off })
        {
            ItemStack stack = hand == Hand.Main ? mainhand : offhand;
            string handName = hand == Hand.Main ? "mainhand" : "offhand";

            ItemUseOnInfo itemUseOn = default;
            if (!stack.IsEmpty)
                blockInteraction.TryGetItem(stack.Item.Id, out itemUseOn);

            if (target.Kind == TargetKind.Block)
            {
                bool blockIsInteractive = false;
                if (Identifier.TryParse(target.BlockId, out Identifier blockIdentifier)
                    && blockInteraction.TryGetBlock(blockIdentifier, out BlockInteractionInfo blockInfo))
                {
                    blockIsInteractive = !blockInfo.PassiveUse && (!self.Sneaking || (mainhand.IsEmpty && offhand.IsEmpty));
                }

                bool itemActsOnBlock = !stack.IsEmpty && itemUseOn.Kind != ItemUseOnKind.Pass;
                if (blockIsInteractive || itemActsOnBlock || (isOnce && hand == Hand.Main))
                {
                    await client.Actions.Interaction.PlaceBlockAsync(
                        target.BlockHit.BlockPos,
                        target.BlockHit.Face,
                        target.BlockHit.Point,
                        hand,
                        target.BlockHit.InsideBlock,
                        ct).ConfigureAwait(false);
                    _itemUseCooldownTicks = ItemUseCooldownAfterSuccess;
                    LastUse = $"use_block:{handName}({target.BlockId})";
                    return true;
                }
            }
            else if (target.Kind == TargetKind.Entity)
            {
                bool shouldInteract = isOnce
                    || !attackActive
                    || IsInteractableEntityType(target.EntityTypeId);

                if (shouldInteract)
                {
                    await client.Actions.Interaction.InteractEntityAsync(target.EntityId, hand, ct).ConfigureAwait(false);
                    _itemUseCooldownTicks = ItemUseCooldownAfterSuccess;
                    LastUse = $"interact:{handName}({target.EntityTypeId}#{target.EntityId})";
                    return true;
                }
            }

            // Fallback to UseItem in air (exact Carpet line 407).
            if (stack.IsEmpty)
                continue;

            // Plain block items cannot be used in air.
            if (itemUseOn.PlacedBlock is not null)
                continue;

            bool hasFood = stack.Components.TryGet(DataComponents.Food, out FoodComponent? food);
            bool hasConsumable = stack.Components.TryGet(DataComponents.Consumable, out ConsumableComponent? consumable);

            // Passive tools (swords, pickaxes, etc.) pass on air right-click unless explicitly single-clicked.
            if (!isOnce && !hasFood && !hasConsumable && stack.Components.Has(DataComponents.Tool))
                continue;

            if (hasFood && food is not null && !creative && !food.CanAlwaysEat && self.Food >= 20)
                continue;

            await client.Actions.Interaction.UseItemAsync(hand, ct).ConfigureAwait(false);

            TimeSpan holdDuration = hasConsumable && consumable is not null && consumable.ConsumeSeconds > 0f
                ? TimeSpan.FromSeconds(consumable.ConsumeSeconds + 0.25)
                : DefaultUseHoldDuration;

            // When attack + continuous use are both active (e.g. sword + offhand food in a mob farm),
            // only hold-block attack while hungry or using an explicit non-food consumable;
            // at full hunger (20), keep a short idle cooldown without blocking attack ticks.
            bool blocksAttack = !attackActive
                || self.Food < 20
                || (hasFood && food is { CanAlwaysEat: true })
                || (hasConsumable && !hasFood);

            if (action.IsContinuous)
            {
                _useHoldUntil = now + holdDuration;
                _useHoldBlocksAttack = blocksAttack;
                _useHoldLabel = $"{handName}({stack.Item.Id})";
            }

            if (blocksAttack || isOnce)
                _itemUseCooldownTicks = ItemUseCooldownAfterSuccess;

            LastUse = $"use_item:{handName}({stack.Item.Id})";
            return blocksAttack || isOnce;
        }

        LastUse = "idle:pass";
        return false;
    }

    /// <summary>
    /// Exact Carpet <c>Tracer.rayTrace</c>: casts block ray first, then clips all nearby pickable
    /// entity AABBs against the ray up to the block hit distance.
    /// </summary>
    internal async Task<RayTarget> TraceTargetAsync(
        UmpkClient client,
        SelfSnapshot self,
        double reach,
        CancellationToken ct)
    {
        BlockHitResult blockHit = await client.Snapshots.RaycastViewAsync(reach, includeFluids: false, ct).ConfigureAwait(false)
            ?? BlockHitResult.Miss;
        double maxDist = blockHit.Hit ? blockHit.Distance : reach;

        int protocol = client.Session?.Version.Version.Protocol ?? 777;
        SharedProtocolData protocolData = _getProtocolData(protocol);

        Vec3d eye = self.EyePosition;
        Vec3d dir = ViewDirection(self.Yaw, self.Pitch);
        Vec3d rayEnd = new(
            eye.X + (dir.X * maxDist),
            eye.Y + (dir.Y * maxDist),
            eye.Z + (dir.Z * maxDist));

        (string blockId, List<CandidateEntity> candidates) = await client.InvokeAsync(c =>
        {
            string hitBlockId = string.Empty;
            if (blockHit.Hit && c.State.HasWorld)
            {
                hitBlockId = c.State.World.GetBlock(blockHit.BlockPos).Block.Id.ToString();
            }

            var list = new List<CandidateEntity>();
            foreach (Entity entity in c.State.Entities.Nearby(eye, reach + 2.0))
            {
                if (entity.Id == self.EntityId)
                    continue;

                string typeId = entity.Type.Id.ToString();
                if (!IsPickableEntityType(typeId))
                    continue;

                (float width, float height) = ResolveEntityDimensions(entity, protocolData);
                float pickInflation = GetPickRadius(typeId);
                double inflatedW = width + (pickInflation * 2.0);
                double inflatedH = height + (pickInflation * 2.0);
                Aabb bounds = Aabb.OfSize(entity.Position.X, entity.Position.Y - pickInflation, entity.Position.Z, inflatedW, inflatedH);
                Vec3d center = new(entity.Position.X, entity.Position.Y + (height * 0.5), entity.Position.Z);
                list.Add(new CandidateEntity(entity.Id, typeId, bounds, center));
            }

            return (hitBlockId, list);
        }, ct).ConfigureAwait(false);

        if (candidates.Count > 0)
        {
            Aabb[] boxes = new Aabb[candidates.Count];
            for (int i = 0; i < candidates.Count; i++)
                boxes[i] = candidates[i].Bounds;

            EntityHitResult entityHit = Raycast.CastEntities(eye, rayEnd, boxes);
            if (entityHit.Hit && entityHit.CandidateIndex >= 0 && entityHit.CandidateIndex < candidates.Count)
            {
                CandidateEntity hit = candidates[entityHit.CandidateIndex];
                return new RayTarget(
                    TargetKind.Entity,
                    blockHit,
                    blockId,
                    hit.Id,
                    hit.TypeId,
                    entityHit.Distance,
                    entityHit.Point);
            }
        }

        if (blockHit.Hit)
        {
            return new RayTarget(
                TargetKind.Block,
                blockHit,
                blockId,
                EntityId: -1,
                EntityTypeId: string.Empty,
                blockHit.Distance,
                blockHit.Point);
        }

        return new RayTarget(TargetKind.Miss, BlockHitResult.Miss, string.Empty, -1, string.Empty, reach, rayEnd);
    }

    /// <summary>
    /// Finds the nearest tracked entity matching an optional type filter and returns its exact AABB center for aiming.
    /// </summary>
    public async Task<(int EntityId, string TypeId, Vec3d AimPoint)?> FindNearestEntityForLookAsync(
        UmpkClient client,
        string? typeFilter,
        double radius,
        CancellationToken ct)
    {
        SelfSnapshot self = await client.Snapshots.SelfAsync(ct).ConfigureAwait(false);
        int protocol = client.Session?.Version.Version.Protocol ?? 777;
        SharedProtocolData protocolData = _getProtocolData(protocol);
        string normalizedFilter = NormalizeId(typeFilter);

        return await client.InvokeAsync<(int, string, Vec3d)?>(c =>
        {
            Vec3d eye = self.EyePosition;
            (int EntityId, string TypeId, Vec3d AimPoint)? best = null;
            double bestDistSq = double.MaxValue;

            foreach (Entity entity in c.State.Entities.Nearby(eye, radius))
            {
                if (entity.Id == self.EntityId)
                    continue;

                string typeId = entity.Type.Id.ToString();
                string shortType = NormalizeId(typeId);

                if (normalizedFilter.Length > 0)
                {
                    if (!string.Equals(shortType, normalizedFilter, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else if (!IsAttackableEntityType(typeId))
                {
                    continue;
                }

                (_, float height) = ResolveEntityDimensions(entity, protocolData);
                var aim = new Vec3d(entity.Position.X, entity.Position.Y + (height * 0.5), entity.Position.Z);
                double dx = aim.X - eye.X;
                double dy = aim.Y - eye.Y;
                double dz = aim.Z - eye.Z;
                double distSq = (dx * dx) + (dy * dy) + (dz * dz);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = (entity.Id, typeId, aim);
                }
            }

            return best;
        }, ct).ConfigureAwait(false);
    }

    internal static (float Width, float Height) ResolveEntityDimensions(Entity entity, SharedProtocolData data)
    {
        if (data.EntityGeometry.TryGetDimensions(entity.Type.Id, selector: false, entity.Pose, out EntityGeometryDimensions dims)
            && dims.Width > 0f && dims.Height > 0f)
        {
            return (dims.Width, dims.Height);
        }

        if (data.BlockInteractions.TryGetFixedEntityDimensions(entity.Type.Id, out float fixedW, out float fixedH)
            && fixedW > 0f && fixedH > 0f)
        {
            return (fixedW, fixedH);
        }

        if (entity.Type.Value.Width > 0f && entity.Type.Value.Height > 0f)
        {
            return (entity.Type.Value.Width, entity.Type.Value.Height);
        }

        return (0.6f, 1.8f);
    }

    internal static Vec3d ViewDirection(float yawDeg, float pitchDeg)
    {
        double yawRad = yawDeg * (Math.PI / 180.0);
        double pitchRad = pitchDeg * (Math.PI / 180.0);
        double cosPitch = Math.Cos(pitchRad);
        return new Vec3d(
            -Math.Sin(yawRad) * cosPitch,
            -Math.Sin(pitchRad),
            Math.Cos(yawRad) * cosPitch);
    }

    internal static string NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return string.Empty;
        string trimmed = id.Trim();
        int colon = trimmed.IndexOf(':');
        return colon >= 0 ? trimmed[(colon + 1)..] : trimmed;
    }

    private static float GetPickRadius(string typeId)
    {
        string shortId = NormalizeId(typeId);
        return shortId switch
        {
            "fireball" or "small_fireball" or "dragon_fireball" or "wither_skull" or "shulker_bullet" => 1.0f,
            _ => 0.0f,
        };
    }

    private static readonly HashSet<string> NonPickableEntityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "item",
        "experience_orb",
        "area_effect_cloud",
        "marker",
        "text_display",
        "block_display",
        "item_display",
        "falling_block",
        "fishing_bobber",
        "lightning_bolt",
        "eye_of_ender",
        "firework_rocket",
        "arrow",
        "spectral_arrow",
        "trident",
        "egg",
        "ender_pearl",
        "experience_bottle",
        "potion",
        "splash_potion",
        "lingering_potion",
        "snowball",
        "llama_spit",
        "wind_charge",
        "breeze_wind_charge",
        "evoker_fangs",
        "ominous_item_spawner",
        "tnt",
    };

    private static readonly HashSet<string> UnattackableExtraTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "leash_knot",
    };

    private static readonly HashSet<string> InteractableEntityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "villager",
        "wandering_trader",
        "horse",
        "donkey",
        "mule",
        "camel",
        "llama",
        "trader_llama",
        "skeleton_horse",
        "zombie_horse",
        "strider",
        "pig",
        "happy_ghast",
        "boat",
        "chest_boat",
        "oak_boat",
        "spruce_boat",
        "birch_boat",
        "jungle_boat",
        "acacia_boat",
        "cherry_boat",
        "dark_oak_boat",
        "mangrove_boat",
        "pale_oak_boat",
        "bamboo_raft",
        "oak_chest_boat",
        "spruce_chest_boat",
        "birch_chest_boat",
        "jungle_chest_boat",
        "acacia_chest_boat",
        "cherry_chest_boat",
        "dark_oak_chest_boat",
        "mangrove_chest_boat",
        "pale_oak_chest_boat",
        "bamboo_chest_raft",
        "minecart",
        "chest_minecart",
        "hopper_minecart",
        "furnace_minecart",
        "command_block_minecart",
        "item_frame",
        "glow_item_frame",
        "interaction",
        "allay",
        "wolf",
        "cat",
        "parrot",
        "cow",
        "mooshroom",
        "sheep",
        "goat",
        "chicken",
        "bee",
        "axolotl",
        "sniffer",
        "armadillo",
        "iron_golem",
        "copper_golem",
        "snow_golem",
    };

    internal static bool IsPickableEntityType(string? typeId)
    {
        string shortId = NormalizeId(typeId);
        return shortId.Length > 0 && !NonPickableEntityTypes.Contains(shortId);
    }

    internal static bool IsAttackableEntityType(string? typeId)
    {
        string shortId = NormalizeId(typeId);
        return shortId.Length > 0
            && !NonPickableEntityTypes.Contains(shortId)
            && !UnattackableExtraTypes.Contains(shortId);
    }

    internal static bool IsInteractableEntityType(string? typeId)
    {
        string shortId = NormalizeId(typeId);
        return shortId.Length > 0 && InteractableEntityTypes.Contains(shortId);
    }

    private async Task InactiveAttackAsync()
    {
        CancellationTokenSource? digCts;
        Task? digTask;
        lock (_gate)
        {
            digCts = _digCts;
            digTask = _digTask;
            _digCts = null;
            _digTask = null;
            _digTarget = null;
        }

        Interlocked.Exchange(ref _blockBrokenFlag, 0);

        if (digCts is null)
            return;

        await digCts.CancelAsync().ConfigureAwait(false);
        if (digTask is not null)
        {
            try { await digTask.ConfigureAwait(false); }
            catch { }
        }
        digCts.Dispose();
    }

    private void InactiveUse()
    {
        _itemUseCooldownTicks = 0;
        _useHoldUntil = DateTimeOffset.MinValue;
        _useHoldBlocksAttack = false;
        _useHoldLabel = string.Empty;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync().ConfigureAwait(false);
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }
}
