using System.Text.Json.Nodes;
using Umpk.Client.Snapshots;
using Umpk.Game.Items;
using Umpk.Game.Items.Components;
using Umpk.Text;

namespace Mcc.BotServer.Protocol;

/// <summary>
/// Trim-safe JSON serialization helpers (using <see cref="JsonObject"/>/<see cref="JsonArray"/>
/// exclusively, with zero reflection) for bot inventory, open containers, and item stacks.
/// </summary>
internal static class JsonSerialization
{
    public static JsonObject SerializeStack(ItemStack stack)
    {
        if (stack.IsEmpty)
        {
            return new JsonObject
            {
                ["isEmpty"] = true,
                ["itemId"] = string.Empty,
                ["count"] = 0,
                ["customName"] = string.Empty,
                ["damage"] = 0,
                ["maxDamage"] = 0,
            };
        }

        var obj = new JsonObject
        {
            ["isEmpty"] = false,
            ["itemId"] = stack.Item.Id.ToString(),
            ["count"] = stack.Count,
            ["customName"] = stack.CustomName?.ToPlainText() ?? string.Empty,
            ["damage"] = stack.Damage,
            ["maxDamage"] = stack.MaxDamage,
        };

        var enchantments = new JsonArray();
        if (stack.Enchantments.Count > 0)
        {
            foreach (EnchantmentInstance ench in stack.Enchantments)
            {
                enchantments.Add((JsonNode)new JsonObject
                {
                    ["id"] = ench.Enchantment.Id.ToString(),
                    ["level"] = ench.Level,
                });
            }
        }
        else if (stack.Components.TryGet(DataComponents.StoredEnchantments, out StoredEnchantmentsComponent? stored)
                 && stored is not null
                 && stored.Enchantments.Count > 0)
        {
            foreach (EnchantmentInstance ench in stored.Enchantments)
            {
                enchantments.Add((JsonNode)new JsonObject
                {
                    ["id"] = ench.Enchantment.Id.ToString(),
                    ["level"] = ench.Level,
                });
            }
        }

        if (enchantments.Count > 0)
            obj["enchantments"] = enchantments;

        if (stack.Components.TryGet(DataComponents.EnchantmentGlintOverride, out EnchantmentGlintOverrideComponent? glint)
            && glint is not null)
        {
            obj["hasGlint"] = glint.ShowGlint;
        }
        else if (enchantments.Count > 0)
        {
            obj["hasGlint"] = true;
        }

        if (stack.Lore.Count > 0)
        {
            var loreArr = new JsonArray();
            foreach (Component line in stack.Lore)
                loreArr.Add((JsonNode?)JsonValue.Create(line.ToPlainText()));
            obj["lore"] = loreArr;
        }

        return obj;
    }

    public static JsonObject SerializePlayerInventory(
        PlayerInventorySnapshot snap,
        string attackMode,
        string useMode,
        bool sneaking)
    {
        var slots = new JsonArray();
        for (int i = 0; i < snap.Slots.Count; i++)
        {
            JsonObject slotJson = SerializeStack(snap.Slots[i]);
            slotJson["slot"] = i;
            slots.Add((JsonNode)slotJson);
        }

        return new JsonObject
        {
            ["stateId"] = snap.StateId,
            ["heldSlot"] = snap.HeldSlot,
            ["cursor"] = SerializeStack(snap.Cursor),
            ["slots"] = slots,
            ["attackMode"] = attackMode,
            ["useMode"] = useMode,
            ["sneaking"] = sneaking,
        };
    }

    public static JsonObject SerializeOpenContainer(
        OpenContainerSnapshot? snap,
        int heldSlot,
        string attackMode,
        string useMode,
        bool sneaking)
    {
        if (snap is null)
        {
            return new JsonObject
            {
                ["open"] = false,
                ["windowId"] = 0,
                ["heldSlot"] = heldSlot,
                ["attackMode"] = attackMode,
                ["useMode"] = useMode,
                ["sneaking"] = sneaking,
            };
        }

        var slots = new JsonArray();
        for (int i = 0; i < snap.Slots.Count; i++)
        {
            JsonObject slotJson = SerializeStack(snap.Slots[i]);
            slotJson["slot"] = i;
            slots.Add((JsonNode)slotJson);
        }

        int containerSlots = Math.Max(0, snap.Slots.Count - 36);

        return new JsonObject
        {
            ["open"] = true,
            ["windowId"] = snap.WindowId,
            ["stateId"] = snap.StateId,
            ["title"] = snap.Title?.ToPlainText() ?? string.Empty,
            ["menuType"] = snap.MenuType?.ToString() ?? snap.LegacyWindowType ?? string.Empty,
            ["slotCount"] = snap.Slots.Count,
            ["containerSlotCount"] = containerSlots,
            ["heldSlot"] = heldSlot,
            ["cursor"] = SerializeStack(snap.Cursor),
            ["slots"] = slots,
            ["attackMode"] = attackMode,
            ["useMode"] = useMode,
            ["sneaking"] = sneaking,
        };
    }
}
