using Umpk.Game.Inventory;
using Umpk.Game.Items;

namespace Mcc.BotServer.Bots;

/// <summary>
/// Plans vanilla-equivalent container drag operations (left-drag even split and right-drag single placement)
/// as sequences of standard <see cref="ClickAction.Pickup"/> actions.
/// </summary>
/// <remarks>
/// Executing drag operations through <see cref="ClickAction.Pickup"/> keeps UMPK's click prediction pipeline
/// and state-id tracking consistent across all protocol versions while producing the exact same final slot
/// distribution as vanilla Minecraft's <c>QUICK_CRAFT</c> (mode 5) drag.
/// </remarks>
internal static class InventoryDragPlanner
{
    public static List<ClickAction.Pickup> PlanDragClicks(
        IReadOnlyList<ItemStack> slots,
        ItemStack cursor,
        MouseButton button,
        IReadOnlyList<int> targetSlots,
        bool isPlayerInventory,
        int? maxStackOverride = null)
    {
        var actions = new List<ClickAction.Pickup>();
        if (cursor.IsEmpty || targetSlots.Count == 0 || button is not (MouseButton.Left or MouseButton.Right))
            return actions;

        int maxStack = Math.Max(1, cursor.MaxStackSize);
        if (maxStackOverride is int ov && ov >= 1)
            maxStack = Math.Min(maxStack, ov);

        // Deduplicate while preserving drag order, keeping only valid & compatible slots.
        var seen = new HashSet<int>();
        var eligible = new List<(int Slot, int ExistingCount, int MaxAdd)>();
        foreach (int slot in targetSlots)
        {
            if (slot < 0 || slot >= slots.Count || !seen.Add(slot))
                continue;
            // Player window crafting output slot (0) cannot be placed into.
            if (isPlayerInventory && slot == 0)
                continue;

            ItemStack existing = slots[slot];
            if (existing.IsEmpty)
            {
                int slotLimit = isPlayerInventory && slot is >= 5 and <= 8 ? 1 : maxStack;
                eligible.Add((slot, 0, slotLimit));
            }
            else if (existing.IsSameItemSameComponents(cursor) && existing.Count < maxStack)
            {
                eligible.Add((slot, existing.Count, maxStack - existing.Count));
            }
        }

        if (eligible.Count == 0)
            return actions;

        int remaining = cursor.Count;

        if (button == MouseButton.Right)
        {
            // Vanilla right-drag: place 1 item into each eligible slot while cursor has items.
            foreach (var entry in eligible)
            {
                if (remaining <= 0)
                    break;
                if (entry.MaxAdd <= 0)
                    continue;
                actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Right));
                remaining--;
            }
            return actions;
        }

        // Vanilla left-drag: evenly split floor(cursorCount / eligibleCount) across eligible slots.
        int perSlot = remaining / eligible.Count;
        if (perSlot <= 0)
            return actions;

        // Single-slot drag with left mouse is identical to a single left-click place.
        if (eligible.Count == 1)
        {
            actions.Add(new ClickAction.Pickup(eligible[0].Slot, MouseButton.Left));
            return actions;
        }

        foreach (var entry in eligible)
        {
            if (remaining <= 0)
                break;

            int toAdd = Math.Min(perSlot, Math.Min(entry.MaxAdd, remaining));
            if (toAdd <= 0)
                continue;

            bool isArmorSlot = isPlayerInventory && entry.Slot is >= 5 and <= 8;

            // Case 1: Placing the entire remaining cursor into this slot (no overflow) -> 1 left-click.
            if (toAdd == remaining && entry.ExistingCount + remaining <= maxStack && !isArmorSlot)
            {
                actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Left));
                remaining = 0;
                break;
            }

            // Case 2: Empty non-armor slot where Left-place + Right-pick-half gets close to toAdd cheaply.
            // After Left-place (slot=C, cursor=0) + Right-pick (slot=floor(C/2), cursor=ceil(C/2)):
            // we get half = remaining / 2 in the slot using only 2 clicks, then right-click (toAdd - half) more.
            int half = remaining / 2;
            if (entry.ExistingCount == 0
                && !isArmorSlot
                && remaining >= 4
                && half <= toAdd
                && (2 + (toAdd - half)) < toAdd)
            {
                actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Left));
                actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Right));
                int extra = toAdd - half;
                for (int i = 0; i < extra; i++)
                {
                    actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Right));
                }
                remaining -= toAdd;
                continue;
            }

            // Case 3: General fallback -> right-click toAdd times.
            for (int i = 0; i < toAdd; i++)
            {
                actions.Add(new ClickAction.Pickup(entry.Slot, MouseButton.Right));
            }
            remaining -= toAdd;
        }

        return actions;
    }
}
