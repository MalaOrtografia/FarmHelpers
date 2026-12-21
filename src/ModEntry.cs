using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.GameData.Objects;
using HectorMods.FarmHelpers.Helpers;
using HectorMods.FarmHelpers.Tasks;

namespace HectorMods.FarmHelpers
{
    public class ModEntry : Mod
    {
        private ModConfig Config;
        private HelperState State = new HelperState();
        private GustavoTask Gustavo;
        private ValentinaTask Valentina;
        private double markerRetryTimer;
        // v0.3.3: consecutive marker scans that found nothing; a
        // marker is only given after several scans over time with
        // the farm's objects actually loaded (see TryGiveMarker).
        private int matecitoScanMisses;
        private int tacoScanMisses;
        private double markerScanElapsed;
        // v0.5.0 hiring: unhired/paused helpers waiting at the bus
        // stop, one-time migration scan, pending talk question.
        private NPC gustavoWaiting;
        private NPC valentinaWaiting;
        private int migrationScanMisses;
        private string pendingQuestionHelper;
        private bool pendingQuestionMenuSeen;
        private double pendingQuestionTimer;

        public override void Entry(IModHelper helper)
        {
            this.Config = helper.ReadConfig<ModConfig>();
            this.Gustavo = new GustavoTask(this.Monitor, this.Config, this.Helper.Translation);
            this.Valentina = new ValentinaTask(this.Monitor, this.Config, this.Helper.Translation);

            helper.Events.Content.AssetRequested += this.OnAssetRequested;
            helper.Events.GameLoop.DayStarted += this.OnDayStarted;
            helper.Events.GameLoop.DayEnding += this.OnDayEnding;
            helper.Events.GameLoop.UpdateTicked += this.OnUpdateTicked;
            helper.Events.GameLoop.SaveLoaded += this.OnSaveLoaded;
            helper.Events.Input.ButtonPressed += this.OnButtonPressed;
        }

