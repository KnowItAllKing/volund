namespace Volund
{
    internal sealed class QueuedEquip
    {
        private object owner, item, action;

        private static bool Usable => Api.IsUsable(ServiceNames.EquipCompletion);

        internal void Begin(object owner, object item, object action)
        {
            if (!Usable) return;
            this.owner = owner;
            this.item = item;
            this.action = action;
        }

        internal void End()
        {
            owner = null;
            item = null;
            action = null;
        }

        internal bool Take(object owner, object item, object action)
        {
            if (!Usable || action == null || item == null || !ReferenceEquals(this.owner, owner) ||
                !ReferenceEquals(this.item, item) || !ReferenceEquals(this.action, action)) return false;
            this.item = null;
            return true;
        }
    }
}
