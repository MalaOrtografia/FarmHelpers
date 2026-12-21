namespace HectorMods.FarmHelpers
{
    public class ModConfig
    {
        /// <summary>Prototype: spawn both helpers on the farm even before hiring, to test them working.</summary>
        public bool PrototypeMode { get; set; } = false;

        // Both helpers work 7:00-19:00 with a lunch break 12:00-14:00
        // (v0.2.0, replacing Gustavo's old 10:00-10:20 mate break and the
        // old 13:00 / 11:00 end times). During the break they stay on
        // the farm (Gustavo drinking mate, Valentina on her phone, both
        // strolling slowly) and resume work at 14:00.
        public int GustavoStartTime { get; set; } = 700;
        public int GustavoEndTime { get; set; } = 1900;
        public int GustavoBreakStart { get; set; } = 1200;
        public int GustavoBreakEnd { get; set; } = 1400;
        public int ValentinaStartTime { get; set; } = 700;
        public int ValentinaEndTime { get; set; } = 1900;
        public int ValentinaBreakStart { get; set; } = 1200;
        public int ValentinaBreakEnd { get; set; } = 1400;

        // v0.6.0 (Héctor): helpers work EVERY day, Sundays and
        // festival/special days included. These two legacy fields are
        // kept only so old config.json files still load; they no
        // longer gate anything (an old config with false must not
        // silently give them Sundays/festivals off again).
        public bool WorkSunday { get; set; } = true;
        public bool WorkFestivals { get; set; } = true;
        /// <summary>v0.6.0: extra pay on festival/special days, as a percentage of the normal per-task total (50 = +50%). Sundays are normal pay unless they are also a festival.</summary>
        public int FestivalPayBonusPercent { get; set; } = 50;
        public int GustavoWateringPrice { get; set; } = 2;
        public int GustavoHarvestPrice { get; set; } = 5;
        public int ValentinaAnimalPrice { get; set; } = 10;
        /// <summary>Real seconds a helper spends on each task (wait next to crop/product before doing it). Slow on purpose.</summary>
        public double SecondsPerTile { get; set; } = 1.2;
        /// <summary>How fast helpers physically walk, in tiles per real second. Character-like, never instant.</summary>
        public double WalkTilesPerSecond { get; set; } = 2.0;
        // LetterDay removed in v0.5.0: the hiring letter arrives the first morning with the mod installed.
    }
}
