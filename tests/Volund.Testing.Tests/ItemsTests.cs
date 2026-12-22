using Volund.Testing;
using WhetstoneExample;

namespace Volund.Testing.Tests
{
    public class ItemsTests
    {
        private readonly ItemsKit kit = new();
        private readonly ItemsKit.Inventory bag;
        private readonly ItemsKit.Stack blade, stones;
        private readonly ItemRecord record;
        private readonly ItemRef weapon, source;
        public ItemsTests()
        {
            bag = kit.Bag(2);
            blade = bag.Add(1);
            stones = bag.Add(2);
            blade.CustomData["other"] = "unchanged";
            Assert.Equal(ItemResult.Ok, kit.Session.Register(new Source("sample", "edge"), 1, out record));
            Assert.Equal(ItemResult.Absent, bag.Capture(record, blade, out weapon));
            bag.Capture(record, stones, out source);
        }

        [Fact]
        public void WhetstoneConsumesOnceAndSurvivesTransferAndReload()
        {
            var id = Guid.NewGuid();
            Assert.Equal(ItemResult.Ok, Whetstone.Sharpen(kit.Session,id,weapon,source));
            Assert.Equal(ItemResult.AlreadyCommitted, Whetstone.Sharpen(kit.Session,id,weapon,source));
            Assert.Equal(1, stones.Count);
            Assert.Equal(1, bag.Notifications);
            var drop = kit.Bag(2);
            drop.Load(bag.Save());
            var chest = kit.Bag(2);
            Assert.True(drop.Transfer(drop.Stacks[0],chest));
            var grave = kit.Bag(2);
            grave.Load(chest.Save());
            var tradingPartner = kit.Bag(2);
            Assert.True(grave.Transfer(grave.Stacks[0],tradingPartner));
            var stand = kit.Bag(2);
            stand.Load(tradingPartner.Save());
            tradingPartner.Load(stand.Save());
            var restored = tradingPartner.Stacks[0];
            Assert.Equal(ItemResult.Ok,tradingPartner.Capture(record,restored,out var item));
            Assert.Equal("1",item.Value);
            Assert.Equal("unchanged",restored.CustomData["other"]);
        }

        [Fact]
        public void UnavailableServiceRefusesExistingAndNewHandles()
        {
            kit.Disable();
            Assert.Equal(ItemResult.Unusable,kit.Session.Register(new Source("new","key"),1,out _));
            Assert.Equal(ItemResult.Unusable,bag.Capture(record,blade,out _));
            Assert.Equal(ItemResult.Unusable,kit.Session.Commit(Guid.NewGuid(),weapon,"no"));
            Assert.Equal(0,bag.Notifications);
        }

