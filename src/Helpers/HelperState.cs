namespace HectorMods.FarmHelpers.Helpers
{
    /// <summary>Persisted per-save state (SMAPI save data).</summary>
    public class HelperState
    {
        public bool LetterSent { get; set; }
        public bool GustavoHired { get; set; }
        public bool ValentinaHired { get; set; }
        public bool GustavoPaused { get; set; }
        public bool MatecitoGiven { get; set; }
        public bool TacoGiven { get; set; }
        public bool ValentinaPaused { get; set; }
        /// <summary>v0.5.0: DaysPlayed value of the day the letter arrived; unhired/paused/not-yet-started helpers wait at the bus stop from that same day.</summary>
        public int MeetingDay { get; set; }
        /// <summary>v0.5.0: first DaysPlayed value on which Gustavo works (hire day + 1; v0.6.0 they work every day, Sundays/festivals included). 0 = not hired / legacy.</summary>
        public int GustavoStartDay { get; set; }
        /// <summary>v0.5.0: first DaysPlayed value on which Valentina works (hire day + 1; v0.6.0 they work every day, Sundays/festivals included). 0 = not hired / legacy.</summary>
        public int ValentinaStartDay { get; set; }
        /// <summary>Legacy field from an earlier v0.5.0 draft (migration auto-hire). Kept only so old save data still loads; never read. Markers never count as hired.</summary>
        public bool MigrationDone { get; set; }
    }
}
