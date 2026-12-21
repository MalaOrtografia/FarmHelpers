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

        public override void Entry(IModHelper helper)
        {
            this.Config = helper.ReadConfig<ModConfig>();
            this.Gustavo = new GustavoTask(this.Monitor, this.Config);
            this.Valentina = new ValentinaTask(this.Monitor, this.Config);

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
        /// A helper works inside their shift, outside their lunch break
        /// (12:00-14:00 by default), on work days, when hired (or always in
        /// prototype mode). During the break they leave and come back at
        /// 14:00: despawn/respawn is simpler and more robust than parking
        /// them somewhere, and their daily counters/carried products live in
        /// the task objects, so nothing is lost across the break.
        /// </summary>
        private bool ShouldWork(int startTime, int endTime, int breakStart, int breakEnd, bool hired, bool paused)
        {
            return this.IsWorkDay()
                && Game1.timeOfDay >= startTime
                && Game1.timeOfDay < endTime
                && !(Game1.timeOfDay >= breakStart && Game1.timeOfDay < breakEnd)
                && (hired && !paused || this.Config.PrototypeMode);
        }

        private void OnUpdateTicked(object sender, UpdateTickedEventArgs e)
        {
            if (!Context.IsWorldReady)
                return;

            GameLocation farm = Game1.getFarm();

            bool gustavoShouldWork = this.ShouldWork(
                this.Config.GustavoStartTime, this.Config.GustavoEndTime,
                this.Config.GustavoBreakStart, this.Config.GustavoBreakEnd,
                this.State.GustavoHired, this.State.GustavoPaused);
            if (gustavoShouldWork && this.Gustavo.Npc == null)
            {
                this.Gustavo.Spawn(farm, this.CreateHelperNpc("Gustavo", farm, new Vector2(64, 15)));
            }
            else if (!gustavoShouldWork && this.Gustavo.Npc != null)
            {
                bool onBreak = Game1.timeOfDay >= this.Config.GustavoBreakStart
                    && Game1.timeOfDay < this.Config.GustavoBreakEnd;
                this.Monitor.Log(onBreak
                    ? "Gustavo on lunch break until 14:00."
                    : "Gustavo finished for today.", LogLevel.Info);
                this.Gustavo.Despawn();
            }

            bool valentinaShouldWork = this.ShouldWork(
                this.Config.ValentinaStartTime, this.Config.ValentinaEndTime,
                this.Config.ValentinaBreakStart, this.Config.ValentinaBreakEnd,
                this.State.ValentinaHired, this.State.ValentinaPaused);
            if (valentinaShouldWork && this.Valentina.Npc == null)
            {
                this.Valentina.Spawn(farm, this.CreateHelperNpc("Valentina", farm, new Vector2(66, 15)));
            }
            else if (!valentinaShouldWork && this.Valentina.Npc != null)
            {
                bool onBreak = Game1.timeOfDay >= this.Config.ValentinaBreakStart
                    && Game1.timeOfDay < this.Config.ValentinaBreakEnd;
                this.Valentina.Despawn(onBreak ? "lunch break until 14:00" : "finished for today");
            }

            if (this.Gustavo.Npc != null)
                this.Gustavo.Update(Game1.currentGameTime);
            if (this.Valentina.Npc != null)
                this.Valentina.Update(Game1.currentGameTime);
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
            // Safety net first: anything Valentina still carries gets
            // deposited (taco chest / player / debris), never lost.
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

        // TODO phase 2: bus-stop hiring dialogue (hire each separately, receive marker item),
        // pause/fire by talking, Gustavo harvesting into the matecito chest,
        // rain behaviour (harvest only), GMCM config menu.
    }
}
