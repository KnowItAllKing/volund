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
