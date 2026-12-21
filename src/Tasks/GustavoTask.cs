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
    ///
    /// v0.2.1 break pose: at 12:00 Gustavo no longer disappears. He stops
    /// where he is, faces the camera and drinks mate (sprite row 4, frames
    /// 16-19: mate low, raised to his mouth, sipping with eyes closed,
    /// lowering it), thermos in the other hand. He also strolls slowly
    /// around the farm while drinking (rows 5-6 are the same poses with
    /// one foot raised, alternated for steps), never through crops, and
    /// at 14:00 resumes work from wherever he ended up.
    ///
    /// v0.1.2 routing: there is no fixed queue sorted from the spawn point (that made
    /// Gustavo criss-cross the field, end to end). After every watering he re-scans
    /// and picks the dry crop nearest to his CURRENT position, measured by real
    /// walking-path cost (Dijkstra over tiles), with a small preference for staying
    /// in the same row and continuing in the same horizontal direction, so he works
    /// contiguous rows like a person. Stepping on a planted crop tile costs a lot in
    /// the path search, so he walks around crops whenever a reasonable path exists
    /// and only crosses them when a crop is otherwise unreachable (e.g. the middle
    /// of a solid block).
    /// </summary>
    public class GustavoTask
    {
        private enum State { Idle, Walking, WateringWait, Break }

        private readonly IMonitor Monitor;
        private readonly ModConfig Config;
        // Cost of stepping onto a planted crop tile in the path search: high enough
        // that he walks around crops, low enough that enclosed crops stay reachable.
        private const int CropTileCost = 8;

        private readonly Queue<Point> path = new Queue<Point>();
        private readonly HashSet<Point> skippedToday = new HashSet<Point>();

        private State state = State.Idle;
        private Point targetCrop;
        private Point standTile;
        private Point? lastWateredCrop;
        private int lastRowDirectionX;
        private double waitTimer;
        private double rescanTimer;
        private double targetTimer;
        private double targetTimeout = 30.0;
        private double walkAnimTimer;
        private int currentDirection = 2;
        private double breakTimer;
        private readonly Random rng = new Random();
        private Point breakAnchor;
        private double strollWaitTimer;
        private double strollTimer;
        private double strollTimeout;
        private double strideTimer;
        // Break pose frames live in rows 4-6 of gustavo.png (sheet is
        // 64x224: 4 walking rows + mate-drinking row + the same poses
        // with left/right foot raised for strolling steps), frames 16-27.
        private const int BreakFrameBase = 16;

        public NPC Npc { get; private set; }
        public int WateredToday { get; private set; }
        public int HarvestedToday { get; private set; }
        public bool IsWorking => this.Npc != null && this.state != State.Idle && this.state != State.Break;
        public bool OnBreak { get; private set; }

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
            this.OnBreak = false;
            this.state = State.Idle;
            this.rescanTimer = 0;
            this.path.Clear();
            this.lastWateredCrop = null;
            this.lastRowDirectionX = 0;
            this.Monitor.Log($"Gustavo spawned at tile {this.Npc.Tile} with {this.ScanDryCrops(farm).Count} dry crops to water.", LogLevel.Info);
        }

        public void Despawn()
        {
            this.Npc?.currentLocation?.characters.Remove(this.Npc);
            this.Npc = null;
            this.OnBreak = false;
            this.path.Clear();
            this.state = State.Idle;
        }

        public void ResetDay()
        {
            this.WateredToday = 0;
            this.HarvestedToday = 0;
            this.skippedToday.Clear();
            this.lastWateredCrop = null;
            this.lastRowDirectionX = 0;
        }

        public int ChargeForToday()
        {
            return this.WateredToday * this.Config.GustavoWateringPrice
                 + this.HarvestedToday * this.Config.GustavoHarvestPrice;
        }

        private List<Point> ScanDryCrops(GameLocation farm)
        {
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
            return tiles;
        }

        /// <summary>
        /// Pick the next crop dynamically: nearest to Gustavo's CURRENT position by
        /// walking-path cost, re-evaluated after every watering. A small bonus for
        /// the row he just watered (and for continuing in the same direction along
        /// it) keeps him working contiguous rows instead of zig-zagging.
        /// Returns false when no dry crop is reachable right now.
        /// </summary>
        private bool TryChooseNextCrop(GameLocation farm, List<Point> dryCrops)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(farm, origin, distances, parents);

            int referenceRow = this.lastWateredCrop?.Y ?? origin.Y;
            bool found = false;
            double bestScore = double.MaxValue;
            Point bestCrop = default;
            Point bestStand = default;

            foreach (Point crop in dryCrops)
            {
                // Stand next to the crop if possible; standing on the crop itself
                // is a last resort (extra penalty), for solid blocks with no gaps.
                var stands = new[]
                {
                    new Point(crop.X, crop.Y + 1),
                    new Point(crop.X, crop.Y - 1),
                    new Point(crop.X - 1, crop.Y),
                    new Point(crop.X + 1, crop.Y),
                    crop,
                };
                for (int i = 0; i < stands.Length; i++)
                {
                    Point stand = stands[i];
                    if (!distances.TryGetValue(stand, out int cost))
                        continue;

                    double score = cost;
                    if (i == stands.Length - 1)
                        score += 4.0; // prefer not to stand on the crop itself
                    if (crop.Y == referenceRow)
                    {
                        score -= 0.35; // finish the row he is working
                        if (this.lastWateredCrop != null && this.lastRowDirectionX != 0)
                        {
                            int direction = Math.Sign(crop.X - this.lastWateredCrop.Value.X);
                            if (direction == this.lastRowDirectionX)
                                score -= 0.15; // keep going the same way along the row
                            else if (direction != 0)
                                score += 0.15;
                        }
                    }

                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestCrop = crop;
                        bestStand = stand;
                        found = true;
                    }
                }
            }

            if (!found)
                return false;

            this.targetCrop = bestCrop;
            this.standTile = bestStand;
            this.path.Clear();
            foreach (Point step in this.ReconstructPath(parents, origin, bestStand))
                this.path.Enqueue(step);
            this.targetTimer = 0;
            this.targetTimeout = 10.0 + this.path.Count / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.5;
            this.state = State.Walking;
            this.Monitor.Log($"Gustavo heading to crop {bestCrop} (stand {bestStand}, path {this.path.Count} tiles, {dryCrops.Count - 1} dry crops after this one).", LogLevel.Debug);
            return true;
        }

        private void RunDijkstra(GameLocation farm, Point origin, Dictionary<Point, int> distances, Dictionary<Point, Point> parents)
        {
            int width = farm.Map?.Layers?[0]?.LayerWidth ?? 0;
            int height = farm.Map?.Layers?[0]?.LayerHeight ?? 0;
            var frontier = new PriorityQueue<Point, int>();
            distances[origin] = 0;
            frontier.Enqueue(origin, 0);

            var directions = new[] { new Point(1, 0), new Point(-1, 0), new Point(0, 1), new Point(0, -1) };
            while (frontier.TryDequeue(out Point current, out int currentCost))
            {
                if (currentCost > distances[current])
                    continue;
                foreach (Point direction in directions)
                {
                    var next = new Point(current.X + direction.X, current.Y + direction.Y);
                    if (width > 0 && (next.X < 0 || next.Y < 0 || next.X >= width || next.Y >= height))
                        continue;
                    int stepCost = this.TileStepCost(farm, next);
                    if (stepCost < 0)
                        continue;
                    int newCost = currentCost + stepCost;
                    if (!distances.TryGetValue(next, out int known) || newCost < known)
                    {
                        distances[next] = newCost;
                        parents[next] = current;
                        frontier.Enqueue(next, newCost);
                    }
                }
            }
        }

        private List<Point> ReconstructPath(Dictionary<Point, Point> parents, Point origin, Point destination)
        {
            var steps = new List<Point>();
            Point current = destination;
            while (current != origin)
            {
                steps.Add(current);
                if (!parents.TryGetValue(current, out Point parent))
                    break;
                current = parent;
            }
            steps.Reverse();
            return steps;
        }

        /// <summary>Walking cost of entering a tile, or -1 if impassable.</summary>
        private int TileStepCost(GameLocation farm, Point tile)
        {
            if (!farm.isTilePassable(new xTile.Dimensions.Location(tile.X, tile.Y), Game1.viewport))
                return -1;
            return this.HasPlantedCrop(farm, tile) ? CropTileCost : 1;
        }

        private bool HasPlantedCrop(GameLocation farm, Point tile)
        {
            var key = new Vector2(tile.X, tile.Y);
            return farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && dirt.crop != null;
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
                case State.Break:
                    this.UpdateBreak(dt);
                    break;
            }
        }

        /// <summary>
        /// Lunch break (12:00-14:00): Gustavo stays right where he is,
        /// puts the watering can away, takes out his mate and thermos and
        /// drinks, facing the camera so the pose is visible. Whatever crop
        /// he was heading to is dropped (it is re-scanned at 14:00 if still
        /// dry); the day's counters are untouched.
        /// </summary>
        public void SetOnBreak(bool onBreak)
        {
            if (this.OnBreak == onBreak)
                return;
            this.OnBreak = onBreak;
            this.breakTimer = 0;
            if (this.Npc == null)
                return;
            if (onBreak)
            {
                this.path.Clear();
                this.breakAnchor = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
                this.strollWaitTimer = 2.5; // first sip standing, then stroll
                this.strideTimer = 0;
                this.state = State.Break;
                this.currentDirection = 2; // face the camera
                this.Npc.faceDirection(2);
                if (this.Npc.Sprite != null)
                    this.Npc.Sprite.CurrentFrame = BreakFrameBase;
                this.Monitor.Log($"Gustavo on lunch break at tile {this.Npc.Tile}: mate and thermos out, drinking and strolling around the farm until 14:00.", LogLevel.Info);
            }
            else
            {
                this.path.Clear();
                this.state = State.Idle;
                this.rescanTimer = 0;
                if (this.Npc.Sprite != null)
                    this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4;
                this.Monitor.Log($"Gustavo finished his mate at tile {this.Npc.Tile}, back to work from there.", LogLevel.Info);
            }
        }

        private void UpdateBreak(double dt)
        {
            GameLocation farm = this.Npc.currentLocation;
            bool strolling = this.UpdateStroll(farm, dt);

            // Sip cycle (~4.8s): mate low -> raised -> sipping (bobbing
            // between the two raised frames) -> lowering -> rest, repeat.
            // While strolling, the same poses alternate with the
            // foot-raised rows so his legs step as he walks.
            this.breakTimer += dt;
            double phase = this.breakTimer % 4.8;
            int frame;
            if (phase < 0.8) frame = 0;       // mate held low
            else if (phase < 1.4) frame = 1;  // raised to his mouth
            else if (phase < 2.0) frame = 2;  // sipping, eyes closed
            else if (phase < 2.6) frame = 1;  // bob down
            else if (phase < 3.2) frame = 2;  // sip again
            else if (phase < 4.0) frame = 3;  // lowering it, content
            else frame = 0;                   // rest before the next sip
            int strideRow = 0;
            if (strolling)
            {
                this.strideTimer += dt;
                int step = (int)(this.strideTimer / 0.38) % 4;
                strideRow = step == 1 ? 1 : step == 3 ? 2 : 0;
            }
            else
            {
                this.strideTimer = 0;
            }
            if (this.Npc.Sprite != null)
                this.Npc.Sprite.CurrentFrame = BreakFrameBase + strideRow * 4 + frame;
        }

        /// <summary>
        /// Slow lunch stroll: walk a few tiles, stand drinking a while,
        /// walk a bit more. Destinations stay near where the break
        /// started and paths never cross planted crops or warp tiles;
        /// if a leg gets blocked it is abandoned, never forced.
        /// Returns true while actually walking.
        /// </summary>
        private bool UpdateStroll(GameLocation farm, double dt)
        {
            if (this.strollWaitTimer > 0)
            {
                this.strollWaitTimer -= dt;
                return false;
            }
            if (this.path.Count == 0 && !this.TryPickStrollDestination(farm))
            {
                this.strollWaitTimer = 5.0; // nowhere nice to stroll; sip here
                return false;
            }

            this.strollTimer += dt;
            if (this.strollTimer > this.strollTimeout)
            {
                this.path.Clear();
                this.strollWaitTimer = 3.0;
                return false;
            }

            while (this.path.Count > 0)
            {
                Point waypointTile = this.path.Peek();
                Vector2 waypoint = new Vector2(waypointTile.X * Game1.tileSize, waypointTile.Y * Game1.tileSize);
                if (Vector2.Distance(this.Npc.Position, waypoint) > 2f)
                    break;
                this.Npc.Position = waypoint;
                this.path.Dequeue();
            }
            if (this.path.Count == 0)
            {
                this.strollWaitTimer = 4.0 + this.rng.NextDouble() * 5.0;
                return false;
            }

            Point nextTile = this.path.Peek();
            if (this.TileStepCost(farm, nextTile) < 0 || this.HasPlantedCrop(farm, nextTile))
            {
                this.path.Clear();
                this.strollWaitTimer = 3.0;
                return false;
            }
            Vector2 destination = new Vector2(nextTile.X * Game1.tileSize, nextTile.Y * Game1.tileSize);
            Vector2 step = destination - this.Npc.Position;
            float stepDistance = step.Length();
            // Strolling pace: half his working walk speed, mate in hand.
            float maxStep = (float)(Math.Max(0.4, this.Config.WalkTilesPerSecond * 0.5) * Game1.tileSize * dt);
            if (stepDistance > 0.01f)
            {
                this.Npc.Position += step / stepDistance * Math.Min(stepDistance, maxStep);
                return true;
            }
            return false;
        }

        private bool TryPickStrollDestination(GameLocation farm)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(farm, origin, distances, parents);

            for (int attempt = 0; attempt < 12; attempt++)
            {
                var candidate = new Point(
                    this.breakAnchor.X + this.rng.Next(-8, 9),
                    this.breakAnchor.Y + this.rng.Next(-8, 9));
                double fromHere = Vector2.Distance(origin.ToVector2(), candidate.ToVector2());
                if (fromHere < 3 || fromHere > 10)
                    continue;
                if (!distances.ContainsKey(candidate)
                    || this.TileStepCost(farm, candidate) < 0
                    || this.HasPlantedCrop(farm, candidate)
                    || farm.warps.Any(w => w.X == candidate.X && w.Y == candidate.Y))
                    continue;
                List<Point> steps = this.ReconstructPath(parents, origin, candidate);
                // The whole stroll path must stay out of the crops.
                if (steps.Exists(t => this.HasPlantedCrop(farm, t)
                    || farm.warps.Any(w => w.X == t.X && w.Y == t.Y)))
                    continue;
                this.path.Clear();
                foreach (Point stepTile in steps)
                    this.path.Enqueue(stepTile);
                this.strollTimer = 0;
                this.strollTimeout = 8.0 + this.path.Count * 2.5;
                return true;
            }
            return false;
        }

        private void UpdateIdle(GameLocation farm, double dt)
        {
            // After a scan that found nothing (or nothing reachable), wait before
            // scanning again instead of running the path search every tick.
            if (this.rescanTimer > 0)
            {
                this.rescanTimer -= dt;
                return;
            }

            // Re-scan and choose the nearest dry crop from where he stands NOW.
            // This runs after every watering, so the route adapts as he works
            // instead of following an order fixed at spawn. Crops planted or
            // dried later in the shift are picked up by the periodic re-scan.
            List<Point> dryCrops = this.ScanDryCrops(farm);
            if (dryCrops.Count == 0)
            {
                this.rescanTimer = 5.0;
                return;
            }

            if (!this.TryChooseNextCrop(farm, dryCrops))
            {
                // Dry crops exist but none is reachable (fenced off, etc.).
                // Wait and re-scan rather than blacklisting them all: the player
                // may open a gate or clear the way.
                this.rescanTimer = 5.0;
                this.Monitor.Log($"Gustavo: {dryCrops.Count} dry crops but none reachable right now, waiting.", LogLevel.Warn);
            }
        }

        private void UpdateWalking(GameLocation farm, double dt)
        {
            if (!this.IsDryCrop(farm, this.targetCrop))
            {
                this.path.Clear();
                this.state = State.Idle;
                return;
            }

            // Timeout: if he cannot reach it (fence, building, blocked), skip it
            // instead of getting stuck or watering from a distance.
            this.targetTimer += dt;
            if (this.targetTimer > this.targetTimeout)
            {
                this.Monitor.Log($"Gustavo: could not reach crop {this.targetCrop} in {this.targetTimeout:0}s, skipping it today.", LogLevel.Warn);
                this.skippedToday.Add(this.targetCrop);
                this.path.Clear();
                this.state = State.Idle;
                return;
            }

            // Follow the computed path waypoint by waypoint, tile by tile.
            while (this.path.Count > 0)
            {
                Point waypointTile = this.path.Peek();
                Vector2 waypoint = new Vector2(waypointTile.X * Game1.tileSize, waypointTile.Y * Game1.tileSize);
                if (Vector2.Distance(this.Npc.Position, waypoint) > 2f)
                    break;
                this.Npc.Position = waypoint;
                this.path.Dequeue();
            }

            if (this.path.Count == 0)
            {
                // Arrived next to the crop: wait the full per-tile time BEFORE watering.
                this.FaceToward(this.targetCrop);
                this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                this.state = State.WateringWait;
                return;
            }

            Point nextTile = this.path.Peek();
            if (this.TileStepCost(farm, nextTile) < 0)
            {
                // The way got blocked after the path was computed (object placed,
                // gate closed): recompute once from here, or give up on this crop.
                this.Monitor.Log($"Gustavo: path to crop {this.targetCrop} blocked at {nextTile}, recomputing route.", LogLevel.Debug);
                if (!this.TryChooseNextCrop(farm, new List<Point> { this.targetCrop }))
                {
                    this.Monitor.Log($"Gustavo: crop {this.targetCrop} no longer reachable, skipping it today.", LogLevel.Warn);
                    this.skippedToday.Add(this.targetCrop);
                    this.state = State.Idle;
                }
                return;
            }

            Vector2 destination = new Vector2(nextTile.X * Game1.tileSize, nextTile.Y * Game1.tileSize);
            Vector2 step = destination - this.Npc.Position;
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
                    if (this.lastWateredCrop != null && this.lastWateredCrop.Value.Y == this.targetCrop.Y)
                    {
                        int direction = Math.Sign(this.targetCrop.X - this.lastWateredCrop.Value.X);
                        if (direction != 0)
                            this.lastRowDirectionX = direction;
                    }
                    this.lastWateredCrop = this.targetCrop;
                    if (Game1.currentLocation == farm)
                        farm.playSound("wateringCan");
                    this.Monitor.Log($"Gustavo watered crop {this.targetCrop} ({this.WateredToday} today, {this.ScanDryCrops(farm).Count} dry crops left).", LogLevel.Info);
                }
            }
            else
            {
                this.Monitor.Log($"Gustavo: crop {this.targetCrop} no longer dry or out of reach, not watering.", LogLevel.Debug);
            }

            // Exactly one crop per wait cycle; the next target is chosen only now,
            // from his current position (dynamic nearest-neighbor).
            this.state = State.Idle;
            this.rescanTimer = 0;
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
