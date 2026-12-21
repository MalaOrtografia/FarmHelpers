using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using StardewValley.Characters;
using StardewValley.Objects;
using StardewValley.Locations;
using StardewValley.TerrainFeatures;
using HectorMods.FarmHelpers.Helpers;

namespace HectorMods.FarmHelpers.Tasks
{
    /// <summary>
    /// Valentina: collects animal products slowly, one by one, like a real character.
    ///
    /// v0.2.0: she really works. Same manual, time-paced movement as Gustavo
    /// (never PathFindController, which completed instantly on Android): she
    /// physically walks tile by tile at WalkTilesPerSecond, waits SecondsPerTile
    /// next to each product/animal, and collects exactly ONE per wait cycle.
    ///
    /// Route: ground products (eggs, feathers, truffles...) and animals with
    /// produce ready (milk, wool) on the farm and inside coops/barns
    /// (AnimalHouse interiors). She walks to the building door, steps inside,
    /// collects everything there nearest-first, walks back out, and deposits
    /// into the chest containing her taco marker when she finishes a building,
    /// carries 10+ products, or no work is left.
    ///
    /// v0.2.1 break pose: at 12:00 Valentina no longer disappears. She
    /// faces the camera and talks on her phone (sprite row 4, frames
    /// 16-19: phone at her ear (no speech bubble since v0.2.3), mouth
    /// opening/closing, free hand gesturing) while strolling slowly
    /// around the farm (rows 5-6 are the same poses with one foot
    /// raised, alternated for steps), never through crops. If the
    /// break catches her inside a coop/barn she walks out first (or
    /// strolls inside if the way out is blocked). At 14:00 she resumes
    /// collecting from wherever she ended up.
    ///
    /// v0.3.0 fences/gates: Valentina routes THROUGH fences and gates
    /// in work and in the lunch stroll and can never get stuck in one
    /// (Héctor saw her trapped in a fence). Gates open as she passes
    /// and close behind her; plain fences cost more in pathfinding so
    /// she prefers gates/openings (see GatePassage).
    ///
    /// No taco chest: products are NEVER lost. She keeps carrying them (and
    /// warns once a day in the log); if a chest appears she deposits there.
    /// At the end of her shift anything still carried goes to the taco chest
    /// if there is one, otherwise to the player's inventory, and any remainder
    /// is dropped as debris by the farmhouse door.
    /// </summary>
    public class ValentinaTask
    {
        private enum State { Idle, Walking, CollectWait, DepositWait, Break, PetWait, DoorWait }
        private enum Goal { None, Collect, EnterBuilding, ExitBuilding, GoDeposit, PetAnimal, OpenDoor, CloseDoor }

        private sealed class WorkTarget
        {
            public GameLocation Location;
            public Building Building; // null = outdoors on the farm
            public Point Tile;
            public FarmAnimal Animal; // set for milk/wool, null for ground products
            public Pet Pet; // v0.6.0: set when the target is the player's pet
            public StardewValley.Object GroundObject; // set for ground products, null for animals
            public string Key;
        }

        // Ground animal products by item id (eggs of every kind, feathers,
        // rabbit's foot, wool, truffle, milk left on the ground...).
        private static readonly HashSet<string> GroundProductIds = new HashSet<string>
        {
            "174", "176", "180", "182", "107", "289", "305", "928", // eggs
            "184", "186", "436", "438", // milk / goat milk
            "440", "444", "446", "430", // wool, duck feather, rabbit's foot, truffle
        };

        private readonly IMonitor Monitor;
        private readonly ModConfig Config;
        private readonly ITranslationHelper Translation;

        private readonly Queue<Point> path = new Queue<Point>();
        private readonly List<Item> carry = new List<Item>();
        private readonly HashSet<string> skippedToday = new HashSet<string>();
        // v0.6.0: animals/pets already petted (or given up on) today,
        // and animal-door open/close attempts already done today.
        private readonly HashSet<string> pettedToday = new HashSet<string>();
        private readonly HashSet<string> doorAttemptedToday = new HashSet<string>();
        private Building pendingDoor;
        private bool pendingDoorOpen;

        private State state = State.Idle;
        private Goal goal = Goal.None;
        private WorkTarget target;
        private Building pendingBuilding;
        private Point standTile;
        private double waitTimer;
        private double rescanTimer;
        private double targetTimer;
        private double targetTimeout = 30.0;
        private double repathTimer;
        private int chaseAttempts;
        private double walkAnimTimer;
        private int currentDirection = 2;
        private bool warnedNoChestToday;
        private bool warnedChestFullToday;
        private double depositCooldown;
        private double breakTimer;
        private readonly Random rng = new Random();
        private Point breakAnchor;
        private double strollWaitTimer;
        private double strollTimer;
        private double strollTimeout;
        private double strideTimer;
        private bool breakEscaping;
        private bool breakExiting;
        // Break pose frames live in rows 4-6 of valentina.png (sheet is
        // 64x480: 4 walking rows + phone-talking row + the same poses
        // with left/right foot raised for strolling steps), frames 16-27.
        // Basket rows (v0.4.0): empty 7-10, full with eggs 11-14; each
        // group is down/right/up/left like rows 0-3.
        private const int BreakFrameBase = 16;
        private const int BasketEmptyFrameBase = 28;
        private const int BasketFullFrameBase = 44;

        public NPC Npc { get; private set; }
        public int CollectedToday { get; private set; }
        public int CarryingCount => this.carry.Sum(item => item.Stack);
        public bool IsWorking => this.Npc != null && this.state != State.Idle && this.state != State.Break;
        public bool OnBreak { get; private set; }

        public ValentinaTask(IMonitor monitor, ModConfig config, ITranslationHelper translation)
        {
            this.Monitor = monitor;
            this.Config = config;
            this.Translation = translation;
        }

        public void Spawn(GameLocation farm, NPC npc)
        {
            this.Npc = npc;
            this.Npc.controller = null; // never let a path controller move her
            farm.addCharacter(npc);
            this.OnBreak = false;
            this.state = State.Idle;
            this.goal = Goal.None;
            this.rescanTimer = 0;
            this.path.Clear();
            int work = this.ScanWork(farm).Count;
            this.Monitor.Log($"Valentina spawned at tile {this.Npc.Tile} with {work} animal products to collect{(this.carry.Count > 0 ? $", still carrying {this.CarryingCount} from before" : "")}.", LogLevel.Info);
            this.LogChestDiagnostic(farm, "spawn");
        }

