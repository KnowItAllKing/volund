using Volund.Testing;

namespace Volund.Testing.Tests
{
    public class ItemInventoryPolicyTests
    {
        [Theory]
        [InlineData(0, false)]
        [InlineData(2, false)]
        [InlineData(5, true)]
        public void PickupConservesUnitsAcrossFullAndMixedStacks(int room, bool fits)
        {
            var kit = new ItemsKit();
            var bag = kit.Bag(2);
            var ground = kit.Bag(1).Add(5);
            var same = bag.Add(50-room);
            var different = bag.Add(1);
            const string key = "volund.item/test/r";
            different.CustomData[key] = "1:S";
            same.CustomData[key] = ground.CustomData[key] = "1:R";
            int total = ground.Count + same.Count + different.Count;
            Assert.Equal(fits,bag.Pickup(ground));
            Assert.Equal(total,ground.Count + same.Count + different.Count);
            Assert.Equal(fits ? 0 : 5,ground.Count);
            Assert.Equal(1,different.Count);
        }

        [Fact]
        public void AutomaticPickupFindsALaterCompatibleStack()
        {
            var kit = new ItemsKit();
            var bag = kit.Bag(2);
            var first = bag.Add(1);
            var later = bag.Add(2);
            var drop = kit.Bag(1).Add(3);
            first.CustomData["volund.item/test/r"] = "1:other";
            later.CustomData["volund.item/test/r"] = drop.CustomData["volund.item/test/r"] = "1:match";
            Assert.True(bag.Pickup(drop));
            Assert.Equal(1,first.Count);
            Assert.Equal(5,later.Count);
            Assert.Equal(0,drop.Count);
        }

        private const string Key = "volund.item/test/r";

        private static PickupPlan<ItemsKit.Stack> Plan(ItemsKit kit, ItemsKit.Inventory bag, ItemsKit.Stack source, int count, int cells) =>
            new PickupPlan<ItemsKit.Stack>(count,new StackSearch<ItemsKit.Stack>(bag.Stacks),s => s.Limit - s.Count,(s,_) => kit.Session.Allow(source.CustomData,s.CustomData,1),
                PickupPlan<ItemsKit.Stack>.EmptyRoom(cells > 0,cells,source.Limit));

        [Theory]
        [InlineData(5,5,true)]
        [InlineData(6,5,false)]
        [InlineData(1,1,true)]
        [InlineData(2,1,false)]
        [InlineData(1,0,false)]
        public void EachFreeCellTakesOneToolBesideARecordedCopy(int count, int cells, bool fits)
        {
            var kit = new ItemsKit();
            var bag = kit.Bag(6);
            var recorded = bag.Add(1);
            recorded.Limit = 1;
            recorded.CustomData[Key] = "1:R";
            var tool = kit.Bag(1).Add(1);
            tool.Limit = 1;
            Assert.Equal(fits,Plan(kit,bag,tool,count,cells).Fits);
        }

        [Theory]
        [InlineData("1:R",23,true)]
        [InlineData("1:R",24,false)]
        [InlineData("1:other",20,true)]
        [InlineData("1:other",21,false)]
        public void RoomCountsWhatTheRuleAcceptsAndEveryFreeCell(string held, int count, bool fits)
        {
            var kit = new ItemsKit();
            var bag = kit.Bag(3);
            var partly = bag.Add(7);
            var source = kit.Bag(1).Add(1);
            partly.Limit = source.Limit = 10;
            partly.CustomData[Key] = held;
            source.CustomData[Key] = "1:R";
            Assert.Equal(fits,Plan(kit,bag,source,count,2).Fits);
        }

