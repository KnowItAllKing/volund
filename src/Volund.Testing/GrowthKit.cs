namespace Volund.Testing
{
    /// <summary>A single target's saved credit and the two native age observations.</summary>
    public sealed class GrowthKit
    {
        /// <summary>Whether the simulated peer can change growth credit.</summary>
        public bool Owner { get; set; } = true;
        /// <summary>Saved growth credit in seconds.</summary>
        public float Credit { get; private set; }
        /// <summary>Raise the stored credit to a finite total if the peer owns the target.</summary>
        public bool TrySetCredit(float total)
        {
            if (!Owner || !(total > Credit) || float.IsInfinity(total)) return false;
            Credit = total;
            return true;
        }
        /// <summary>Plant age in seconds after applying the stored credit.</summary>
        public double PlantAge(double elapsed) => elapsed + Credit;
        /// <summary>Whether elapsed time plus growth credit exceeds the maturation duration.</summary>
        public bool AnimalMature(double elapsed, float duration) => elapsed > duration - Credit;
    }
}
