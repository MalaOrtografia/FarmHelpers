using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.TerrainFeatures;

namespace HectorMods.FarmHelpers.Tasks
{
    /// <summary>
    /// Gustavo: walks tile by tile to dry crops and waters them slowly, like a real character.
    ///
    /// IMPORTANT (v0.1.1 fix): movement is fully manual and paced by real elapsed time.
    /// v0.1.0 used PathFindController, which on Android completed instantly and fired its
    /// end-behavior without walking, so the whole queue drained in successive ticks and
    /// every crop got watered at once. Here Gustavo physically moves his Position toward
    /// the next tile at a fixed tiles/second speed, then waits SecondsPerTile next to a
    /// crop before watering exactly ONE crop. The next crop is only targeted after that.
    /// </summary>
    public class GustavoTask
    {
        private enum State { Idle, Walking, WateringWait }

        private readonly IMonitor Monitor;
        private readonly ModConfig Config;
        private readonly Queue<Point> queue = new Queue<Point>();
        private readonly HashSet<Point> skippedToday = new HashSet<Point>();

        private State state = State.Idle;
        private Point targetCrop;
        private Point standTile;
        private double waitTimer;
        private double rescanTimer;
        private double targetTimer;
        private double walkAnimTimer;
        private int currentDirection = 2;

        public NPC Npc { get; private set; }
        public int WateredToday { get; private set; }
        public int HarvestedToday { get; private set; }
        public bool IsWorking => this.Npc != null && this.state != State.Idle;

        public GustavoTask(IMonitor monitor, ModConfig config)
        {
            this.Monitor = monitor;
            this.Config = config;
        }

        public void Spawn(GameLocation farm, NPC npc)
        {
            this.Npc = npc;
            this.Npc.controller = null; // never let a path controller move him
            farm.addCharacter(npc);
            this.state = State.Idle;
            this.rescanTimer = 0;
            this.RebuildQueue(farm);
            this.Monitor.Log($"Gustavo spawned at tile {this.Npc.Tile} with {this.queue.Count} dry crops queued.", LogLevel.Info);
        }

        public void Despawn()
        {
            this.Npc?.currentLocation?.characters.Remove(this.Npc);
            this.Npc = null;
            this.queue.Clear();
            this.state = State.Idle;
        }

        public void ResetDay()
        {
            this.WateredToday = 0;
            this.HarvestedToday = 0;
            this.skippedToday.Clear();
        }

        public int ChargeForToday()
        {
            return this.WateredToday * this.Config.GustavoWateringPrice
                 + this.HarvestedToday * this.Config.GustavoHarvestPrice;
        }

        private void RebuildQueue(GameLocation farm)
        {
            this.queue.Clear();
            var tiles = new List<Point>();
            foreach (var pair in farm.terrainFeatures.Pairs)
            {
                var tile = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (this.skippedToday.Contains(tile))
                    continue;
                if (pair.Value is HoeDirt dirt
                    && dirt.crop != null
                    && !dirt.crop.dead.Value
                    && dirt.state.Value == HoeDirt.dry)
                {
                    tiles.Add(tile);
                }
            }
            Vector2 origin = this.Npc?.Tile ?? Vector2.Zero;
            foreach (Point tile in tiles.OrderBy(t => Vector2.Distance(origin, new Vector2(t.X, t.Y))))
                this.queue.Enqueue(tile);
        }

        public void Update(GameTime time)
        {
            if (this.Npc == null)
                return;
            GameLocation farm = this.Npc.currentLocation;
            if (farm == null)
                return;

            // Clamp dt so lag spikes / time-speed mods can never teleport him.
            double dt = Math.Min(time.ElapsedGameTime.TotalSeconds, 0.05);
            if (dt <= 0)
                return;

            switch (this.state)
            {
                case State.Idle:
                    this.UpdateIdle(farm, dt);
                    break;
                case State.Walking:
                    this.UpdateWalking(farm, dt);
                    break;
                case State.WateringWait:
                    this.UpdateWateringWait(farm, dt);
                    break;
            }
        }

