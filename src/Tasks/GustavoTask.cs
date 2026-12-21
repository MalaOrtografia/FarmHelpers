using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Objects;
using StardewValley.Locations;
using StardewValley.TerrainFeatures;
using HectorMods.FarmHelpers.Helpers;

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
    ///
    /// v0.3.0 harvesting (Héctor: "Primero cosecha y luego riega"):
    /// Gustavo harvests every reachable ripe crop first, one tile per
    /// wait cycle, nearest by walking path with the same row continuity
    /// as watering, and only waters dry crops when no ripe crop is
    /// reachable. The harvest itself is the vanilla Crop.harvest, so
    /// yield, quality, extra drops and regrow behaviour are exactly the
    /// game's; v0.3.2 captures the yield from BOTH new farm debris
    /// and any items vanilla (or another mod) put straight into the
    /// player's inventory during the harvest call, by diffing a
    /// per-slot inventory snapshot taken immediately before it, so
    /// the harvest never stays with the player. He deposits into the chest
    /// holding his matecito when carrying 10+, after the harvest phase
    /// before watering, and when no work is left; with no matecito
    /// chest nothing is lost (carry, warn once a day, end-of-shift
    /// safety net to chest/player/debris, like Valentina). Fences and
    /// gates never trap him: he routes through them, opening gates and
    /// closing them behind him (see GatePassage).
    ///
    /// Tools (Héctor: "Sumá la canasta de cosecha" + "cuando Gustavo
    /// riega también era buena una regadera"): exactly one tool shows
    /// per task. Harvesting/depositing he carries a woven basket
    /// (empty rows 7-10, full of produce rows 11-14, chosen by carry
    /// count); walking to water / watering he carries a green
    /// watering can (rows 15-18, tilted with droplets rows 19-22
    /// during the watering wait); break is mate + Stanley termolar
    /// (rows 4-6); idle/no work shows no tool (rows 0-3).
    /// </summary>
    public class GustavoTask
    {
        private enum State { Idle, Walking, WateringWait, HarvestWait, DepositWait, Break }
        private enum Goal { None, Harvest, Water, GoDeposit, FillPetBowl }

        private readonly IMonitor Monitor;
        private readonly ModConfig Config;
        private readonly ITranslationHelper Translation;
        // Cost of stepping onto a planted crop tile in the path search: high enough
        // that he walks around crops, low enough that enclosed crops stay reachable.
        private const int CropTileCost = 8;

        private readonly Queue<Point> path = new Queue<Point>();
        private readonly HashSet<Point> skippedWaterToday = new HashSet<Point>();
        private readonly HashSet<Point> skippedHarvestToday = new HashSet<Point>();
        // v0.3.3 belt-and-braces: a tile harvested today is never
        // harvested again today, even if the crop somehow stays ripe.
        private readonly HashSet<Point> harvestedTodayTiles = new HashSet<Point>();
        private readonly List<Item> carry = new List<Item>();

        private State state = State.Idle;
        private Goal goal = Goal.None;
        private bool warnedNoChestToday;
        private bool warnedChestFullToday;
        private double depositCooldown;
        private Point targetCrop;
        // v0.6.0: pet water bowl(s) filled/attempted today.
        private readonly HashSet<Building> petBowlsDoneToday = new HashSet<Building>();
        private Building targetPetBowl;
        private Point standTile;
        private Point? lastWorkedCrop;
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
        private bool breakEscaping;
        // Break pose frames live in rows 4-6 of gustavo.png (sheet is
        // 64x224: 4 walking rows + mate-drinking row + the same poses
        // with left/right foot raised for strolling steps), frames 16-27.
        private const int BreakFrameBase = 16;
        // Tool rows in gustavo.png (64x736, 16x32 frames): basket empty
        // 7-10, basket full 11-14, watering can 15-18, can tilted with
        // droplets 19-22; each group is down/right/up/left like rows 0-3.
        private const int BasketEmptyFrameBase = 28;
        private const int BasketFullFrameBase = 44;
        private const int WateringCanFrameBase = 60;
        private const int WateringCanTiltedFrameBase = 76;

        public NPC Npc { get; private set; }
        public int WateredToday { get; private set; }
        public int HarvestedToday { get; private set; }
        public int CarryingCount => this.carry.Sum(item => item.Stack);
        public bool IsWorking => this.Npc != null && this.state != State.Idle && this.state != State.Break;
        public bool OnBreak { get; private set; }

        public GustavoTask(IMonitor monitor, ModConfig config, ITranslationHelper translation)
        {
            this.Monitor = monitor;
            this.Config = config;
            this.Translation = translation;
        }

        public void Spawn(GameLocation farm, NPC npc)
        {
            this.Npc = npc;
            this.Npc.controller = null; // never let a path controller move him
            farm.addCharacter(npc);
            this.OnBreak = false;
            this.state = State.Idle;
            this.goal = Goal.None;
            this.rescanTimer = 0;
            this.path.Clear();
            this.lastWorkedCrop = null;
            this.lastRowDirectionX = 0;
            this.Monitor.Log($"Gustavo spawned at tile {this.Npc.Tile} with {this.ScanRipeCrops(farm).Count} ripe crops to harvest first and {this.ScanDryCrops(farm).Count} dry crops to water after{(this.carry.Count > 0 ? $", still carrying {this.CarryingCount} harvested items from before" : "")}.", LogLevel.Info);
            this.LogChestDiagnostic(farm, "spawn");
        }

        public void Despawn()
        {
            if (this.Npc != null)
            {
                GatePassage.CloseAll(this.Npc.currentLocation, this.Monitor);
                this.Monitor.Log($"Gustavo leaving{(this.carry.Count > 0 ? $", carrying {this.CarryingCount} harvested items to deposit later" : "")}.", LogLevel.Info);
            }
            this.Npc?.currentLocation?.characters.Remove(this.Npc);
            this.Npc = null;
            this.OnBreak = false;
            this.path.Clear();
            this.state = State.Idle;
            this.goal = Goal.None;
        }

        /// <summary>
        /// End of shift safety net: deposit everything still carried so
        /// no harvest is ever lost (matecito chest, else player
        /// inventory, else debris by the farmhouse door).
        /// </summary>
        public void EndOfShift(GameLocation farm)
        {
            if (this.carry.Count == 0)
                return;
            var found = ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm);
            if (found != null)
            {
                // A designated chest exists: deposit there, never hand
                // the harvest to the player just because the walk or
                // the farm-only search failed (v0.3.1).
                if (this.DepositCarried(found, "end of shift") == 0)
                    return;
                // Chest truly full: leftover goes to the player, but
                // loudly (log + HUD once a day), never silently.
                this.Monitor.Log($"Gustavo: matecito chest at {found.Describe()} is full, giving the leftover {this.CarryingCount} harvested items to the player. Make room in that chest or move the matecito to a bigger one.", LogLevel.Warn);
                this.GiveCarriedToPlayer(farm);
                return;
            }
            this.WarnNoChest();
            this.Monitor.Log($"Gustavo: no matecito chest found anywhere, giving {this.CarryingCount} harvested items to the player instead. Put his matecito in a chest so he can deposit there.", LogLevel.Warn);
            this.GiveCarriedToPlayer(farm);
        }

        private void GiveCarriedToPlayer(GameLocation farm)
        {
            foreach (Item item in this.carry)
            {
                if (!Game1.player.addItemToInventoryBool(item))
                {
                    Game1.createItemDebris(item, new Vector2(64, 16) * Game1.tileSize, 2, farm);
                    this.Monitor.Log($"Gustavo: player inventory full, dropped {item.Stack}x {item.DisplayName} by the farmhouse door.", LogLevel.Warn);
                }
            }
            this.carry.Clear();
        }

        /// <summary>
        /// Deposit everything carried into the designated chest,
        /// wherever it is. Returns how many stacks remain (chest full).
        /// </summary>
        private int DepositCarried(ChestFinder.DesignatedChest found, string context)
        {
            var remaining = new List<Item>();
            foreach (Item item in this.carry)
            {
                string label = $"{item.Stack}x {item.DisplayName}";
                Item leftover = found.Chest.addItem(item);
                if (leftover == null)
                    this.Monitor.Log($"Gustavo deposited {label} in his matecito chest ({found.Describe()}, {context}).", LogLevel.Info);
                else
                    remaining.Add(leftover);
            }
            this.carry.Clear();
            this.carry.AddRange(remaining);
            if (remaining.Count > 0)
            {
                this.depositCooldown = 60.0; // keep working, retry later
                this.WarnChestFull(found);
            }
            return remaining.Count;
        }

        private void WarnChestFull(ChestFinder.DesignatedChest found)
        {
            this.Monitor.Log($"Gustavo: matecito chest at {found.Describe()} is full, still carrying {this.CarryingCount} harvested items.", LogLevel.Warn);
            if (!this.warnedChestFullToday)
            {
                this.warnedChestFullToday = true;
                Game1.addHUDMessage(new HUDMessage(this.Translation.Get("chest.full.gustavo")));
            }
        }

        private void WarnNoChest()
        {
            if (this.warnedNoChestToday)
                return;
            this.warnedNoChestToday = true;
            this.Monitor.Log($"Gustavo: carrying {this.CarryingCount} harvested items but no matecito chest exists anywhere. Put his matecito in a chest and he will deposit there; nothing will be lost meanwhile.", LogLevel.Warn);
            Game1.addHUDMessage(new HUDMessage(this.Translation.Get("chest.missing.gustavo")));
        }

        private void LogChestDiagnostic(GameLocation farm, string when)
        {
            var found = ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm);
            if (found != null)
                this.Monitor.Log($"Gustavo ({when}): matecito chest found at {found.Describe()} ({found.Chest.Items.Count(i => i != null)} stacks inside).", LogLevel.Info);
            else
                this.Monitor.Log($"Gustavo ({when}): NO matecito chest found anywhere (searched farm, all locations and building interiors).", LogLevel.Warn);
        }

        /// <summary>
        /// Deposit is due. Walk to the chest if it is on the farm; if
        /// the walk cannot be pathed (stand tiles blocked, e.g. by the
        /// neighbouring taco chest) or the chest is in another
        /// location, deposit into it anyway and log it — the harvest
        /// must never end up with the player while a designated chest
        /// exists (v0.3.1).
        /// </summary>
        private bool TryDepositDue(GameLocation farm, ChestFinder.DesignatedChest found, string reason)
        {
            if (this.carry.Count == 0 || found == null || this.depositCooldown > 0)
                return false;
            if (found.Location == farm)
            {
                if (this.TryWalkToChest(farm, found.Chest))
                    return true;
                this.Monitor.Log($"Gustavo: no reachable stand tile/path to his matecito chest at {found.Describe()}, depositing into it anyway ({reason}).", LogLevel.Warn);
                this.DepositCarried(found, reason + ", walk failed");
                return true;
            }
            this.Monitor.Log($"Gustavo: matecito chest is at {found.Describe()}, carrying the harvest there to deposit ({reason}).", LogLevel.Info);
            this.DepositCarried(found, reason);
            return true;
        }

        /// <summary>Walk to the chest failed mid-way: deposit anyway.</summary>
        private void DepositFallback(GameLocation farm, string reason)
        {
            var found = ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm);
            if (found == null)
            {
                this.WarnNoChest();
                return;
            }
            this.Monitor.Log($"Gustavo: {reason}; depositing into his matecito chest at {found.Describe()} anyway.", LogLevel.Warn);
            this.DepositCarried(found, reason);
        }

        public void ResetDay()
        {
            this.WateredToday = 0;
            this.HarvestedToday = 0;
            this.skippedWaterToday.Clear();
            this.skippedHarvestToday.Clear();
            this.harvestedTodayTiles.Clear();
            this.warnedNoChestToday = false;
            this.warnedChestFullToday = false;
            this.depositCooldown = 0;
            this.petBowlsDoneToday.Clear();
            this.targetPetBowl = null;
            // carry is deliberately NOT cleared: harvest is never lost.
            this.lastWorkedCrop = null;
            this.lastRowDirectionX = 0;
        }

        public int ChargeForToday()
        {
            int total = this.WateredToday * this.Config.GustavoWateringPrice
                      + this.HarvestedToday * this.Config.GustavoHarvestPrice;
            // v0.6.0: festival/special days pay a little more
            // (default +50%, configurable). Sundays are normal.
            if (total > 0 && Utility.isFestivalDay(Game1.dayOfMonth, Game1.season))
                total += total * this.Config.FestivalPayBonusPercent / 100;
            return total;
        }

        private List<Point> ScanDryCrops(GameLocation farm)
        {
            var tiles = new List<Point>();
            foreach (var pair in farm.terrainFeatures.Pairs)
            {
                var tile = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (this.skippedWaterToday.Contains(tile))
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

        private List<Point> ScanRipeCrops(GameLocation farm)
        {
            var tiles = new List<Point>();
            foreach (var pair in farm.terrainFeatures.Pairs)
            {
                var tile = new Point((int)pair.Key.X, (int)pair.Key.Y);
                if (this.skippedHarvestToday.Contains(tile)
                    || this.harvestedTodayTiles.Contains(tile))
                    continue;
                if (pair.Value is HoeDirt dirt && IsRipeDirt(dirt))
                    tiles.Add(tile);
            }
            return tiles;
        }

        /// <summary>
        /// Vanilla harvestable test (same condition the game and the
        /// Junimo harvesters use): final growth phase reached, and for
        /// regrowing crops the regrow countdown finished. Forage crops
        /// (wild seeds) are left alone; giant crops are resource clumps,
        /// not HoeDirt, so they never appear here.
        /// </summary>
        private static bool IsRipeDirt(HoeDirt dirt)
        {
            Crop crop = dirt.crop;
            return crop != null
                && !crop.dead.Value
                && crop.currentPhase.Value >= crop.phaseDays.Count - 1
                && (!crop.fullyGrown.Value || crop.dayOfCurrentPhase.Value <= 0);
        }

        private bool IsRipeCrop(GameLocation farm, Point tile)
        {
            if (this.harvestedTodayTiles.Contains(tile))
                return false;
            var key = new Vector2(tile.X, tile.Y);
            return farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && IsRipeDirt(dirt);
        }

        /// <summary>
        /// Pick the next crop dynamically: nearest to Gustavo's CURRENT position by
        /// walking-path cost, re-evaluated after every watering. A small bonus for
        /// the row he just watered (and for continuing in the same direction along
        /// it) keeps him working contiguous rows instead of zig-zagging.
        /// Returns false when no crop in the list is reachable right now.
        /// </summary>
        private bool TryChooseNextCrop(GameLocation farm, List<Point> crops, Goal goal)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(farm, origin, distances, parents);

            int referenceRow = this.lastWorkedCrop?.Y ?? origin.Y;
            bool found = false;
            double bestScore = double.MaxValue;
            Point bestCrop = default;
            Point bestStand = default;

            foreach (Point crop in crops)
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
                    if (GatePassage.IsFence(farm, stand, out _))
                        score += 2.0; // prefer not to stand in a fence/gate
                    if (crop.Y == referenceRow)
                    {
                        score -= 0.35; // finish the row he is working
                        if (this.lastWorkedCrop != null && this.lastRowDirectionX != 0)
                        {
                            int direction = Math.Sign(crop.X - this.lastWorkedCrop.Value.X);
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
            this.goal = goal;
            this.path.Clear();
            foreach (Point step in this.ReconstructPath(parents, origin, bestStand))
                this.path.Enqueue(step);
            this.targetTimer = 0;
            this.targetTimeout = 10.0 + this.path.Count / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.5;
            this.state = State.Walking;
            this.Monitor.Log($"Gustavo heading to {(goal == Goal.Harvest ? "harvest" : "water")} crop {bestCrop} (stand {bestStand}, path {this.path.Count} tiles, {crops.Count - 1} more after this one).", LogLevel.Debug);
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
            // Fences/gates are never solid for Gustavo (v0.3.0): he
            // prefers gates/openings but crosses the fence line when
            // that is the way, so he can never get stuck in one.
            int fenceCost = GatePassage.StepCost(farm, tile);
            if (fenceCost >= 0)
                return fenceCost;
            if (this.IsSolidTile(farm, tile))
                return -1;
            return this.HasPlantedCrop(farm, tile) ? CropTileCost : 1;
        }
        // ---------- collision (v0.2.2) ----------
        // isTilePassable alone only checks the map, so helpers walked
        // straight through chests, machines, fences and buildings.
        // This solid-tile set is the real collision: map-impassable
        // tiles, non-passable objects (chests, machines, fences with
        // closed gates, sprinklers...), trees/bushes/clumps, building
        // footprints (except the human door), furniture, other
        // characters and farm animals. Cached briefly because animals
        // move and gates open/close.
        private HashSet<Point> solidCache;
        private GameLocation solidCacheLocation;
        private double solidCacheTime = -10;

        private HashSet<Point> GetSolidTiles(GameLocation location)
        {
            double now = Game1.currentGameTime?.TotalGameTime.TotalSeconds ?? 0;
            if (this.solidCache != null && this.solidCacheLocation == location
                && now - this.solidCacheTime < 0.5)
                return this.solidCache;
            var solid = new HashSet<Point>();
            int width = location.Map?.Layers?[0]?.LayerWidth ?? 0;
            int height = location.Map?.Layers?[0]?.LayerHeight ?? 0;
            for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                    if (!location.isTilePassable(new xTile.Dimensions.Location(x, y), Game1.viewport))
                        solid.Add(new Point(x, y));
            foreach (var obj in location.objects.Values)
            {
                if (obj is Fence)
                    continue; // fences/gates: Gustavo crosses them (GatePassage)
                if (obj.isPassable())
                    continue;
                AddBoxTiles(solid, obj.boundingBox.Value);
            }
            foreach (var pair in location.terrainFeatures.Pairs)
            {
                if (pair.Value is HoeDirt || pair.Value is Flooring || pair.Value is Grass)
                    continue;
                solid.Add(new Point((int)pair.Key.X, (int)pair.Key.Y));
            }
            foreach (var feature in location.largeTerrainFeatures)
                AddBoxTiles(solid, feature.getBoundingBox());
            foreach (var clump in location.resourceClumps)
                AddBoxTiles(solid, clump.getBoundingBox());
            foreach (var building in location.buildings)
            {
                Point door = new Point(
                    building.tileX.Value + building.humanDoor.Value.X,
                    building.tileY.Value + building.humanDoor.Value.Y);
                for (int x = building.tileX.Value; x < building.tileX.Value + building.tilesWide.Value; x++)
                    for (int y = building.tileY.Value; y < building.tileY.Value + building.tilesHigh.Value; y++)
                        if (new Point(x, y) != door)
                            solid.Add(new Point(x, y));
            }
            foreach (var item in location.furniture)
                AddBoxTiles(solid, item.boundingBox.Value);
            foreach (var character in location.characters)
                if (character != this.Npc)
                    solid.Add(new Point((int)character.Tile.X, (int)character.Tile.Y));
            if (location is Farm farmLoc)
                foreach (var animal in farmLoc.animals.Values)
                    solid.Add(new Point((int)animal.Tile.X, (int)animal.Tile.Y));
            if (location is AnimalHouse animalHouse)
                foreach (var animal in animalHouse.animals.Values)
                    solid.Add(new Point((int)animal.Tile.X, (int)animal.Tile.Y));
            this.solidCache = solid;
            this.solidCacheLocation = location;
            this.solidCacheTime = now;
            return solid;
        }

        private static void AddBoxTiles(HashSet<Point> solid, Rectangle box)
        {
            if (box.Width <= 0 || box.Height <= 0)
                return;
            int x0 = box.Left / Game1.tileSize;
            int x1 = (box.Right - 1) / Game1.tileSize;
            int y0 = box.Top / Game1.tileSize;
            int y1 = (box.Bottom - 1) / Game1.tileSize;
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    solid.Add(new Point(x, y));
        }

        private bool IsSolidTile(GameLocation location, Point tile)
        {
            return this.GetSolidTiles(location).Contains(tile);
        }

        /// <summary>
        /// Tiles the lunch stroll must not step on: anything solid,
        /// planted crops, grass/flowers and any ground object
        /// (forage included), plus warp tiles.
        /// </summary>
        private bool IsStrollBlocked(GameLocation location, Point tile)
        {
            if (this.IsSolidTile(location, tile) || this.HasPlantedCrop(location, tile))
                return true;
            var key = new Vector2(tile.X, tile.Y);
            if (location.objects.TryGetValue(key, out var obj) && !(obj is Fence))
                return true; // ground objects block the stroll, fences/gates do not
            if (location.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is Grass)
                return true;
            return location.warps.Any(w => w.X == tile.X && w.Y == tile.Y);
        }

        private bool IsFlooring(GameLocation location, Point tile)
        {
            var key = new Vector2(tile.X, tile.Y);
            return location.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is Flooring;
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

            GatePassage.Maintain(farm, this.Monitor);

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
                case State.HarvestWait:
                    this.UpdateHarvestWait(farm, dt);
                    break;
                case State.DepositWait:
                    this.UpdateDepositWait(farm, dt);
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
                this.goal = Goal.None; // carried harvest and counters stay untouched
                this.breakAnchor = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
                this.strollWaitTimer = this.IsStrollBlocked(Game1.getFarm(), this.breakAnchor) ? 0 : 2.5; // exit crops first, else first sip standing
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
                this.goal = Goal.None;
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
                this.breakEscaping = false;
                this.strollWaitTimer = 4.0 + this.rng.NextDouble() * 5.0;
                return false;
            }

            Point nextTile = this.path.Peek();
            GatePassage.EnsureOpen(farm, nextTile, this.Monitor);
            if (this.TileStepCost(farm, nextTile) < 0
                || (!this.breakEscaping && this.IsStrollBlocked(farm, nextTile)))
            {
                this.path.Clear();
                this.breakEscaping = false;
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

            // Caught among crops/flowers when the break started: first
            // walk out to the nearest free tile (the escape leg may
            // cross crops/grass, never anything solid), then stroll.
            if (this.IsStrollBlocked(farm, origin))
            {
                Point? escape = null;
                int escapeCost = int.MaxValue;
                foreach (var pair in distances)
                {
                    if (pair.Value == 0 || pair.Value > 16 || pair.Value >= escapeCost)
                        continue;
                    if (this.IsStrollBlocked(farm, pair.Key))
                        continue;
                    escape = pair.Key;
                    escapeCost = pair.Value;
                }
                if (escape == null)
                    return false;
                this.path.Clear();
                foreach (Point stepTile in this.ReconstructPath(parents, origin, escape.Value))
                    this.path.Enqueue(stepTile);
                this.breakEscaping = true;
                this.breakAnchor = escape.Value;
                this.strollTimer = 0;
                this.strollTimeout = 8.0 + this.path.Count * 2.5;
                return true;
            }

            // Normal stroll: whole path free of crops/flowers/objects,
            // preferring paths and destinations on flooring/paths.
            List<Point> bestSteps = null;
            Point bestCandidate = default;
            double bestScore = double.MaxValue;
            for (int attempt = 0; attempt < 24; attempt++)
            {
                var candidate = new Point(
                    this.breakAnchor.X + this.rng.Next(-8, 9),
                    this.breakAnchor.Y + this.rng.Next(-8, 9));
                double fromHere = Vector2.Distance(origin.ToVector2(), candidate.ToVector2());
                if (fromHere < 3 || fromHere > 10 || !distances.ContainsKey(candidate))
                    continue;
                List<Point> steps = this.ReconstructPath(parents, origin, candidate);
                if (steps.Exists(t => this.IsStrollBlocked(farm, t)))
                    continue;
                int flooringSteps = steps.Count(t => this.IsFlooring(farm, t));
                double score = fromHere - flooringSteps * 1.5
                    - (this.IsFlooring(farm, candidate) ? 3.0 : 0.0);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestSteps = steps;
                    bestCandidate = candidate;
                }
            }
            if (bestSteps == null)
                return false;
            this.path.Clear();
            foreach (Point stepTile in bestSteps)
                this.path.Enqueue(stepTile);
            this.breakEscaping = false;
            this.strollTimer = 0;
            this.strollTimeout = 8.0 + this.path.Count * 2.5;
            return true;
        }

        private void UpdateIdle(GameLocation farm, double dt)
        {
            if (this.depositCooldown > 0)
                this.depositCooldown -= dt;
            // No task, no tool: back to the plain walking rows.
            if (this.Npc.Sprite != null && this.Npc.Sprite.CurrentFrame >= BasketEmptyFrameBase)
                this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4;
            // After a scan that found nothing (or nothing reachable), wait before
            // scanning again instead of running the path search every tick.
            if (this.rescanTimer > 0)
            {
                this.rescanTimer -= dt;
                return;
            }

            var found = ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm);

            // Full hands: deposit before anything else.
            if (this.CarryingCount >= 10 && this.TryDepositDue(farm, found, "full hands"))
                return;

            // v0.6.0: fill the pet's water bowl once a day, first
            // thing (he walks there with his watering can). If the
            // bowl cannot be reached it is marked attempted and he
            // simply carries on with the crops.
            if (this.TryStartPetBowl(farm))
                return;

            // FIRST harvest (Héctor: "Primero cosecha y luego riega"):
            // every reachable ripe crop, nearest from where he stands
            // NOW, re-scanned after each harvest so newly ripe crops
            // always regain priority over watering.
            List<Point> ripeCrops = this.ScanRipeCrops(farm);
            if (ripeCrops.Count > 0 && this.TryChooseNextCrop(farm, ripeCrops, Goal.Harvest))
                return;
            if (ripeCrops.Count > 0)
                this.Monitor.Log($"Gustavo: {ripeCrops.Count} ripe crops but none reachable right now, watering meanwhile.", LogLevel.Warn);

            // Harvest phase done: drop the load at the matecito chest
            // before starting to water.
            if (this.TryDepositDue(farm, found, "after harvest phase"))
                return;

            // THEN water the dry crops, same dynamic nearest route.
            List<Point> dryCrops = this.ScanDryCrops(farm);
            if (dryCrops.Count > 0)
            {
                if (this.TryChooseNextCrop(farm, dryCrops, Goal.Water))
                    return;
                // Dry crops exist but none is reachable. Wait and
                // re-scan rather than blacklisting them all.
                this.rescanTimer = 5.0;
                this.Monitor.Log($"Gustavo: {dryCrops.Count} dry crops but none reachable right now, waiting.", LogLevel.Warn);
                return;
            }

            // No work left: deposit whatever he still carries.
            if (this.TryDepositDue(farm, found, "no work left"))
                return;
            if (this.carry.Count > 0 && found == null)
                this.WarnNoChest();
            this.rescanTimer = 5.0;
        }

        /// <summary>
        /// v0.6.0: find a pet bowl building not yet filled today and
        /// walk to a tile beside it. Returns false when there is no
        /// (more) bowl to fill or none is reachable (attempted bowls
        /// are remembered so he never loops on one).
        /// </summary>
        private bool TryStartPetBowl(GameLocation farm)
        {
            foreach (Building building in farm.buildings)
            {
                if (this.petBowlsDoneToday.Contains(building))
                    continue;
                bool isPetBowl = building.GetType().Name == "PetBowl"
                    || building.buildingType.Value == "Pet Bowl";
                if (!isPetBowl)
                    continue;
                var bowlTile = new Point(building.tileX.Value, building.tileY.Value);
                this.targetPetBowl = building;
                this.targetCrop = bowlTile; // face/distance checks reuse this
                if (this.TryWalkToAdjacent(farm, bowlTile, Goal.FillPetBowl))
                {
                    this.Monitor.Log($"Gustavo heading to fill the pet's water bowl at {bowlTile}.", LogLevel.Info);
                    return true;
                }
                this.Monitor.Log($"Gustavo: cannot reach the pet's water bowl at {bowlTile}, skipping it today.", LogLevel.Warn);
                this.petBowlsDoneToday.Add(building);
                this.targetPetBowl = null;
            }
            return false;
        }

        /// <summary>Walk to a free tile next to a destination tile (pet bowl).</summary>
        private bool TryWalkToAdjacent(GameLocation farm, Point destinationTile, Goal goal)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(farm, origin, distances, parents);
            bool found = false;
            int bestCost = int.MaxValue;
            Point bestStand = default;
            foreach (Point stand in new[]
            {
                new Point(destinationTile.X, destinationTile.Y + 1),
                new Point(destinationTile.X + 1, destinationTile.Y + 1),
                new Point(destinationTile.X - 1, destinationTile.Y),
                new Point(destinationTile.X + 2, destinationTile.Y),
                new Point(destinationTile.X, destinationTile.Y - 1),
                new Point(destinationTile.X + 1, destinationTile.Y - 1),
            })
            {
                if (distances.TryGetValue(stand, out int cost) && cost < bestCost)
                {
                    bestCost = cost;
                    bestStand = stand;
                    found = true;
                }
            }
            if (!found)
                return false;
            this.standTile = bestStand;
            this.goal = goal;
            this.path.Clear();
            foreach (Point step in this.ReconstructPath(parents, origin, bestStand))
                this.path.Enqueue(step);
            this.targetTimer = 0;
            this.targetTimeout = 10.0 + this.path.Count / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.5;
            this.state = State.Walking;
            return true;
        }

        /// <summary>Walk to a tile next to the matecito chest to deposit.</summary>
        private bool TryWalkToChest(GameLocation farm, Chest chest)
        {
            Point chestTile = new Point((int)chest.TileLocation.X, (int)chest.TileLocation.Y);
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(farm, origin, distances, parents);

            // Prefer the FRONT of the chest (south tile), then the
            // sides, then the back. With the taco chest right beside
            // the matecito chest (Héctor's setup) the side tile between
            // them is the other chest itself and must never be chosen;
            // solid tiles are absent from distances, so only free,
            // reachable stand tiles compete here.
            bool found = false;
            double bestScore = double.MaxValue;
            Point bestStand = default;
            var stands = new[]
            {
                (tile: new Point(chestTile.X, chestTile.Y + 1), penalty: 0.0),  // front
                (tile: new Point(chestTile.X - 1, chestTile.Y), penalty: 2.0),  // west
                (tile: new Point(chestTile.X + 1, chestTile.Y), penalty: 2.0),  // east
                (tile: new Point(chestTile.X, chestTile.Y - 1), penalty: 4.0),  // back
            };
            foreach (var (stand, penalty) in stands)
            {
                if (distances.TryGetValue(stand, out int cost)
                    && cost + penalty < bestScore)
                {
                    bestScore = cost + penalty;
                    bestStand = stand;
                    found = true;
                }
            }
            if (!found)
            {
                this.Monitor.Log($"Gustavo: matecito chest at {chestTile} on {farm.Name}, but no free reachable stand tile around it (front {stands[0].tile}, west {stands[1].tile}, east {stands[2].tile}, back {stands[3].tile}); path not found.", LogLevel.Warn);
                return false;
            }

            this.standTile = bestStand;
            this.goal = Goal.GoDeposit;
            this.path.Clear();
            foreach (Point step in this.ReconstructPath(parents, origin, bestStand))
                this.path.Enqueue(step);
            this.targetTimer = 0;
            this.targetTimeout = 10.0 + this.path.Count / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.5;
            this.state = State.Walking;
            this.Monitor.Log($"Gustavo heading to his matecito chest at {chestTile} on {farm.Name}, stand tile {bestStand}, path found ({this.path.Count} tiles), carrying {this.CarryingCount} items.", LogLevel.Info);
            return true;
        }

        private void UpdateWalking(GameLocation farm, double dt)
        {
            bool targetStillValid =
                this.goal == Goal.Harvest ? this.IsRipeCrop(farm, this.targetCrop)
                : this.goal == Goal.Water ? this.IsDryCrop(farm, this.targetCrop)
                : this.goal == Goal.FillPetBowl
                    ? this.targetPetBowl != null
                      && !this.petBowlsDoneToday.Contains(this.targetPetBowl)
                : this.goal == Goal.GoDeposit
                    && ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm) != null;
            if (!targetStillValid)
            {
                this.path.Clear();
                this.state = State.Idle;
                this.goal = Goal.None;
                return;
            }

            // Timeout: if he cannot reach it (building, blocked), skip it
            // instead of getting stuck or working from a distance.
            this.targetTimer += dt;
            if (this.targetTimer > this.targetTimeout)
            {
                if (this.goal == Goal.GoDeposit)
                {
                    this.DepositFallback(farm, $"could not reach his matecito chest in {this.targetTimeout:0}s");
                    this.path.Clear();
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.rescanTimer = 2.0;
                    return;
                }
                this.Monitor.Log($"Gustavo: could not reach crop {this.targetCrop} in {this.targetTimeout:0}s, skipping it today.", LogLevel.Warn);
                if (this.goal == Goal.FillPetBowl && this.targetPetBowl != null)
                {
                    this.petBowlsDoneToday.Add(this.targetPetBowl);
                    this.targetPetBowl = null;
                }
                else if (this.goal == Goal.Harvest)
                    this.skippedHarvestToday.Add(this.targetCrop);
                else if (this.goal == Goal.Water)
                    this.skippedWaterToday.Add(this.targetCrop);
                this.path.Clear();
                this.state = State.Idle;
                this.goal = Goal.None;
                this.rescanTimer = 2.0;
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
                // Arrived: wait the full per-tile time BEFORE doing the task.
                if (this.goal != Goal.GoDeposit)
                    this.FaceToward(this.targetCrop);
                else if (this.Npc.Sprite != null)
                    this.Npc.Sprite.CurrentFrame = this.BasketFrameBase() + this.SpriteRow() * 4;
                this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                this.state = this.goal == Goal.Harvest ? State.HarvestWait
                    : this.goal == Goal.GoDeposit ? State.DepositWait
                    : State.WateringWait;
                return;
            }

            Point nextTile = this.path.Peek();
            GatePassage.EnsureOpen(farm, nextTile, this.Monitor);
            if (this.TileStepCost(farm, nextTile) < 0)
            {
                // The way got blocked after the path was computed (object
                // placed): recompute once from here, or give up for today.
                this.Monitor.Log($"Gustavo: path blocked at {nextTile}, recomputing route.", LogLevel.Debug);
                bool repathed = this.goal == Goal.FillPetBowl
                    ? this.TryWalkToAdjacent(farm, this.targetCrop, Goal.FillPetBowl)
                    : this.goal == Goal.GoDeposit
                    ? ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm) is ChestFinder.DesignatedChest foundChest
                        && foundChest.Location == farm
                        && this.TryWalkToChest(farm, foundChest.Chest)
                    : this.TryChooseNextCrop(farm, new List<Point> { this.targetCrop }, this.goal);
                if (!repathed && this.goal == Goal.GoDeposit)
                {
                    this.DepositFallback(farm, "way to his matecito chest blocked and no alternative route");
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.rescanTimer = 2.0;
                    return;
                }
                if (!repathed)
                {
                    this.Monitor.Log($"Gustavo: crop {this.targetCrop} no longer reachable, skipping it today.", LogLevel.Warn);
                    if (this.goal == Goal.FillPetBowl && this.targetPetBowl != null)
                    {
                        this.petBowlsDoneToday.Add(this.targetPetBowl);
                        this.targetPetBowl = null;
                    }
                    else if (this.goal == Goal.Harvest)
                        this.skippedHarvestToday.Add(this.targetCrop);
                    else if (this.goal == Goal.Water)
                        this.skippedWaterToday.Add(this.targetCrop);
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.rescanTimer = 2.0;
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
            // Tilted can, droplets falling (4-frame cycle).
            this.walkAnimTimer += dt;
            if (this.Npc.Sprite != null)
                this.Npc.Sprite.CurrentFrame = WateringCanTiltedFrameBase + this.SpriteRow() * 4
                    + (int)(this.walkAnimTimer * 6) % 4;
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;

            // v0.6.0: pet bowl filled with the same tilted-can wait.
            if (this.goal == Goal.FillPetBowl)
            {
                Building bowl = this.targetPetBowl;
                this.targetPetBowl = null;
                this.goal = Goal.None;
                this.state = State.Idle;
                this.rescanTimer = 0;
                if (bowl != null)
                {
                    this.petBowlsDoneToday.Add(bowl);
                    float bowlDistance = Vector2.Distance(this.Npc.Tile,
                        new Vector2(this.targetCrop.X, this.targetCrop.Y));
                    if (bowlDistance <= 2.5f)
                        GameReflection.FillPetBowl(bowl, this.Monitor);
                    else
                        this.Monitor.Log("Gustavo: pet bowl out of reach, not filling it from a distance.", LogLevel.Warn);
                }
                return;
            }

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
                    if (this.lastWorkedCrop != null && this.lastWorkedCrop.Value.Y == this.targetCrop.Y)
                    {
                        int direction = Math.Sign(this.targetCrop.X - this.lastWorkedCrop.Value.X);
                        if (direction != 0)
                            this.lastRowDirectionX = direction;
                    }
                    this.lastWorkedCrop = this.targetCrop;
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
            this.goal = Goal.None;
            this.rescanTimer = 0;
        }

        private void UpdateHarvestWait(GameLocation farm, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;

            this.state = State.Idle;
            this.goal = Goal.None;
            this.rescanTimer = 0;

            // Only ever harvest from right next to the crop (max 1 tile away).
            float tileDistance = Vector2.Distance(this.Npc.Tile, new Vector2(this.targetCrop.X, this.targetCrop.Y));
            var key = new Vector2(this.targetCrop.X, this.targetCrop.Y);
            if (tileDistance > 1.5f
                || !farm.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                || !(feature is HoeDirt dirt)
                || !IsRipeDirt(dirt))
            {
                this.Monitor.Log($"Gustavo: crop {this.targetCrop} no longer ripe or out of reach, not harvesting.", LogLevel.Debug);
                return;
            }

            // Vanilla harvest: exact yield/quality/extra drops/regrow.
            // Scythe crops (wheat, kale, fiber...) and flowers go
            // through the same call, like Junimo harvesters.
            //
            // v0.3.2 (Héctor's Android log: chest found, Valentina
            // deposited fine, but Gustavo's harvests "yielded
            // nothing" while the items reached HIM): on his setup
            // Crop.harvest does NOT leave the yield as farm debris
            // for us to capture -- it lands directly in the player
            // inventory (vanilla behaviour and/or another mod's
            // magnet/collection). So snapshot the player inventory
            // per slot AND the farm debris immediately before the
            // call, then diff both immediately after: every gained
            // item is removed from the player / debris and moved to
            // Gustavo's carry. Only the exact gained amounts are
            // taken; what the player already had is untouched.
            string cropDiagnostic =
                $"indexOfHarvest={dirt.crop.indexOfHarvest.Value}, "
                + $"whichForageCrop={dirt.crop.whichForageCrop.Value}, "
                + $"currentPhase={dirt.crop.currentPhase.Value}, "
                + $"fullyGrown={dirt.crop.fullyGrown.Value}, "
                + $"dayOfCurrentPhase={dirt.crop.dayOfCurrentPhase.Value}";
            var inventoryBefore = SnapshotPlayerInventory();
            var debrisBefore = new HashSet<Debris>(farm.debris);
            // v0.3.3: snapshot crop state + HUD messages too. Log
            // evidence: tile {72,30} yielded 1x Chirivia quality 2
            // nineteen times -- Crop.harvest gave the yield but did
            // NOT remove/advance the crop on Hector's setup, so it
            // stayed ripe forever. After capturing, if the same crop
            // is still there still ripe and unchanged, we advance it
            // ourselves (remove non-regrow, reset regrow countdown).
            Crop cropBefore = dirt.crop;
            int phaseBefore = cropBefore.currentPhase.Value;
            bool fullyGrownBefore = cropBefore.fullyGrown.Value;
            int dayOfPhaseBefore = cropBefore.dayOfCurrentPhase.Value;
            var hudBefore = new List<HUDMessage>();
            try { hudBefore.AddRange(Game1.hudMessages); } catch { }
            // v0.3.4: snapshot player animation state. Vanilla
            // Crop.harvest adds the yield to the PLAYER and triggers
            // the hold-item celebration (arms up, facing camera),
            // even though we capture the item back the same tick and
            // suppress the HUD. Hector's video: items no longer
            // reach him, but his character still celebrates. Any
            // change to this state during the synchronous harvest
            // call is harvest-caused (player input is not processed
            // mid-call), so it can be safely reverted afterwards --
            // unless the player was already busy before (holding an
            // item, eating, mid tool swing: canMove false), in
            // which case we leave them completely alone.
            int facingBefore = 2;
            int frameBefore = -1;
            bool playerBusyBefore = true;
            try
            {
                facingBefore = Game1.player.FacingDirection;
                frameBefore = Game1.player.Sprite.CurrentFrame;
                playerBusyBefore = Game1.player.isEating
                    || !Game1.player.canMove;
            }
            catch { playerBusyBefore = true; }
            bool harvested = dirt.crop.harvest(this.targetCrop.X, this.targetCrop.Y, dirt);
            var captured = new List<Item>();
            captured.AddRange(this.CaptureInventoryGains(inventoryBefore));
            foreach (Debris debris in farm.debris.ToList())
            {
                if (debrisBefore.Contains(debris) || debris.item == null)
                    continue;
                captured.Add(debris.item);
                farm.debris.Remove(debris);
                this.Monitor.Log($"Gustavo captured harvest yield from debris: {debris.item.Stack}x {debris.item.DisplayName} (quality {debris.item.Quality}).", LogLevel.Info);
            }

            if (captured.Count == 0)
            {
                // Nothing yielded/captured: blacklist tile today, no charge.
                this.skippedHarvestToday.Add(this.targetCrop);
                this.Monitor.Log($"Gustavo: harvest at {this.targetCrop} yielded nothing captured (harvested={harvested}, {cropDiagnostic}), skipping that tile today, no charge.", LogLevel.Warn);
                return;
            }

            // v0.3.3: make sure the crop actually advances, blacklist
            // the tile for today, and silence the player pickup HUD
            // for yield Gustavo captured (it only passed through the
            // player's inventory for an instant).
            this.AdvanceCropAfterHarvest(dirt, cropBefore, phaseBefore,
                fullyGrownBefore, dayOfPhaseBefore);
            this.harvestedTodayTiles.Add(this.targetCrop);
            this.SuppressCapturedPickupHud(hudBefore, captured);
            this.SuppressPlayerHoldCelebration(captured,
                facingBefore, frameBefore, playerBusyBefore);
            this.carry.AddRange(captured);
            this.HarvestedToday++;
            if (this.lastWorkedCrop != null && this.lastWorkedCrop.Value.Y == this.targetCrop.Y)
            {
                int direction = Math.Sign(this.targetCrop.X - this.lastWorkedCrop.Value.X);
                if (direction != 0)
                    this.lastRowDirectionX = direction;
            }
            this.lastWorkedCrop = this.targetCrop;
            this.Monitor.Log($"Gustavo harvested crop {this.targetCrop}: {string.Join(", ", captured.Select(i => $"{i.Stack}x {i.DisplayName}"))} ({this.HarvestedToday} tiles today, carrying {this.CarryingCount}, {this.ScanRipeCrops(farm).Count} ripe crops left).", LogLevel.Info);
            // Exactly one crop tile per wait cycle; next target (ripe
            // first, then dry) is chosen only now, from here.
        }

        /// <summary>
        /// v0.3.3: after a successful captured harvest, ensure the
        /// crop state advanced. Vanilla normally removes a non-regrow
        /// crop or restarts the regrow countdown itself; on Hector's
        /// setup it did neither for the parsnip at {72,30} (harvested
        /// 19 times). Only intervene when the SAME crop object is
        /// still present, still ripe, and its phase/fullyGrown/
        /// dayOfCurrentPhase are unchanged from before the harvest --
        /// if vanilla already advanced it, leave it exactly as-is.
        /// Regrow reset mirrors vanilla: fullyGrown=true and
        /// dayOfCurrentPhase=regrowAfterHarvest (counts DOWN to 0,
        /// which is when IsRipeDirt considers it ripe again).
        /// </summary>
        private void AdvanceCropAfterHarvest(HoeDirt dirt, Crop cropBefore,
            int phaseBefore, bool fullyGrownBefore, int dayOfPhaseBefore)
        {
            try
            {
                if (dirt.crop == null)
                {
                    this.Monitor.Log($"Gustavo: crop at {this.targetCrop} already gone after harvest (vanilla removed it).", LogLevel.Debug);
                    return;
                }
                if (!ReferenceEquals(dirt.crop, cropBefore))
                {
                    this.Monitor.Log($"Gustavo: crop at {this.targetCrop} was replaced during harvest, leaving the new crop alone.", LogLevel.Debug);
                    return;
                }
                Crop crop = dirt.crop;
                bool unchanged = crop.currentPhase.Value == phaseBefore
                    && crop.fullyGrown.Value == fullyGrownBefore
                    && crop.dayOfCurrentPhase.Value == dayOfPhaseBefore;
                if (!unchanged || !IsRipeDirt(dirt))
                {
                    this.Monitor.Log($"Gustavo: crop at {this.targetCrop} already advanced by vanilla (phase {phaseBefore}->{crop.currentPhase.Value}, fullyGrown {fullyGrownBefore}->{crop.fullyGrown.Value}, dayOfCurrentPhase {dayOfPhaseBefore}->{crop.dayOfCurrentPhase.Value}).", LogLevel.Debug);
                    return;
                }
                int regrow = 0;
                try { regrow = crop.GetData()?.RegrowDays ?? 0; } catch { regrow = 0; }
                if (regrow > 0)
                {
                    crop.fullyGrown.Value = true;
                    crop.dayOfCurrentPhase.Value = regrow;
                    this.Monitor.Log($"Gustavo: regrow crop at {this.targetCrop} was still ripe/unchanged after harvest; reset regrow countdown to {regrow} days.", LogLevel.Info);
                }
                else
                {
                    dirt.crop = null;
                    this.Monitor.Log($"Gustavo: non-regrow crop at {this.targetCrop} was still ripe/unchanged after harvest; removed it so it cannot be harvested again.", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Gustavo: could not advance crop at {this.targetCrop} after harvest ({ex.GetType().Name}: {ex.Message}); tile is blacklisted for today anyway.", LogLevel.Warn);
            }
        }

        /// <summary>
        /// v0.3.3: remove only HUD messages that appeared during the
        /// harvest call and match a captured item's display name, so
        /// Hector no longer sees a pickup notice for produce Gustavo
        /// took to his own chest. Unrelated messages are untouched.
        /// </summary>
        private void SuppressCapturedPickupHud(
            List<HUDMessage> hudBefore, List<Item> captured)
        {
            try
            {
                var names = new HashSet<string>(
                    captured.Select(i => i.DisplayName));
                var added = Game1.hudMessages
                    .Where(m => !hudBefore.Contains(m)).ToList();
                foreach (HUDMessage message in added)
                {
                    string text = message?.message;
                    if (text != null && names.Any(n =>
                        !string.IsNullOrEmpty(n) && text.Contains(n)))
                    {
                        Game1.hudMessages.Remove(message);
                        this.Monitor.Log($"Gustavo: suppressed player pickup HUD for captured harvest ('{text}').", LogLevel.Debug);
                    }
                }
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Gustavo: could not suppress pickup HUD ({ex.GetType().Name}: {ex.Message}).", LogLevel.Debug);
            }
        }


        /// <summary>
        /// v0.3.4: cancel the player's hold-item celebration that
        /// vanilla Crop.harvest triggers when the yield passes
        /// through the player inventory on its way to Gustavo's
        /// carry. Only acts when the player was idle before the
        /// harvest (not holding/eating/tool-swinging) and the
        /// harvest visibly changed their state: temporaryItem now
        /// holds a captured item, or facing/frame changed while
        /// movement got locked. Restores facing and stops the
        /// animation; a busy player is never touched.
        /// </summary>
        private void SuppressPlayerHoldCelebration(List<Item> captured,
            int facingBefore, int frameBefore,
            bool playerBusyBefore)
        {
            try
            {
                if (playerBusyBefore || Game1.player == null)
                    return;
                bool poseChanged = !Game1.player.canMove
                    && (Game1.player.FacingDirection != facingBefore
                        || Game1.player.Sprite.CurrentFrame != frameBefore);
                if (!poseChanged)
                    return;
                Game1.player.completelyStopAnimatingOrDoingAction();
                Game1.player.faceDirection(facingBefore);
                this.Monitor.Log($"Gustavo: cancelled player hold-item celebration for captured harvest (facing restored to {facingBefore}).", LogLevel.Debug);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Gustavo: could not suppress player hold celebration ({ex.GetType().Name}: {ex.Message}).", LogLevel.Debug);
            }
        }

        /// <summary>One player-inventory slot before a harvest.</summary>
        private sealed class InventorySlotSnapshot
        {
            public string QualifiedItemId;
            public int Quality;
            public int Stack;
        }

        private static List<InventorySlotSnapshot> SnapshotPlayerInventory()
        {
            var snapshot = new List<InventorySlotSnapshot>();
            foreach (Item item in Game1.player.Items)
            {
                snapshot.Add(item == null
                    ? null
                    : new InventorySlotSnapshot
                    {
                        QualifiedItemId = item.QualifiedItemId,
                        Quality = item.Quality,
                        Stack = item.Stack
                    });
            }
            return snapshot;
        }

        /// <summary>
        /// Diff the player inventory against the pre-harvest snapshot
        /// and move every gained item into Gustavo's hands: whole new
        /// slots are taken as-is, stack growth in an existing slot is
        /// split off (clone via getOne, quality preserved) leaving the
        /// player's original stack untouched. Slots that shrank,
        /// emptied or were replaced by a different item are left
        /// alone -- only unambiguous gains are removed.
        /// </summary>
        private List<Item> CaptureInventoryGains(List<InventorySlotSnapshot> before)
        {
            var captured = new List<Item>();
            var items = Game1.player.Items;
            for (int slot = 0; slot < items.Count; slot++)
            {
                Item item = items[slot];
                if (item == null || item.Stack <= 0)
                    continue;
                InventorySlotSnapshot previous = slot < before.Count ? before[slot] : null;
                if (previous == null)
                {
                    // Brand-new slot filled by the harvest.
                    items[slot] = null;
                    captured.Add(item);
                    this.Monitor.Log($"Gustavo captured harvest yield from player inventory slot {slot}: {item.Stack}x {item.DisplayName} (quality {item.Quality}).", LogLevel.Info);
                }
                else if (previous.QualifiedItemId == item.QualifiedItemId
                    && previous.Quality == item.Quality
                    && item.Stack > previous.Stack)
                {
                    // Yield merged into a stack the player already had:
                    // split off exactly the gained amount.
                    int gained = item.Stack - previous.Stack;
                    Item split = item.getOne();
                    split.Stack = gained;
                    split.Quality = item.Quality;
                    item.Stack = previous.Stack;
                    captured.Add(split);
                    this.Monitor.Log($"Gustavo captured harvest yield from player inventory slot {slot} (merged stack): {gained}x {split.DisplayName} (quality {split.Quality}), player's stack restored to {previous.Stack}.", LogLevel.Info);
                }
            }
            return captured;
        }

        private void UpdateDepositWait(GameLocation farm, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;
            this.goal = Goal.None;
            this.state = State.Idle;
            this.rescanTimer = 0;

            var found = ChestFinder.FindAnywhere(ChestFinder.MatecitoId, farm);
            if (found == null)
            {
                this.Monitor.Log("Gustavo: matecito chest disappeared before depositing, keeping the harvest.", LogLevel.Warn);
                this.WarnNoChest();
                return;
            }
            if (this.DepositCarried(found, "walked to chest") == 0
                && Game1.currentLocation == farm)
                farm.playSound("coin");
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
                this.Npc.Sprite.CurrentFrame = this.WaitFrameBase() + this.SpriteRow() * 4;
        }

        /// <summary>Basket rows: empty hands, empty basket; carrying, full.</summary>
        private int BasketFrameBase()
        {
            return this.carry.Count > 0 ? BasketFullFrameBase : BasketEmptyFrameBase;
        }

        /// <summary>Frame base while walking: basket, can, or no tool.</summary>
        private int WalkFrameBase()
        {
            switch (this.goal)
            {
                case Goal.Harvest:
                case Goal.GoDeposit:
                    return this.BasketFrameBase();
                case Goal.Water:
                    return WateringCanFrameBase;
                default:
                    return 0;
            }
        }

        /// <summary>Frame base standing at the crop: basket, or tilted can.</summary>
        private int WaitFrameBase()
        {
            switch (this.goal)
            {
                case Goal.Harvest:
                case Goal.GoDeposit:
                    return this.BasketFrameBase();
                case Goal.Water:
                    return WateringCanTiltedFrameBase;
                default:
                    return 0;
            }
        }

        /// <summary>Gentle basket bob while harvesting/depositing.</summary>
        private void AnimateBasketWait(double dt)
        {
            this.walkAnimTimer += dt;
            if (this.Npc.Sprite != null)
                this.Npc.Sprite.CurrentFrame = this.BasketFrameBase() + this.SpriteRow() * 4
                    + (int)(this.walkAnimTimer * 3) % 2 * 2;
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
            this.Npc.Sprite.CurrentFrame = this.WalkFrameBase() + this.SpriteRow() * 4 + frame;
        }
    }
}
