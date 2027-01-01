using Mcc.BotServer.Bots;
using Umpk.Game.World;
using Umpk.Geometry;
using Xunit;

namespace Mcc.BotServer.Tests;

public sealed class CarpetActionPackTests
{
    [Fact]
    public void EntityFilters_MatchVanillaPickableAttackableAndInteractableRules()
    {
        Assert.False(CarpetActionPack.IsPickableEntityType("minecraft:item"));
        Assert.False(CarpetActionPack.IsPickableEntityType("minecraft:experience_orb"));
        Assert.False(CarpetActionPack.IsPickableEntityType("minecraft:arrow"));
        Assert.False(CarpetActionPack.IsPickableEntityType("minecraft:text_display"));
        Assert.False(CarpetActionPack.IsAttackableEntityType("minecraft:leash_knot"));

        Assert.True(CarpetActionPack.IsPickableEntityType("minecraft:zombie"));
        Assert.True(CarpetActionPack.IsAttackableEntityType("minecraft:zombie"));
        Assert.True(CarpetActionPack.IsAttackableEntityType("minecraft:armor_stand"));
        Assert.True(CarpetActionPack.IsAttackableEntityType("minecraft:end_crystal"));
        Assert.True(CarpetActionPack.IsAttackableEntityType("minecraft:player"));

        Assert.True(CarpetActionPack.IsInteractableEntityType("minecraft:villager"));
        Assert.True(CarpetActionPack.IsInteractableEntityType("minecraft:minecart"));
        Assert.True(CarpetActionPack.IsInteractableEntityType("minecraft:item_frame"));
        Assert.False(CarpetActionPack.IsInteractableEntityType("minecraft:zombified_piglin"));
        Assert.False(CarpetActionPack.IsInteractableEntityType("minecraft:zombie"));
    }

    [Fact]
    public void ViewDirectionAndAabbRaycast_HitTargetInFrontAndRejectBehind()
    {
        // Looking along +Z (yaw = 0, pitch = 0) from eye (0, 65.62, 0).
        Vec3d eye = new(0, 65.62, 0);
        Vec3d dir = CarpetActionPack.ViewDirection(0f, 0f);
        Assert.InRange(dir.Z, 0.999, 1.001);

        Vec3d end = new(eye.X + dir.X * 4.5, eye.Y + dir.Y * 4.5, eye.Z + dir.Z * 4.5);
        Aabb behind = Aabb.OfSize(0, 64, -2.0, 0.6, 1.95);
        Aabb inFront = Aabb.OfSize(0, 64, 2.5, 0.6, 1.95);

        EntityHitResult hit = Raycast.CastEntities(eye, end, [behind, inFront]);
        Assert.True(hit.Hit);
        Assert.Equal(1, hit.CandidateIndex);
        Assert.InRange(hit.Distance, 2.1, 2.3);
    }

    [Fact]
    public void ActionState_FactoriesMatchCarpetSemantics()
    {
        var once = CarpetActionPack.ActionState.Once();
        Assert.Equal(1, once.Limit);
        Assert.Equal(1, once.Interval);
        Assert.False(once.IsContinuous);

        var cont = CarpetActionPack.ActionState.Continuous();
        Assert.Equal(-1, cont.Limit);
        Assert.Equal(1, cont.Interval);
        Assert.True(cont.IsContinuous);

        var interval = CarpetActionPack.ActionState.Every(12, 3);
        Assert.Equal(-1, interval.Limit);
        Assert.Equal(12, interval.Interval);
        Assert.Equal(15, interval.Next);
        Assert.Equal("interval:12+3", interval.Label);
    }

    [Fact]
    public void SharedProtocolData_Loads26_3RegistriesAndBlockInteractions()
    {
        var manager = new BotManager(_ => { }, _ => { });
        SharedProtocolData data = manager.GetProtocolData(777);
        Assert.Equal(777, data.Protocol);
        Assert.True(data.Registries.Items.Count > 1000);
        Assert.True(data.BlockInteractions.HasData);
        Assert.True(data.BlockInteractions.TryGetBlock(Umpk.Identifier.Parse("minecraft:stone"), out var stone));
        Assert.True(stone.PassiveUse);
        Assert.True(data.BlockInteractions.TryGetBlock(Umpk.Identifier.Parse("minecraft:chest"), out var chest));
        Assert.False(chest.PassiveUse);
    }
}
