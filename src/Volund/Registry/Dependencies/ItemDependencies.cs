namespace Volund.Registry.Dependencies
{
    internal static class ItemDependencies
    {
        private const string Game = Assemblies.Valheim;
        private static readonly Need[] Needs = { Need.Required(ServiceCatalog.Items) };

        private static readonly Need[] Optional = { Need.Optional(ServiceCatalog.Items) };

        internal static readonly MethodDependency Armour = Declare.Method("items.armour",
            "Supply fixed armour even at a nonzero world level.", Game, "ItemDrop+ItemData", "GetArmor", Scope.Instance, "float", new[] { "int", "float" }, Optional);
        internal static readonly MethodDependency Weight = Declare.Method("items.weight",
            "Apply fixed unit weight to the requested stack.", Game, "ItemDrop+ItemData", "GetWeight", Scope.Instance, "float", new[] { "int" }, Optional);
        internal static readonly MethodDependency UnitWeight = Declare.Method("items.unit-weight",
            "Report the same fixed unit weight in item details.", Game, "ItemDrop+ItemData", "GetNonStackedWeight", Scope.Instance, "float", new string[0], Optional);

        internal static readonly MethodDependency SameType = Declare.Method("items.same-type",
            "Respect the targeted inventory merge test, including other mods' vetoes.", Game, "ItemDrop+ItemData", "IsSameType", Scope.Instance, "bool", new[] { "ItemDrop+ItemData" }, Needs);

        internal static readonly MethodDependency Remove = Declare.Method("items.remove",
            "Reserve the old upgrade until its replacement is ready.", Game, "Inventory", "RemoveItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData" }, Needs);

        internal static readonly MethodDependency Factory = Declare.Method("items.factory",
            "Create the vanilla upgrade output with the original cell reserved.", Game, "Inventory", "AddItem", Scope.Instance, "ItemDrop+ItemData",
            new[] { "string","int","int","int","long","string","Vector2i","bool","bool","bool" }, Needs);

        internal static readonly FieldDependency BreakRefund = Declare.Field("items.break-refund",
            "Recognize the deliberate destruction branch of a risky upgrade.", Game, "ItemDrop+ItemData+SharedData", "m_breakReturnIngreientsAmount", Scope.Instance, "float", Needs);

        internal static readonly FieldDependency Max = Declare.Field("items.max",
            "Capacity for record-compatible merges.", Game, "ItemDrop+ItemData+SharedData", "m_maxStackSize", Scope.Instance, "int", Needs);

        internal static readonly MethodDependency Width = Declare.Method("items.width",
            "Validate a proposed cell against the real grid.", Game, "Inventory", "GetWidth", Scope.Instance, "int", new string[0], Needs);

        internal static readonly MethodDependency Height = Declare.Method("items.height",
            "Validate a proposed cell against the real grid.", Game, "Inventory", "GetHeight", Scope.Instance, "int", new string[0], Needs);

        internal static readonly MethodDependency CanAdd = Declare.Method("items.canadd",
            "Check complete pickup capacity.", Game, "Inventory", "CanAddItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData", "int" }, Needs);

        internal static readonly MethodDependency TopFirst = Declare.Method("items.topfirst",
            "Use the same slot search order as pickup.", Game, "Inventory", "TopFirst", Scope.Instance, "bool", new[] { "ItemDrop+ItemData" }, Needs);

        internal static readonly MethodDependency GroundSplit = Declare.Method("items.groundsplit",
            "Consult the split rule before dropping a partial stack.", Game, "Humanoid", "DropItem", Scope.Instance, "bool", new[] { "Inventory", "ItemDrop+ItemData", "int" }, Needs);

        internal static readonly FieldDependency Upgrade = Declare.Field("items.upgrade",
            "Identify the item selected for an upgrade.", Game, "InventoryGui", "m_craftUpgradeItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly MethodDependency Craft = Declare.Method("items.craft",
            "Capture upgrade policy before consuming ingredients.", Game, "InventoryGui", "DoCrafting", Scope.Instance, "void", new[] { "Player" }, Needs);

        internal static readonly FieldDependency Shared = Declare.Field("items.shared",
            "Read the name used by world stacking, and the kind of a weapon without a prefab for a reach factor.", Game, "ItemDrop+ItemData", "m_shared",
            Scope.Instance, "ItemDrop+ItemData+SharedData", new[] { Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.MeleeReach) });

        internal static readonly FieldDependency Name = Declare.Field("items.name",
            "Match the game name used by world stacking.", Game, "ItemDrop+ItemData+SharedData", "m_name", Scope.Instance, "string", Needs);

        internal static readonly FieldDependency Quality = Declare.Field("items.quality",
            "Revalidate item quality before a write.", Game, "ItemDrop+ItemData", "m_quality", Scope.Instance, "int", Needs);

        internal static readonly FieldDependency World = Declare.Field("items.world",
            "Revalidate world level before a write.", Game, "ItemDrop+ItemData", "m_worldLevel", Scope.Instance, "int", Needs);

        internal static readonly FieldDependency Prefab = Declare.Field("items.prefab",
            "Revalidate the prefab before a write, and name the kind of weapon a reach factor is held on.", Game, "ItemDrop+ItemData", "m_dropPrefab",
            Scope.Instance, "UnityEngine.GameObject", new[] { Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.MeleeReach) });

        internal static readonly FieldDependency Custom = Declare.Field("items.custom",
            "Read and replace the complete item metadata dictionary.", Game, "ItemDrop+ItemData", "m_customData", Scope.Instance, "System.Collections.Generic.Dictionary<string,string>", Needs);

        internal static readonly FieldDependency Stack = Declare.Field("items.stack",
            "Validate and debit a stack.", Game, "ItemDrop+ItemData", "m_stack", Scope.Instance, "int", new[] { Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly FieldDependency Equipped = Declare.Field("items.equipped",
            "Refuse edits to equipped items.", Game, "ItemDrop+ItemData", "m_equipped", Scope.Instance, "bool", Needs);

        internal static readonly FieldDependency StandView = Declare.Field("items.standview",
            "Read the serialized attachment.", Game, "ItemStand", "m_nview", Scope.Instance, "ZNetView", Needs);

        internal static readonly FieldDependency ArmorView = Declare.Field("items.armorview",
            "Read the serialized attachment.", Game, "ArmorStand", "m_nview", Scope.Instance, "ZNetView", Needs);

        internal static readonly FieldDependency ArmorKeys = Declare.Field("items.armor-keys",
            "Validate the serialized slot index.", Game, "ArmorStand", "s_itemKeyHashes", Scope.Static, "int[]", Needs);

        internal static readonly FieldDependency GridX = Declare.Field("items.grid-x",
            "Read the column for inventory events.", "assembly_utils", "Vector2i", "x", Scope.Instance, "int", Needs);

        internal static readonly FieldDependency GridY = Declare.Field("items.grid-y",
            "Read the row for inventory events.", "assembly_utils", "Vector2i", "y", Scope.Instance, "int", Needs);

        internal static readonly FieldDependency Position = Declare.Field("items.position",
            "Place displaced items in an available cell.", Game, "ItemDrop+ItemData", "m_gridPos", Scope.Instance, "Vector2i", Needs);

        internal static readonly MethodDependency Clone = Declare.Method("items.clone",
            "Prepare a displaced item with its metadata.", Game, "ItemDrop+ItemData", "Clone", Scope.Instance, "ItemDrop+ItemData", new string[0], Needs);

        internal static readonly MethodDependency List = Declare.Method("items.list",
            "Resolve inventory membership and publish staged edits.", Game, "Inventory", "GetAllItems", Scope.Instance, "System.Collections.Generic.List<ItemDrop+ItemData>", new string[0], Needs);

        internal static readonly MethodDependency Empty = Declare.Method("items.empty",
            "Check capacity before editing.", Game, "Inventory", "GetEmptySlots", Scope.Instance, "int", new string[0], Needs);

        internal static readonly MethodDependency Slot = Declare.Method("items.slot",
            "Choose a free grid cell.", Game, "Inventory", "FindEmptySlot", Scope.Instance, "Vector2i", new[] { "bool" }, Needs);

        internal static readonly MethodDependency At = Declare.Method("items.at",
            "Identify the target of a grid drag.", Game, "Inventory", "GetItemAt", Scope.Instance, "ItemDrop+ItemData", new[] { "int", "int" }, Needs);

        internal static readonly MethodDependency Changed = Declare.Method("items.changed",
            "Notify inventory observers after both writes.", Game, "Inventory", "Changed", Scope.Instance, "void", new[] { "bool", "bool" }, Needs);

        internal static readonly FieldDependency OnChanged = Declare.Field("items.on-changed",
            "Tell each inventory observer by itself after a notice that threw.", Game, "Inventory", "m_onChanged", Scope.Instance, "System.Action", Optional);

        internal static readonly MethodDependency ContainerBag = Declare.Method("items.container-bag",
            "Identify the current chest inventory.", Game, "Container", "GetInventory", Scope.Instance, "Inventory", new string[0], Needs);

        internal static readonly MethodDependency ContainerOwner = Declare.Method("items.container-owner",
            "Refuse writes after chest ownership changes.", Game, "Container", "IsOwner", Scope.Instance, "bool", new string[0], Needs);

        internal static readonly MethodDependency ContainerLoad = Declare.Method("items.container-load",
            "Remember the stored contents a chest's live list was read from.", Game, "Container", "Load", Scope.Instance, "bool", new string[0], Optional);

        internal static readonly MethodDependency ContainerSave = Declare.Method("items.container-save",
            "Remember the stored contents a chest's live list was written to.", Game, "Container", "Save", Scope.Instance, "void", new string[0], Optional);

        internal static readonly FieldDependency ContainerView = Declare.Field("items.container-view",
            "Read a chest's stored contents before a write.", Game, "Container", "m_nview", Scope.Instance, "ZNetView", Optional);

        internal static readonly FieldDependency StoredItems = Declare.Field("items.stored-items",
            "Read a chest's stored contents before a write.", Game, "ZDOVars", "s_items", Scope.Static, "int", Optional);

        internal static readonly MethodDependency PlayerBag = Declare.Method("items.player-bag",
            "Identify the local bag.", Game, "Humanoid", "GetInventory", Scope.Instance, "Inventory", new string[0], Needs);

        internal static readonly MethodDependency PlayerOwner = Declare.Method("items.player-owner",
            "Verify local authority.", Game, "Character", "IsOwner", Scope.Instance, "bool", new string[0], Needs);

        internal static readonly FieldDependency Right = Declare.Field("items.right",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_rightItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Left = Declare.Field("items.left",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_leftItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Chest = Declare.Field("items.chest",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_chestItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Leg = Declare.Field("items.leg",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_legItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Ammo = Declare.Field("items.ammo",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_ammoItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Helmet = Declare.Field("items.helmet",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_helmetItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Shoulder = Declare.Field("items.shoulder",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_shoulderItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Trinket = Declare.Field("items.trinket",
            "Identify the equipped trinket.", Game, "Humanoid", "m_trinketItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Utility = Declare.Field("items.utility",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_utilityItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency HiddenRight = Declare.Field("items.hidden-right",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_hiddenRightItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency HiddenLeft = Declare.Field("items.hidden-left",
            "Identify the equipment slot, including hidden hands.", Game, "Humanoid", "m_hiddenLeftItem", Scope.Instance, "ItemDrop+ItemData", Needs);

        internal static readonly FieldDependency Drop = Declare.Field("items.drop",
            "Read a visible drop.", Game, "ItemDrop", "m_itemData", Scope.Instance, "ItemDrop+ItemData", new[] { Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.LooseBodies) });

        internal static readonly MethodDependency Load = Declare.Method("items.load",
            "Read serialized drop or stand records.", Game, "ItemDrop", "LoadFromZDO", Scope.Static, "void", new[] { "ItemDrop+ItemData", "ZDO", "int" }, Needs);

        internal static readonly MethodDependency Unequip = Declare.Method("items.unequip",
            "Observe the unequipped slot.", Game, "Humanoid", "UnequipItem", Scope.Instance, "void", new[] { "ItemDrop+ItemData", "bool" }, Needs);

        private static readonly Need[] Completion = { Need.Required(ServiceCatalog.EquipCompletion) };

        internal static readonly FieldDependency ActionItem = Declare.Field("items.action-item",
            "Match the item loaded from the completed action at the native equip call.", Game, "Player+MinorActionData", "m_item", Scope.Instance, "ItemDrop+ItemData", Completion);

        internal static readonly MethodDependency AdvanceQueue = Declare.Method("items.advance-queue",
            "Identify the native hand assignment at completion of a timed equip.", Game, "Player", "UpdateActionQueue", Scope.Instance, "void", new[] { "float" }, Completion);

        internal static readonly MethodDependency Equip = Declare.Method("items.equip",
            "Veto equip and observe hand restoration.", Game, "Humanoid", "EquipItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData", "bool" }, new[] { Need.Required(ServiceCatalog.Items), Need.Required(ServiceCatalog.EquipCompletion) });

        internal static readonly MethodDependency StandOccupied = Declare.Method("items.standoccupied",
            "Read the current attachment before decoding its record.", Game, "ItemStand", "HaveAttachment", Scope.Instance, "bool", new string[0], Needs);

        internal static readonly MethodDependency ArmorOccupied = Declare.Method("items.armoroccupied",
            "Read the current attachment before decoding its record.", Game, "ArmorStand", "HaveAttachment", Scope.Instance, "bool", new[] { "int" }, Needs);

        internal static readonly MethodDependency StandAttach = Declare.Method("items.stand-attach",
            "Ask the split rule before an item stand takes one unit of a stack.", Game, "ItemStand", "UpdateAttach", Scope.Instance, "void", new string[0], Optional);

        internal static readonly FieldDependency StandQueue = Declare.Field("items.stand-queue",
            "Identify the stack an item stand is about to take from.", Game, "ItemStand", "m_queuedItem", Scope.Instance, "ItemDrop+ItemData", Optional);

        internal static readonly MethodDependency ArmorAttach = Declare.Method("items.armor-attach",
            "Ask the split rule before an armor stand takes one unit of a stack.", Game, "ArmorStand", "UpdateAttach", Scope.Instance, "void", new string[0], Optional);

        internal static readonly FieldDependency ArmorQueue = Declare.Field("items.armor-queue",
            "Identify the stack an armor stand is about to take from.", Game, "ArmorStand", "m_queuedItem", Scope.Instance, "ItemDrop+ItemData", Optional);

        internal static readonly MethodDependency Zdo = Declare.Method("items.zdo",
            "Read the current attachment before decoding its record.", Game, "ZNetView", "GetZDO", Scope.Instance, "ZDO", new string[0], Needs);

        internal static readonly MethodDependency Place = Declare.Method("items.place",
            "Guard split and targeted merge.", Game, "Inventory", "AddItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData", "int", "int", "int", "bool" }, Needs);

        internal static readonly MethodDependency Add = Declare.Method("items.add",
            "Track the incoming automatic merge operand.", Game, "Inventory", "AddItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData" }, Needs);

        internal static readonly MethodDependency AddAt = Declare.Method("items.add-at",
            "Track a positioned automatic merge operand.", Game, "Inventory", "AddItem", Scope.Instance, "bool", new[] { "ItemDrop+ItemData", "Vector2i" }, Needs);

        internal static readonly MethodDependency FreeStack = Declare.Method("items.free-stack",
            "Guard automatic stack selection.", Game, "Inventory", "FindFreeStackItem", Scope.Instance, "ItemDrop+ItemData", new[] { "string", "int", "float" }, Needs);

        internal static readonly MethodDependency AutoStack = Declare.Method("items.auto-stack",
            "Protect records on loose items during automatic world consolidation.", Game, "ItemDrop", "AutoStackItems", Scope.Instance, "void", new string[0], Needs);

        internal static readonly MethodDependency Move = Declare.Method("items.move",
            "Follow whole stacks across copy-then-remove.", Game, "Inventory", "MoveItemToThis", Scope.Instance, "bool", new[] { "Inventory", "ItemDrop+ItemData", "int", "int", "int" }, Needs);
    }
}