        public void Despawn(string reason)
        {
            if (this.Npc != null)
                GatePassage.CloseAll(this.Npc.currentLocation, this.Monitor);
            if (this.Npc != null)
                this.Monitor.Log($"Valentina leaving ({reason}){(this.carry.Count > 0 ? $", carrying {this.CarryingCount} products to deposit later" : "")}.", LogLevel.Info);
            this.Npc?.currentLocation?.characters.Remove(this.Npc);
            this.Npc = null;
            this.OnBreak = false;
            this.path.Clear();
            this.state = State.Idle;
            this.goal = Goal.None;
            this.target = null;
        }

        public void ResetDay()
        {
            this.CollectedToday = 0;
            this.skippedToday.Clear();
            this.pettedToday.Clear();
            this.doorAttemptedToday.Clear();
            this.pendingDoor = null;
            this.warnedNoChestToday = false;
            this.warnedChestFullToday = false;
            this.depositCooldown = 0;
            // carry is deliberately NOT cleared: products are never lost.
        }

        public int ChargeForToday()
        {
            int total = this.CollectedToday * this.Config.ValentinaAnimalPrice;
            // v0.6.0: festival/special days pay a little more
            // (default +50%, configurable). Sundays are normal.
            if (total > 0 && Utility.isFestivalDay(Game1.dayOfMonth, Game1.season))
                total += total * this.Config.FestivalPayBonusPercent / 100;
            return total;
        }

        /// <summary>
        /// End of shift safety net: deposit everything still carried so no
        /// product is ever lost (taco chest, else player inventory, else
        /// debris by the farmhouse door).
        /// </summary>
        public void EndOfShift(GameLocation farm)
        {
            if (this.carry.Count == 0)
                return;
            var found = ChestFinder.FindAnywhere(ChestFinder.TacoId, farm);
            if (found != null)
            {
                if (this.DepositCarried(found, "end of shift") == 0)
                    return;
                this.Monitor.Log($"Valentina: taco chest at {found.Describe()} is full, giving the leftover {this.CarryingCount} products to the player. Make room in that chest or move the taco to a bigger one.", LogLevel.Warn);
                this.GiveCarriedToPlayer(farm);
                return;
            }
            this.WarnNoChest();
            this.Monitor.Log($"Valentina: no taco chest found anywhere, giving {this.CarryingCount} products to the player instead. Put her taco in a chest so she can deposit there.", LogLevel.Warn);
            this.GiveCarriedToPlayer(farm);
        }

