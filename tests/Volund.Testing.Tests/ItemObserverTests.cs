using Volund.Control;

namespace Volund.Testing.Tests
{
    public class ItemObserverTests
    {
        private sealed class Thing
        {
            internal readonly string Name;
            internal string Slot;
            internal string Grid = "0,0";
            internal readonly Dictionary<string,string> Data = new();
            internal Thing(string name) => Name = name;
        }

        private readonly ItemSession session = new ItemsKit().Session;
        private readonly ItemObserver observer = new();
        private readonly List<Thing> bag = new();
        private readonly List<string> heard = new();
        private readonly Dictionary<Guid,string> names = new();

        private ItemRecord Register(string name, int version = 1, Action<ItemEvent> then = null)
        {
            Assert.Equal(ItemResult.Ok, session.Register(new Source("mod", name), version, out var schema, events: e =>
            {
                heard.Add($"{name}: {e.Kind} {names[e.Identity]} {e.Value} {e.Slot}");
                then?.Invoke(e);
            }));
            return schema;
        }

        private Thing Put(string name, string slot = null, params string[] records)
        {
            var thing = new Thing(name) { Slot = slot };
            names[session.Identify(thing)] = name;
            foreach (string record in records) Write(thing, record, record + "1");
            bag.Add(thing);
            return thing;
        }

        private static string Key(string record) => "volund.item/mod/" + record;
        private static void Write(Thing thing, string record, string value, int version = 1) => thing.Data[Key(record)] = version + ":" + value;
        private static void Erase(Thing thing, string record) => thing.Data.Remove(Key(record));

        private string[] Look()
        {
            heard.Clear();
            if (observer.Wanted(session))
                observer.Observe(session, bag.Select(t => new ObservedItem(t, t.Slot, t.Grid, t.Data)));
            return heard.ToArray();
        }

        [Fact]
        public void AnAddedRecordEntersForItsOwnSchema()
        {
            Register("a"); Register("b"); Register("c");
            var item = Put("sword", null, "a", "c");
            Look();
            Write(item, "b", "new");
            Assert.Equal(new[] { "b: Entered sword new 0,0" }, Look());
            Assert.Empty(Look());
        }

        [Fact]
        public void AnAddedRecordOnAWornItemIsEquippedToo()
        {
            Register("a"); Register("b"); Register("c");
            var item = Put("sword", "right", "a", "c");
            Look();
            Write(item, "b", "new");
            Assert.Equal(new[] { "b: Entered sword new 0,0", "b: Equipped sword new right" }, Look());
        }

        [Fact]
        public void ARemovedRecordLeavesWithItsOldPayloadAndPlace()
        {
            Register("a"); Register("b"); Register("c");
            var item = Put("sword", null, "a", "b", "c");
            Look();
            Erase(item, "b");
            item.Grid = "3,1";
            Assert.Equal(new[] { "b: Left sword b1 0,0" }, Look());
            Assert.Empty(Look());
        }

        [Theory]
        [InlineData("right")]
        [InlineData(null)]
        public void ARemovedRecordOfAWornItemIsUnequippedToo(string slot)
        {
            Register("a"); Register("b");
            var item = Put("sword", "right", "a", "b");
            Look();
            Erase(item, "b");
            item.Slot = slot;
            var expected = new List<string> { "b: Left sword b1 0,0", "b: Unequipped sword b1 right" };
            if (slot == null) expected.Insert(1, "a: Unequipped sword a1 right");
            Assert.Equal(expected, Look());
        }

        [Fact]
        public void OneEditCanTakeOneRecordAndGiveAnother()
        {
            Register("a"); Register("b"); Register("c");
            var item = Put("sword", "right", "a", "b");
            Look();
            Erase(item, "a");
            Write(item, "c", "new");
            Assert.Equal(new[]
            {
                "a: Left sword a1 0,0", "a: Unequipped sword a1 right", "c: Entered sword new 0,0", "c: Equipped sword new right"
            }, Look());
        }

