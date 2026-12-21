using System.Linq;
using StardewValley;
using StardewValley.Objects;

namespace HectorMods.FarmHelpers.Helpers
{
    /// <summary>
    /// Finds the chest designated for a helper: the chest that contains their marker item
    /// (Gustavo's matecito / Valentina's taco). Moving the item moves the deposit chest.
    /// </summary>
    public static class ChestFinder
    {
        public const string MatecitoId = "HectorMods.FarmHelpers.Matecito";
        public const string TacoId = "HectorMods.FarmHelpers.Taco";

        public static Chest Find(GameLocation location, string markerItemId)
        {
            foreach (var obj in location.objects.Values)
            {
                if (obj is Chest chest && chest.Items.Any(item => item != null && item.ItemId == markerItemId))
                    return chest;
            }
            return null;
        }

        public static bool Deposit(Chest chest, Item item)
        {
            if (chest == null || item == null)
                return false;
            return chest.addItem(item) == null; // null remainder = fully deposited
        }
    }
}
