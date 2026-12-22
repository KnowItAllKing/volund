using System;
using System.Collections.Generic;
using Volund.Registry.Dependencies;
using Shared = ItemDrop.ItemData.SharedData;
using D = ItemDrop.ItemData;
using Map = System.Collections.Generic.Dictionary<string,string>;
using I = Volund.Registry.Dependencies.ItemDependencies;

namespace Volund.Game
{
    internal static class ItemBindings
    {
        internal static readonly GameMethod<Func<D,D,bool>> SameType = Bind.Method<Func<D,D,bool>>(I.SameType);
        internal static readonly GameMethod<Func<Inventory,string,int,float,D>> Find = Bind.Method<Func<Inventory,string,int,float,D>>(I.FreeStack);
        internal static readonly GameMethod<Func<Inventory,D,bool>> Remove = Bind.Method<Func<Inventory,D,bool>>(I.Remove);
        internal static readonly GameMethod<Func<Inventory,string,int,int,int,long,string,Vector2i,bool,bool,bool,D>> Factory =
            Bind.Method<Func<Inventory,string,int,int,int,long,string,Vector2i,bool,bool,bool,D>>(I.Factory);
        internal static readonly GameField<Shared, int> Max = Bind.Field<Shared, int>(I.Max);
        internal static readonly GameMethod<Func<Inventory, int>> Width = Bind.Method<Func<Inventory, int>>(I.Width);
        internal static readonly GameMethod<Func<Inventory, int>> Height = Bind.Method<Func<Inventory, int>>(I.Height);
        internal static readonly GameMethod<Func<Inventory, D, int, bool>> CanAdd = Bind.Method<Func<Inventory, D, int, bool>>(I.CanAdd);
        internal static readonly GameMethod<Func<Inventory, D, bool>> TopFirst = Bind.Method<Func<Inventory, D, bool>>(I.TopFirst);
        internal static readonly GameMethod<Func<Humanoid, Inventory, D, int, bool>> GroundSplit = Bind.Method<Func<Humanoid, Inventory, D, int, bool>>(I.GroundSplit);
        internal static readonly GameField<InventoryGui, D> Upgrade = Bind.Field<InventoryGui, D>(I.Upgrade);
        internal static readonly GameField<D, Shared> Shared = Bind.Field<D, Shared>(I.Shared);
        internal static readonly GameField<Shared, string> Name = Bind.Field<Shared, string>(I.Name);
        internal static readonly GameField<D, int> Quality = Bind.Field<D, int>(I.Quality);
        internal static readonly GameField<D, int> World = Bind.Field<D, int>(I.World);
        internal static readonly GameField<D, UnityEngine.GameObject> Prefab = Bind.Field<D, UnityEngine.GameObject>(I.Prefab);
        internal static readonly GameField<ItemStand, ZNetView> StandView = Bind.Field<ItemStand, ZNetView>(I.StandView);
        internal static readonly GameField<ArmorStand, ZNetView> ArmorView = Bind.Field<ArmorStand, ZNetView>(I.ArmorView);
        internal static readonly GameMethod<Func<ItemStand, bool>> StandOccupied = Bind.Method<Func<ItemStand, bool>>(I.StandOccupied);
        internal static readonly GameMethod<Func<ArmorStand, int, bool>> ArmorOccupied = Bind.Method<Func<ArmorStand, int, bool>>(I.ArmorOccupied);
        internal static readonly GameField<ItemStand, D> StandQueue = Bind.Field<ItemStand, D>(I.StandQueue);
        internal static readonly GameField<ArmorStand, D> ArmorQueue = Bind.Field<ArmorStand, D>(I.ArmorQueue);
        internal static readonly GameMethod<Func<ZNetView, ZDO>> Zdo = Bind.Method<Func<ZNetView, ZDO>>(I.Zdo);
        internal static readonly GameStaticField<int[]> ArmorKeys = Bind.StaticField<int[]>(I.ArmorKeys);
        internal static readonly GameField<D, Map> Custom = Bind.Field<D, Map>(I.Custom);
        internal static readonly GameField<D, int> Stack = Bind.Field<D, int>(I.Stack);
        internal static readonly GameField<D, bool> Equipped = Bind.Field<D, bool>(I.Equipped);
        internal static readonly GameField<D, Vector2i> Position = Bind.Field<D, Vector2i>(I.Position);
        internal static readonly GameMethod<Func<D, D>> Clone = Bind.Method<Func<D, D>>(I.Clone);
        internal static readonly GameMethod<Func<Inventory, List<D>>> List = Bind.Method<Func<Inventory, List<D>>>(I.List);
        internal static readonly GameMethod<Func<Inventory, int>> Empty = Bind.Method<Func<Inventory, int>>(I.Empty);
        internal static readonly GameMethod<Func<Inventory, bool, Vector2i>> Slot = Bind.Method<Func<Inventory, bool, Vector2i>>(I.Slot);
        internal static readonly GameMethod<Func<Inventory, int, int, D>> At = Bind.Method<Func<Inventory, int, int, D>>(I.At);
        internal static readonly GameMethod<Action<Inventory, bool, bool>> Changed = Bind.Method<Action<Inventory, bool, bool>>(I.Changed);
        internal static readonly GameField<Inventory, Action> OnChanged = Bind.Field<Inventory, Action>(I.OnChanged);
        internal static readonly GameMethod<Func<Container, Inventory>> ContainerBag = Bind.Method<Func<Container, Inventory>>(I.ContainerBag);
        internal static readonly GameMethod<Func<Container, bool>> ContainerOwner = Bind.Method<Func<Container, bool>>(I.ContainerOwner);
        internal static readonly GameField<Container, ZNetView> ContainerView = Bind.Field<Container, ZNetView>(I.ContainerView);
        internal static readonly GameStaticField<int> StoredItems = Bind.StaticField<int>(I.StoredItems);
        internal static readonly GameMethod<Func<ZDO, int, byte[], byte[]>> StoredBytes = Bind.Method<Func<ZDO, int, byte[], byte[]>>(HoldDependencies.Read);
        internal static readonly GameMethod<Func<Humanoid, Inventory>> PlayerBag = Bind.Method<Func<Humanoid, Inventory>>(I.PlayerBag);
        internal static readonly GameMethod<Func<Character, bool>> PlayerOwner = Bind.Method<Func<Character, bool>>(I.PlayerOwner);
        internal static readonly GameField<Humanoid, D> Right = Bind.Field<Humanoid, D>(I.Right);
        internal static readonly GameField<Humanoid, D> Left = Bind.Field<Humanoid, D>(I.Left);
        internal static readonly GameField<Humanoid, D> Chest = Bind.Field<Humanoid, D>(I.Chest);
        internal static readonly GameField<Humanoid, D> Leg = Bind.Field<Humanoid, D>(I.Leg);
        internal static readonly GameField<Humanoid, D> Ammo = Bind.Field<Humanoid, D>(I.Ammo);
        internal static readonly GameField<Humanoid, D> Helmet = Bind.Field<Humanoid, D>(I.Helmet);
        internal static readonly GameField<Humanoid, D> Shoulder = Bind.Field<Humanoid, D>(I.Shoulder);
        internal static readonly GameField<Humanoid, D> Trinket = Bind.Field<Humanoid, D>(I.Trinket);
        internal static readonly GameField<Humanoid, D> Utility = Bind.Field<Humanoid, D>(I.Utility);
        internal static readonly GameField<Humanoid, D> HiddenRight = Bind.Field<Humanoid, D>(I.HiddenRight);
        internal static readonly GameField<Humanoid, D> HiddenLeft = Bind.Field<Humanoid, D>(I.HiddenLeft);
        internal static readonly GameField<ItemDrop, D> Drop = Bind.Field<ItemDrop, D>(I.Drop);
        internal static readonly GameMethod<Action<D, ZDO, int>> Load = Bind.Method<Action<D, ZDO, int>>(I.Load);
    }
}
