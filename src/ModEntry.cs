using System;
using System.Collections.Generic;
using System.Reflection;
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
        // v0.5.0 hiring: unhired/paused/not-yet-started helpers
        // waiting at the bus stop, pending talk question.
        private NPC gustavoWaiting;
        private NPC valentinaWaiting;
        private string pendingQuestionHelper;
        private bool pendingQuestionMenuSeen;
        private double pendingQuestionTimer;
        private double waitingEnsureTimer;
        private int waitingIndicatorCounter;
        // v0.6.0 daily dialogue flow: touches per helper per player
        // today (1st = presentation, 2nd = gendered extra line,
        // 3rd+ = pause/fire menu). Key: "<helper>|<player id>".
        private readonly Dictionary<string, int> talkCountToday = new Dictionary<string, int>();
        private int talkCountDay = -1;
        // v0.6.0 marker delivery presentation: item + message to
        // hold up over the player's head once no menu/dialogue is
        // open (the hire dialogue itself comes first).
        private readonly Queue<(Item Item, string Message)> pendingHoldUps =
            new Queue<(Item Item, string Message)>();

        // v0.6.2 multiplayer: only the main player (host in online
        // co-op, player 1 in split-screen, the player in single
        // player) simulates the helpers: spawning, tasks, waiting
        // NPCs, letter, markers, charging and save-data writes.
        // Farmhands previously ran all of that too, with an empty
        // (unhired) local state, which could spawn duplicates and
        // never let them talk (their local NPC references are
        // null; they only see the host's synced NPCs). Farmhands
        // now only converse (see OnButtonPressed).
        private bool IsMainPlayer => Context.IsMainPlayer;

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
                        // v0.6.0 (Héctor: "que no sean basura"):
                        // quest-type special item, not junk.
                        Type = "Quest",
                        Category = -20,
                        Price = 0, // unsellable
                        Texture = "Mods/HectorMods.FarmHelpers/Objects",
                        SpriteIndex = 0,
                        Edibility = -300, // inedible
                        CanBeGivenAsGift = false,
                        CanBeTrashed = false,
                        ExcludeFromRandomSale = true,
                        ExcludeFromShippingCollection = true,
                        ContextTags = new List<string> { "hectormods_marker" }
                    };
                    data[ChestFinder.TacoId] = new ObjectData
                    {
                        Name = ChestFinder.TacoId,
                        DisplayName = this.Helper.Translation.Get("item.taco.name"),
                        Description = this.Helper.Translation.Get("item.taco.description"),
                        Type = "Quest",
                        Category = -20,
                        Price = 0,
                        Texture = "Mods/HectorMods.FarmHelpers/Objects",
                        SpriteIndex = 1,
                        Edibility = -300,
                        CanBeGivenAsGift = false,
                        CanBeTrashed = false,
                        ExcludeFromRandomSale = true,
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
            // Save data belongs to the host's save; a farmhand
            // keeps an unused default state and never reads/writes it.
            this.State = this.IsMainPlayer
                ? this.Helper.Data.ReadSaveData<HelperState>("hectormods-farmhelpers-state")
                  ?? new HelperState()
                : new HelperState();
            this.gustavoWaiting = null;
            this.valentinaWaiting = null;
            this.pendingQuestionHelper = null;
            this.talkCountToday.Clear();
            this.talkCountDay = -1;
            this.pendingHoldUps.Clear();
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
            if (!this.IsMainPlayer || !Context.IsWorldReady || Game1.player == null)
                return;
            this.markerScanElapsed += 5.0; // called on the 5s retry timer
            bool changed = false;
            // v0.5.0 (Héctor's correction): markers are given ONLY
            // on hire (or in prototype mode). Before hiring nothing
            // is delivered or retried, so no mate/taco arrives
            // every 5 seconds. After hiring, delivery retries only
            // until the marker fits / is found already existing.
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
            // v0.6.0 (Héctor): the acquisition notice must SHOW the
            // item image. This HUDMessage form is the vanilla
            // item-pickup one: icon + "+1 <name>".
            Game1.addHUDMessage(new HUDMessage(marker.Name)
            {
                number = 1,
                messageSubject = marker,
                noIcon = false
            });
            // And the player holds it up with both hands like an
            // achievement, with the explanation as its message.
            // Queued: on hire the dialogue box is still open, so it
            // plays as soon as the player is free again. If the
            // inventory had been full we never reach here and the
            // retry delivers (and presents) it later instead.
            this.pendingHoldUps.Enqueue((marker, this.Helper.Translation.Get(messageKey)));
            this.Monitor.Log($"Gave marker item {itemId} to the player (icon notice + hold-up queued).", LogLevel.Info);
            return true;
        }

        /// <summary>
        /// v0.6.0: play queued marker hold-ups when the player is
        /// free (no dialogue/menu). Uses the game's own
        /// hold-up-then-message animation (both hands over the
        /// head, item shown, then the explanation message) via
        /// reflection so a signature difference can never break
        /// compilation; falls back to a plain HUD message.
        /// </summary>
        private void UpdatePendingHoldUps()
        {
            if (!this.IsMainPlayer || this.pendingHoldUps.Count == 0 || !Context.IsPlayerFree || Game1.player == null)
                return;
            var (item, message) = this.pendingHoldUps.Dequeue();
            try
            {
                MethodInfo method = typeof(Farmer).GetMethod("holdUpItemThenMessage",
                    BindingFlags.Public | BindingFlags.Instance);
                if (method != null)
                {
                    var parameters = method.GetParameters();
                    object[] args = parameters.Length >= 3
                        ? new object[] { item, message, true }
                        : new object[] { item, message };
                    method.Invoke(Game1.player, args);
                    this.Monitor.Log($"Player holds up {item.DisplayName} like an achievement.", LogLevel.Info);
                    return;
                }
                this.Monitor.Log("Farmer.holdUpItemThenMessage not found; showing marker message as HUD instead.", LogLevel.Warn);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Hold-up animation failed ({ex.GetType().Name}: {ex.Message}); showing marker message as HUD instead.", LogLevel.Warn);
            }
            Game1.addHUDMessage(new HUDMessage(message));
        }

        /// <summary>
        /// v0.6.0 (Héctor): helpers work EVERY day, Sundays and
        /// festival/special days included. Festival days simply pay
        /// FestivalPayBonusPercent more (see ChargeForToday in each
        /// task); Sundays are normal pay. The legacy
        /// WorkSunday/WorkFestivals config fields no longer gate
        /// anything, so an old config.json cannot undo this.
        /// </summary>
        private bool IsWorkDay() => true;

        private bool IsFestivalDay()
            => Utility.isFestivalDay(Game1.dayOfMonth, Game1.season);

        private void OnDayStarted(object sender, DayStartedEventArgs e)
        {
            // Daily talk counts reset for every player (farmhands
            // converse too); simulation reset/letter/markers are
            // host-only.
            this.talkCountToday.Clear();
            this.talkCountDay = (int)Game1.stats.DaysPlayed;
            if (!this.IsMainPlayer)
                return;
            this.Gustavo.ResetDay();
            this.Valentina.ResetDay();
            // v0.5.0 (Héctor's correction): the letter arrives the
            // first morning with the mod installed (6:00 mailbox),
            // and they already wait at the bus stop that same day.
            // No migration/auto-hire: markers left over from the
            // prototype do NOT count as hired.
            this.MaybeSendLetter();
            this.TryGiveMarkers(); // hired helpers only; no-op before hiring
        }

        /// <summary>
        /// A helper is present for their whole shift (7:00-19:00 by
        /// default) on work days, when hired (or always in prototype
        /// mode). The lunch break (12:00-14:00) no longer despawns them
        /// (v0.2.1): Gustavo stays drinking mate and Valentina stays
        /// talking on her phone, both strolling slowly around the farm,
        /// and at 14:00 they resume work from wherever they are.
        /// </summary>
        private bool ShouldBePresent(int startTime, int endTime, bool hired, bool paused, int startDay)
        {
            // Hired helpers start work the NEXT day (startDay =
            // DaysPlayed at hire + 1); they work every day since v0.6.0, so a
            // Sunday/festival start day is a normal work day.
            bool started = (int)Game1.stats.DaysPlayed >= startDay;
            return this.IsWorkDay()
                && Game1.timeOfDay >= startTime
                && Game1.timeOfDay < endTime
                && (hired && !paused && started || this.Config.PrototypeMode);
        }

        private bool IsOnBreak(int breakStart, int breakEnd)
        {
            return Game1.timeOfDay >= breakStart && Game1.timeOfDay < breakEnd;
        }

        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            // Host-only simulation (spawn/tasks/waiting/markers):
            // a farmhand running this spawned duplicate helpers
            // from her empty local state.
            if (!this.IsMainPlayer || !Context.IsWorldReady)
                return;

            this.markerRetryTimer -= Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
            if (this.markerRetryTimer <= 0)
            {
                this.markerRetryTimer = 5.0;
                this.MaybeSendLetter();
                this.TryGiveMarkers();
            }
            this.UpdatePendingQuestion(Game1.currentGameTime);
            this.UpdatePendingHoldUps();

            GameLocation farm = Game1.getFarm();

            bool gustavoPresent = this.ShouldBePresent(
                this.Config.GustavoStartTime, this.Config.GustavoEndTime,
                this.State.GustavoHired, this.State.GustavoPaused, this.State.GustavoStartDay);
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
                this.State.ValentinaHired, this.State.ValentinaPaused, this.State.ValentinaStartDay);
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

            // v0.5.2: waiting tiles in the MIDDLE of the path
            // south of the bus door. 1.6 widened BusStop, so the
            // v0.5.1 tiles (15,11)/(17,11) landed west behind the
            // bush/ticket machine -- Héctor's 2026-12-21 screenshot
            // shows only Gustavo's boina peeking over the bush and
            // he asked for them "más al medio". Path row is y=12;
            // bus door is around x=20, so they flank it.
            this.waitingEnsureTimer -= Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
            if (this.waitingEnsureTimer <= 0)
            {
                this.waitingEnsureTimer = 1.0;
                this.waitingIndicatorCounter++;
                this.gustavoWaiting = this.ManageWaitingNpc("Gustavo", this.gustavoWaiting,
                    this.State.GustavoHired, this.State.GustavoPaused, this.State.GustavoStartDay,
                    this.Config.GustavoStartTime, this.Config.GustavoEndTime, new Vector2(19, 12));
                this.valentinaWaiting = this.ManageWaitingNpc("Valentina", this.valentinaWaiting,
                    this.State.ValentinaHired, this.State.ValentinaPaused, this.State.ValentinaStartDay,
                    this.Config.ValentinaStartTime, this.Config.ValentinaEndTime, new Vector2(21, 12));
            }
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
            if (!this.IsMainPlayer)
                return; // charging/deposit/state are host-only
            // Safety net first: anything either helper still carries
            // gets deposited (marker chest / player / debris), never lost.
            this.Gustavo.EndOfShift(Game1.getFarm());
            this.Valentina.EndOfShift(Game1.getFarm());
            int gustavoPay = this.Gustavo.ChargeForToday();
            int valentinaPay = this.Valentina.ChargeForToday();
            // v0.6.0: festival/special-day bonus is already included
            // in ChargeForToday; say so in the report.
            string bonusNote = this.IsFestivalDay() && this.Config.FestivalPayBonusPercent != 0
                ? this.Helper.Translation.Get("report.festival-bonus",
                    new { percent = this.Config.FestivalPayBonusPercent })
                : "";
            if (gustavoPay > 0)
            {
                Game1.player.Money = Math.Max(0, Game1.player.Money - gustavoPay);
                Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get("report.gustavo", new
                {
                    watered = this.Gustavo.WateredToday,
                    harvested = this.Gustavo.HarvestedToday,
                    paid = gustavoPay
                }) + bonusNote));
            }
            if (valentinaPay > 0)
            {
                Game1.player.Money = Math.Max(0, Game1.player.Money - valentinaPay);
                Game1.addHUDMessage(new HUDMessage(this.Helper.Translation.Get("report.valentina", new
                {
                    count = this.Valentina.CollectedToday,
                    paid = valentinaPay
                }) + bonusNote));
            }
            this.Gustavo.Despawn();
            this.Valentina.Despawn("day ended");
            this.RemoveWaitingNpc(ref this.gustavoWaiting);
            this.RemoveWaitingNpc(ref this.valentinaWaiting);
            this.SaveState();
        }


        // ---------- v0.5.0 hiring: letter, bus stop, talk ----------

        /// <summary>
        /// v0.5.0 (Héctor's correction 2026-12-21): as soon as the
        /// mod is installed, the letter arrives at the house
        /// mailbox on the first morning (first DayStarted, any
        /// date, advanced saves included; if the mod is added
        /// mid-day it appears on load). They wait at the bus stop
        /// THAT SAME DAY. No migration/auto-hire: mate/taco markers
        /// left over from the prototype never count as hired and
        /// are never re-delivered before hiring.
        /// </summary>
        private void MaybeSendLetter()
        {
            if (!this.IsMainPlayer || this.Config.PrototypeMode)
                return;
            int today = (int)Game1.stats.DaysPlayed;
            if (this.State.LetterSent)
            {
                // Normalise state from the earlier v0.5.0 draft,
                // which scheduled the meeting for tomorrow.
                if (this.State.MeetingDay > today)
                {
                    this.State.MeetingDay = today;
                    this.SaveState();
                }
                return;
            }
            if (this.State.GustavoHired && this.State.ValentinaHired)
                return;
            const string letterId = "HectorMods.FarmHelpers.Letter";
            if (!Game1.player.mailbox.Contains(letterId)
                && !Game1.player.mailReceived.Contains(letterId))
                Game1.player.mailbox.Add(letterId);
            this.State.LetterSent = true;
            // Letter this morning; they wait at the bus stop today.
            this.State.MeetingDay = today;
            this.SaveState();
            this.Monitor.Log($"Hiring letter delivered; helpers wait at the bus stop from today (day {today}).", LogLevel.Info);
        }

        private bool MeetingReached()
        {
            if (!this.State.LetterSent)
                return false;
            return (int)Game1.stats.DaysPlayed >= this.State.MeetingDay;
        }

        private NPC ManageWaitingNpc(string name, NPC waiting, bool hired, bool paused, int startDay,
            int startTime, int endTime, Vector2 tile)
        {
            if (!this.IsMainPlayer)
                return waiting; // waiting NPCs are host-spawned/synced
            // Wait at the stop while unhired, paused, or hired but
            // not started yet (hire day: work begins tomorrow,
            // so they stay at the stop that day).
            bool notStarted = hired && (int)Game1.stats.DaysPlayed < startDay;
            bool shouldWait = !this.Config.PrototypeMode
                && this.MeetingReached()
                && (!hired || paused || notStarted)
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
            GameLocation busStop = Game1.getLocationFromName("BusStop");
            if (busStop == null)
                return waiting;
            // v0.5.1 robust ensure (runs ~1x/sec): if the NPC was
            // removed by a location update/warp, is in another
            // location, or drifted far from the waiting tile,
            // put them back. Never duplicate: drop any other
            // same-name character already at the stop.
            for (int i = busStop.characters.Count - 1; i >= 0; i--)
            {
                NPC other = busStop.characters[i];
                if (other != null && other != waiting && other.Name == name)
                {
                    busStop.characters.RemoveAt(i);
                    this.Monitor.Log($"{name}: removed duplicate waiting NPC at bus stop.", LogLevel.Info);
                }
            }
            bool present = waiting != null
                && waiting.currentLocation == busStop
                && busStop.characters.Contains(waiting);
            if (!present)
            {
                waiting?.currentLocation?.characters.Remove(waiting);
                waiting = this.CreateHelperNpc(name, busStop, tile);
                waiting.faceDirection(2);
                busStop.addCharacter(waiting);
                this.Monitor.Log($"{name} waiting at the bus stop tile {tile} ({(paused ? "paused" : hired ? "hired, starts tomorrow" : "not hired yet")}).", LogLevel.Info);
            }
            else if (Vector2.Distance(waiting.Tile, tile) > 2f)
            {
                waiting.Position = tile * Game1.tileSize;
                waiting.faceDirection(2);
                this.Monitor.Log($"{name} repositioned to bus stop waiting tile {tile}.", LogLevel.Info);
            }
            // v0.5.2: floating "!" over unhired helpers so the
            // player spots them (only while player is at the stop,
            // every ~4s, staggered per helper -- not spam).
            if (!hired && Game1.player != null
                && Game1.player.currentLocation == busStop
                && (this.waitingIndicatorCounter + (name == "Valentina" ? 2 : 0)) % 4 == 0)
                waiting.showTextAboveHead("!", duration: 2500);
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
            // v0.5.2: two ways to talk (Héctor asked "click/tap
            // directly on them?" on Android):
            //  1. Action button near a helper (within ~2.5 tiles).
            //  2. Tap/click DIRECTLY on the helper sprite
            //     (MouseLeft, cursor tile on/adjacent to the NPC,
            //     player within ~3.5 tiles).
            // IsPlayerFree is false with a menu/dialogue open, so
            // taps in menus never trigger this.
            bool isTap = e.Button == SButton.MouseLeft;
            if (!Context.IsWorldReady || !Context.IsPlayerFree
                || (!isTap && !e.Button.IsActionButton()))
                return;
            if (Game1.player == null || this.pendingQuestionHelper != null)
                return;
            string name = null;
            NPC npc = null;
            float bestDistance = isTap ? 1.6f : 2.6f;
            // v0.6.2: on the host the helpers are the local task/
            // waiting references; on a farmhand those are null and
            // the helpers exist only as the host's SYNCED NPCs in
            // her current location, so also scan the location's
            // characters by name (deduped by reference).
            var candidates = new List<(string Name, NPC Npc)>
            {
                ("Gustavo", this.gustavoWaiting), ("Valentina", this.valentinaWaiting),
                ("Gustavo", this.Gustavo.Npc), ("Valentina", this.Valentina.Npc)
            };
            if (Game1.player.currentLocation != null)
            {
                foreach (NPC synced in Game1.player.currentLocation.characters)
                {
                    if (synced != null && (synced.Name == "Gustavo" || synced.Name == "Valentina"))
                        candidates.Add((synced.Name, synced));
                }
            }
            var seen = new HashSet<NPC>();
            foreach (var candidate in candidates)
            {
                NPC c = candidate.Npc;
                if (c == null || !seen.Add(c)
                    || c.currentLocation != Game1.player.currentLocation)
                    continue;
                float playerDistance = Vector2.Distance(Game1.player.Tile, c.Tile);
                // Tap: measure cursor->NPC (sprite is 2 tiles tall,
                // Tile is the feet, so tapping the head is ~1 tile
                // away); action button: measure player->NPC.
                float distance = isTap
                    ? Vector2.Distance(e.Cursor.Tile, c.Tile)
                    : playerDistance;
                if (distance <= bestDistance && (!isTap || playerDistance <= 3.6f))
                {
                    bestDistance = distance;
                    name = candidate.Name;
                    npc = c;
                }
            }
            if (npc == null)
                return;
            // Consume the tap/action so vanilla doesn't also swing
            // a tool or open its own interaction on the same press.
            this.Helper.Input.Suppress(e.Button);
            if (this.IsMainPlayer)
                npc.faceDirection(this.DirectionToward(npc.Tile, Game1.player.Tile));

            // v0.6.2 (Héctor): a farmhand (or split-screen player
            // 2) can CONVERSE only -- presentation on the 1st touch
            // of the day, extra line on the 2nd, friendly working
            // line after that, greeted by HER character's gender.
            // No hire/pause/fire menu ever: management stays with
            // the host. Her local state is empty, so this branch
            // must not consult IsStartedHelper/State.
            if (!this.IsMainPlayer)
            {
                int farmhandTouch = this.RegisterTalkTouch(name);
                string farmhandText = farmhandTouch == 1
                    ? this.PresentationText(name)
                    : farmhandTouch == 2
                        ? this.ExtraLineText(name)
                        : this.Helper.Translation.Get(name.ToLowerInvariant() + ".working-intro");
                this.EnsureLocalPortrait(name, npc);
                var farmhandTalk = new Dialogue(npc, null, farmhandText);
                npc.CurrentDialogue.Push(farmhandTalk);
                Game1.drawDialogue(npc);
                this.Monitor.Log($"{name}: farmhand dialogue touch #{farmhandTouch} for player {Game1.player.Name} ({(Game1.player.IsMale ? "patrón" : "patrona")}).", LogLevel.Info);
                return;
            }

            // v0.6.0 daily dialogue flow for hired helpers who have
            // started work (working or paused; prototype counts as
            // working): 1st touch today = full presentation, 2nd
            // touch = gendered extra line only, later touches = the
            // existing pause/resume/fire/nothing menu. Counted per
            // helper AND per player, so in multiplayer each farmer
            // gets their own presentation, greeted as patrón or
            // patrona according to THAT farmer's gender. Unhired
            // and hired-but-not-started helpers keep the hiring /
            // pending dialogue + menu exactly as before.
            if (this.IsStartedHelper(name))
            {
                int touch = this.RegisterTalkTouch(name);
                if (touch == 1 || touch == 2)
                {
                    string text = touch == 1
                        ? this.PresentationText(name)
                        : this.ExtraLineText(name);
                    var talk = new Dialogue(npc, null, text);
                    npc.CurrentDialogue.Push(talk);
                    Game1.drawDialogue(npc);
                    this.Monitor.Log($"{name}: daily dialogue touch #{touch} for player {Game1.player.Name} ({(Game1.player.IsMale ? "patrón" : "patrona")}).", LogLevel.Info);
                    return; // no menu on the presentation / extra line
                }
            }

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

        /// <summary>
        /// v0.6.2: a synced NPC's portrait texture is not reliably
        /// synced to farmhands (it can be null/default there), so
        /// load this client's own Portraits/<name> asset -- already
        /// provided via OnAssetRequested on every client -- before
        /// showing dialogue.
        /// </summary>
        private void EnsureLocalPortrait(string name, NPC npc)
        {
            try
            {
                npc.Portrait = this.Helper.GameContent.Load<Texture2D>($"Portraits/{name}");
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"Could not load local portrait for {name} ({ex.GetType().Name}: {ex.Message}); dialogue will use whatever portrait the synced NPC has.", LogLevel.Warn);
            }
        }

        /// <summary>Hired and already started (working or paused), or prototype mode.</summary>
        private bool IsStartedHelper(string name)
        {
            if (this.Config.PrototypeMode)
                return true;
            bool hired = name == "Gustavo" ? this.State.GustavoHired : this.State.ValentinaHired;
            int startDay = name == "Gustavo" ? this.State.GustavoStartDay : this.State.ValentinaStartDay;
            return hired && (int)Game1.stats.DaysPlayed >= startDay;
        }

        private int RegisterTalkTouch(string name)
        {
            int today = (int)Game1.stats.DaysPlayed;
            if (this.talkCountDay != today)
            {
                this.talkCountToday.Clear();
                this.talkCountDay = today;
            }
            string key = name + "|" + Game1.player.UniqueMultiplayerID;
            this.talkCountToday.TryGetValue(key, out int count);
            count++;
            this.talkCountToday[key] = count;
            return count;
        }

        private string PatronTitle()
            => this.Helper.Translation.Get(Game1.player.IsMale ? "talk.title.male" : "talk.title.female");

        private string PresentationText(string name)
        {
            string title = this.PatronTitle();
            return name == "Gustavo"
                ? this.Helper.Translation.Get("gustavo.presentation", new
                {
                    title,
                    water = this.Config.GustavoWateringPrice,
                    harvest = this.Config.GustavoHarvestPrice
                })
                : this.Helper.Translation.Get("valentina.presentation", new
                {
                    title,
                    price = this.Config.ValentinaAnimalPrice
                });
        }

        private string ExtraLineText(string name)
        {
            string suffix = Game1.player.IsMale ? "extra-patron" : "extra-patrona";
            return this.Helper.Translation.Get(name.ToLowerInvariant() + "." + suffix);
        }

        private string TalkIntroKey(string name)
        {
            bool hired = name == "Gustavo" ? this.State.GustavoHired : this.State.ValentinaHired;
            bool paused = name == "Gustavo" ? this.State.GustavoPaused : this.State.ValentinaPaused;
            int startDay = name == "Gustavo" ? this.State.GustavoStartDay : this.State.ValentinaStartDay;
            string prefix = name.ToLowerInvariant();
            if (!hired)
                return prefix + ".intro";
            if (paused)
                return prefix + ".paused-intro";
            if ((int)Game1.stats.DaysPlayed < startDay)
                return prefix + ".pending-intro";
            return prefix + ".working-intro";
        }

        /// <summary>After the intro dialogue box closes, show the choice.</summary>
        private void UpdatePendingQuestion(GameTime time)
        {
            if (!this.IsMainPlayer || this.pendingQuestionHelper == null)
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
            int startDay = name == "Gustavo" ? this.State.GustavoStartDay : this.State.ValentinaStartDay;
            bool notStarted = hired && !paused && (int)Game1.stats.DaysPlayed < startDay;
            var answers = new List<Response>();
            if (!hired)
            {
                answers.Add(new Response("hire", this.Helper.Translation.Get("hire.yes")));
                answers.Add(new Response("nothing", this.Helper.Translation.Get("hire.no")));
            }
            else if (notStarted)
            {
                answers.Add(new Response("fire", this.Helper.Translation.Get("talk.fire")));
                answers.Add(new Response("nothing", this.Helper.Translation.Get("talk.nothing")));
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
            if (!this.IsMainPlayer)
                return; // hire/pause/fire is host-only, always
            bool isGustavo = name == "Gustavo";
            string prefix = name.ToLowerInvariant();
            GameLocation farm = Game1.getFarm();
            switch (answer)
            {
                case "hire":
                {
                    // Work begins tomorrow, even if tomorrow is a
                    // Sunday or a festival (v0.6.0: every day).
                    // Marker is given now so the player can set up
                    // the chest today; if a prototype marker already
                    // exists anywhere, no second one is delivered.
                    int startDay = (int)Game1.stats.DaysPlayed + 1;
                    if (isGustavo) { this.State.GustavoHired = true; this.State.GustavoPaused = false; this.State.GustavoStartDay = startDay; }
                    else { this.State.ValentinaHired = true; this.State.ValentinaPaused = false; this.State.ValentinaStartDay = startDay; }
                    this.SaveState();
                    this.TryGiveMarkers(); // marker on hire only; retries if inventory full
                    this.ShowHelperDialogue(name, prefix + ".hired");
                    this.Monitor.Log($"{name} hired at the bus stop; starts work tomorrow (startDay={startDay}), not today.", LogLevel.Info);
                    break;
                }
                case "resume":
                {
                    // Resume is immediate (next work period today),
                    // unlike first hire which starts tomorrow.
                    int today = (int)Game1.stats.DaysPlayed;
                    if (isGustavo)
                    {
                        this.State.GustavoPaused = false;
                        if (this.State.GustavoStartDay > today)
                            this.State.GustavoStartDay = today;
                    }
                    else
                    {
                        this.State.ValentinaPaused = false;
                        if (this.State.ValentinaStartDay > today)
                            this.State.ValentinaStartDay = today;
                    }
                    this.SaveState();
                    this.ShowHelperDialogue(name, prefix + ".resumed");
                    this.Monitor.Log($"{name} resumed work.", LogLevel.Info);
                    break;
                }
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
                        this.State.GustavoStartDay = 0;
                        this.Gustavo.EndOfShift(farm);
                        this.Gustavo.Despawn();
                    }
                    else
                    {
                        this.State.ValentinaHired = false;
                        this.State.ValentinaPaused = false;
                        this.State.ValentinaStartDay = 0;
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
            if (!this.IsMainPlayer)
                return; // never let a farmhand write host save data
            this.Helper.Data.WriteSaveData("hectormods-farmhelpers-state", this.State);
        }

        // TODO phase 2: rain behaviour (harvest only), GMCM config menu,
        // true walk-in from the bus-stop road (start/resume currently
        // spawns at the farmhouse on the next tick).
    }
}