        // ---------- custom items: matecito + taco (inedible, unsellable markers) ----------
        private void OnAssetRequested(object sender, AssetRequestedEventArgs e)
        {
            if (e.NameWithoutLocale.IsEquivalentTo("Mods/HectorMods.FarmHelpers/Objects"))
            {
                e.LoadFromModFile<Texture2D>("assets/objects.png", AssetLoadPriority.Medium);
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Characters/Gustavo"))
            {
                e.LoadFromModFile<Texture2D>("assets/gustavo.png", AssetLoadPriority.Medium);
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Characters/Valentina"))
            {
                e.LoadFromModFile<Texture2D>("assets/valentina.png", AssetLoadPriority.Medium);
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Portraits/Gustavo"))
            {
                e.LoadFromModFile<Texture2D>("assets/gustavo_portrait.png", AssetLoadPriority.Medium);
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Portraits/Valentina"))
            {
                e.LoadFromModFile<Texture2D>("assets/valentina_portrait.png", AssetLoadPriority.Medium);
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Data/Objects"))
            {
                e.Edit(asset =>
                {
                    var data = asset.AsDictionary<string, ObjectData>().Data;
                    data[ChestFinder.MatecitoId] = new ObjectData
                    {
                        Name = ChestFinder.MatecitoId,
                        DisplayName = this.Helper.Translation.Get("item.matecito.name"),
                        Description = this.Helper.Translation.Get("item.matecito.description"),
                        Type = "Basic",
                        Category = -20, // junk/misc: not a gift, not food
                        Price = 0,
                        Texture = "Mods/HectorMods.FarmHelpers/Objects",
                        SpriteIndex = 0,
                        Edibility = -300, // inedible
                        ExcludeFromShippingCollection = true,
                        ContextTags = new List<string> { "hectormods_marker" }
                    };
                    data[ChestFinder.TacoId] = new ObjectData
                    {
                        Name = ChestFinder.TacoId,
                        DisplayName = this.Helper.Translation.Get("item.taco.name"),
                        Description = this.Helper.Translation.Get("item.taco.description"),
                        Type = "Basic",
                        Category = -20,
                        Price = 0,
                        Texture = "Mods/HectorMods.FarmHelpers/Objects",
                        SpriteIndex = 1,
                        Edibility = -300,
                        ExcludeFromShippingCollection = true,
                        ContextTags = new List<string> { "hectormods_marker" }
                    };
                });
            }
            else if (e.NameWithoutLocale.IsEquivalentTo("Data/mail"))
            {
                e.Edit(asset =>
                {
                    var data = asset.AsDictionary<string, string>().Data;
                    data["HectorMods.FarmHelpers.Letter"] =
                        this.Helper.Translation.Get("letter.text") + "[#]Gustavo & Valentina";
                });
            }
        }

        private void OnSaveLoaded(object sender, SaveLoadedEventArgs e)
        {
            this.State = this.Helper.Data.ReadSaveData<HelperState>("hectormods-farmhelpers-state")
                         ?? new HelperState();
            this.gustavoWaiting = null;
            this.valentinaWaiting = null;
            this.migrationScanMisses = 0;
            this.pendingQuestionHelper = null;
        }


        /// <summary>
        /// Give the player each helper's chest marker once per save
        /// (matecito for Gustavo's harvest chest, taco for Valentina's
        /// animal-products chest). Flags persist in save data; v0.3.2
        /// also scans the player inventory AND every chest anywhere
        /// before giving, so if the flags revert (closing without
        /// sleeping) an existing marker is detected and never
        /// duplicated. If the inventory is full the item is NOT
        /// marked given and delivery retries until it fits, so a
        /// marker is never lost.
        /// </summary>
        private void TryGiveMarkers()
        {
            if (!Context.IsWorldReady || Game1.player == null)
                return;
            this.markerScanElapsed += 5.0; // called on the 5s retry timer
            bool changed = false;
            // v0.5.0: markers are given on hire (or in prototype
            // mode), never automatically to a brand-new save.
            if (this.State.GustavoHired || this.Config.PrototypeMode)
                changed |= this.TryGiveMarker(
                    ChestFinder.MatecitoId, this.State.MatecitoGiven,
                    () => this.State.MatecitoGiven = true, "marker.matecito.received");
            if (this.State.ValentinaHired || this.Config.PrototypeMode)
                changed |= this.TryGiveMarker(
                    ChestFinder.TacoId, this.State.TacoGiven,
                    () => this.State.TacoGiven = true, "marker.taco.received");
            if (changed)
                this.SaveState();
        }

        private bool TryGiveMarker(string itemId, bool alreadyGiven, Action markGiven, string messageKey)
        {
            if (alreadyGiven)
                return false;
            // Already carrying it (e.g. state flags reverted after
            // closing without sleeping): don't duplicate.
            foreach (Item held in Game1.player.Items)
            {
                if (held != null
                    && (held.ItemId == itemId
                        || held.QualifiedItemId == "(O)" + itemId
                        || held.Name == itemId))
                {
                    markGiven();
                    this.Monitor.Log($"Marker {itemId} already in player inventory, not giving another.", LogLevel.Info);
                    return true;
                }
            }
            // Already designating a chest somewhere (the usual case
            // when flags revert): that marker counts as given.
            GameLocation farm = Game1.getFarm();
            var existingChest = ChestFinder.FindAnywhere(itemId, farm);
            if (existingChest != null)
            {
                markGiven();
                this.Monitor.Log($"Marker {itemId} already in a chest at {existingChest.Describe()}, not giving another.", LogLevel.Info);
                return true;
            }
            // v0.3.3 (log evidence: markers given again although the
            // matecito was already in its chest, which Gustavo's
            // spawn scan found minutes later): the first scan can run
            // before locations/chest contents are fully loaded, so a
            // single miss proves nothing. Log the scan state and only
            // give after 3 consecutive misses spanning the retry
            // timer with farm objects present. A genuinely new save
            // just receives its markers ~10-15s later.
            int misses = itemId == ChestFinder.MatecitoId
                ? ++this.matecitoScanMisses
                : ++this.tacoScanMisses;
            int farmObjects = farm == null || farm.objects == null ? -1 : farm.objects.Count();
            int locations = Game1.locations == null ? -1 : Game1.locations.Count;
            this.Monitor.Log($"Marker scan for {itemId}: not in inventory ({Game1.player.Items.Count} slots) nor any chest; farm objects={farmObjects}, locations={locations}, miss #{misses}, scan elapsed~{this.markerScanElapsed:0}s.", LogLevel.Info);
            if (misses < 3 || farmObjects <= 0 || locations <= 0)
            {
                this.Monitor.Log($"Marker {itemId} not given yet: waiting for repeated scans with world fully loaded (miss #{misses}/3).", LogLevel.Info);
                return false;
            }
            Item marker = ItemRegistry.Create("(O)" + itemId);
            if (marker == null)
            {
                this.Monitor.Log($"Could not create marker item {itemId}.", LogLevel.Warn);
                return false;
            }
            if (!Game1.player.addItemToInventoryBool(marker))
            {
                this.Monitor.Log(
                    $"Player inventory full: marker {itemId} not given yet, will retry.",
                    LogLevel.Info);
                return false;
            }
            markGiven();
            Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get(messageKey)));
            this.Monitor.Log($"Gave marker item {itemId} to the player.", LogLevel.Info);
            return true;
        }

        private bool IsWorkDay()
        {
            if (!this.Config.WorkSunday && SDate.Now().DayOfWeek == DayOfWeek.Sunday)
                return false;
            if (!this.Config.WorkFestivals
                && Utility.isFestivalDay(Game1.dayOfMonth, Game1.season))
                return false;
            return true;
        }

        private void OnDayStarted(object sender, DayStartedEventArgs e)
        {
            this.Gustavo.ResetDay();
            this.Valentina.ResetDay();
            // v0.5.0: run migration + letter right at day start
            // (6:00), not only on the 5s timer, so an existing save
            // has its helpers hired before the 7:00 shift starts
            // the same day. The timer keeps retrying if the first
            // chest scan misses.
            this.RunMigrationScan();
            this.MaybeSendLetter();
            this.TryGiveMarkers();
            // v0.5.0: letter is sent from the update tick, only
            // after the one-time migration scan has resolved, so an
            // existing save with markers never gets a letter.
        }

        /// <summary>
        /// A helper is present for their whole shift (7:00-19:00 by
        /// default) on work days, when hired (or always in prototype
        /// mode). The lunch break (12:00-14:00) no longer despawns them
        /// (v0.2.1): Gustavo stays drinking mate and Valentina stays
        /// talking on her phone, both strolling slowly around the farm,
        /// and at 14:00 they resume work from wherever they are.
        /// </summary>
        private bool ShouldBePresent(int startTime, int endTime, bool hired, bool paused)
        {
            return this.IsWorkDay()
                && Game1.timeOfDay >= startTime
                && Game1.timeOfDay < endTime
                && (hired && !paused || this.Config.PrototypeMode);
        }

        private bool IsOnBreak(int breakStart, int breakEnd)
        {
            return Game1.timeOfDay >= breakStart && Game1.timeOfDay < breakEnd;
        }

        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            if (!Context.IsWorldReady)
                return;

            this.markerRetryTimer -= Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
            if (this.markerRetryTimer <= 0)
            {
                this.markerRetryTimer = 5.0;
                this.RunMigrationScan();
                this.MaybeSendLetter();
                this.TryGiveMarkers();
            }
            this.UpdatePendingQuestion(Game1.currentGameTime);

            GameLocation farm = Game1.getFarm();

            bool gustavoPresent = this.ShouldBePresent(
                this.Config.GustavoStartTime, this.Config.GustavoEndTime,
                this.State.GustavoHired, this.State.GustavoPaused);
            if (gustavoPresent && this.Gustavo.Npc == null)
            {
                this.Gustavo.Spawn(farm, this.CreateHelperNpc("Gustavo", farm, new Vector2(64, 15)));
            }
            else if (!gustavoPresent && this.Gustavo.Npc != null)
            {
                this.Monitor.Log("Gustavo finished for today.", LogLevel.Info);
                this.Gustavo.EndOfShift(farm); // never lose carried harvest
                this.Gustavo.Despawn();
            }
            if (this.Gustavo.Npc != null)
            {
                this.Gustavo.SetOnBreak(this.IsOnBreak(
                    this.Config.GustavoBreakStart, this.Config.GustavoBreakEnd));
                this.Gustavo.Update(Game1.currentGameTime);
            }

            bool valentinaPresent = this.ShouldBePresent(
                this.Config.ValentinaStartTime, this.Config.ValentinaEndTime,
                this.State.ValentinaHired, this.State.ValentinaPaused);
            if (valentinaPresent && this.Valentina.Npc == null)
            {
                this.Valentina.Spawn(farm, this.CreateHelperNpc("Valentina", farm, new Vector2(66, 15)));
            }
            else if (!valentinaPresent && this.Valentina.Npc != null)
            {
                this.Valentina.EndOfShift(farm); // never lose carried products
                this.Valentina.Despawn("finished for today");
            }
            if (this.Valentina.Npc != null)
            {
                this.Valentina.SetOnBreak(this.IsOnBreak(
                    this.Config.ValentinaBreakStart, this.Config.ValentinaBreakEnd));
                this.Valentina.Update(Game1.currentGameTime);
            }

            this.gustavoWaiting = this.ManageWaitingNpc("Gustavo", this.gustavoWaiting,
                this.State.GustavoHired, this.State.GustavoPaused,
                this.Config.GustavoStartTime, this.Config.GustavoEndTime, new Vector2(8, 24));
            this.valentinaWaiting = this.ManageWaitingNpc("Valentina", this.valentinaWaiting,
                this.State.ValentinaHired, this.State.ValentinaPaused,
                this.Config.ValentinaStartTime, this.Config.ValentinaEndTime, new Vector2(10, 24));
        }

        private NPC CreateHelperNpc(string name, GameLocation location, Vector2 tile)
        {
            // AnimatedSprite takes the asset name in 1.6; the texture itself is
            // provided through OnAssetRequested (Characters/<name>).
            Texture2D portrait = this.Helper.GameContent.Load<Texture2D>($"Portraits/{name}");
            var sprite = new AnimatedSprite($"Characters/{name}", 0, 16, 32);
            // spawn at the farmhouse door area; phase 2: walk in from the bus stop path
            var npc = new NPC(sprite, tile * Game1.tileSize, location.Name, 2, name, false, portrait);
            return npc;
        }

        private void OnDayEnding(object sender, DayEndingEventArgs e)
        {
            // Safety net first: anything either helper still carries
            // gets deposited (marker chest / player / debris), never lost.
            this.Gustavo.EndOfShift(Game1.getFarm());
            this.Valentina.EndOfShift(Game1.getFarm());
            int gustavoPay = this.Gustavo.ChargeForToday();
            int valentinaPay = this.Valentina.ChargeForToday();
            if (gustavoPay > 0)
            {
                Game1.player.Money = Math.Max(0, Game1.player.Money - gustavoPay);
                Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get("report.gustavo", new
                {
                    watered = this.Gustavo.WateredToday,
                    harvested = this.Gustavo.HarvestedToday,
                    paid = gustavoPay
                })));
            }
            if (valentinaPay > 0)
            {
                Game1.player.Money = Math.Max(0, Game1.player.Money - valentinaPay);
                Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get("report.valentina", new
                {
                    count = this.Valentina.CollectedToday,
                    paid = valentinaPay
                })));
            }
            this.Gustavo.Despawn();
            this.Valentina.Despawn("day ended");
            this.RemoveWaitingNpc(ref this.gustavoWaiting);
            this.RemoveWaitingNpc(ref this.valentinaWaiting);
            this.SaveState();
        }


        // ---------- v0.5.0 hiring: letter, bus stop, talk ----------

        private bool MarkerExists(string itemId, bool givenFlag)
        {
            if (givenFlag)
                return true;
            foreach (Item held in Game1.player.Items)
            {
                if (held != null
                    && (held.ItemId == itemId
                        || held.QualifiedItemId == "(O)" + itemId
                        || held.Name == itemId))
                    return true;
            }
            return ChestFinder.FindAnywhere(itemId, Game1.getFarm()) != null;
        }

        /// <summary>
        /// One-time migration (v0.5.0): a save from before hiring
        /// existed already has the markers in chests/inventory and
        /// the helpers working. That counts as already hired +
        /// letter done, so nothing changes for that player. Runs
        /// on the 5s timer until both markers are found or 3 scans
        /// with the world loaded found nothing (same lesson as
        /// v0.3.3: early scans can miss chest contents). Never
        /// re-runs once done, so firing a helper later sticks
        /// even though their marker stays in its chest.
        /// </summary>
        private void RunMigrationScan()
        {
            if (this.State.MigrationDone || !Context.IsWorldReady || Game1.player == null)
                return;
            bool gustavoKnown = this.State.GustavoHired
                || this.MarkerExists(ChestFinder.MatecitoId, this.State.MatecitoGiven);
            bool valentinaKnown = this.State.ValentinaHired
                || this.MarkerExists(ChestFinder.TacoId, this.State.TacoGiven);
            if (gustavoKnown && !this.State.GustavoHired)
            {
                this.State.GustavoHired = true;
                this.State.GustavoPaused = false;
                this.State.MatecitoGiven = true;
                this.Monitor.Log("Migration: matecito found, Gustavo counts as already hired.", LogLevel.Info);
            }
            if (valentinaKnown && !this.State.ValentinaHired)
            {
                this.State.ValentinaHired = true;
                this.State.ValentinaPaused = false;
                this.State.TacoGiven = true;
                this.Monitor.Log("Migration: taco found, Valentina counts as already hired.", LogLevel.Info);
            }
            GameLocation farm = Game1.getFarm();
            bool worldLoaded = farm != null && farm.objects != null && farm.objects.Count() > 0
                && Game1.locations != null && Game1.locations.Count > 0;
            if ((gustavoKnown && valentinaKnown) || (worldLoaded && ++this.migrationScanMisses >= 3))
            {
                this.State.MigrationDone = true;
                if (this.State.GustavoHired && this.State.ValentinaHired)
                    this.State.LetterSent = true; // no letter for an existing save
                this.Monitor.Log($"Migration done: Gustavo hired={this.State.GustavoHired}, Valentina hired={this.State.ValentinaHired}.", LogLevel.Info);
            }
            this.SaveState();
        }

        private void MaybeSendLetter()
        {
            if (this.Config.PrototypeMode || !this.State.MigrationDone || this.State.LetterSent)
                return;
            if (this.State.GustavoHired && this.State.ValentinaHired)
                return;
            bool letterDue = Game1.year > 1
                || Game1.currentSeason != "spring"
                || Game1.dayOfMonth >= this.Config.LetterDay;
            if (!letterDue)
                return;
            const string letterId = "HectorMods.FarmHelpers.Letter";
            if (!Game1.player.mailbox.Contains(letterId)
                && !Game1.player.mailReceived.Contains(letterId))
                Game1.player.mailbox.Add(letterId);
            this.State.LetterSent = true;
            // Letter arrives this morning; they wait tomorrow 7:00.
            this.State.MeetingDay = (int)Game1.stats.DaysPlayed + 1;
            this.SaveState();
            this.Monitor.Log($"Hiring letter delivered; helpers wait at the bus stop from day {this.State.MeetingDay}.", LogLevel.Info);
        }

        private bool MeetingReached()
        {
            if (this.State.MeetingDay > 0)
                return (int)Game1.stats.DaysPlayed >= this.State.MeetingDay;
            return this.State.LetterSent; // legacy state without a meeting day
        }

        private NPC ManageWaitingNpc(string name, NPC waiting, bool hired, bool paused,
            int startTime, int endTime, Vector2 tile)
        {
            bool shouldWait = !this.Config.PrototypeMode
                && this.MeetingReached()
                && (!hired || paused)
                && this.IsWorkDay()
                && Game1.timeOfDay >= startTime
                && Game1.timeOfDay < endTime;
            if (!shouldWait)
            {
                if (waiting != null)
                {
                    waiting.currentLocation?.characters.Remove(waiting);
                    this.Monitor.Log($"{name} left the bus stop.", LogLevel.Info);
                }
                return null;
            }
            if (waiting == null)
            {
                GameLocation busStop = Game1.getLocationFromName("BusStop");
                if (busStop == null)
                    return null;
                waiting = this.CreateHelperNpc(name, busStop, tile);
                waiting.faceDirection(2);
                busStop.addCharacter(waiting);
                this.Monitor.Log($"{name} waiting at the bus stop ({(paused ? "paused" : "not hired yet")}).", LogLevel.Info);
            }
            // Face the player when they come close.
            if (Game1.player != null && Game1.player.currentLocation == waiting.currentLocation
                && Vector2.Distance(Game1.player.Tile, waiting.Tile) <= 3f)
                waiting.faceDirection(this.DirectionToward(waiting.Tile, Game1.player.Tile));
            return waiting;
        }

        private void RemoveWaitingNpc(ref NPC waiting)
        {
            waiting?.currentLocation?.characters.Remove(waiting);
            waiting = null;
        }

        private int DirectionToward(Vector2 from, Vector2 to)
        {
            Vector2 diff = to - from;
            if (Math.Abs(diff.X) > Math.Abs(diff.Y))
                return diff.X > 0 ? 1 : 3;
            return diff.Y > 0 ? 2 : 0;
        }

        private void OnButtonPressed(object sender, ButtonPressedEventArgs e)
        {
            if (!Context.IsWorldReady || !Context.IsPlayerFree || !e.Button.IsActionButton())
                return;
            if (Game1.player == null || this.pendingQuestionHelper != null)
                return;
            string name = null;
            NPC npc = null;
            foreach (var candidate in new[]
            {
                ("Gustavo", this.gustavoWaiting), ("Valentina", this.valentinaWaiting),
                ("Gustavo", this.Gustavo.Npc), ("Valentina", this.Valentina.Npc)
            })
            {
                NPC c = candidate.Item2;
                if (c != null && c.currentLocation == Game1.player.currentLocation
                    && Vector2.Distance(Game1.player.Tile, c.Tile) <= 1.6f)
                {
                    name = candidate.Item1;
                    npc = c;
                    break;
                }
            }
            if (npc == null)
                return;
            npc.faceDirection(this.DirectionToward(npc.Tile, Game1.player.Tile));
            string introKey = this.TalkIntroKey(name);
            string intro = name == "Gustavo"
                ? this.Helper.Translation.Get(introKey, new
                {
                    water = this.Config.GustavoWateringPrice,
                    harvest = this.Config.GustavoHarvestPrice
                })
                : this.Helper.Translation.Get(introKey, new { price = this.Config.ValentinaAnimalPrice });
            var dialogue = new Dialogue(npc, null, intro);
            npc.CurrentDialogue.Push(dialogue);
            Game1.drawDialogue(npc);
            this.pendingQuestionHelper = name;
            this.pendingQuestionMenuSeen = false;
            this.pendingQuestionTimer = 0;
        }

        private string TalkIntroKey(string name)
        {
            bool hired = name == "Gustavo" ? this.State.GustavoHired : this.State.ValentinaHired;
            bool paused = name == "Gustavo" ? this.State.GustavoPaused : this.State.ValentinaPaused;
            string prefix = name.ToLowerInvariant();
            if (!hired)
                return prefix + ".intro";
            return prefix + (paused ? ".paused-intro" : ".working-intro");
        }

        /// <summary>After the intro dialogue box closes, show the choice.</summary>
        private void UpdatePendingQuestion(GameTime time)
        {
            if (this.pendingQuestionHelper == null)
                return;
            this.pendingQuestionTimer += time.ElapsedGameTime.TotalSeconds;
            if (Game1.activeClickableMenu != null)
            {
                this.pendingQuestionMenuSeen = true;
                return;
            }
            if (!this.pendingQuestionMenuSeen && this.pendingQuestionTimer < 2.0)
                return; // dialogue may not have opened yet
            string name = this.pendingQuestionHelper;
            this.pendingQuestionHelper = null;
            if (this.pendingQuestionTimer > 60.0)
                return;
            bool hired = name == "Gustavo" ? this.State.GustavoHired : this.State.ValentinaHired;
            bool paused = name == "Gustavo" ? this.State.GustavoPaused : this.State.ValentinaPaused;
            var answers = new List<Response>();
            if (!hired)
            {
                answers.Add(new Response("hire", this.Helper.Translation.Get("hire.yes")));
                answers.Add(new Response("nothing", this.Helper.Translation.Get("hire.no")));
            }
            else if (paused)
            {
                answers.Add(new Response("resume", this.Helper.Translation.Get("talk.resume")));
                answers.Add(new Response("fire", this.Helper.Translation.Get("talk.fire")));
                answers.Add(new Response("nothing", this.Helper.Translation.Get("talk.nothing")));
            }
            else
            {
                answers.Add(new Response("pause", this.Helper.Translation.Get("talk.pause")));
                answers.Add(new Response("fire", this.Helper.Translation.Get("talk.fire")));
                answers.Add(new Response("nothing", this.Helper.Translation.Get("talk.nothing")));
            }
            string question = this.Helper.Translation.Get(name.ToLowerInvariant() + ".question");
            Game1.currentLocation.createQuestionDialogue(question, answers.ToArray(),
                (who, answer) => this.HandleTalkAnswer(name, answer));
        }

        private void HandleTalkAnswer(string name, string answer)
        {
            bool isGustavo = name == "Gustavo";
            string prefix = name.ToLowerInvariant();
            GameLocation farm = Game1.getFarm();
            switch (answer)
            {
                case "hire":
                    if (isGustavo) { this.State.GustavoHired = true; this.State.GustavoPaused = false; }
                    else { this.State.ValentinaHired = true; this.State.ValentinaPaused = false; }
                    this.SaveState();
                    this.TryGiveMarkers(); // marker on hire; retries if inventory full
                    this.ShowHelperDialogue(name, prefix + ".hired");
                    this.Monitor.Log($"{name} hired at the bus stop; walks to the farm for the current/next shift.", LogLevel.Info);
                    break;
                case "resume":
                    if (isGustavo) this.State.GustavoPaused = false;
                    else this.State.ValentinaPaused = false;
                    this.SaveState();
                    this.ShowHelperDialogue(name, prefix + ".resumed");
                    this.Monitor.Log($"{name} resumed work.", LogLevel.Info);
                    break;
                case "pause":
                    if (isGustavo)
                    {
                        this.State.GustavoPaused = true;
                        this.Gustavo.EndOfShift(farm);
                        this.Gustavo.Despawn();
                    }
                    else
                    {
                        this.State.ValentinaPaused = true;
                        this.Valentina.EndOfShift(farm);
                        this.Valentina.Despawn("paused by player");
                    }
                    this.SaveState();
                    Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get(prefix + ".paused")));
                    this.Monitor.Log($"{name} paused by player; waits at the bus stop.", LogLevel.Info);
                    break;
                case "fire":
                    if (isGustavo)
                    {
                        this.State.GustavoHired = false;
                        this.State.GustavoPaused = false;
                        this.Gustavo.EndOfShift(farm);
                        this.Gustavo.Despawn();
                    }
                    else
                    {
                        this.State.ValentinaHired = false;
                        this.State.ValentinaPaused = false;
                        this.Valentina.EndOfShift(farm);
                        this.Valentina.Despawn("fired by player");
                    }
                    this.SaveState();
                    Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get(prefix + ".fired")));
                    this.Monitor.Log($"{name} fired by player; marker stays with the player, waits at the bus stop.", LogLevel.Info);
                    break;
            }
        }

        private void ShowHelperDialogue(string name, string textKey)
        {
            NPC npc = name == "Gustavo"
                ? (this.gustavoWaiting ?? this.Gustavo.Npc)
                : (this.valentinaWaiting ?? this.Valentina.Npc);
            if (npc == null)
            {
                Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get(textKey)));
                return;
            }
            var dialogue = new Dialogue(npc, null, this.Helper.Translation.Get(textKey));
            npc.CurrentDialogue.Push(dialogue);
            Game1.drawDialogue(npc);
        }

        private void SaveState()
        {
            this.Helper.Data.WriteSaveData("hectormods-farmhelpers-state", this.State);
        }

        // TODO phase 2: rain behaviour (harvest only), GMCM config menu,
        // true walk-in from the bus-stop road (hire/resume currently
        // spawns at the farmhouse on the next tick).
    }
}