        [Fact]
        public void AKeptRecordHearsOnlyAChangeOfSlot()
        {
            Register("a"); Register("b");
            var item = Put("sword", "right", "a", "b");
            Look();
            Write(item, "a", "a2");
            item.Grid = "5,0";
            Assert.Empty(Look());
            item.Slot = "left";
            Assert.Equal(new[]
            {
                "a: Unequipped sword a2 right", "b: Unequipped sword b1 right", "a: Equipped sword a2 left", "b: Equipped sword b1 left"
            }, Look());
            item.Slot = null;
            Assert.Equal(new[] { "a: Unequipped sword a2 left", "b: Unequipped sword b1 left" }, Look());
        }

        [Fact]
        public void EachEventGoesToEverySchemaBeforeTheNextAndLossesComeFirst()
        {
            Register("a"); Register("b");
            var gone = Put("sword", "right", "a", "b");
            var stays = Put("cape", "shoulder", "a");
            Look();
            bag.Remove(gone);
            Erase(stays, "a");
            Write(stays, "b", "new");
            Put("shield", "left", "a", "b");
            Assert.Equal(new[]
            {
                "a: Left sword a1 0,0", "b: Left sword b1 0,0", "a: Unequipped sword a1 right", "b: Unequipped sword b1 right",
                "a: Left cape a1 0,0", "a: Unequipped cape a1 shoulder",
                "b: Entered cape new 0,0", "b: Equipped cape new shoulder",
                "a: Entered shield a1 0,0", "b: Entered shield b1 0,0", "a: Equipped shield a1 left", "b: Equipped shield b1 left"
            }, Look());
        }

        [Fact]
        public void ARecordOfAnotherVersionGivesNoEventUntilItCanBeRead()
        {
            Register("a"); Register("b");
            var item = Put("sword", "right", "a");
            Write(item, "b", "future", version: 2);
            Assert.Equal(new[] { "a: Entered sword a1 0,0", "a: Equipped sword a1 right" }, Look());
            item.Slot = null;
            Assert.Equal(new[] { "a: Unequipped sword a1 right" }, Look());
            Erase(item, "b");
            Assert.Empty(Look());
            Write(item, "b", "future", version: 2);
            Assert.Empty(Look());
            Write(item, "b", "known");
            Assert.Equal(new[] { "b: Entered sword known 0,0" }, Look());
            Write(item, "b", "future", version: 2);
            Assert.Equal(new[] { "b: Left sword known 0,0" }, Look());
        }

        [Fact]
        public void ALaterSchemaHearsWhatIsAlreadyInTheBag()
        {
            Register("a");
            Put("sword", "right", "a", "b");
            Put("cape", null, "b");
            Assert.Equal(2, Look().Length);
            Register("b");
            Assert.Equal(new[] { "b: Entered sword b1 0,0", "b: Equipped sword b1 right", "b: Entered cape b1 0,0" }, Look());
            Assert.Empty(Look());
        }

