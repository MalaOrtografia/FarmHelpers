using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Objects;

namespace HectorMods.FarmHelpers.Helpers
{
    /// <summary>
    /// Finds the chest designated for a helper: the chest that contains their marker item
    /// (Gustavo's matecito / Valentina's taco). Moving the item moves the deposit chest.
    ///
    /// v0.3.1 fix (Héctor: "Gustavo a pesar de tener su mate en el baúl, me da
    /// las cosas a mí"): the old search only looked at ONE location (the
    /// farm), so a matecito chest inside the farmhouse, a shed, the
    /// greenhouse or a barn/coop was invisible and the end-of-shift safety
    /// net handed the harvest to the player. FindAnywhere searches every
    /// game location plus every building interior, and marker matching is
    /// robust (ItemId, QualifiedItemId, or internal Name).
    /// </summary>
    public static class ChestFinder
    {
        public const string MatecitoId = "HectorMods.FarmHelpers.Matecito";
        public const string TacoId = "HectorMods.FarmHelpers.Taco";

        /// <summary>A designated chest plus where it actually is.</summary>
        public sealed class DesignatedChest
        {
            public Chest Chest;
            public GameLocation Location;

            public Point Tile => new Point(
                (int)this.Chest.TileLocation.X, (int)this.Chest.TileLocation.Y);

            public string Describe() =>
                $"{this.Location?.Name ?? "?"} at tile {this.Tile}";
        }

        private static bool MatchesMarker(Item item, string markerItemId)
        {
            if (item == null)
                return false;
            return item.ItemId == markerItemId
                || item.QualifiedItemId == "(O)" + markerItemId
                || (item.QualifiedItemId != null
                    && item.QualifiedItemId.EndsWith(markerItemId))
                || item.Name == markerItemId;
        }

        private static Chest FindIn(GameLocation location, string markerItemId)
        {
            if (location?.objects == null)
                return null;
            foreach (var obj in location.objects.Values)
            {
                if (obj is Chest chest
                    && chest.Items.Any(item => MatchesMarker(item, markerItemId)))
                    return chest;
            }
            return null;
        }

        /// <summary>Search a single location (kept for existing callers).</summary>
        public static Chest Find(GameLocation location, string markerItemId)
        {
            return FindIn(location, markerItemId);
        }

        /// <summary>
        /// Search everywhere a designated chest could reasonably be: the
        /// preferred location first (usually the farm, so a farm chest wins
        /// over a second marker chest indoors), then the farm, then every
        /// game location (farmhouse, greenhouse, town, ...), then every
        /// building interior (sheds, barns, coops, cabins, greenhouse).
        /// Returns the chest AND its location, or null if the marker is in
        /// no chest anywhere.
        /// </summary>
        public static DesignatedChest FindAnywhere(
            string markerItemId, GameLocation preferred = null)
        {
            var searched = new HashSet<GameLocation>();

            DesignatedChest Search(GameLocation location)
            {
                if (location == null || !searched.Add(location))
                    return null;
                Chest chest = FindIn(location, markerItemId);
                return chest != null
                    ? new DesignatedChest { Chest = chest, Location = location }
                    : null;
            }

            DesignatedChest found = Search(preferred) ?? Search(Game1.getFarm());
            if (found != null)
                return found;

            if (Game1.locations != null)
            {
                foreach (GameLocation location in Game1.locations)
                {
                    found = Search(location);
                    if (found != null)
                        return found;
                }
                // Building interiors are not all in Game1.locations.
                foreach (GameLocation location in Game1.locations)
                {
                    if (location?.buildings == null)
                        continue;
                    foreach (var building in location.buildings)
                    {
                        found = Search(building?.indoors?.Value);
                        if (found != null)
                            return found;
                    }
                }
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
