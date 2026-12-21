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
        /// <summary>v0.5.0: DaysPlayed value from which unhired/paused helpers wait at the bus stop (day after the letter arrives).</summary>
        public int MeetingDay { get; set; }
        /// <summary>v0.5.0: one-time migration scan done (existing saves with markers count as already hired). Never re-run, so firing later sticks.</summary>
        public bool MigrationDone { get; set; }
    }
}
