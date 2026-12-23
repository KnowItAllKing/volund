using Volund.Control;

namespace Volund.Testing.Tests
{
    public class ItemStoredContentsTests
    {
        private readonly ItemsKit kit = new();
        private readonly ItemsKit.Inventory bag;
        private readonly ItemsKit.Stack blade, stones;
        private readonly ItemRecord record;
        private readonly ItemRef weapon, source;
        private bool splits = true;
        private Action asked;

        public ItemStoredContentsTests()
        {
            bag = kit.Bag(4);
            blade = bag.Add(1);
            blade.Kind = "blade";
            stones = bag.Add(3);
            Assert.Equal(ItemResult.Ok, kit.Session.Register(new Source("sample", "stored"), 1, out record,
                split: (_, _) => { asked?.Invoke(); return splits; }));
            bag.Capture(record, stones, out var plain);
            Assert.Equal(ItemResult.Ok, kit.Session.Commit(Guid.NewGuid(), plain, "charged"));
            bag.Capture(record, blade, out weapon);
            bag.Capture(record, stones, out source);
        }

        private void RefusesUntilCurrent(Func<ItemResult> commit)
        {
            var before = bag.Save();
            int notices = bag.Notifications;
            bag.StoredIsLive = false;
            Assert.Equal(ItemResult.Stale, commit());
            Assert.Equal(before, bag.Save());
            Assert.Equal(notices, bag.Notifications);

            bag.StoredIsLive = true;
            Assert.Equal(ItemResult.Ok, commit());
            Assert.NotEqual(before, bag.Save());
            Assert.Equal(notices + 1, bag.Notifications);
        }

        [Fact]
        public void ACommitWaitsForNewerStoredContents()
        {
            var id = Guid.NewGuid();
            RefusesUntilCurrent(() => kit.Session.Commit(id, weapon, "sharp"));
        }

        [Fact]
        public void ACommitOfTwoItemsAndAReturnedOneWaitsForNewerStoredContents()
        {
            var template = kit.Bag(1).Add(1);
            template.Kind = "gem";
            Assert.Equal(ItemResult.Ok, bag.PrepareReturn(record, template, "old", out var returned));
            var id = Guid.NewGuid();
            RefusesUntilCurrent(() => kit.Session.Commit(id, weapon, "sharp", source, "charged", 1, returned));
            Assert.Equal(2, stones.Count);
            Assert.Equal(3, bag.Stacks.Count);
        }

        [Fact]
        public void AnEquipmentEditWaitsForNewerStoredContents()
        {
            Assert.True(bag.TryEquip(blade, "right"));
            bag.Capture(record, blade, out var worn);
            var edit = new EquipmentEdit(new[] { worn }, new[] { "sharp" });
            RefusesUntilCurrent(edit.Commit);
        }

        [Fact]
        public void AnotherOwnerIsNamedBeforeNewerStoredContents()
        {
            bag.StoredIsLive = false;
            bag.Owned = false;
            Assert.Equal(ItemResult.ForeignOwner, kit.Session.Commit(Guid.NewGuid(), weapon, "sharp"));
            bag.Owned = true;
            Assert.Equal(ItemResult.Stale, kit.Session.Commit(Guid.NewGuid(), weapon, "sharp"));
        }

        [Fact]
        public void ANewCaptureIsRefusedToo()
        {
            bag.StoredIsLive = false;
            Assert.Equal(ItemResult.Absent, bag.Capture(record, blade, out var again));
            Assert.Equal(ItemResult.Stale, kit.Session.Commit(Guid.NewGuid(), again, "sharp"));
        }

        [Fact]
        public void NewerStoredContentsDuringASplitRuleStopTheCommit()
        {
            asked = () => bag.StoredIsLive = false;
            var before = bag.Save();
            int notices = bag.Notifications;
            Assert.Equal(ItemResult.Stale, kit.Session.Commit(Guid.NewGuid(), weapon, "sharp", source, "charged", 1));
            Assert.False(bag.StoredIsLive);
            Assert.Equal(before, bag.Save());
            Assert.Equal(notices, bag.Notifications);
        }

        private static readonly byte[] One = { 1, 2, 3 };

        public static TheoryData<byte[], byte[], bool> Pairs => new()
        {
            { One, new byte[] { 1, 2, 3 }, true },
            { One, new byte[] { 1, 2 }, false },
            { One, new byte[] { 1, 2, 4 }, false },
            { One, null, false },
            { null, One, false },
            { null, new byte[0], false },
            { null, null, true }
        };

        [Fact]
        public void AStoredArrayIsTheSameAsItself() => Assert.True(StoredBytes.Same(One, One));

        [Theory]
        [MemberData(nameof(Pairs))]
        public void StoredBytesAreComparedByContent(byte[] stored, byte[] live, bool same) =>
            Assert.Equal(same, StoredBytes.Same(stored, live));
    }
}
