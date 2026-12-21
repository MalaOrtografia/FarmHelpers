namespace HectorMods.FarmHelpers
{
    public class ModConfig
    {
        /// <summary>Prototype: spawn Gustavo on the farm even before hiring, to test walking/watering.</summary>
        public bool PrototypeMode { get; set; } = true;
        public int GustavoStartTime { get; set; } = 700;
        public int GustavoEndTime { get; set; } = 1300;
        public int GustavoMateBreakStart { get; set; } = 1000;
        public int GustavoMateBreakEnd { get; set; } = 1020;
        public int ValentinaStartTime { get; set; } = 700;
        public int ValentinaEndTime { get; set; } = 1100;
        public bool WorkSunday { get; set; } = false;
        public bool WorkFestivals { get; set; } = false;
        public int GustavoWateringPrice { get; set; } = 2;
        public int GustavoHarvestPrice { get; set; } = 5;
        public int ValentinaAnimalPrice { get; set; } = 10;
        /// <summary>Real seconds Gustavo spends on each tile (walk pause + animation). Slow on purpose.</summary>
        public double SecondsPerTile { get; set; } = 1.2;
        /// <summary>How fast Gustavo physically walks, in tiles per real second. Character-like, never instant.</summary>
        public double WalkTilesPerSecond { get; set; } = 2.0;
        public int LetterDay { get; set; } = 3;
    }
}