        private void UpdateIdle(GameLocation farm, double dt)
        {
            if (this.queue.Count == 0)
            {
                // Re-scan periodically instead of only at spawn, so crops planted
                // or dried later in the shift still get watered.
                this.rescanTimer -= dt;
                if (this.rescanTimer > 0)
                    return;
                this.rescanTimer = 5.0;
                this.RebuildQueue(farm);
                if (this.queue.Count > 0)
                    this.Monitor.Log($"Gustavo re-scanned: {this.queue.Count} dry crops queued.", LogLevel.Info);
                if (this.queue.Count == 0)
                    return;
            }

            Point crop = this.queue.Dequeue();
            if (!this.IsDryCrop(farm, crop))
                return; // already watered/removed; try next on the following tick

            Point? stand = this.FindStandTile(farm, crop);
            if (stand == null)
            {
                this.Monitor.Log($"Gustavo: no reachable tile next to crop {crop}, skipping it today.", LogLevel.Warn);
                this.skippedToday.Add(crop);
                return;
            }

            this.targetCrop = crop;
            this.standTile = stand.Value;
            this.targetTimer = 0;
            this.state = State.Walking;
            this.Monitor.Log($"Gustavo heading to crop {crop} (stand {this.standTile}), {this.queue.Count} left in queue.", LogLevel.Debug);
        }

        private void UpdateWalking(GameLocation farm, double dt)
        {
            if (!this.IsDryCrop(farm, this.targetCrop))
            {
                this.state = State.Idle;
                return;
            }

            Vector2 destination = new Vector2(this.standTile.X * Game1.tileSize, this.standTile.Y * Game1.tileSize);
            Vector2 delta = destination - this.Npc.Position;
            float distance = delta.Length();

            if (distance <= 2f)
            {
                // Arrived next to the crop: wait the full per-tile time BEFORE watering.
                this.Npc.Position = destination;
                this.FaceToward(this.targetCrop);
                this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                this.state = State.WateringWait;
                return;
            }

            // Timeout: if he cannot reach it (fence, building, blocked), skip it
            // instead of getting stuck or watering from a distance.
            this.targetTimer += dt;
            double timeout = 10.0 + distance / Game1.tileSize / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.0;
            if (this.targetTimer > timeout)
            {
                this.Monitor.Log($"Gustavo: could not reach crop {this.targetCrop} in {timeout:0}s, skipping it today.", LogLevel.Warn);
                this.skippedToday.Add(this.targetCrop);
                this.state = State.Idle;
                return;
            }

            // Step tile by tile: move toward the centre of the next tile on the
            // dominant axis, at a fixed character-like speed.
            Point currentTile = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            Point nextTile = this.ChooseNextTile(farm, currentTile);
            if (nextTile == currentTile && currentTile != this.standTile)
            {
                // Boxed in right now; wait for the timeout to skip this crop.
                return;
            }

            Vector2 waypoint = new Vector2(nextTile.X * Game1.tileSize, nextTile.Y * Game1.tileSize);
            Vector2 step = waypoint - this.Npc.Position;
            float stepDistance = step.Length();
            float maxStep = (float)(Math.Max(0.5, this.Config.WalkTilesPerSecond) * Game1.tileSize * dt);

            if (stepDistance > 0.01f)
            {
                Vector2 move = step / stepDistance * Math.Min(stepDistance, maxStep);
                this.Npc.Position += move;
                this.FaceDirection(move);
                this.AnimateWalk(dt);
            }
        }

        private void UpdateWateringWait(GameLocation farm, double dt)
        {
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;

            // Only ever water from right next to the crop (max 1 tile away).
            float tileDistance = Vector2.Distance(this.Npc.Tile, new Vector2(this.targetCrop.X, this.targetCrop.Y));
            if (tileDistance <= 1.5f && this.IsDryCrop(farm, this.targetCrop))
            {
                var key = new Vector2(this.targetCrop.X, this.targetCrop.Y);
                if (farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                    && feature is HoeDirt dirt)
                {
                    dirt.state.Value = HoeDirt.watered;
                    this.WateredToday++;
                    if (Game1.currentLocation == farm)
                        farm.playSound("wateringCan");
                    this.Monitor.Log($"Gustavo watered crop {this.targetCrop} ({this.WateredToday} today, {this.queue.Count} left in queue).", LogLevel.Info);
                }
            }
            else
            {
                this.Monitor.Log($"Gustavo: crop {this.targetCrop} no longer dry or out of reach, not watering.", LogLevel.Debug);
            }

            // Exactly one crop per wait cycle; the next target starts only now.
            this.state = State.Idle;
            this.rescanTimer = Math.Min(this.rescanTimer, 1.0);
        }

