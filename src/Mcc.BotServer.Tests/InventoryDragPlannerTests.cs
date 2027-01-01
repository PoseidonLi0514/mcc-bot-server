using System.Reflection;
using Mcc.BotServer.Bots;
using Umpk.Client;
using Umpk.Data.Java;
using Umpk.Game.Inventory;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Game.Registries;
using Xunit;

namespace Mcc.BotServer.Tests;

public sealed class InventoryDragPlannerTests
{
    private static readonly RegistryAccess Regs = JavaGameData.Registries(777);
    private static readonly RegistryEntry<ItemDefinition> Stone = Regs.Items.First(i => i.Id.ToString() == "minecraft:stone");
    private static readonly RegistryEntry<ItemDefinition> Dirt = Regs.Items.First(i => i.Id.ToString() == "minecraft:dirt");
    private static readonly RegistryEntry<ItemDefinition> EnderPearl = Regs.Items.First(i => i.Id.ToString() == "minecraft:ender_pearl");

    private static SlotLayout CreateLayout(int slotCount, bool isPlayerInventory)
    {
        Type t = typeof(UmpkClient).Assembly.GetType("Umpk.Client.Internal.GenericLayouts")!;
        MethodInfo m = t.GetMethod("For", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        return (SlotLayout)m.Invoke(null, [slotCount, isPlayerInventory])!;
    }

    private static ContainerSnapshot ExecutePlannedDrag(
        ItemStack[] initialSlots,
        ItemStack initialCursor,
        MouseButton button,
        int[] targetSlots,
        bool isPlayerInventory,
        out int clickCount)
    {
        List<ClickAction.Pickup> plan = InventoryDragPlanner.PlanDragClicks(
            initialSlots, initialCursor, button, targetSlots, isPlayerInventory);
        clickCount = plan.Count;

        SlotLayout layout = CreateLayout(initialSlots.Length, isPlayerInventory);
        var state = new ContainerSnapshot(initialSlots, initialCursor, 1);
        foreach (ClickAction.Pickup step in plan)
        {
            state = ClickSimulator.Apply(state, step, layout).State;
        }
        return state;
    }

    [Fact]
    public void LeftDrag_TwoEmptySlots_64Items_Splits32And32InThreeClicks()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 46).ToArray();
        ContainerSnapshot result = ExecutePlannedDrag(
            slots, new ItemStack(Stone, 64), MouseButton.Left, [9, 10], true, out int clicks);

