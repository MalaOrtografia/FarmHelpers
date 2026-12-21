using System.Collections.Generic;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Buildings;
using HectorMods.FarmHelpers.Helpers;

namespace HectorMods.FarmHelpers.Tasks
{
    /// <summary>
    /// Valentina: collects animal products slowly, animal by animal.
    /// Phase 1: structure + scanning only. Walking into coops/barns and collecting
    /// ground eggs / milking / shearing is phase 2 (needs cross-location pathfinding).
    /// </summary>
    public class ValentinaTask
    {
        private readonly IMonitor Monitor;
        private readonly ModConfig Config;

        public NPC Npc { get; private set; }
        public int CollectedToday { get; private set; }

        public ValentinaTask(IMonitor monitor, ModConfig config)
        {
            this.Monitor = monitor;
            this.Config = config;
        }

        /// <summary>Counts animals with produce ready, per building interior. Used to plan her route.</summary>
        public Dictionary<string, int> ScanReadyProduce(GameLocation farm)
        {
            var result = new Dictionary<string, int>();
            foreach (Building building in farm.buildings)
            {
                GameLocation indoors = building.indoors.Value;
                if (indoors == null)
                    continue;
                int ready = 0;
                foreach (FarmAnimal animal in indoors.Animals.Values)
                {
                    if (!string.IsNullOrEmpty(animal.currentProduce.Value))
                        ready++;
                }
                // ground produce (eggs, duck feathers, rabbit's feet...)
                foreach (var obj in indoors.objects.Values)
                {
                    if (obj.Category == StardewValley.Object.EggCategory)
                        ready++;
                }
                if (ready > 0)
                    result[building.buildingType.Value] = ready;
            }
            return result;
        }

        public int ChargeForToday() => this.CollectedToday * this.Config.ValentinaAnimalPrice;
        public void ResetDay() => this.CollectedToday = 0;
    }
}