        private void GiveCarriedToPlayer(GameLocation farm)
        {
            foreach (Item item in this.carry)
            {
                if (!Game1.player.addItemToInventoryBool(item))
                {
                    Game1.createItemDebris(item, new Vector2(64, 16) * Game1.tileSize, 2, farm);
                    this.Monitor.Log($"Valentina: player inventory full, dropped {item.Stack}x {item.DisplayName} by the farmhouse door.", LogLevel.Warn);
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
                    this.Monitor.Log($"Valentina deposited {label} in her taco chest ({found.Describe()}, {context}).", LogLevel.Info);
                else
                    remaining.Add(leftover);
            }
            this.carry.Clear();
            this.carry.AddRange(remaining);
            if (remaining.Count > 0)
            {
                this.depositCooldown = 60.0;
                this.WarnChestFull(found);
            }
            return remaining.Count;
        }

        private void WarnChestFull(ChestFinder.DesignatedChest found)
        {
            this.Monitor.Log($"Valentina: taco chest at {found.Describe()} is full, still carrying {this.CarryingCount} products.", LogLevel.Warn);
            if (!this.warnedChestFullToday)
            {
                this.warnedChestFullToday = true;
                Game1.addHUDMessage(new HUDMessage(this.Translation.Get("chest.full.valentina")));
            }
        }

        private void WarnNoChest()
        {
            if (this.warnedNoChestToday)
                return;
            this.warnedNoChestToday = true;
            this.Monitor.Log($"Valentina: carrying {this.CarryingCount} products but no taco chest exists anywhere. Put her taco in a chest and she will deposit there; nothing will be lost meanwhile.", LogLevel.Warn);
            Game1.addHUDMessage(new HUDMessage(this.Translation.Get("chest.missing.valentina")));
        }

        private void LogChestDiagnostic(GameLocation farm, string when)
        {
            var found = ChestFinder.FindAnywhere(ChestFinder.TacoId, farm);
            if (found != null)
                this.Monitor.Log($"Valentina ({when}): taco chest found at {found.Describe()} ({found.Chest.Items.Count(i => i != null)} stacks inside).", LogLevel.Info);
            else
                this.Monitor.Log($"Valentina ({when}): NO taco chest found anywhere (searched farm, all locations and building interiors).", LogLevel.Warn);
        }

        /// <summary>Walk to the chest failed: deposit into it anyway.</summary>
        private void DepositFallback(string reason)
        {
            var found = ChestFinder.FindAnywhere(ChestFinder.TacoId, Game1.getFarm());
            if (found == null)
            {
                this.WarnNoChest();
                return;
            }
            this.Monitor.Log($"Valentina: {reason}; depositing into her taco chest at {found.Describe()} anyway.", LogLevel.Warn);
            this.DepositCarried(found, reason);
        }

        // ---------------- scanning ----------------

        private List<WorkTarget> ScanWork(GameLocation farm)
        {
            var work = new List<WorkTarget>();
            this.ScanLocation(farm, null, work);
            foreach (Building building in farm.buildings)
            {
                GameLocation indoors = building.indoors.Value;
                if (indoors is AnimalHouse)
                    this.ScanLocation(indoors, building, work);
            }
            return work;
        }

        private void ScanLocation(GameLocation location, Building building, List<WorkTarget> work)
        {
            foreach (var pair in location.objects.Pairs)
            {
                StardewValley.Object obj = pair.Value;
                if (obj == null || !this.IsGroundProduct(obj))
                    continue;
                var tile = new Point((int)pair.Key.X, (int)pair.Key.Y);
                string key = $"ground:{location.Name}:{tile.X},{tile.Y}:{obj.ItemId}";
                if (this.skippedToday.Contains(key))
                    continue;
                work.Add(new WorkTarget { Location = location, Building = building, Tile = tile, GroundObject = obj, Key = key });
            }
            foreach (FarmAnimal animal in location.Animals.Values)
            {
                if (animal == null || string.IsNullOrEmpty(animal.currentProduce.Value))
                    continue;
                string key = $"animal:{animal.myID.Value}";
                if (this.skippedToday.Contains(key))
                    continue;
                work.Add(new WorkTarget
                {
                    Location = location,
                    Building = building,
                    Tile = new Point((int)animal.Tile.X, (int)animal.Tile.Y),
                    Animal = animal,
                    Key = key,
                });
            }
        }

        private bool IsGroundProduct(StardewValley.Object obj)
        {
            return obj.Category == StardewValley.Object.EggCategory
                || obj.Category == StardewValley.Object.MilkCategory
                || GroundProductIds.Contains(obj.ItemId);
        }

        // ---------------- update ----------------

        public void Update(GameTime time)
        {
            if (this.Npc == null)
                return;
            GameLocation location = this.Npc.currentLocation;
            if (location == null)
                return;

            // Clamp dt so lag spikes / time-speed mods can never teleport her.
            double dt = Math.Min(time.ElapsedGameTime.TotalSeconds, 0.05);
            if (dt <= 0)
                return;

            GatePassage.Maintain(location, this.Monitor);

            switch (this.state)
            {
                case State.Idle:
                    this.UpdateIdle(location, dt);
                    break;
                case State.Walking:
                    this.UpdateWalking(location, dt);
                    break;
                case State.CollectWait:
                    this.UpdateCollectWait(location, dt);
                    break;
                case State.DepositWait:
                    this.UpdateDepositWait(location, dt);
                    break;
                case State.PetWait:
                    this.UpdatePetWait(location, dt);
                    break;
                case State.DoorWait:
                    this.UpdateDoorWait(location, dt);
                    break;
                case State.Break:
                    this.UpdateBreak(dt);
                    break;
            }
        }

        /// <summary>
        /// Lunch break (12:00-14:00): Valentina stays right where she is
        /// (even inside a coop/barn), takes out her phone and talks,
        /// facing the camera so the pose is visible. Whatever she was
        /// heading to is dropped (re-scanned at 14:00; a product she was
        /// about to collect is neither taken nor charged); products she
        /// already carries stay carried, counters untouched.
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
                this.state = State.Break;
                this.goal = Goal.None;
                this.target = null;
                this.pendingBuilding = null;
                this.breakAnchor = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
                this.strideTimer = 0;
                this.breakExiting = false;
                this.strollWaitTimer = 2.5; // first chat standing, then stroll (0 if she must exit crops, set below)
                // Caught inside a coop/barn: walk out to stroll on the
                // farm. If the way out cannot be pathed, she simply
                // strolls inside instead of getting stuck.
                GameLocation here = this.Npc.currentLocation;
                if (here != null && here != Game1.getFarm())
                {
                    Warp exit = here.warps.FirstOrDefault(w => w.TargetName == "Farm")
                                ?? here.warps.FirstOrDefault();
                    if (exit != null && this.TryPathTo(here, new Point(exit.X, exit.Y)))
                    {
                        this.breakExiting = true;
                        this.strollWaitTimer = 0;
                    }
                }
                if (!this.breakExiting && here == Game1.getFarm()
                    && this.IsStrollBlocked(here, this.breakAnchor))
                    this.strollWaitTimer = 0; // walk out of the crops/flowers first
                this.currentDirection = 2; // face the camera
                this.Npc.faceDirection(2);
                if (this.Npc.Sprite != null)
                    this.Npc.Sprite.CurrentFrame = BreakFrameBase;
                this.Monitor.Log($"Valentina on lunch break in {this.Npc.currentLocation?.Name} at tile {this.Npc.Tile}: phone out, talking and strolling until 14:00{(this.carry.Count > 0 ? $", still carrying {this.CarryingCount} products" : "")}.", LogLevel.Info);
            }
            else
            {
                this.path.Clear();
                this.breakExiting = false;
                this.state = State.Idle;
                this.goal = Goal.None;
                this.rescanTimer = 0;
                if (this.Npc.Sprite != null)
                    this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4;
                this.Monitor.Log($"Valentina hung up the phone in {this.Npc.currentLocation?.Name} at tile {this.Npc.Tile}, back to work from there.", LogLevel.Info);
            }
        }