        [Fact]
        public async Task CommitFromAnotherThreadCannotSpend()
        {
            var result = await Task.Factory.StartNew(() => Whetstone.Sharpen(kit.Session,Guid.NewGuid(),weapon,source),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.Equal(ItemResult.Unusable,result);
            Assert.Equal(2,stones.Count);
        }

        [Fact]
        public void RecaptureAfterMoveHasOriginalIdentity()
        {
            var replacement = bag.Move(blade);
            bag.Capture(record,replacement,out var fresh);
            Assert.Equal(weapon.Identity,fresh.Identity);
            Assert.Equal(ItemResult.Stale,kit.Session.Commit(Guid.NewGuid(),weapon,"old"));
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),fresh,"fresh"));
        }

        [Fact]
        public void SplitRefusalDoesNotSpendOrWrite()
        {
            kit.Session.Register(new Source("example","reserved"),1,out var rule,split: (value,count) => false);
            bag.Capture(rule,stones,out var initial);
            kit.Session.Commit(Guid.NewGuid(),initial,"reserved");
            bag.Capture(rule,stones,out var captured);
            var before = bag.Save();
            Assert.Equal(ItemResult.Refused,kit.Session.Commit(Guid.NewGuid(),weapon,"paid",captured,null,1));
            Assert.Equal(before,bag.Save());
        }

        [Fact]
        public void EquipmentCallbackCannotCommitOrTransferAuthority()
        {
            ItemResult nested = ItemResult.Ok;
            kit.Session.Register(new Source("example","equip"),1,out var rule,equip: (value,slot) =>
            {
                nested = kit.Session.Commit(Guid.NewGuid(),weapon,"nested");
                bag.Owned = false;
                return true;
            });
            bag.Capture(rule,blade,out var before);
            kit.Session.Commit(Guid.NewGuid(),before,"gate");
            Assert.False(bag.TryEquip(blade,"right"));
            Assert.False(blade.Equipped);
            Assert.Equal(ItemResult.Busy,nested);
        }

        [Fact]
        public void FutureAndForeignPayloadsSurviveReloadAndRejectedMerge()
        {
            var roomy = kit.Bag(4);
            var src = roomy.Add(2);
            src.CustomData["volund.item/sample/edge"] = "300:future";
            src.CustomData["third-party"] = "opaque";
            roomy.Load(roomy.Save());
            var restored = roomy.Stacks[0];
            Assert.Equal(ItemResult.UnknownVersion,roomy.Capture(record,restored,out var unknown));
            Assert.Equal(ItemResult.UnknownVersion,kit.Session.Commit(Guid.NewGuid(),unknown,"overwrite"));
            Assert.False(roomy.Merge(restored,roomy.Add(1)));
            Assert.Equal(src.CustomData,restored.CustomData);
        }

        [Fact]
        public void AnUnregisteredRecordStaysOnItsItem()
        {
            const string key = "volund.item/absent/charge";
            var roomy = kit.Bag(4);
            var stack = roomy.Add(3);
            stack.CustomData[key] = "1:lit";
            var part = roomy.Split(stack,1);
            Assert.Equal("1:lit",part.CustomData[key]);
            Assert.False(roomy.Merge(part,roomy.Add(1)));
            Assert.True(roomy.Merge(part,stack));
            var chest = kit.Bag(1);
            Assert.True(roomy.Transfer(stack,chest));
            chest.Load(chest.Save());
            Assert.Equal(3,chest.Stacks[0].Count);
            Assert.Equal(ItemResult.Ok,kit.Session.Register(new Source("absent","charge"),1,out var charge));
            Assert.Equal(ItemResult.Ok,chest.Capture(charge,chest.Stacks[0],out var kept));
            Assert.Equal("lit",kept.Value);
        }

        [Fact]
        public void AnUpgradeKeepsAnUnregisteredRecordWithoutItsCompanionKeys()
        {
            const string key = "volund.item/absent/charge", companion = "absent.companion";
            var forge = kit.Bag(1);
            var stack = forge.Add(1);
            stack.CustomData[key] = "1:lit";
            stack.CustomData[companion] = "blue";
            var saved = forge.Save();
            Assert.True(forge.Upgrade(stack));
            Assert.Equal(new Dictionary<string,string> { [key] = "1:lit" },forge.Stacks[0].CustomData);

            Assert.Equal(ItemResult.Ok,kit.Session.Register(new Source("absent","charge"),1,out _,ownedKeys:new[]{companion}));
            forge.Load(saved);
            Assert.True(forge.Upgrade(forge.Stacks[0]));
            Assert.Equal(new Dictionary<string,string> { [key] = "1:lit", [companion] = "blue" },forge.Stacks[0].CustomData);
        }

        [Theory]
        [InlineData("move", ItemResult.Stale)]
        [InlineData("metadata", ItemResult.Stale)]
        [InlineData("container", ItemResult.ForeignOwner)]
        [InlineData("other-bag", ItemResult.DifferentInventory)]
        [InlineData("equipped", ItemResult.Equipped)]
        [InlineData("count", ItemResult.InvalidCount)]
        [InlineData("full", ItemResult.Full)]
        [InlineData("future", ItemResult.UnknownVersion)]
        public void RefusalsLeaveBothStacksUntouched(string failure, ItemResult expected)
        {
            ItemRef other = source;
            int count = 1;
            switch (failure)
            {
                case "move": bag.Move(stones); break;
                case "metadata": stones.CustomData["other"] = "changed"; break;
                case "container": bag.Owned = false; break;
                case "other-bag":
                    var foreign = kit.Bag(1);
                    foreign.Capture(record,foreign.Add(1),out other);
                    break;
                case "equipped": stones.Equipped = true; break;
                case "count": count = 3; break;
                case "future":
                    stones.CustomData["volund.item/sample/edge"] = "27:future";
                    Assert.Equal(ItemResult.UnknownVersion,bag.Capture(record,stones,out other));
                    break;
            }
            bag.PrepareReturn(record,stones,"old",out var displaced);
            var before = bag.Save();
            Assert.Equal(expected,kit.Session.Commit(Guid.NewGuid(),weapon,"1",other,null,count,
                failure == "full" ? displaced : null));
            Assert.Equal(before,bag.Save());
            Assert.Equal(0,bag.Notifications);
        }

        [Fact]
        public void EquippedDestinationRequiresOptInAndPreservesDictionaryIdentity()
        {
            blade.Equipped = true;
            bag.Capture(record,blade,out var captured);
            var foreignReference = blade.CustomData;
            Assert.Equal(ItemResult.Equipped,kit.Session.Commit(Guid.NewGuid(),captured,"charged"));
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),captured,"charged",allowEquippedDestination:true));
            Assert.Same(foreignReference,blade.CustomData);
            Assert.Equal("unchanged",foreignReference["other"]);
        }

        [Fact]
        public void DisplacedUnitTakesTheLastConsumedStacksSlot()
        {
            bag.PrepareReturn(record,stones,"previous setting",out var displaced);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),weapon,"new setting",source,null,2,displaced));
            bag.Capture(record,bag.Stacks[1],out var returned);
            Assert.Equal("previous setting",returned.Value);
            Assert.Equal(1,returned.Count);
            Assert.Equal(1,bag.Notifications);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SplitCopiesPayloadAndMergeRequiresAgreement(bool customRule)
        {
            var roomy = kit.Bag(3);
            var stack = roomy.Add(3);
            kit.Session.Register(new Source("sample","charge"),1,out var charge,
                customRule ? (left,right) => left == right || right == "spent" : null, (value,n) => n == 1);
            roomy.Capture(charge,stack,out var before);
            kit.Session.Commit(Guid.NewGuid(),before,"lit");
            Assert.Null(roomy.Split(stack,2));
            var part = roomy.Split(stack,1);
            Assert.True(roomy.Merge(part,stack));
            part = roomy.Split(stack,1);
            roomy.Capture(charge,stack,out before);
            kit.Session.Commit(Guid.NewGuid(),before,"spent");
            Assert.Equal(customRule,roomy.Merge(part,stack));
        }

        [Fact]
        public void SplitAndMergeEventsNameGridCellsAndPickupReportsMerged()
        {
            var events = new List<ItemEvent>();
            kit.Session.Register(new Source("sample","watch"),1,out var watch,events: events.Add);
            var roomy = kit.Bag(4);
            roomy.Add(1).Kind = "filler";
            var stack = roomy.Add(3);
            roomy.Capture(watch,stack,out var before);
            kit.Session.Commit(Guid.NewGuid(),before,"lit");
            roomy.SuggestedCell = 3;
            var part = roomy.Split(stack,1);
            roomy.SuggestedCell = null;
            Assert.Equal((ItemEventKind.Split,"3,0"),(events[^1].Kind,events[^1].Slot));
            Assert.True(roomy.Merge(part,stack));
            Assert.Equal((ItemEventKind.Merged,"1,0"),(events[^1].Kind,events[^1].Slot));

            events.Clear();
            var ground = kit.Bag(1).Add(2);
            foreach (var pair in stack.CustomData) ground.CustomData[pair.Key] = pair.Value;
            Assert.True(roomy.Pickup(ground));
            Assert.Equal(5,stack.Count);
            var merged = Assert.Single(events);
            Assert.Equal((ItemEventKind.Merged,"1,0"),(merged.Kind,merged.Slot));
        }

        [Fact]
        public void EquippingOverAnotherStackRaisesUnequippedBeforeEquipped()
        {
            var events = new List<ItemEvent>();
            kit.Session.Register(new Source("sample","watch"),1,out var watch,events: events.Add);
            foreach (var stack in new[] { blade, stones })
            {
                bag.Capture(watch,stack,out var before);
                kit.Session.Commit(Guid.NewGuid(),before,"worn");
            }
            bag.Capture(watch,blade,out var first);
            bag.Capture(watch,stones,out var second);
            Assert.True(bag.TryEquip(blade,"right"));
            events.Clear();
            Assert.True(bag.TryEquip(stones,"right"));
            Assert.False(blade.Equipped);
            Assert.Equal(new[] { (ItemEventKind.Unequipped,first.Identity,"right"),(ItemEventKind.Equipped,second.Identity,"right") },
                events.Select(e => (e.Kind,e.Identity,e.Slot)).ToArray());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MovingAnEquippedStackKeepsItEquippedUnlessTheVetoRefuses(bool veto)
        {
            var events = new List<ItemEvent>();
            bool refuse = false;
            kit.Session.Register(new Source("sample","worn"),1,out var worn,equip: (value,slot) => !refuse,events: events.Add);
            bag.Capture(worn,blade,out var before);
            kit.Session.Commit(Guid.NewGuid(),before,"on");
            bag.Capture(worn,blade,out var original);
            Assert.True(bag.TryEquip(blade,"right"));
            events.Clear();
            refuse = veto;
            var replacement = bag.Move(blade);
            Assert.Equal(!veto,replacement.Equipped);
            Assert.Equal(veto ? null : replacement,bag.Equipped("right"));
            bag.Capture(worn,replacement,out var moved);
            Assert.Equal(original.Identity,moved.Identity);
            if (!veto) Assert.Empty(events);
            else Assert.Equal((ItemEventKind.Unequipped,original.Identity,"right"),
                events.Select(e => (e.Kind,e.Identity,e.Slot)).Single());
        }

        private static readonly string[] IllFormed = { "\uD800", "\uDC00", "edge\uD800", "\uDC00\uD800" };
        private const string Emoji = "\uD83D\uDE00";

        private static void WritesStrictly(string text)
        {
            using var writer = new BinaryWriter(new MemoryStream(), new System.Text.UTF8Encoding(false, true));
            writer.Write(text);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void IllFormedPayloadsAreInvalidAndChangeNothing(int index)
        {
            string text = IllFormed[index];
            kit.Session.Register(new Source("sample","kept"),1,out var kept,ownedKeys:new[]{"companion"});
            bag.Capture(kept,stones,out var keptSource);
            bag.PrepareReturn(record,stones,"old",out var displaced);
            var before = bag.Save();
            var id = Guid.NewGuid();
            Assert.Equal(ItemResult.Invalid,kit.Session.Commit(id,weapon,text));
            Assert.Equal(ItemResult.Invalid,kit.Session.Commit(id,weapon,"1",source,text,1));
            Assert.Equal(ItemResult.Invalid,kit.Session.Commit(id,weapon,text,source,null,2,displaced));
            Assert.Equal(ItemResult.Invalid,kit.Session.Commit(id,keptSource,"1",firstKeys:new(){["companion"]=text}));
            Assert.Equal(ItemResult.Invalid,kit.Session.Commit(id,weapon,"1",keptSource,null,secondKeys:new(){["companion"]=text}));
            Assert.Equal(before,bag.Save());
            Assert.Equal(2,stones.Count);
            Assert.Equal(0,bag.Notifications);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(id,weapon,"1",source,null,2,displaced));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void IllFormedTextIsInvalidBeforeAnySplitCallback(bool allowed)
        {
            int asked = 0;
            kit.Session.Register(new Source("sample","counted"),1,out var counted,split:(_,_) => { asked++; return allowed; },ownedKeys:new[]{"companion"});
            bag.Capture(counted,stones,out var plain);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),plain,"1"));
            bag.Capture(counted,stones,out var paying);
            bag.Capture(counted,blade,out var target);
            foreach (var text in IllFormed)
            {
                var companion = new Dictionary<string,string> { ["companion"] = text };
                Assert.Equal(ItemResult.Invalid,kit.Session.Commit(Guid.NewGuid(),target,text,paying,"1",1));
                Assert.Equal(ItemResult.Invalid,kit.Session.Commit(Guid.NewGuid(),target,"1",paying,text,1));
                Assert.Equal(ItemResult.Invalid,kit.Session.Commit(Guid.NewGuid(),target,"1",paying,"1",1,firstKeys:companion));
                Assert.Equal(ItemResult.Invalid,kit.Session.Commit(Guid.NewGuid(),target,"1",paying,"1",1,secondKeys:companion));
            }
            Assert.Equal(0,asked);
            Assert.Equal(allowed ? ItemResult.Ok : ItemResult.Refused,kit.Session.Commit(Guid.NewGuid(),target,"1",paying,"1",1));
            Assert.Equal(1,asked);
        }

        [Fact]
        public void ASpentOperationIsAlreadyCommittedWhateverItsText()
        {
            kit.Session.Register(new Source("sample","kept"),1,out var kept,ownedKeys:new[]{"companion"});
            bag.Capture(kept,blade,out var target);
            bag.Capture(kept,stones,out var paying);
            var id = Guid.NewGuid();
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(id,target,"1"));
            foreach (var text in IllFormed)
            {
                var companion = new Dictionary<string,string> { ["companion"] = text };
                Assert.Equal(ItemResult.AlreadyCommitted,kit.Session.Commit(id,target,text));
                Assert.Equal(ItemResult.AlreadyCommitted,kit.Session.Commit(id,target,"1",paying,text));
                Assert.Equal(ItemResult.AlreadyCommitted,kit.Session.Commit(id,target,"1",firstKeys:companion));
                Assert.Equal(ItemResult.AlreadyCommitted,kit.Session.Commit(id,target,"1",paying,secondKeys:companion));
            }
        }

        [Fact]
        public void AnEmojiPayloadIsStoredAndSaves()
        {
            kit.Session.Register(new Source("sample","kept"),1,out var kept,ownedKeys:new[]{"companion"});
            bag.Capture(kept,blade,out var keptBlade);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),keptBlade,Emoji,firstKeys:new(){["companion"]=Emoji}));
            bag.Capture(record,blade,out var captured);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),captured,Emoji));
            Assert.Equal(ItemResult.Ok,bag.PrepareReturn(record,stones,Emoji,out _));
            foreach (var pair in blade.CustomData) { WritesStrictly(pair.Key); WritesStrictly(pair.Value); }
            bag.Load(bag.Save());
            Assert.Equal(ItemResult.Ok,bag.Capture(record,bag.Stacks[0],out var loaded));
            Assert.Equal(Emoji,loaded.Value);
            Assert.Equal(Emoji,bag.Stacks[0].CustomData["companion"]);
        }

        [Fact]
        public void PreparingAnIllFormedReturnIsInvalid()
        {
            foreach (var text in IllFormed)
            {
                Assert.Equal(ItemResult.Invalid,bag.PrepareReturn(record,stones,text,out var output));
                Assert.Null(output);
            }
        }

        [Fact]
        public void AnIllFormedEquipmentPayloadIsInvalid()
        {
            blade.Equipped = true;
            bag.Capture(record,blade,out var worn);
            var before = bag.Save();
            foreach (var text in IllFormed)
                Assert.Equal(ItemResult.Invalid,new EquipmentEdit(new[] { worn },new[] { text }).Commit());
            Assert.Equal(before,bag.Save());
            Assert.Equal(ItemResult.Ok,new EquipmentEdit(new[] { worn },new[] { Emoji }).Commit());
            Assert.Equal(ItemResult.Ok,bag.Capture(record,blade,out var paid));
            Assert.Equal(Emoji,paid.Value);
        }

        [Fact]
        public void IllFormedRegistrationTextIsInvalid()
        {
            foreach (var text in IllFormed)
            {
                Assert.Equal(ItemResult.Invalid,kit.Session.Register(new Source(text,"name"),1,out var byGuid));
                Assert.Null(byGuid);
                Assert.Equal(ItemResult.Invalid,kit.Session.Register(new Source("guid",text),1,out var byName));
                Assert.Null(byName);
                Assert.Equal(ItemResult.Invalid,kit.Session.Register(new Source("guid","keys"),1,out var byKey,ownedKeys:new[]{text}));
                Assert.Null(byKey);
            }
            Assert.Equal(ItemResult.Ok,kit.Session.Register(new Source(Emoji,Emoji),1,out _,ownedKeys:new[]{Emoji}));
            Assert.Equal(ItemResult.Ok,kit.Session.Register(new Source("guid","keys"),1,out _));
        }

        private sealed class Provider : ItemSession.IHealth
        {
            internal readonly List<string> Faults = new(), Forgiven = new();
            public bool Usable => Faults.Count == 0;
            public void Fault(Exception error) => Faults.Add(error.Message);
            public void Forgive(string place, Exception error) => Forgiven.Add(place + ": " + error.Message);
        }

        private static Action ThrowsOnce()
        {
            bool thrown = false;
            return () =>
            {
                if (thrown) return;
                thrown = true;
                throw new InvalidOperationException("other mod");
            };
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ANoticeThatThrowsLeavesTheEditDoneAndItemsRuled(bool equipment)
        {
            var health = new Provider();
            kit.Session.Health = health;
            var asked = new List<string>();
            Assert.Equal(ItemResult.Ok,kit.Session.Register(new Source("sample","rule"),1,out var rule,
                merge: (_,_) => { asked.Add("merge"); return false; },equip: (_,_) => { asked.Add("equip"); return false; },
                upgrade: UpgradePolicy.Refuse));
            var chest = kit.Bag(3);
            ItemsKit.Stack first = chest.Add(1),second = chest.Add(1);
            first.Equipped = equipment;
            chest.Capture(rule,first,out var item);
            byte[] saved = null;
            chest.BeforeListeners = ThrowsOnce();
            chest.Listeners = () => saved = chest.Save();

            var operation = Guid.NewGuid();
            var edit = equipment ? new EquipmentEdit(new[] { item },new[] { "done" }) : null;
            ItemResult Commit() => equipment ? edit.Commit() : kit.Session.Commit(operation,item,"done");
            Assert.Equal(ItemResult.Ok,Commit());
            Assert.Equal(new[] { "Inventory.Changed: other mod" },health.Forgiven);
            Assert.Empty(health.Faults);
            Assert.Equal(chest.Save(),saved);
            Assert.Equal(1,chest.FollowUps);
            Assert.Equal(ItemResult.AlreadyCommitted,Commit());
            first.Equipped = false;
            Assert.Equal(ItemResult.Ok,chest.Capture(rule,first,out item));
            Assert.Equal("done",item.Value);

            Assert.False(chest.Merge(first,second));
            Assert.False(chest.TryEquip(first,"right"));
            Assert.False(chest.Upgrade(first));
            Assert.Equal(new[] { "merge","equip" },asked);
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),item,"next"));
            Assert.Single(health.Forgiven);
            Assert.Equal(2,chest.FollowUps);
        }

        [Fact]
        public void AListenerThatThrowsDoesNotKeepTheOthersFromRunning()
        {
            var health = new Provider();
            kit.Session.Health = health;
            var told = new List<string>();
            void Broken() => throw new InvalidOperationException("other mod");
            bag.Listeners = () => told.Add("first");
            bag.Listeners += Broken;
            bag.Listeners += () => told.Add("last");
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),weapon,"done"));
            Assert.Equal(new[] { "first","first","last" },told);
            Assert.Equal(1,bag.FollowUps);
            Assert.Empty(health.Faults);
            Assert.Equal(2,health.Forgiven.Count);
            Assert.Contains(nameof(Broken),health.Forgiven[1]);
        }

        [Fact]
        public void ANoticeThatThrowsWithoutListenersIsOneFailedCall()
        {
            var health = new Provider();
            kit.Session.Health = health;
            bag.BeforeListeners = ThrowsOnce();
            Assert.Equal(ItemResult.Ok,kit.Session.Commit(Guid.NewGuid(),weapon,"done"));
            Assert.Single(health.Forgiven);
            Assert.Empty(health.Faults);
        }

        [Fact]
        public void OperationsRefuseACellOutsideTheGrid()
        {
            Assert.Null(bag.Add(1));
            Assert.Equal(2,bag.Stacks.Count);
            Assert.All(bag.Stacks,s => Assert.InRange(s.Position,0,bag.Capacity - 1));

            var roomy = kit.Bag(3);
            var stack = roomy.Add(3);
            roomy.SuggestedCell = 3;
            Assert.Null(roomy.Add(1));
            Assert.Null(roomy.Split(stack,1));
            Assert.False(roomy.Pickup(kit.Bag(1).Add(60)));
            var other = kit.Bag(1).Add(1);
            Assert.False(kit.Bag(1).Transfer(other,roomy));
            Assert.Single(roomy.Stacks);
            Assert.Equal(3,stack.Count);
        }
    }
}
