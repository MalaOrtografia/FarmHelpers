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
            changed |= this.TryGiveMarker(
                ChestFinder.MatecitoId, this.State.MatecitoGiven,
                () => this.State.MatecitoGiven = true, "marker.matecito.received");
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
            this.TryGiveMarkers();

            // hiring letter: day 3 of spring year 1, or next day on an existing save
            bool letterDue = !this.State.LetterSent
                && (Game1.year > 1
                    || Game1.currentSeason != "spring"
                    || Game1.dayOfMonth >= this.Config.LetterDay);
            if (letterDue && !this.Config.PrototypeMode)
            {
                Game1.player.mailForTomorrow.Add("HectorMods.FarmHelpers.Letter");
                this.State.LetterSent = true;
                this.SaveState();
            }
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

            if (!this.State.MatecitoGiven || !this.State.TacoGiven)
            {
                this.markerRetryTimer -= Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
                if (this.markerRetryTimer <= 0)
                {
                    this.markerRetryTimer = 5.0;
                    this.TryGiveMarkers();
                }
            }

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
            this.SaveState();
        }

        private void SaveState()
        {
            this.Helper.Data.WriteSaveData("hectormods-farmhelpers-state", this.State);
        }

        // TODO phase 2: bus-stop hiring dialogue (hire each separately; markers already given),
        // pause/fire by talking, rain behaviour (harvest only), GMCM config menu.
    }
}
