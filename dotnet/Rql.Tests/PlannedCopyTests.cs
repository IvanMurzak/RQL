using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// A write into a copy (copy-on-read member, value type) is refused while it is planned when the member that gets the changed copy
    /// back refuses it (spec §13): a dry run says what the real run says.
    /// </summary>
    public class PlannedCopyTests
    {
        public struct Range { public int Min; public int Max; public int[] Marks; }

        public sealed class Node { public int Value = 1; }

        public sealed class Holder { public Range Range { get; set; } = new Range { Min = 0, Max = 1 }; }

        /// <summary>A struct whose property changes the object it refers to.</summary>
        public struct Handle
        {
            private readonly Node _node;
            public Handle(Node node) { _node = node; }
            public int Value { get => _node.Value; set => _node.Value = value; }
        }

        /// <summary>A struct that is a list: its items are in an array that every copy of it shares.</summary>
        public struct Wrapper : IList<int>, IList
        {
            private readonly int[] _items;
            public Wrapper(params int[] items) { _items = items; }
            public int this[int i] { get => _items[i]; set => _items[i] = value; }
            object? IList.this[int i] { get => _items[i]; set => _items[i] = (int)value!; }
            public int Count => _items.Length;
            public bool IsReadOnly => false;
            public bool IsFixedSize => true;
            public bool IsSynchronized => false;
            public object SyncRoot => _items;
            public IEnumerator<int> GetEnumerator() => ((IEnumerable<int>)_items).GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
            public bool Contains(int item) => IndexOf(item) >= 0;
            public bool Contains(object? value) => value is int i && Contains(i);
            public int IndexOf(int item) => System.Array.IndexOf(_items, item);
            public int IndexOf(object? value) => value is int i ? IndexOf(i) : -1;
            public void CopyTo(int[] array, int index) => _items.CopyTo(array, index);
            public void CopyTo(Array array, int index) => _items.CopyTo(array, index);
            public void Add(int item) => throw new NotSupportedException();
            public int Add(object? value) => throw new NotSupportedException();
            public void Insert(int index, int item) => throw new NotSupportedException();
            public void Insert(int index, object? value) => throw new NotSupportedException();
            public bool Remove(int item) => throw new NotSupportedException();
            public void Remove(object? value) => throw new NotSupportedException();
            public void RemoveAt(int index) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
        }

        public struct Outer { public Range Inner; public List<int> Open; }

        public sealed class Host
        {
            public string Name { get; set; } = "h";
            public List<string?> Stored = new List<string?> { "a", "b" };
            public Range[] StoredRanges = { new Range { Min = 0, Max = 1 }, new Range { Min = 5, Max = 9, Marks = new[] { 6, 7 } } };
            public Range StoredRange = new Range { Min = 0, Max = 1 };
            public Node[] StoredNodes = { new Node() };
            public Holder[] StoredHolders = { new Holder() };
            public Node Shared = new Node();
            public Handle Handle;
            public Outer Outer = new Outer { Inner = new Range { Min = 0, Max = 1 }, Open = new List<int> { 1 } };
            public Outer[] Outers = { new Outer { Inner = new Range { Min = 0, Max = 1 } } };
            public Outer[] SameOuters => Outers;
            public Wrapper Array = new Wrapper(1, 2);
            public List<int> Live = new List<int> { 1 };
            public Host() { Handle = new Handle(Shared); }
        }

        private sealed class OuterAdapter : RqlTypeAdapter<Outer>
        {
            // A list is changed in place: its member is not assigned, so not asked.
            protected override void Members(MemberTable<Outer> m) =>
                m.Wrap<Range>("Inner", validate: (o, v) => HostAdapter.Bad(v)).Wrap<List<int>>("Open", validate: (o, v) => "never assigned");
        }

        private sealed class HolderAdapter : RqlTypeAdapter<Holder>
        {
            protected override void Members(MemberTable<Holder> m) => m.Wrap<Range>("Range", validate: (h, v) => HostAdapter.Bad(v));
        }

        private sealed class HostAdapter : RqlTypeAdapter<Host>
        {
            internal static string? Bad(Range r) => r.Min > r.Max ? $"{r.Min} > {r.Max}" : r.Marks != null && r.Marks.Any(m => m < 0) ? "a mark below 0" : null;

            // The setters check too, like a host whose setter throws: they say what the real run does.
            private static void Check(string? reason) { if (reason != null) throw new ArgumentException(reason); }

            private static string? Bad(List<string?> items) => items.IndexOf(null) is var i && i >= 0 ? $"[{i}] is empty" : null;

            protected override void Members(MemberTable<Host> m) =>
                m.Hide("Stored", "StoredRanges", "StoredRange", "StoredNodes", "StoredHolders", "Shared")
                 .Add("Items", h => h.Stored.ToList(), (h, v) => { Check(Bad(v)); h.Stored = v; }, (h, v) => Bad(v))
                 .Add("Ranges", h => h.StoredRanges.ToArray(), (h, v) => { foreach (var r in v) Check(Bad(r)); h.StoredRanges = v; },
                     (h, v) => v.Select(Bad).FirstOrDefault(r => r != null))
                 .Add("Range", h => h.StoredRange, (h, v) => { Check(Bad(v)); h.StoredRange = v; }, (h, v) => Bad(v))
                 .Add("Nodes", h => h.StoredNodes.ToArray(), (h, v) => { Check(v.Any(n => n.Value < 0) ? "negative" : null); h.StoredNodes = v; },
                     (h, v) => v.Any(n => n.Value < 0) ? "negative" : null)
                 .Add("Holders", h => h.StoredHolders.ToArray(), (h, v) => h.StoredHolders = v)
                 .Wrap<Handle>("Handle", validate: (h, v) => v.Value > 100 ? "too big" : null)
                 .Add("SameRange", h => h.StoredRange, (h, v) => h.StoredRange = v, (h, v) => Bad(v))
                 .Wrap<Wrapper>("Array", validate: (h, v) => null)
                 .Wrap<List<int>>("Live", validate: (h, v) => null)
                 .CopyOnRead("Items", "Ranges", "Nodes", "Holders", "Live");
        }

        private static (Host host, QueryResult result) Run(string set, bool dryRun)
        {
            var host = new Host();
            var e = new RqlEngine().AddSource("h", () => host).AddAdapter(new HostAdapter()).AddAdapter(new OuterAdapter()).AddAdapter(new HolderAdapter());
            e.Mutations.Enabled = true;
            return (host, e.Execute("h | set " + set, options: new QueryOptions { AllowMutation = true, DryRun = dryRun }));
        }

        [Theory]
        [InlineData("Items[0] = null", "[0] is empty")]
        [InlineData("Items[-1] = null", "[1] is empty")]
        [InlineData("Items[0] = \"x\", Items[1] = null", "[1] is empty")]
        [InlineData("Ranges[0].Min = 2", "2 > 1")]
        [InlineData("Range.Min = 2", "2 > 1")]
        [InlineData("Range = {Min: 1, Max: 3}, Range.Min = 4", "4 > 3")]
        [InlineData("Range.Max = 3, Range.Min = 4", "4 > 3")]
        [InlineData("Outer.Inner.Min = 2", "2 > 1")]
        [InlineData("Outer = {Inner: {Min: 0, Max: 3}}, Outer.Inner.Min = 4", "4 > 3")]
        [InlineData("Outers[0].Inner.Max = 3, SameOuters[0].Inner.Min = 4", "4 > 3")]
        [InlineData("Holders[0].Range.Min = 2", "2 > 1")]
        public void TheMemberRefusesItsChangedCopyBeforeAnyWrite(string set, string reason)
        {
            foreach (var dryRun in new[] { true, false })
            {
                var (host, r) = Run("Name = \"new\", " + set, dryRun);
                Assert.False(r.Ok, r.ToJson(includeStats: false));
                Assert.Equal("invalid-value", r.Diagnostics[0].Code);
                Assert.EndsWith(reason, r.Diagnostics[0].Message);
                Assert.Equal("h", host.Name);
                Assert.Equal(new[] { "a", "b" }, host.Stored);
                Assert.Equal((0, 1), (host.StoredRanges[0].Min, host.StoredRanges[0].Max));
                Assert.Equal(6, host.StoredRanges[1].Marks[0]);
                Assert.Equal((0, 1), (host.StoredRange.Min, host.StoredRange.Max));
            }
        }

        /// <summary>Each write is checked with the ones before it: alone, the last of these would be refused.</summary>
        [Theory]
        [InlineData("Items[0] = \"x\", Items[1] = \"y\"", 2)]
        [InlineData("Ranges[0].Max = 9, Ranges[0].Min = 5", 2)]
        [InlineData("Range.Max = 9, Range.Min = 5", 2)]
        [InlineData("Range = {Min: 1, Max: 9}, Range.Min = 5", 2)]
        [InlineData("Ranges[1].Marks[0] = 8, Ranges[1].Marks[1] = 9", 2)]
        [InlineData("Outer = {Inner: {Min: 0, Max: 9}}, Outer.Inner.Min = 5", 2)]
        [InlineData("Outers[0] = {Inner: {Min: 0, Max: 9}}, Outers[0].Inner.Min = 5", 2)]
        [InlineData("Outers[0].Inner.Max = 9, SameOuters[0].Inner.Min = 5", 2)]
        [InlineData("Holders[0].Range.Max = 9, Holders[0].Range.Min = 5", 2)]
        [InlineData("Outer.Open[0] = 5", 1)]
        [InlineData("Handle.Value = 7", 1)]
        public void WritesThatTheHostTakesAreTaken(string set, int changes)
        {
            foreach (var dryRun in new[] { true, false })
            {
                var (_, r) = Run(set, dryRun);
                Assert.True(r.Ok, r.ToJson(includeStats: false));
                Assert.Equal(changes, r.Rows!.Count);
            }
        }

        [Fact]
        public void ADryRunChangesNothing()
        {
            var (host, r) = Run("Items[0] = \"x\", Ranges[1].Marks[0] = 8, Range.Max = 5, Nodes[0].Value = 5, Handle.Value = 7, Outer.Inner.Max = 5", dryRun: true);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(new[] { "a", "b" }, host.Stored);
            Assert.Equal(6, host.StoredRanges[1].Marks[0]);
            Assert.Equal(1, host.StoredRange.Max);
            Assert.Equal(1, host.StoredNodes[0].Value);
            Assert.Equal(1, host.Shared.Value);
            Assert.Equal(1, host.Outer.Inner.Max);
        }

        /// <summary>
        /// An object or a list in the copy may be the host's own, and a setter may change more than the copy: none is used to ask,
        /// so the write itself is refused and everything is put back.
        /// </summary>
        [Theory]
        [InlineData("Nodes[0].Value = -1", "negative")]
        [InlineData("Ranges[1].Marks[0] = -1", "a mark below 0")]
        [InlineData("Ranges[1].Marks[0] = 8, Ranges[1].Max = 3", "5 > 3")]
        [InlineData("Handle.Value = 101", "too big")]
        public void WhatPlanningCannotTryIsCheckedByTheWrite(string set, string reason)
        {
            Assert.True(Run(set, dryRun: true).result.Ok);
            var (host, r) = Run("Name = \"new\", " + set, dryRun: false);
            Assert.Equal("coercion-failed", r.Diagnostics[0].Code);
            Assert.Contains($"failed ({reason})", r.Diagnostics[0].Message);
            Assert.Equal("h", host.Name);
            Assert.Equal(1, host.StoredNodes[0].Value);
            Assert.Equal(6, host.StoredRanges[1].Marks[0]);
            Assert.Equal(9, host.StoredRanges[1].Max);
            Assert.Equal(1, host.Shared.Value);
        }

        /// <summary>The items of a struct list are the host's, and so is what a getter gives twice, whatever its member says.</summary>
        [Theory]
        [InlineData("Array[0] = 7")]
        [InlineData("Live[0] = 7")]
        public void WhatIsNoCopyIsNotChangedByADryRun(string set)
        {
            var (host, r) = Run(set, dryRun: true);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(1, host.Array[0]);
            Assert.Equal(1, host.Live[0]);
            Assert.True(Run(set, dryRun: false).result.Ok);
        }

        /// <summary>As for every validation, only the writes into the same copy are seen.</summary>
        [Fact]
        public void AnotherMemberIsSeenAsItWasBeforeTheSet()
        {
            foreach (var dryRun in new[] { true, false })
                Assert.Equal("invalid-value", Run("Range.Max = 9, SameRange.Min = 5", dryRun).result.Diagnostics[0].Code);
        }

        /// <summary>The planned change does not leak into what the host's batch check and hooks are shown.</summary>
        [Fact]
        public void HostsSeeTheOldAndTheNewValue()
        {
            var host = new Host();
            var e = new RqlEngine().AddSource("h", () => host).AddAdapter(new HostAdapter()).AddAdapter(new OuterAdapter()).AddAdapter(new HolderAdapter());
            e.Mutations.Enabled = true;
            var seen = new List<MutationRecord>();
            e.Mutations.ValidateBatch = records => { seen.AddRange(records); return null; };
            var r = e.Execute("h | set Range = {Min: 1, Max: 9}, Range.Min = 5", options: new QueryOptions { AllowMutation = true, DryRun = true });
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(1, ((Range)seen[0].New!).Min);
            Assert.Equal(0, ((Range)seen[0].Old!).Min);
        }
    }
}
