using System;
using Volund.Control;

namespace Volund
{
    internal sealed class ItemBoundary : ItemSession.IHealth
    {
        public bool Usable => Api.IsUsable(ServiceNames.Items);
        public void Fault(Exception error) => Fault("inventory operation", error);
        public void Forgive(string place, Exception error)
        {
            try { GameCalls.Forgive(ServiceNames.Items, place, error); }
            catch (DependencyUnavailableException missing) { Fault(missing); }
        }

        internal static ItemResult Fault(string operation, Exception error)
        {
            ServiceStates.Fault(ServiceNames.Items, operation, error);
            return ItemResult.Unusable;
        }

        internal static void SwitchOff(string part, string what, Exception error) =>
            ServiceStates.Degrade(ServiceNames.Items, part, what, error);

        internal static ItemResult Load(Action load) =>
            GameCalls.Try(ServiceNames.Items, "ItemDrop.LoadFromZDO", load) ? ItemResult.Ok : ItemResult.Invalid;
    }
}