        Assert.Equal(3, clicks);
        Assert.Equal(32, result.GetSlot(9).Count);
        Assert.Equal(32, result.GetSlot(10).Count);
        Assert.True(result.Cursor.IsEmpty);
    }

    [Fact]
    public void LeftDrag_ThreeEmptySlots_64Items_Splits21EachWithRemainder1()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 46).ToArray();
        ContainerSnapshot result = ExecutePlannedDrag(
            slots, new ItemStack(Stone, 64), MouseButton.Left, [9, 10, 11], true, out int clicks);

        Assert.Equal(21, result.GetSlot(9).Count);
        Assert.Equal(21, result.GetSlot(10).Count);
        Assert.Equal(21, result.GetSlot(11).Count);
        Assert.Equal(1, result.Cursor.Count);
        Assert.True(clicks < 63, $"Expected halving optimization to reduce clicks below 63, got {clicks}");
    }

    [Fact]
    public void LeftDrag_FourEmptySlots_64Items_Splits16EachNoRemainder()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 63).ToArray();
        ContainerSnapshot result = ExecutePlannedDrag(
            slots, new ItemStack(Stone, 64), MouseButton.Left, [0, 1, 2, 3], false, out int _);

        Assert.Equal(16, result.GetSlot(0).Count);
        Assert.Equal(16, result.GetSlot(1).Count);
        Assert.Equal(16, result.GetSlot(2).Count);
        Assert.Equal(16, result.GetSlot(3).Count);
        Assert.True(result.Cursor.IsEmpty);
    }

    [Fact]
    public void LeftDrag_SingleSlot_PlacesAllInOneClick()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 46).ToArray();
        ContainerSnapshot result = ExecutePlannedDrag(
            slots, new ItemStack(Stone, 25), MouseButton.Left, [18], true, out int clicks);

        Assert.Equal(1, clicks);
        Assert.Equal(25, result.GetSlot(18).Count);
        Assert.True(result.Cursor.IsEmpty);
    }

    [Fact]
    public void LeftDrag_RespectsPartialStacksMaxStackAndSkipsIncompatibleSlots()
    {
        ItemStack pearl14 = new ItemStack(EnderPearl, 14).With(DataComponents.MaxStackSize, new MaxStackSizeComponent(16));
        ItemStack pearl12 = new ItemStack(EnderPearl, 12).With(DataComponents.MaxStackSize, new MaxStackSizeComponent(16));

        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 63).ToArray();
        slots[0] = pearl14;                // room = 2 (max 16)
        slots[1] = new ItemStack(Dirt, 5); // incompatible -> skipped
        slots[2] = ItemStack.Empty;        // room = 16

        // Cursor has 12 ender pearls across 2 eligible slots (0 and 2) -> perSlot = 6
        // Slot 0 gets capped at +2 (14 -> 16), Slot 2 gets +6 (0 -> 6), cursor keeps 4.
        ContainerSnapshot result = ExecutePlannedDrag(
            slots, pearl12, MouseButton.Left, [0, 1, 2], false, out int _);

        Assert.Equal(16, result.GetSlot(0).Count);
        Assert.Equal(5, result.GetSlot(1).Count);
        Assert.Equal(Dirt.Id, result.GetSlot(1).Item.Id);
        Assert.Equal(6, result.GetSlot(2).Count);
        Assert.Equal(4, result.Cursor.Count);
    }

    [Fact]
    public void LeftDrag_HonorsClientMaxStackOverride()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 63).ToArray();
        slots[0] = new ItemStack(EnderPearl, 14);
        slots[1] = ItemStack.Empty;

        List<ClickAction.Pickup> plan = InventoryDragPlanner.PlanDragClicks(
            slots, new ItemStack(EnderPearl, 12), MouseButton.Left, [0, 1], false, maxStackOverride: 16);

        // Slot 0 should only receive 2 clicks (to cap at 16), slot 1 receives 6 items (2 clicks via halving: 10->5 + 1 right = 3 clicks)
        SlotLayout layout = CreateLayout(63, false);
        var state = new ContainerSnapshot(slots, new ItemStack(EnderPearl, 12), 1);
        foreach (ClickAction.Pickup step in plan)
            state = ClickSimulator.Apply(state, step, layout).State;

        Assert.Equal(16, state.GetSlot(0).Count);
        Assert.Equal(6, state.GetSlot(1).Count);
        Assert.Equal(4, state.Cursor.Count);
    }

    [Fact]
    public void RightDrag_PlacesOnePerSlotUntilCursorRunsOut()
    {
        ItemStack[] slots = Enumerable.Repeat(ItemStack.Empty, 63).ToArray();
        slots[1] = new ItemStack(Stone, 64); // already full -> skipped

        ContainerSnapshot result = ExecutePlannedDrag(
            slots, new ItemStack(Stone, 3), MouseButton.Right, [0, 1, 2, 3, 4], false, out int clicks);

        Assert.Equal(3, clicks);
        Assert.Equal(1, result.GetSlot(0).Count);
        Assert.Equal(64, result.GetSlot(1).Count);
        Assert.Equal(1, result.GetSlot(2).Count);
        Assert.Equal(1, result.GetSlot(3).Count);
        Assert.True(result.GetSlot(4).IsEmpty);
        Assert.True(result.Cursor.IsEmpty);
    }
}
