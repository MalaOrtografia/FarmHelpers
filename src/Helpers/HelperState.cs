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
    }
}
