using UnityEngine;

namespace RandomSpawn.Tasks
{
    /// <summary>
    /// Hands over a task's items: into the pack, or at the player's feet when it is full. The saga's GrantItem rule
    /// (RunService.GrantItem / DropAtPlayerFeet), checked against 1.0.32.
    /// </summary>
    /// <remarks>
    /// Every reward is marked picked up (ItemData.m_pickedUp), so it never counts as gathered: Player.OnInventoryChanged
    /// raises the pickup stat only for an item that enters the pack with the flag clear, and the flag is saved with a
    /// dropped item too (ItemDrop.Save). Inventory.CanAddItem is asked first because the name-based AddItem, finding no
    /// room part way, drops a single default stack and loses the rest.
    /// </remarks>
    internal static class TaskRewards
    {
        /// <summary>Gives Count of the item. "inventory", "dropped at your feet", or null when it could not be given.</summary>
        public static string Grant(Player player, string itemPrefab, int count)
        {
            if (player == null || string.IsNullOrEmpty(itemPrefab) || count <= 0) return null;   // Unity's ==
            var prefab = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(itemPrefab) : null;
            var drop = prefab != null ? prefab.GetComponent<ItemDrop>() : null;
            if (drop == null || drop.m_itemData == null) return null;

            var inventory = player.GetInventory();
            if (inventory != null && inventory.CanAddItem(prefab, count) &&
                inventory.AddItem(itemPrefab, count, drop.m_itemData.m_quality, drop.m_itemData.m_variant, 0L, string.Empty,
                                  cheated: false, pickedUp: true) != null)
                return "inventory";

            int max = Mathf.Max(1, drop.m_itemData.m_shared.m_maxStackSize);
            Vector3 feet = player.transform.position + player.transform.forward * 0.8f + Vector3.up * 0.5f;
            for (int left = count; left > 0;)
            {
                int n = Mathf.Min(left, max);
                left -= n;
                Vector2 jitter = Random.insideUnitCircle * 0.3f;
                var go = Object.Instantiate(prefab, feet + new Vector3(jitter.x, 0f, jitter.y), Quaternion.identity);
                var spawned = go != null ? go.GetComponent<ItemDrop>() : null;
                if (spawned == null) return null;
                ItemDrop.OnCreateNew(spawned);          // world level, not cheated
                spawned.m_itemData.m_pickedUp = true;   // saved by SetStack's Save below
                spawned.SetStack(n);
            }
            return "dropped at your feet";
        }

        /// <summary>The item's own name token ("$item_resin"), which MessageHud translates, or the prefab name.</summary>
        public static string Token(string itemPrefab)
        {
            var go = ObjectDB.instance != null ? ObjectDB.instance.GetItemPrefab(itemPrefab) : null;
            var drop = go != null ? go.GetComponent<ItemDrop>() : null;
            return drop != null && drop.m_itemData?.m_shared != null ? drop.m_itemData.m_shared.m_name : itemPrefab;
        }
    }
}