        [Fact]
        public void WhatFitsCanBePlacedStackByStack()
        {
            for (int cells = 0; cells <= 3; cells++)
                for (int count = 1; count <= 40; count++)
                {
                    var kit = new ItemsKit();
                    kit.Session.Register(new Source("test","r"),1,out _,merge:(_,to) => to == "accepts");
                    var bag = kit.Bag(2 + cells);
                    foreach (string value in new[] { "1:refuses","1:accepts" })
                    {
                        var held = bag.Add(7);
                        held.Limit = 10;
                        held.CustomData[Key] = value;
                    }
                    var batch = kit.Bag(1).Add(1);
                    batch.Limit = 10;
                    bool fits = Plan(kit,bag,batch,count,cells).Fits;
                    Assert.Equal(count <= 3 + cells * 10,fits);
                    if (!fits) continue;
                    for (int left = count; left > 0; left -= 10)
                    {
                        var part = kit.Bag(1).Add(Math.Min(left,10));
                        part.Limit = 10;
                        Assert.True(bag.Pickup(part),$"{count} units, {cells} cells, {left} left");
                    }
                    Assert.Equal(14 + count,bag.Stacks.Sum(s => s.Count));
                }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ABatchWithACellForEachStackFitsWhateverTheSearchOrTheRuleSays(bool patched)
        {
            for (int cells = 1; cells <= 3; cells++)
                for (int count = 1; count <= 40; count++)
                {
                    var kit = new ItemsKit();
                    kit.Session.Register(new Source("test","r"),1,out _,merge:(_,to) => to == "accepts");
                    var bag = kit.Bag(1 + cells);
                    var held = bag.Add(7);
                    held.Limit = 10;
                    if (patched) bag.PatchedSearch = _ => held;
                    else held.CustomData[Key] = "1:accepts";
                    ItemsKit.Stack Part(int units)
                    {
                        var part = kit.Bag(1).Add(units);
                        part.Limit = 10;
                        if (!patched) part.CustomData[Key] = "1:incoming";
                        return part;
                    }
                    var search = new StackSearch<ItemsKit.Stack>(bag.Stacks,patched ? () => held : null);
                    long room = PickupPlan<ItemsKit.Stack>.EmptyRoom(true,PickupPlan<ItemsKit.Stack>.CellsCounted(count,cells,10,true),10);
                    bool aCellEach = count <= cells * 10;
                    Assert.Equal(aCellEach || count <= 3 + 10,new PickupPlan<ItemsKit.Stack>(count,search,s => s.Limit - s.Count,(_,_) => true,room).Fits);
                    if (!aCellEach) continue;
                    for (int left = count; left > 0; left -= 10)
                        Assert.True(bag.Pickup(Part(Math.Min(left,10))),$"{count} units, {cells} cells, {left} left");
                    Assert.Equal(7 + count,bag.Stacks.Sum(s => s.Count));
                }
        }

        [Theory]
        [InlineData(24,2,true,1)]
        [InlineData(20,2,true,2)]
        [InlineData(21,2,true,1)]
        [InlineData(24,2,false,2)]
        public void WhenPartsMayStayApartCellsCountOnlyIfEachStackHasOne(int count, int cells, bool apart, int counted) =>
            Assert.Equal(counted,PickupPlan<object>.CellsCounted(count,cells,10,apart));

        [Theory]
        [InlineData(true,5,1,5L)]
        [InlineData(true,1,50,50L)]
        [InlineData(true,0,50,50L)]
        [InlineData(false,5,50,0L)]
        [InlineData(true,32,int.MaxValue,32L * int.MaxValue)]
        public void EmptyRoomIsAFullStackForEachCell(bool usable, int cells, int stackSize, long room) =>
            Assert.Equal(room,PickupPlan<object>.EmptyRoom(usable,cells,stackSize));

        [Fact]
        public void ARaisedStackSizeNearTheLargestNumberStillHasRoom()
        {
            var plan = new PickupPlan<object>(int.MaxValue,new StackSearch<object>(Array.Empty<object>()),null,null,PickupPlan<object>.EmptyRoom(true,5,int.MaxValue - 1));
            Assert.True(plan.Fits);
        }

        [Fact]
        public void DisplacedUnitCanRejoinMatchingRemainderOfPreviouslyFullStack()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","socket"),1,out var schema);
            var bag = kit.Bag(2);
            var sword = bag.Add(1);
            var stones = bag.Add(50);
            sword.Kind = "sword";
            stones.Kind = "stone";
            bag.Capture(schema,sword,out var dest);
            bag.Capture(schema,stones,out var source);
            bag.PrepareReturn(schema,stones,null,out var returned);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),dest,"swap",source,null,1,returned));
            Assert.Equal(50,stones.Count);
            Assert.Equal(2,bag.Stacks.Count);
        }

        [Theory]
        [InlineData(UpgradePolicy.Carry,true,"value")]
        [InlineData(UpgradePolicy.Drop,true,null)]
        [InlineData(UpgradePolicy.Refuse,false,"value")]
        public void UpgradePolicyControlsReplacement(UpgradePolicy policy,bool succeeds,string expected)
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var record, upgrade:policy);
            var bag = kit.Bag(1);
            var old = bag.Add(1);
            bag.Capture(record,old,out var snapshot);
            kit.Session.Commit(Guid.NewGuid(),snapshot,"value");
            Assert.Equal(succeeds,bag.Upgrade(old));
            bag.Capture(record,bag.Stacks[0],out var result);
            Assert.Equal(expected,result.Value);
            Assert.Equal(succeeds,!ReferenceEquals(old,bag.Stacks[0]));
        }

        [Fact]
        public void FeedWithDeclaredLegacyKeysReturnsToMatchingStackInFullBag()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var record,ownedKeys:new[]{"legacy"});
            var bag = kit.Bag(3);
            var weapon = bag.Add(1);
            var stones = bag.Add(2);
            var dun = bag.Add(4);
            stones.CustomData["legacy"] = "stamp";
            stones.Kind = "lit";
            dun.Kind = "dun";
            bag.Capture(record,weapon,out var dest);
            bag.Capture(record,stones,out var src);
            bag.PrepareReturn(record,dun,null,out var returned);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),dest,"paid",src,null,1,returned,
                secondKeys:new() { ["legacy"]="revised" }));
            Assert.Equal(5,dun.Count);
            Assert.Equal(1,stones.Count);
            Assert.Equal("revised",stones.CustomData["legacy"]);
        }

        [Fact]
        public void PositionAndCrossBagCopiesInvalidateHandles()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var record);
            var bag = kit.Bag(2);
            var item = bag.Add(1);
            bag.Capture(record,item,out var old);
            item.Position++;
            Assert.Equal(ItemResult.Stale,kit.Session.Commit(Guid.NewGuid(),old,"write"));
            var chest = kit.Bag(2);
            Assert.True(bag.Transfer(item,chest));
            chest.Capture(record,chest.Stacks[0],out var moved);
            Assert.NotEqual(old.Identity,moved.Identity);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(3)]
        [InlineData(0)]
        public void InvalidOrOccupiedReturnedCellPreventsBothWrites(int suggested)
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var record);
            var bag = kit.Bag(3);
            var blade = bag.Add(1);
            var stones = bag.Add(2);
            bag.Capture(record,blade,out var dest);
            bag.Capture(record,stones,out var src);
            bag.PrepareReturn(record,stones,"old",out var returned);
            bag.SuggestedCell = suggested;
            var before = bag.Save();
            Assert.Equal(ItemResult.Full,kit.Session.Commit(Guid.NewGuid(),dest,"new",src,null,1,returned));
            Assert.Equal(before,bag.Save());
        }

        [Theory]
        [InlineData(5,true)]
        [InlineData(6,false)]
        public void APickupDoesNotShareAnOccupiedCell(int count, bool fits)
        {
            var kit = new ItemsKit();
            var bag = kit.Bag(3);
            var held = bag.Add(45);
            bag.SuggestedCell = held.Position;
            var ground = kit.Bag(1).Add(count);
            Assert.Equal(fits,bag.Pickup(ground));
            Assert.Equal((fits ? 50 : 45,fits ? 0 : 6),(held.Count,ground.Count));
            Assert.Single(bag.Stacks);
        }

        [Fact]
        public void UndeclaredCompanionDataCannotBeSpentOrRewritten()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var record,ownedKeys:new[]{"declared"});
            var bag = kit.Bag(2);
            var blade = bag.Add(1);
            var stones = bag.Add(2);
            stones.CustomData["foreign"] = "retained";
            bag.Capture(record,blade,out var dest);
            bag.Capture(record,stones,out var src);
            var before = bag.Save();
            Assert.Equal(ItemResult.Refused,kit.Session.Commit(Guid.NewGuid(),dest,"new",src,null,1));
            Assert.Equal(ItemResult.Refused,kit.Session.Commit(Guid.NewGuid(),src,"new",firstKeys:new(){["foreign"]=null}));
            Assert.Equal(before,bag.Save());
        }

        [Fact]
        public void WorldMergeConsultsOnlyTheActualPair()
        {
            var bag = new ItemsKit().Bag(4);
            var plain = bag.Add(1);
            var plain2 = bag.Add(1);
            var marked = bag.Add(1);
            marked.CustomData["volund.item/t/r"] = "1:A";
            Assert.True(bag.WorldMergeAllowed(plain,plain2));
            Assert.False(bag.WorldMergeAllowed(plain,marked));
            var other = bag.Add(1);
            other.CustomData["volund.item/t/r"] = "1:B";
            Assert.False(bag.WorldMergeAllowed(marked,other));
            other.CustomData["volund.item/t/r"] = "1:A";
            Assert.True(bag.WorldMergeAllowed(marked,other));
        }

        [Theory]
        [InlineData("accepts",true)]
        [InlineData("refuses",false)]
        [InlineData("throws",false)]
        public void EqualDropsMergeOnlyWithTheMergeRulesConsent(string rule, bool merges)
        {
            var kit = new ItemsKit();
            var asked = new List<(string, string)>();
            kit.Session.Register(new Source("test","r"),1,out _,merge:(from,to) =>
            {
                asked.Add((from,to));
                return rule == "throws" ? throw new InvalidOperationException("rule") : rule == "accepts";
            });
            var bag = kit.Bag(3);
            var from = bag.Add(1);
            var to = bag.Add(1);
            from.CustomData[Key] = to.CustomData[Key] = "1:same";
            Assert.Equal(merges,bag.WorldMergeAllowed(from,to));
            Assert.Equal(new[] { ("same","same") },asked);
        }

        [Fact]
        public void EveryMergeRuleOfEqualDropsMustAccept()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out _,merge:(_,_) => true);
            kit.Session.Register(new Source("test","second"),1,out var second,merge:(_,_) => false);
            var bag = kit.Bag(2);
            var from = bag.Add(1);
            var to = bag.Add(1);
            from.CustomData[Key] = to.CustomData[Key] = "1:same";
            Assert.True(bag.WorldMergeAllowed(from,to));
            from.CustomData[second.Key] = to.CustomData[second.Key] = "1:same";
            Assert.False(bag.WorldMergeAllowed(from,to));
        }

        [Fact]
        public void DropsThatDifferAndPlainDropsAskNoMergeRule()
        {
            var kit = new ItemsKit();
            int asked = 0;
            kit.Session.Register(new Source("test","r"),1,out _,merge:(_,_) => { asked++; return true; });
            var bag = kit.Bag(3);
            var from = bag.Add(1);
            var to = bag.Add(1);
            from.CustomData["foreign"] = "a";
            Assert.True(bag.WorldMergeAllowed(from,to));
            from.CustomData[Key] = to.CustomData[Key] = "1:same";
            Assert.False(bag.WorldMergeAllowed(from,to));
            to.CustomData["foreign"] = "a";
            to.CustomData[Key] = "1:other";
            Assert.False(bag.WorldMergeAllowed(from,to));
            Assert.Equal(0,asked);
        }

        [Fact]
        public void WithTheItemServiceOffDropsMergeAsInTheGame()
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out _,merge:(_,_) => false);
            var bag = kit.Bag(2);
            var from = bag.Add(1);
            var to = bag.Add(1);
            from.CustomData[Key] = "1:value";
            Assert.False(bag.WorldMergeAllowed(from,to));
            kit.Disable();
            Assert.True(bag.WorldMergeAllowed(from,to));
        }

        [Theory]
        [InlineData("accepts",true)]
        [InlineData("refuses",false)]
        [InlineData("throws",false)]
        public void OneUnitLeavesAStackOnlyWithTheSplitRulesConsent(string rule, bool leaves)
        {
            var kit = new ItemsKit();
            var asked = new List<(string, int)>();
            kit.Session.Register(new Source("test","r"),1,out _,split:(value,units) =>
            {
                asked.Add((value,units));
                return rule == "throws" ? throw new InvalidOperationException("rule") : rule == "accepts";
            });
            var data = new Dictionary<string,string> { [Key] = "1:value" };
            Assert.Equal(leaves,kit.Session.MaySplit(data,2,1));
            Assert.Equal(new[] { ("value",1) },asked);
        }

        [Theory]
        [InlineData(true,1,1)]
        [InlineData(true,5,5)]
        [InlineData(true,5,9)]
        [InlineData(false,5,1)]
        public void AWholeStackAndAPlainOneLeaveUnasked(bool recorded, int stack, int leaving)
        {
            var kit = new ItemsKit();
            int asked = 0;
            kit.Session.Register(new Source("test","r"),1,out _,split:(_,_) => { asked++; return false; });
            var data = new Dictionary<string,string>();
            if (recorded) data[Key] = "1:value";
            Assert.True(kit.Session.MaySplit(data,stack,leaving));
            Assert.Equal(0,asked);
        }

        private static (ItemsKit Kit, ItemsKit.Inventory Bag, ItemRecord Schema, List<string> Asked) Searched(string named, string accepted)
        {
            var kit = new ItemsKit();
            var asked = new List<string>();
            kit.Session.Register(new Source("test","r"),1,out var schema,merge:(_,to) => { asked.Add(to); return accepted.Contains(to); });
            var bag = kit.Bag(5);
            foreach (var (value, count) in new[] { ("a",48),("b",45),("c",49) })
                bag.Add(count).CustomData[Key] = "1:" + value;
            var elsewhere = kit.Bag(1).Add(1);
            bag.PatchedSearch = _ => named == "elsewhere" ? elsewhere : bag.Stacks.Take(3).FirstOrDefault(s => s.CustomData[Key] == "1:" + named);
            return (kit,bag,schema,asked);
        }

        private static int[] Counts(ItemsKit.Inventory bag) => bag.Stacks.Select(s => s.Count).ToArray();

        [Theory]
        [InlineData("b","abc","b",new[] { 48,50,49,1 })]
        [InlineData("b","ac","b,a,c",new[] { 50,45,50,3 })]
        [InlineData("b","c","b,a,c",new[] { 48,45,50,5 })]
        [InlineData("b","","b,a,c",new[] { 48,45,49,6 })]
        [InlineData("c","ab","c,a,b",new[] { 50,49,49 })]
        [InlineData("none","abc","",new[] { 48,45,49,6 })]
        [InlineData("elsewhere","abc","",new[] { 48,45,49,6 })]
        public void TheStackAnotherModsSearchNamesComesFirst(string named, string accepted, string order, int[] counts)
        {
            var (kit,bag,_,asked) = Searched(named,accepted);
            var ground = kit.Bag(1).Add(6);
            Assert.True(bag.Pickup(ground));
            Assert.Equal(order,string.Join(",",asked));
            Assert.Equal(counts,Counts(bag));
        }

        [Fact]
        public void AFullStackNamedByAnotherModsSearchGivesANewCell()
        {
            var (kit,bag,_,asked) = Searched("c","abc");
            bag.Stacks[2].Limit = 49;
            Assert.True(bag.Pickup(kit.Bag(1).Add(1)));
            Assert.Empty(asked);
            Assert.Equal(new[] { 48,45,49,1 },Counts(bag));
        }

        [Fact]
        public void WithoutAnotherModsSearchEachStackIsTriedInTheBagsOrder()
        {
            var (kit,bag,_,asked) = Searched("c","bc");
            bag.PatchedSearch = null;
            Assert.True(bag.Pickup(kit.Bag(1).Add(6)));
            Assert.Equal(new[] { "a","b","c" },asked);
            Assert.Equal(new[] { 48,50,50 },Counts(bag));
        }

        [Theory]
        [InlineData("b","abc","b",new[] { 48,46,49,1 })]
        [InlineData("b","c","b,a,c",new[] { 48,45,50,1 })]
        [InlineData("b","","b,a,c",new[] { 48,45,49,1,1 })]
        [InlineData("none","abc","",new[] { 48,45,49,1,1 })]
        [InlineData("elsewhere","abc","",new[] { 48,45,49,1,1 })]
        public void AReturnedUnitTriesTheNamedStackFirst(string named, string accepted, string order, int[] counts)
        {
            var (kit,bag,schema,asked) = Searched(named,accepted);
            var blade = bag.Add(1);
            blade.Kind = "blade";
            bag.Capture(schema,blade,out var edited);
            bag.PrepareReturn(schema,kit.Bag(1).Add(1),null,out var returned);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),edited,"value",returnTemplate:returned));
            Assert.Equal(order,string.Join(",",asked));
            Assert.Equal(counts,Counts(bag));
        }

        private static (ItemsKit Kit, ItemsKit.Inventory Bag, ItemRecord Schema, ItemsKit.Stack Other, ItemsKit.Stack Named, ItemsKit.Stack Unit)
            KeptApart(string unitData, string otherData)
        {
            var kit = new ItemsKit();
            kit.Session.Register(new Source("test","r"),1,out var schema,ownedKeys:new[]{"legacy"});
            var bag = kit.Bag(5);
            var other = bag.Add(5);
            var named = bag.Add(5);
            var unit = kit.Bag(1).Add(1);
            named.CustomData[Key] = "1:R";
            if (unitData != null) unit.CustomData["foreign"] = unitData;
            if (otherData != null) other.CustomData["foreign"] = otherData;
            bag.PatchedSearch = _ => named;
            return (kit,bag,schema,other,named,unit);
        }

        private static void Return(ItemsKit kit, ItemsKit.Inventory bag, ItemRecord schema, ItemsKit.Stack unit)
        {
            var blade = bag.Add(1);
            blade.Kind = "blade";
            bag.Capture(schema,blade,out var edited);
            bag.PrepareReturn(schema,unit,null,out var returned);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),edited,"value",returnTemplate:returned));
        }

        [Theory]
        [InlineData(null,"Y",false)]
        [InlineData("Y",null,false)]
        [InlineData("Y","Z",false)]
        [InlineData("Y","Y",true)]
        [InlineData(null,null,true)]
        public void AStackAnotherModsSearchPassedOverTakesOnlyEqualForeignData(string unitData, string otherData, bool joins)
        {
            var (_,bag,_,other,named,unit) = KeptApart(unitData,otherData);
            Assert.True(bag.Pickup(unit));
            Assert.Equal((joins ? 6 : 5,5),(other.Count,named.Count));
            Assert.Equal(joins ? 2 : 3,bag.Stacks.Count);

            var (kit,returnBag,schema,returnOther,returnNamed,returnUnit) = KeptApart(unitData,otherData);
            Return(kit,returnBag,schema,returnUnit);
            Assert.Equal((joins ? 6 : 5,5),(returnOther.Count,returnNamed.Count));
            Assert.Equal(joins ? 3 : 4,returnBag.Stacks.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void OnlyAPassedOverStackIsHeldToEqualForeignData(bool named)
        {
            var (kit,bag,schema,other,_,unit) = KeptApart(null,"Y");
            bag.PatchedSearch = named ? _ => other : null;
            Assert.True(bag.Pickup(unit));
            Assert.Equal(6,other.Count);
            Return(kit,bag,schema,kit.Bag(1).Add(1));
            Assert.Equal(7,other.Count);
        }

        [Theory]
        [InlineData("before",false)]
        [InlineData("after",true)]
        public void AReturnedUnitIsComparedWithWhatTheEditLeaves(string unitData, bool joins)
        {
            var (kit,bag,schema,other,_,unit) = KeptApart(null,null);
            var blade = bag.Add(1);
            blade.Kind = "blade";
            other.CustomData["legacy"] = "before";
            unit.CustomData["legacy"] = unitData;
            bag.Capture(schema,blade,out var first);
            bag.Capture(schema,other,out var second);
            bag.PrepareReturn(schema,unit,null,out var returned);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),first,"value",second,null,1,returned,
                secondKeys:new() { ["legacy"] = "after" }));
            Assert.Equal(joins ? 5 : 4,other.Count);
            Assert.Equal(joins ? 3 : 4,bag.Stacks.Count);
        }

        [Fact]
        public void ThrowingEquipCallbackKeepsItsSchema()
        {
            var kit = new ItemsKit();
            var first = true;
            kit.Session.Register(new Source("test","r"),1,out var record,equip:(value,slot) =>
            { if (first) { first = false; throw new Exception(); } return true; });
            var bag = kit.Bag(1);
            var item = bag.Add(1);
            bag.Capture(record,item,out var old);
            kit.Session.Commit(Guid.NewGuid(),old,"known");
            Assert.False(bag.TryEquip(item,"right"));
            Assert.True(bag.TryEquip(item,"right"));
        }
    }
}
