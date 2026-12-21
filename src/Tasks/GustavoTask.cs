using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Pathfinding;
using StardewValley.TerrainFeatures;
using HectorMods.FarmHelpers.Helpers;

namespace HectorMods.FarmHelpers.Tasks
{
    /// <summary>
    /// Gustavo: walks tile by tile to dry crops and waters them slowly, like a real character.
    /// Phase 1 (this prototype): watering only. Harvesting is queued the same way in phase 2.
    /// </summary>
    public class GustavoTask
    {
        private readonly IMonitor Monitor;
        private readonly ModConfig Config;
        private readonly Queue<Point> queue = new Queue<Point>();
        private double waitTimer;
        private bool walking;

        public NPC Npc { get; private set; }
        public int WateredToday { get; private set; }
        public int HarvestedToday { get; private set; }
        public bool IsWorking => this.Npc != null && (this.walking || this.queue.Count > 0 || this.waitTimer > 0);

        public GustavoTask(IMonitor monitor, ModConfig config)
        {
            this.Monitor = monitor;
            this.Config = config;
        }

        public void Spawn(GameLocation farm, NPC npc)
        {
            this.Npc = npc;
            farm.addCharacter(npc);
            this.RebuildQueue(farm);
            this.Monitor.Log($"Gustavo spawned with {this.queue.Count} dry crops queued.", LogLevel.Info);
        }

        public void Despawn()
        {
            this.Npc?.currentLocation?.characters.Remove(this.Npc);
            this.Npc = null;
            this.queue.Clear();
            this.walking = false;
        }

        private void RebuildQueue(GameLocation farm)
        {
            this.queue.Clear();
            var tiles = new List<Point>();
            foreach (var pair in farm.terrainFeatures.Pairs)
            {
                if (pair.Value is HoeDirt dirt
                    && dirt.crop != null
                    && !dirt.crop.dead.Value
                    && dirt.state.Value == HoeDirt.dry)
                {
                    tiles.Add(new Point((int)pair.Key.X, (int)pair.Key.Y));
                }
            }
            // nearest-first from Gustavo, so he works like a person, not a teleporting script
            Vector2 origin = this.Npc?.Tile ?? Vector2.Zero;
            foreach (Point tile in tiles.OrderBy(t => Vector2.Distance(origin, new Vector2(t.X, t.Y))))
                this.queue.Enqueue(tile);
        }

        public void Update(GameTime time)
        {
            if (this.Npc == null || Game1.currentLocation == null)
                return;
            if (this.waitTimer > 0)
            {
                this.waitTimer -= time.ElapsedGameTime.TotalSeconds;
                return;
            }
            if (this.walking)
                return; // PathFindController end-behavior clears this flag
            if (this.queue.Count == 0)
                return;

            Point target = this.queue.Dequeue();
            GameLocation farm = this.Npc.currentLocation;
            // stand next to the crop, not on it
            Point stand = new Point(target.X, target.Y + 1);
            if (!farm.isTilePassable(new xTile.Dimensions.Location(stand.X, stand.Y), Game1.viewport))
                stand = target;

            this.walking = true;
            this.Npc.controller = new PathFindController(
                this.Npc, farm, stand, facingDirection: 0,
                endBehaviorFunction: (character, location) =>
                {
                    this.walking = false;
                    this.WaterTile(location, target);
                });
            if (this.Npc.controller.pathToEndPoint == null || this.Npc.controller.pathToEndPoint.Count == 0)
            {
                // unreachable tile: skip it instead of getting stuck forever
                this.walking = false;
                this.Npc.controller = null;
            }
        }

        private void WaterTile(GameLocation farm, Point tile)
        {
            var key = new Vector2(tile.X, tile.Y);
            if (farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && dirt.state.Value == HoeDirt.dry)
            {
                dirt.state.Value = HoeDirt.watered;
                this.WateredToday++;
                farm.playSound("wateringCan");
            }
            // slow, deliberate pace: one tile at a time
            this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
        }

        public int ChargeForToday()
        {
            return this.WateredToday * this.Config.GustavoWateringPrice
                 + this.HarvestedToday * this.Config.GustavoHarvestPrice;
        }

        public void ResetDay()
        {
            this.WateredToday = 0;
            this.HarvestedToday = 0;
        }
    }
}
