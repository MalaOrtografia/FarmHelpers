using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Objects;

namespace HectorMods.FarmHelpers.Helpers
{
    /// <summary>
    /// Fences and gates never trap the helpers (v0.3.0, Héctor saw
    /// Valentina get stuck in a fence). Both helpers' pathfinding routes
    /// THROUGH fence/gate tiles: a gate tile costs a little more than
    /// open ground and a plain fence tile more still, so they prefer
    /// gates and openings but climb through the fence line when that is
    /// the way. When a helper is about to step onto a closed gate, the
    /// gate is opened with the vanilla toggle (same swing and sound as
    /// the player clicking it) and closed again once the helper has
    /// left and nobody is standing on or next to it. Gates the player
    /// opened themselves are never touched: only gates recorded here
    /// (opened by a helper) get closed. If the vanilla toggle somehow
    /// does not move the gate, the helper still walks through: fences
    /// are simply not solid for them.
    /// </summary>
    public static class GatePassage
    {
        // Walking cost of entering a gate / plain fence tile. Open
        // ground costs 1, so gates are preferred over fence lines and
        // both are avoided when a short way around exists.
        public const int GateTileCost = 2;
        public const int FenceTileCost = 5;

        private sealed class OpenedGate
        {
            public GameLocation Location;
            public Point Tile;
            public Fence Fence;
        }

        private static readonly List<OpenedGate> OpenedByHelpers = new List<OpenedGate>();

        public static bool IsFence(GameLocation location, Point tile, out Fence fence)
        {
            fence = null;
            if (location.objects.TryGetValue(new Vector2(tile.X, tile.Y), out StardewValley.Object obj)
                && obj is Fence found)
            {
                fence = found;
                return true;
            }
            return false;
        }

        /// <summary>Step cost for a fence/gate tile, or -1 if the tile has no fence.</summary>
        public static int StepCost(GameLocation location, Point tile)
        {
            if (!IsFence(location, tile, out Fence fence))
                return -1;
            return fence.isGate.Value ? GateTileCost : FenceTileCost;
        }

        /// <summary>
        /// Open the gate on this tile if it is a closed gate, recording
        /// that a helper opened it so it can be closed behind them.
        /// Plain fences and already-open gates need nothing.
        /// </summary>
        public static void EnsureOpen(GameLocation location, Point tile, IMonitor monitor)
        {
            if (!IsFence(location, tile, out Fence fence)
                || !fence.isGate.Value
                || fence.gatePosition.Value != 0)
                return;
            fence.checkForAction(Game1.player); // vanilla gate toggle: swing + sound
            if (fence.gatePosition.Value == 0)
                fence.gatePosition.Value = 88; // toggle did not take; open it directly
            if (!OpenedByHelpers.Exists(g => g.Location == location && g.Tile == tile))
                OpenedByHelpers.Add(new OpenedGate { Location = location, Tile = tile, Fence = fence });
            monitor.Log($"Helper opened the gate at {tile} in {location.Name} to pass through.", LogLevel.Debug);
        }

        /// <summary>
        /// Close every gate a helper opened in this location once nobody
        /// is on it or next to it (player, helpers, other characters;
        /// animals only block while standing on the gate tile itself).
        /// </summary>
        public static void Maintain(GameLocation location, IMonitor monitor)
        {
            CloseOpened(location, monitor, requireClearSurroundings: true);
        }

        /// <summary>
        /// Shift end / despawn: close helper-opened gates even if someone
        /// is merely next to them, but never on top of anyone standing
        /// on the gate tile.
        /// </summary>
        public static void CloseAll(GameLocation location, IMonitor monitor)
        {
            if (location != null)
                CloseOpened(location, monitor, requireClearSurroundings: false);
        }

        private static void CloseOpened(GameLocation location, IMonitor monitor, bool requireClearSurroundings)
        {
            for (int i = OpenedByHelpers.Count - 1; i >= 0; i--)
            {
                OpenedGate gate = OpenedByHelpers[i];
                if (gate.Location != location)
                    continue;
                // Gate removed/replaced, or someone already closed it.
                if (!IsFence(location, gate.Tile, out Fence fence)
                    || fence != gate.Fence
                    || !fence.isGate.Value
                    || fence.gatePosition.Value == 0)
                {
                    OpenedByHelpers.RemoveAt(i);
                    continue;
                }
                if (IsOccupied(location, gate.Tile, requireClearSurroundings))
                    continue;
                fence.checkForAction(Game1.player); // vanilla toggle closes it
                if (fence.gatePosition.Value != 0)
                    fence.gatePosition.Value = 0;
                OpenedByHelpers.RemoveAt(i);
                monitor.Log($"Helper closed the gate at {gate.Tile} in {location.Name} behind them.", LogLevel.Debug);
            }
        }

        private static bool IsOccupied(GameLocation location, Point tile, bool includeSurroundings)
        {
            int radius = includeSurroundings ? 1 : 0;
            if (Game1.player != null && Game1.player.currentLocation == location
                && Chebyshev(Game1.player.Tile, tile) <= radius)
                return true;
            foreach (NPC character in location.characters)
            {
                if (Chebyshev(character.Tile, tile) <= radius)
                    return true;
            }
            foreach (FarmAnimal animal in location.Animals.Values)
            {
                // An animal ON the gate blocks closing; one merely next
                // to it does not (closing sooner keeps it from wandering out).
                if (Chebyshev(animal.Tile, tile) <= 0)
                    return true;
            }
            return false;
        }

        private static int Chebyshev(Vector2 tile, Point other)
        {
            return Math.Max(
                Math.Abs((int)tile.X - other.X),
                Math.Abs((int)tile.Y - other.Y));
        }
    }
}