        [Fact]
        public void ALaterSchemaHearsNothingOfWhatLeftBeforeIt()
        {
            Register("a");
            Put("sword", "right", "a", "b");
            Look();
            Register("b");
            bag.Clear();
            Assert.Equal(new[] { "a: Left sword a1 0,0", "a: Unequipped sword a1 right" }, Look());
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public void ASchemaRegisteredAgainHearsNothingNew(int version)
        {
            Register("a");
            var first = Register("b");
            var item = Put("sword", "right", "a", "b");
            Look();
            first.Dispose();
            Register("b", version);
            Assert.Empty(Look());
            Erase(item, "b");
            Assert.Equal(version == 1 ? new[] { "b: Left sword b1 0,0", "b: Unequipped sword b1 right" } : Array.Empty<string>(), Look());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ASchemaRegisteredAgainLaterHearsTheBagAnew(bool another)
        {
            if (another) Register("a");
            var first = Register("b");
            Put("sword", null, "b");
            Put("cape", null, "b");
            Assert.Equal(2, Look().Length);
            first.Dispose();
            Assert.Empty(Look());
            bag.RemoveAt(1);
            Register("b");
            Assert.Equal(new[] { "b: Entered sword b1 0,0" }, Look());
        }

        [Fact]
        public void ACallbackCanDisposeItsOwnSchema()
        {
            Register("a");
            ItemRecord second = null;
            second = Register("b", then: _ => second.Dispose());
            Register("c");
            var item = Put("sword", "right", "a");
            Look();
            Write(item, "b", "new");
            Write(item, "c", "new");
            Assert.Equal(new[] { "b: Entered sword new 0,0", "c: Entered sword new 0,0", "c: Equipped sword new right" }, Look());
            Erase(item, "b");
            Assert.Empty(Look());
        }

        [Fact]
        public void ACallbackCanDisposeTheNextSchema()
        {
            ItemRecord next = null;
            Register("a", then: _ => next.Dispose());
            next = Register("b");
            Register("c");
            Put("sword", "right", "a", "b", "c");
            Assert.Equal(new[]
            {
                "a: Entered sword a1 0,0", "c: Entered sword c1 0,0", "a: Equipped sword a1 right", "c: Equipped sword c1 right"
            }, Look());
        }

        [Fact]
        public void ACallbackCanTurnTheSessionOff()
        {
            Register("a", then: _ => session.Enabled = false);
            Register("b");
            Put("sword", "right", "a", "b");
            Put("cape", null, "b");
            Assert.Equal(new[] { "a: Entered sword a1 0,0" }, Look());
        }

        private static readonly (bool There, bool Recorded, string Slot)[] States =
        {
            (false, false, null), (true, false, null), (true, false, "right"),
            (true, true, null), (true, true, "right"), (true, true, "left")
        };

        [Fact]
        public void OneSchemaHearsExactlyWhatItHeardIn074()
        {
            Register("a");
            var things = new[] { Put("sword"), Put("cape") };
            var before = new Dictionary<Guid,ObservedItem>();
            int compared = 0;
            void Compare(int first, int second)
            {
                bag.Clear();
                foreach (var (thing, state) in things.Zip(new[] { States[first], States[second] }))
                {
                    Erase(thing, "a");
                    if (state.Recorded) Write(thing, "a", "v" + compared);
                    thing.Slot = state.Slot;
                    thing.Grid = $"{first},{second}";
                    if (state.There) bag.Add(thing);
                }
                heard.Clear();
                Previous(before, bag);
                var expected = heard.ToArray();
                Assert.Equal(expected, Look());
                compared++;
            }
            for (int from = 0; from < States.Length * States.Length; from++)
                for (int to = 0; to < States.Length * States.Length; to++)
                {
                    Compare(from / States.Length, from % States.Length);
                    Compare(to / States.Length, to % States.Length);
                }
            Assert.Equal(2592, compared);
        }

        private void Previous(Dictionary<Guid,ObservedItem> seen, List<Thing> now)
        {
            var old = new Dictionary<Guid,ObservedItem>(seen);
            seen.Clear();
            foreach (var t in now.Where(t => t.Data.Keys.Any(session.Records.ContainsKey)))
                seen[session.Identify(t)] = new ObservedItem(t, t.Slot, t.Grid, new Dictionary<string,string>(t.Data));
            foreach (var (id, before) in old)
            {
                seen.TryGetValue(id, out var after);
                if (after == null) session.Notify(ItemEventKind.Left, before.Item, before.Data, before.Grid);
                if (before.Slot != null && after?.Slot != before.Slot) session.Notify(ItemEventKind.Unequipped, before.Item, before.Data, before.Slot);
            }
            foreach (var (id, after) in seen)
            {
                old.TryGetValue(id, out var before);
                if (before == null) session.Notify(ItemEventKind.Entered, after.Item, after.Data, after.Grid);
                if (after.Slot != null && before?.Slot != after.Slot) session.Notify(ItemEventKind.Equipped, after.Item, after.Data, after.Slot);
            }
        }
    }
}
