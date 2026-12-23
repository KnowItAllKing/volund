namespace Volund.Control
{
    internal struct StoredMovement
    {
        private object _driven;

        internal void Mark(object character) => _driven = character;

        internal bool Take(object character)
        {
            if (!ReferenceEquals(character, _driven)) return false;
            _driven = null;
            return true;
        }
    }
}