        private bool IsDryCrop(GameLocation farm, Point tile)
        {
            var key = new Vector2(tile.X, tile.Y);
            return farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && dirt.crop != null
                && !dirt.crop.dead.Value
                && dirt.state.Value == HoeDirt.dry;
        }

        private Point? FindStandTile(GameLocation farm, Point crop)
        {
            var candidates = new[]
            {
                new Point(crop.X, crop.Y + 1),
                new Point(crop.X, crop.Y - 1),
                new Point(crop.X - 1, crop.Y),
                new Point(crop.X + 1, crop.Y),
            };
            Vector2 origin = this.Npc.Tile;
            foreach (Point candidate in candidates.OrderBy(c => Vector2.Distance(origin, new Vector2(c.X, c.Y))))
            {
                if (this.IsWalkable(farm, candidate))
                    return candidate;
            }
            return null;
        }

        private Point ChooseNextTile(GameLocation farm, Point current)
        {
            if (current == this.standTile)
                return current;

            int dx = Math.Sign(this.standTile.X - current.X);
            int dy = Math.Sign(this.standTile.Y - current.Y);

            // Prefer the axis with the greater remaining distance, fall back to the other.
            var options = new List<Point>();
            if (Math.Abs(this.standTile.X - current.X) >= Math.Abs(this.standTile.Y - current.Y))
            {
                if (dx != 0) options.Add(new Point(current.X + dx, current.Y));
                if (dy != 0) options.Add(new Point(current.X, current.Y + dy));
            }
            else
            {
                if (dy != 0) options.Add(new Point(current.X, current.Y + dy));
                if (dx != 0) options.Add(new Point(current.X + dx, current.Y));
            }

            foreach (Point option in options)
            {
                if (option == this.standTile || this.IsWalkable(farm, option))
                    return option;
            }
            return current;
        }

        private bool IsWalkable(GameLocation farm, Point tile)
        {
            if (!farm.isTilePassable(new xTile.Dimensions.Location(tile.X, tile.Y), Game1.viewport))
                return false;
            // Don't trample planted crops while walking to the next one.
            var key = new Vector2(tile.X, tile.Y);
            if (farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && dirt.crop != null)
                return false;
            return true;
        }

        private void FaceDirection(Vector2 move)
        {
            int direction;
            if (Math.Abs(move.X) > Math.Abs(move.Y))
                direction = move.X > 0 ? 1 : 3; // right / left
            else
                direction = move.Y > 0 ? 2 : 0; // down / up
            if (this.currentDirection != direction)
            {
                this.currentDirection = direction;
                this.Npc.faceDirection(direction);
            }
        }

        private void FaceToward(Point tile)
        {
            Vector2 delta = new Vector2(tile.X, tile.Y) - this.Npc.Tile;
            if (delta.LengthSquared() > 0.01f)
                this.FaceDirection(delta);
            if (this.Npc.Sprite != null)
                this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4;
        }

        // Sprite sheet rows are down/right/up/left, while facing values are up/right/down/left.
        private int SpriteRow()
        {
            switch (this.currentDirection)
            {
                case 0: return 2; // up
                case 1: return 1; // right
                case 3: return 3; // left
                default: return 0; // down
            }
        }

        private void AnimateWalk(double dt)
        {
            if (this.Npc.Sprite == null)
                return;
            this.walkAnimTimer += dt;
            int frame = (int)(this.walkAnimTimer * 6) % 4;
            this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4 + frame;
        }
    }
}