        private void UpdateBreak(double dt)
        {
            GameLocation location = this.Npc.currentLocation;
            bool strolling = location != null && this.UpdateStroll(location, dt);

            // Talking cycle: 4 frames at ~0.45s each (mouth opens and
            // closes, free hand gestures; no speech bubble since v0.2.3).
            // While strolling, the same poses alternate with the
            // foot-raised rows so her legs step as she walks.
            this.breakTimer += dt;
            int frame = (int)(this.breakTimer / 0.45) % 4;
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
        /// Slow lunch stroll while on the phone: walk a few tiles, stand
        /// chatting a while, walk a bit more. Destinations stay near
        /// where the break started (or outside the building she came
        /// out of) and paths never cross planted crops or warp tiles;
        /// if a leg gets blocked it is abandoned, never forced.
        /// Returns true while actually walking.
        /// </summary>
        private bool UpdateStroll(GameLocation location, double dt)
        {
            if (this.strollWaitTimer > 0)
            {
                this.strollWaitTimer -= dt;
                return false;
            }
            if (this.path.Count == 0)
            {
                if (this.breakExiting)
                {
                    // Reached the exit warp: step outside and stroll there.
                    this.breakExiting = false;
                    Building building = Game1.getFarm().buildings
                        .FirstOrDefault(b => b.indoors.Value == location);
                    Point outside = building != null
                        ? new Point(this.DoorTile(building).X, this.DoorTile(building).Y + 1)
                        : new Point(66, 15);
                    this.Monitor.Log("Valentina stepped outside for her lunch stroll, still on the phone.", LogLevel.Info);
                    this.TransferTo(Game1.getFarm(), outside);
                    this.breakAnchor = outside;
                    this.strollWaitTimer = 2.0;
                    return false;
                }
                if (!this.TryPickStrollDestination(location))
                {
                    this.strollWaitTimer = 5.0; // nowhere nice to stroll; chat here
                    return false;
                }
            }

            this.strollTimer += dt;
            if (this.strollTimer > this.strollTimeout)
            {
                this.path.Clear();
                this.breakExiting = false; // stroll wherever she is instead
                this.breakAnchor = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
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
                if (!this.breakExiting)
                    this.strollWaitTimer = 4.0 + this.rng.NextDouble() * 5.0;
                return false;
            }

            Point nextTile = this.path.Peek();
            GatePassage.EnsureOpen(location, nextTile, this.Monitor);
            if (this.TileStepCost(location, nextTile) < 0
                || (!this.breakExiting && !this.breakEscaping && this.IsStrollBlocked(location, nextTile)))
            {
                this.path.Clear();
                this.breakExiting = false;
                this.breakEscaping = false;
                this.breakAnchor = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
                this.strollWaitTimer = 3.0;
                return false;
            }
            Vector2 dest = new Vector2(nextTile.X * Game1.tileSize, nextTile.Y * Game1.tileSize);
            Vector2 step = dest - this.Npc.Position;
            float stepDistance = step.Length();
            // Strolling pace: half her working walk speed, phone in hand.
            float maxStep = (float)(Math.Max(0.4, this.Config.WalkTilesPerSecond * 0.5) * Game1.tileSize * dt);
            if (stepDistance > 0.01f)
            {
                this.Npc.Position += step / stepDistance * Math.Min(stepDistance, maxStep);
                return true;
            }
            return false;
        }

        private bool TryPickStrollDestination(GameLocation location)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(location, origin, distances, parents);

            // Caught among crops/flowers when the break started: first
            // walk out to the nearest free tile (the escape leg may
            // cross crops/grass, never anything solid), then stroll.
            if (this.IsStrollBlocked(location, origin))
            {
                Point? escape = null;
                int escapeCost = int.MaxValue;
                foreach (var pair in distances)
                {
                    if (pair.Value == 0 || pair.Value > 16 || pair.Value >= escapeCost)
                        continue;
                    if (this.IsStrollBlocked(location, pair.Key))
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
                if (steps.Exists(t => this.IsStrollBlocked(location, t)))
                    continue;
                int flooringSteps = steps.Count(t => this.IsFlooring(location, t));
                double score = fromHere - flooringSteps * 1.5
                    - (this.IsFlooring(location, candidate) ? 3.0 : 0.0);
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

        /// <summary>Path straight to a tile (used to leave a building for the break).</summary>
        private bool TryPathTo(GameLocation location, Point destination)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(location, origin, distances, parents);
            if (!distances.ContainsKey(destination))
            {
                // Warp tiles are sometimes impassable: head for a tile
                // next to it instead, she steps out from there.
                Point? adjacent = null;
                foreach (Point stand in this.StandTiles(destination))
                {
                    if (stand != destination && distances.ContainsKey(stand))
                    {
                        adjacent = stand;
                        break;
                    }
                }
                if (adjacent == null)
                    return false;
                destination = adjacent.Value;
            }
            this.path.Clear();
            foreach (Point stepTile in this.ReconstructPath(parents, origin, destination))
                this.path.Enqueue(stepTile);
            this.strollTimer = 0;
            this.strollTimeout = 8.0 + this.path.Count * 2.5;
            return true;
        }

        private bool HasPlantedCrop(GameLocation location, Point tile)
        {
            var key = new Vector2(tile.X, tile.Y);
            return location.terrainFeatures.TryGetValue(key, out TerrainFeature feature)
                && feature is HoeDirt dirt
                && dirt.crop != null;
        }

        private void UpdateIdle(GameLocation location, double dt)
        {
            // No work: basket away, plain standing pose.
            if (this.Npc.Sprite != null && this.Npc.Sprite.CurrentFrame >= BasketEmptyFrameBase)
                this.Npc.Sprite.CurrentFrame = this.SpriteRow() * 4;
            if (this.depositCooldown > 0)
                this.depositCooldown -= dt;
            if (this.rescanTimer > 0)
            {
                this.rescanTimer -= dt;
                return;
            }

            GameLocation farm = Game1.getFarm();
            bool onFarm = location == farm;
            var found = ChestFinder.FindAnywhere(ChestFinder.TacoId, farm);
            List<WorkTarget> work = this.ScanWork(farm);
            var workHere = work.Where(w => w.Location == location).ToList();

            // Deposit trip: full hands, or nothing left to collect anywhere.
            if (this.carry.Count > 0 && found != null && this.depositCooldown <= 0
                && (this.CarryingCount >= 10 || work.Count == 0))
            {
                if (found.Location == location)
                {
                    Point chestTile = found.Tile;
                    if (this.TryWalkTo(location, chestTile, Goal.GoDeposit, null))
                    {
                        this.Monitor.Log($"Valentina heading to her taco chest at {chestTile} on {location.Name}, stand tile {this.standTile}, path found ({this.path.Count} tiles), carrying {this.CarryingCount} products.", LogLevel.Info);
                        return;
                    }
                    this.DepositFallback($"no reachable stand tile/path to her taco chest at {found.Describe()}");
                    return;
                }
                if (found.Location == farm)
                {
                    if (this.TryWalkToExit(location))
                        return;
                }
                else
                {
                    this.Monitor.Log($"Valentina: taco chest is at {found.Describe()}, carrying the products there to deposit.", LogLevel.Info);
                    this.DepositCarried(found, "deposit due");
                    return;
                }
            }

            // v0.6.0 animal doors: open every coop/barn in the
            // morning, close them all at 17:30, walking to each
            // door. If closing time catches her inside a building
            // she walks out first, so she never traps herself.
            if (onFarm && this.TryStartDoorPhase(farm))
                return;
            if (!onFarm && Game1.timeOfDay >= 1730 && this.HasDoorPhaseLeft(farm, open: false))
            {
                if (this.TryWalkToExit(location))
                    return;
                this.rescanTimer = 5.0;
                return;
            }

            // v0.6.0: pet every animal here once a day (farm animals
            // and the player's pet), walking to each one, before
            // collecting products in this location.
            var petHere = this.ScanPetTargets(location);
            if (petHere.Count > 0)
            {
                if (this.TryChooseNearest(location, petHere, Goal.PetAnimal))
                    return;
                // Unreachable right now: fall through to collecting
                // instead of standing still; petting retries later.
                this.Monitor.Log($"Valentina: {petHere.Count} animals to pet in {location.Name} but none reachable right now, collecting meanwhile.", LogLevel.Warn);
            }

            // Nearest work in the location she is in right now.
            if (workHere.Count > 0)
            {
                if (this.TryChooseNearest(location, workHere))
                    return;
                // Work here but unreachable: wait and re-scan (gate may open).
                this.rescanTimer = 5.0;
                this.Monitor.Log($"Valentina: {workHere.Count} products in {location.Name} but none reachable right now, waiting.", LogLevel.Warn);
                return;
            }

            // Nothing here: leave the building, or head to the next one with work.
            if (!onFarm)
            {
                if (this.TryWalkToExit(location))
                    return;
                this.rescanTimer = 5.0;
                return;
            }

            if (this.carry.Count > 0 && found != null && this.depositCooldown <= 0)
            {
                if (found.Location == farm)
                {
                    if (this.TryWalkTo(location, found.Tile, Goal.GoDeposit, null))
                    {
                        this.Monitor.Log($"Valentina heading to her taco chest at {found.Tile} on {farm.Name}, stand tile {this.standTile}, path found ({this.path.Count} tiles), carrying {this.CarryingCount} products.", LogLevel.Info);
                        return;
                    }
                    this.DepositFallback($"no reachable stand tile/path to her taco chest at {found.Describe()}");
                    return;
                }
                this.Monitor.Log($"Valentina: taco chest is at {found.Describe()}, carrying the products there to deposit.", LogLevel.Info);
                this.DepositCarried(found, "no work left here");
                return;
            }

            var buildingsWithWork = work.Where(w => w.Building != null)
                .Select(w => w.Building).Distinct().ToList();
            // v0.6.0: also enter buildings whose animals still need
            // petting today, even if no product is ready inside.
            foreach (Building building in farm.buildings)
            {
                if (buildingsWithWork.Contains(building))
                    continue;
                GameLocation indoors = building.indoors.Value;
                if (indoors is AnimalHouse && this.ScanPetTargets(indoors).Count > 0)
                    buildingsWithWork.Add(building);
            }
            if (buildingsWithWork.Count > 0)
            {
                Building nearest = buildingsWithWork
                    .OrderBy(b => Vector2.Distance(this.Npc.Tile, this.DoorTile(b).ToVector2()))
                    .First();
                if (this.TryWalkTo(location, this.DoorTile(nearest), Goal.EnterBuilding, nearest))
                {
                    this.Monitor.Log($"Valentina heading to {nearest.buildingType.Value} ({work.Count(w => w.Building == nearest)} products inside, animals to pet inside too).", LogLevel.Info);
                    return;
                }
                this.rescanTimer = 5.0;
                this.Monitor.Log($"Valentina: cannot reach the door of {nearest.buildingType.Value}, waiting.", LogLevel.Warn);
                return;
            }

            if (this.carry.Count > 0 && found == null)
                this.WarnNoChest();
            this.rescanTimer = 5.0;
        }

        /// <summary>
        /// v0.6.0: every farm animal in this location not yet petted
        /// today, plus the player's pet(s) when they are here.
        /// </summary>
        private List<WorkTarget> ScanPetTargets(GameLocation location)
        {
            var targets = new List<WorkTarget>();
            foreach (FarmAnimal animal in location.Animals.Values)
            {
                if (animal == null)
                    continue;
                string key = $"animal:{animal.myID.Value}";
                if (this.pettedToday.Contains(key))
                    continue;
                targets.Add(new WorkTarget
                {
                    Location = location,
                    Tile = new Point((int)animal.Tile.X, (int)animal.Tile.Y),
                    Animal = animal,
                    Key = key,
                });
            }
            foreach (NPC character in location.characters)
            {
                if (character is Pet pet)
                {
                    string key = $"pet:{pet.Name}";
                    if (this.pettedToday.Contains(key))
                        continue;
                    targets.Add(new WorkTarget
                    {
                        Location = location,
                        Tile = new Point((int)pet.Tile.X, (int)pet.Tile.Y),
                        Pet = pet,
                        Key = key,
                    });
                }
            }
            return targets;
        }

        private static bool IsAnimalBuilding(Building building)
            => building.indoors.Value is AnimalHouse;

        private string DoorKey(Building building, bool open)
            => $"{(open ? "open" : "close")}:{building.buildingType.Value}:{building.tileX.Value},{building.tileY.Value}";

        private bool HasDoorPhaseLeft(GameLocation farm, bool open)
        {
            foreach (Building building in farm.buildings)
            {
                if (!IsAnimalBuilding(building))
                    continue;
                if (this.doorAttemptedToday.Contains(this.DoorKey(building, open)))
                    continue;
                bool isOpen = GameReflection.IsAnimalDoorOpen(building, out bool known);
                if (!known || isOpen != open)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// v0.6.0: walk to each animal building door and open it
        /// (morning) or close it (from 17:30). Doors already in the
        /// right state are skipped; unreachable doors are attempted
        /// once per phase and logged, never looped on. Modded
        /// animal houses are included via the AnimalHouse check.
        /// Returns true when she started walking to a door.
        /// </summary>
        private bool TryStartDoorPhase(GameLocation farm)
        {
            bool open = Game1.timeOfDay < 1730;
            foreach (Building building in farm.buildings
                .Where(IsAnimalBuilding)
                .OrderBy(b => Vector2.Distance(this.Npc.Tile, this.DoorTile(b).ToVector2())))
            {
                string key = this.DoorKey(building, open);
                if (this.doorAttemptedToday.Contains(key))
                    continue;
                bool isOpen = GameReflection.IsAnimalDoorOpen(building, out bool known);
                if (known && isOpen == open)
                {
                    this.doorAttemptedToday.Add(key);
                    this.Monitor.Log($"Valentina: {building.buildingType.Value} animal door already {(open ? "open" : "closed")}, skipping.", LogLevel.Debug);
                    continue;
                }
                this.pendingDoor = building;
                this.pendingDoorOpen = open;
                if (this.TryWalkTo(farm, this.DoorTile(building),
                        open ? Goal.OpenDoor : Goal.CloseDoor, building))
                {
                    // TryWalkTo stores the building as pendingBuilding;
                    // keep our own reference for the door action.
                    this.pendingDoor = building;
                    this.Monitor.Log($"Valentina heading to {(open ? "open" : "close")} the {building.buildingType.Value} animal door.", LogLevel.Info);
                    return true;
                }
                this.Monitor.Log($"Valentina: cannot reach the {building.buildingType.Value} door to {(open ? "open" : "close")} it, skipping it today.", LogLevel.Warn);
                this.doorAttemptedToday.Add(key);
                this.pendingDoor = null;
            }
            return false;
        }

        private Point DoorTile(Building building)
        {
            Point door = building.humanDoor.Value;
            return new Point(building.tileX.Value + door.X, building.tileY.Value + door.Y);
        }

        private bool TryChooseNearest(GameLocation location, List<WorkTarget> workHere, Goal goal = Goal.Collect)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(location, origin, distances, parents);

            bool found = false;
            double bestScore = double.MaxValue;
            WorkTarget best = null;
            Point bestStand = default;
            foreach (WorkTarget candidate in workHere)
            {
                foreach (Point stand in this.StandTiles(candidate.Tile))
                {
                    if (stand == candidate.Tile)
                        continue; // collect from beside it, never on top of it
                    if (!distances.TryGetValue(stand, out int cost))
                        continue;
                    double score = cost;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = candidate;
                        bestStand = stand;
                        found = true;
                    }
                }
            }
            if (!found)
                return false;

            this.target = best;
            this.chaseAttempts = 0;
            this.StartWalking(location, parents, origin, bestStand, goal);
            string bestName = best.Animal != null ? best.Animal.Name
                : best.Pet != null ? best.Pet.Name
                : best.GroundObject.DisplayName;
            this.Monitor.Log($"Valentina heading to {bestName} at {best.Tile} in {location.Name} ({(goal == Goal.PetAnimal ? "to pet" : "to collect")}, path {this.path.Count} tiles, {workHere.Count - 1} more here).", LogLevel.Debug);
            return true;
        }

        private IEnumerable<Point> StandTiles(Point tile)
        {
            yield return new Point(tile.X, tile.Y + 1);
            yield return new Point(tile.X, tile.Y - 1);
            yield return new Point(tile.X - 1, tile.Y);
            yield return new Point(tile.X + 1, tile.Y);
            yield return tile;
        }

        private bool TryWalkTo(GameLocation location, Point destinationTile, Goal goal, Building building)
        {
            Point origin = new Point((int)this.Npc.Tile.X, (int)this.Npc.Tile.Y);
            var distances = new Dictionary<Point, int>();
            var parents = new Dictionary<Point, Point>();
            this.RunDijkstra(location, origin, distances, parents);

            bool found = false;
            double bestScore = double.MaxValue;
            Point bestStand = default;
            foreach (Point stand in this.StandTiles(destinationTile))
            {
                if (stand == destinationTile)
                    continue; // stand NEXT TO chest/door/warp, never inside it
                if (!distances.TryGetValue(stand, out int cost))
                    continue;
                // Depositing: prefer the FRONT of the chest, then the
                // sides, then the back (the matecito chest sits right
                // beside the taco chest; its tile is solid and never
                // in distances, so it can never be chosen).
                double penalty = 0;
                if (goal == Goal.GoDeposit)
                {
                    if (stand.Y == destinationTile.Y)
                        penalty = 2.0;
                    else if (stand.Y < destinationTile.Y)
                        penalty = 4.0;
                }
                if (cost + penalty < bestScore)
                {
                    bestScore = cost + penalty;
                    bestStand = stand;
                    found = true;
                }
            }
            if (!found)
                return false;

            this.pendingBuilding = building;
            this.target = null;
            this.StartWalking(location, parents, origin, bestStand, goal);
            return true;
        }

        private bool TryWalkToExit(GameLocation indoors)
        {
            Warp exit = indoors.warps.FirstOrDefault(w => w.TargetName == "Farm")
                        ?? indoors.warps.FirstOrDefault();
            if (exit == null)
            {
                this.Monitor.Log($"Valentina: no exit warp found in {indoors.Name}, teleporting back to the farm.", LogLevel.Warn);
                this.TransferTo(Game1.getFarm(), new Point(66, 15));
                return true;
            }
            return this.TryWalkTo(indoors, new Point(exit.X, exit.Y), Goal.ExitBuilding, null);
        }

        private void StartWalking(GameLocation location, Dictionary<Point, Point> parents, Point origin, Point stand, Goal goal)
        {
            this.standTile = stand;
            this.goal = goal;
            this.path.Clear();
            foreach (Point step in this.ReconstructPath(parents, origin, stand))
                this.path.Enqueue(step);
            this.targetTimer = 0;
            this.repathTimer = 0;
            this.targetTimeout = 10.0 + this.path.Count / Math.Max(0.5, this.Config.WalkTilesPerSecond) * 2.5;
            this.state = State.Walking;
        }

        private void UpdateWalking(GameLocation location, double dt)
        {
            this.targetTimer += dt;
            if (this.targetTimer > this.targetTimeout)
            {
                if (this.goal == Goal.GoDeposit)
                {
                    this.DepositFallback($"could not reach her taco chest in {this.targetTimeout:0}s");
                    this.path.Clear();
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.target = null;
                    this.rescanTimer = 2.0;
                    return;
                }
                this.Monitor.Log($"Valentina: could not reach her goal ({this.goal}) in {this.targetTimeout:0}s, skipping it today.", LogLevel.Warn);
                if (this.goal == Goal.PetAnimal && this.target != null)
                    this.pettedToday.Add(this.target.Key);
                else if ((this.goal == Goal.OpenDoor || this.goal == Goal.CloseDoor)
                    && this.pendingDoor != null)
                {
                    this.doorAttemptedToday.Add(this.DoorKey(this.pendingDoor, this.pendingDoorOpen));
                    this.pendingDoor = null;
                }
                else if (this.target != null)
                    this.skippedToday.Add(this.target.Key);
                this.path.Clear();
                this.state = State.Idle;
                this.goal = Goal.None;
                this.target = null;
                this.rescanTimer = 2.0;
                return;
            }

            // Animals wander: if hers moved away, re-path to where it is now.
            // v0.6.0: same chase for petting farm animals and the pet.
            if ((this.goal == Goal.Collect || this.goal == Goal.PetAnimal)
                && (this.target?.Animal != null || this.target?.Pet != null))
            {
                this.repathTimer += dt;
                Vector2 chasedTileF = this.target.Animal != null
                    ? this.target.Animal.Tile
                    : this.target.Pet.Tile;
                Point animalTile = new Point((int)chasedTileF.X, (int)chasedTileF.Y);
                if (this.repathTimer >= 1.0 && animalTile != this.target.Tile
                    && Vector2.Distance(this.Npc.Tile, chasedTileF) > 2f)
                {
                    this.repathTimer = 0;
                    WorkTarget chased = this.target;
                    Goal chasedGoal = this.goal;
                    chased.Tile = animalTile;
                    if (++this.chaseAttempts > 5
                        || !this.TryWalkTo(location, animalTile, chasedGoal, null))
                    {
                        string chasedName = chased.Animal != null ? chased.Animal.Name : chased.Pet.Name;
                        this.Monitor.Log($"Valentina: {chasedName} keeps wandering off, skipping it today.", LogLevel.Warn);
                        if (chasedGoal == Goal.PetAnimal)
                            this.pettedToday.Add(chased.Key);
                        else
                            this.skippedToday.Add(chased.Key);
                        this.state = State.Idle;
                        this.goal = Goal.None;
                        this.target = null;
                        return;
                    }
                    this.target = chased; // TryWalkTo cleared it; restore
                    return;
                }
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
                this.OnArrived(location);
                return;
            }

            Point nextTile = this.path.Peek();
            GatePassage.EnsureOpen(location, nextTile, this.Monitor);
            if (this.TileStepCost(location, nextTile) < 0)
            {
                // Blocked after the path was computed: recompute once from here.
                Point destination = this.goal == Goal.Collect && this.target != null
                    ? this.target.Tile
                    : this.standTile;
                WorkTarget savedTarget = this.target;
                Building savedBuilding = this.pendingBuilding;
                Goal savedGoal = this.goal;
                if (!this.TryWalkTo(location, destination, savedGoal, savedBuilding))
                {
                    if (savedGoal == Goal.GoDeposit)
                    {
                        this.DepositFallback($"way to her taco chest blocked at {nextTile} and no alternative route");
                        this.state = State.Idle;
                        this.goal = Goal.None;
                        this.target = null;
                        this.rescanTimer = 2.0;
                        return;
                    }
                    this.Monitor.Log($"Valentina: way blocked at {nextTile} and no alternative route, skipping.", LogLevel.Warn);
                    if (savedGoal == Goal.PetAnimal && savedTarget != null)
                        this.pettedToday.Add(savedTarget.Key);
                    else if ((savedGoal == Goal.OpenDoor || savedGoal == Goal.CloseDoor)
                        && this.pendingDoor != null)
                    {
                        this.doorAttemptedToday.Add(this.DoorKey(this.pendingDoor, this.pendingDoorOpen));
                        this.pendingDoor = null;
                    }
                    else if (savedTarget != null)
                        this.skippedToday.Add(savedTarget.Key);
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.target = null;
                    this.rescanTimer = 2.0;
                    return;
                }
                this.target = savedTarget;
                return;
            }

            Vector2 dest = new Vector2(nextTile.X * Game1.tileSize, nextTile.Y * Game1.tileSize);
            Vector2 step = dest - this.Npc.Position;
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

        private void OnArrived(GameLocation location)
        {
            switch (this.goal)
            {
                case Goal.Collect:
                    if (this.target != null)
                        this.FaceToward(this.target.Tile);
                    this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                    this.state = State.CollectWait;
                    break;
                case Goal.EnterBuilding:
                {
                    GameLocation indoors = this.pendingBuilding?.indoors.Value;
                    if (indoors != null)
                    {
                        Warp exit = indoors.warps.FirstOrDefault(w => w.TargetName == "Farm")
                                    ?? indoors.warps.FirstOrDefault();
                        Point entry = exit != null ? new Point(exit.X, exit.Y - 1) : new Point(2, 2);
                        if (this.TileStepCost(indoors, entry) < 0)
                            entry = exit != null ? new Point(exit.X, exit.Y) : entry;
                        this.Monitor.Log($"Valentina entered {this.pendingBuilding.buildingType.Value}.", LogLevel.Info);
                        this.TransferTo(indoors, entry);
                    }
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.rescanTimer = 0;
                    break;
                }
                case Goal.ExitBuilding:
                {
                    Building building = Game1.getFarm().buildings
                        .FirstOrDefault(b => b.indoors.Value == location);
                    Point outside = building != null
                        ? new Point(this.DoorTile(building).X, this.DoorTile(building).Y + 1)
                        : new Point(66, 15);
                    this.Monitor.Log($"Valentina left {location.Name} carrying {this.CarryingCount} products.", LogLevel.Info);
                    this.TransferTo(Game1.getFarm(), outside);
                    this.state = State.Idle;
                    this.goal = Goal.None;
                    this.rescanTimer = 0;
                    break;
                }
                case Goal.GoDeposit:
                    this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                    this.state = State.DepositWait;
                    break;
                case Goal.PetAnimal:
                    if (this.target != null)
                        this.FaceToward(this.target.Tile);
                    this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                    this.state = State.PetWait;
                    break;
                case Goal.OpenDoor:
                case Goal.CloseDoor:
                    if (this.pendingDoor != null)
                        this.FaceToward(this.DoorTile(this.pendingDoor));
                    this.waitTimer = Math.Max(0.2, this.Config.SecondsPerTile);
                    this.state = State.DoorWait;
                    break;
                default:
                    this.state = State.Idle;
                    break;
            }
        }

        private void TransferTo(GameLocation destination, Point tile)
        {
            this.Npc.currentLocation?.characters.Remove(this.Npc);
            this.Npc.Position = new Vector2(tile.X * Game1.tileSize, tile.Y * Game1.tileSize);
            destination.addCharacter(this.Npc);
            if (this.Npc.currentLocation != destination)
                this.Npc.currentLocation = destination;
            this.path.Clear();
        }

        private void UpdateCollectWait(GameLocation location, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;

            WorkTarget target = this.target;
            this.target = null;
            this.goal = Goal.None;
            this.state = State.Idle;
            this.rescanTimer = 0;
            if (target == null)
                return;

            // Only ever collect from right next to the product/animal.
            Vector2 targetTile = target.Animal != null
                ? target.Animal.Tile
                : new Vector2(target.Tile.X, target.Tile.Y);
            if (Vector2.Distance(this.Npc.Tile, targetTile) > 1.5f)
            {
                this.Monitor.Log("Valentina: product/animal moved out of reach, not collecting from a distance.", LogLevel.Debug);
                return;
            }

            if (target.Animal != null)
            {
                FarmAnimal animal = target.Animal;
                if (string.IsNullOrEmpty(animal.currentProduce.Value))
                    return;
                Item item = ItemRegistry.Create(animal.currentProduce.Value, 1, animal.produceQuality.Value);
                if (item == null)
                {
                    this.Monitor.Log($"Valentina: could not create produce '{animal.currentProduce.Value}' from {animal.Name}, skipping it today.", LogLevel.Warn);
                    this.skippedToday.Add(target.Key);
                    return;
                }
                animal.currentProduce.Value = null;
                this.carry.Add(item);
                this.CollectedToday++;
                this.PlaySound(location, "coin");
                this.Monitor.Log($"Valentina collected {item.DisplayName} from {animal.Name} ({this.CollectedToday} today, carrying {this.CarryingCount}).", LogLevel.Info);
            }
            else
            {
                var key = new Vector2(target.Tile.X, target.Tile.Y);
                if (!location.objects.TryGetValue(key, out StardewValley.Object obj) || obj != target.GroundObject)
                    return; // already taken (e.g. by the player)
                location.objects.Remove(key);
                this.carry.Add(obj);
                this.CollectedToday += obj.Stack;
                this.PlaySound(location, "coin");
                this.Monitor.Log($"Valentina picked up {obj.Stack}x {obj.DisplayName} at {target.Tile} in {location.Name} ({this.CollectedToday} today, carrying {this.CarryingCount}).", LogLevel.Info);
            }
            // Exactly one product per wait cycle; the next target is chosen
            // only now, from her current position.
        }

        /// <summary>
        /// v0.6.0: pet one farm animal or the player's pet, using the
        /// game's own petting logic (friendship, heart, daily flag),
        /// exactly once per animal per day from right beside it.
        /// </summary>
        private void UpdatePetWait(GameLocation location, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;
            WorkTarget target = this.target;
            this.target = null;
            this.goal = Goal.None;
            this.state = State.Idle;
            this.rescanTimer = 0;
            if (target == null)
                return;
            // Mark first: whatever happens, never loop on this animal.
            this.pettedToday.Add(target.Key);
            Vector2 targetTile = target.Animal != null
                ? target.Animal.Tile
                : target.Pet != null ? target.Pet.Tile
                : new Vector2(target.Tile.X, target.Tile.Y);
            if (Vector2.Distance(this.Npc.Tile, targetTile) > 2.0f)
            {
                this.Monitor.Log("Valentina: animal/pet moved out of reach, not petting from a distance.", LogLevel.Warn);
                return;
            }
            if (target.Animal != null)
            {
                target.Animal.pet(Game1.player);
                this.Monitor.Log($"Valentina petted {target.Animal.Name} in {location.Name}.", LogLevel.Info);
            }
            else if (target.Pet != null)
            {
                // Vanilla pet interaction: friendship + heart, once a day.
                bool handled = target.Pet.checkAction(Game1.player, location);
                if (!handled)
                    target.Pet.doEmote(20); // heart
                this.Monitor.Log($"Valentina petted the pet {target.Pet.Name} in {location.Name}.", LogLevel.Info);
            }
        }

        /// <summary>v0.6.0: open/close one animal door after walking to it.</summary>
        private void UpdateDoorWait(GameLocation location, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;
            Building building = this.pendingDoor;
            bool open = this.pendingDoorOpen;
            this.pendingDoor = null;
            this.goal = Goal.None;
            this.state = State.Idle;
            this.rescanTimer = 0;
            if (building == null)
                return;
            this.doorAttemptedToday.Add(this.DoorKey(building, open));
            GameReflection.SetAnimalDoor(building, open, this.Monitor);
        }

        private void UpdateDepositWait(GameLocation location, double dt)
        {
            this.AnimateBasketWait(dt);
            this.waitTimer -= dt;
            if (this.waitTimer > 0)
                return;
            this.goal = Goal.None;
            this.state = State.Idle;
            this.rescanTimer = 0;

            var found = ChestFinder.FindAnywhere(ChestFinder.TacoId, Game1.getFarm());
            if (found == null)
            {
                this.Monitor.Log("Valentina: taco chest disappeared before depositing, keeping the products.", LogLevel.Warn);
                this.WarnNoChest();
                return;
            }
            if (this.DepositCarried(found, "walked to chest") == 0)
                this.PlaySound(location, "coin");
        }

        private void PlaySound(GameLocation location, string sound)
        {
            if (Game1.currentLocation == location)
                location.playSound(sound);
        }

        // ---------------- pathfinding (same approach as Gustavo) ----------------

        private void RunDijkstra(GameLocation location, Point origin, Dictionary<Point, int> distances, Dictionary<Point, Point> parents)
        {
            int width = location.Map?.Layers?[0]?.LayerWidth ?? 0;
            int height = location.Map?.Layers?[0]?.LayerHeight ?? 0;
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
                    int stepCost = this.TileStepCost(location, next);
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

        private int TileStepCost(GameLocation location, Point tile)
        {
            // Fences/gates are never solid for Valentina (v0.3.0): she
            // prefers gates/openings but crosses the fence line when
            // that is the way, so she can never get stuck in one.
            int fenceCost = GatePassage.StepCost(location, tile);
            if (fenceCost >= 0)
                return fenceCost;
            return this.IsSolidTile(location, tile) ? -1 : 1;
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
                    continue; // fences/gates: Valentina crosses them (GatePassage)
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


        // ---------------- sprite helpers (same as Gustavo) ----------------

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
                this.Npc.Sprite.CurrentFrame = this.BasketFrameBase() + this.SpriteRow() * 4;
        }

        /// <summary>Basket rows: empty hands, empty basket; carrying, eggs show.</summary>
        private int BasketFrameBase()
        {
            return this.carry.Count > 0 ? BasketFullFrameBase : BasketEmptyFrameBase;
        }

        /// <summary>Basket while working (collect/building/deposit), none idle/break.</summary>
        private int WalkFrameBase()
        {
            return this.goal == Goal.None ? 0 : this.BasketFrameBase();
        }

        /// <summary>Gentle basket bob while collecting/depositing.</summary>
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
