using System;
using System.Collections.Generic;
using System.Linq;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>A member the host denies is not changed in part either; one that only cannot be assigned still is (spec §8).</summary>
    public class DeniedMemberTests
    {
        public struct Bag { public List<int> Items; public int N; }
        public class Leaf { public int X { get; set; } public List<int> Own { get; } = new List<int> { 1 }; }
        public class Owner
        {
            public List<int> Open { get; } = new List<int> { 1, 2 };
            [RqlReadOnly] public List<int> List { get; set; } = new List<int> { 1, 2 };
            [RqlReadOnly] public int[] Array = { 1, 2 };
            [RqlReadOnly] public Dictionary<string, int> Map { get; } = new Dictionary<string, int> { ["k"] = 1 };
            [RqlReadOnly] public Dictionary<string, List<int>> Deep { get; } = new Dictionary<string, List<int>> { ["k"] = new List<int> { 1 } };
            [RqlReadOnly] public List<Leaf> Leaves { get; } = new List<Leaf> { new Leaf() };
            [RqlReadOnly] public Bag Held = new Bag { Items = new List<int> { 1 } };
            [RqlReadOnly] public Dictionary<string, Bag> Bags { get; } = new Dictionary<string, Bag> { ["k"] = new Bag { Items = new List<int> { 1 } } };
            public Bag Got => new Bag { Items = Open };
            [RqlReadOnly] public Leaf Leaf { get; } = new Leaf();
            public Dictionary<string, int> Props { get; } = new Dictionary<string, int> { ["k"] = 1 };
            public Dictionary<string, Leaf> Named { get; } = new Dictionary<string, Leaf> { ["k"] = new Leaf() };
        }

        private static RqlEngine Engine(Owner o)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            return e;
        }

        [Theory]
        [InlineData("set List[0] = 5")]
        [InlineData("set List[-1] = 5")]
        [InlineData("set $[\"List\"][0] = 5")]
        [InlineData("set Array[0] = 5")]
        [InlineData("set Map[\"k\"] = 5")]
        [InlineData("set Map[\"new\"] = 5")]
        [InlineData("set Map.k = 5")]
        [InlineData("set Deep[\"k\"] = [5]")]
        [InlineData("set Deep[\"k\"][0] = 5")]
        [InlineData("set Leaves[0] = null")]
        [InlineData("set Held.N = 5")]
        [InlineData("set Held.Items[0] = 5")]
        [InlineData("set Bags[\"k\"].N = 5")]
        [InlineData("set Bags[\"k\"].Items[0] = 5")]
        [InlineData("get Map | set Value = 5")]
        [InlineData("get Deep | set Value[0] = 5")]
        [InlineData("set Open[0] = 5, Map[\"k\"] = 5")]
        public void ByAttribute(string set)
        {
            var o = new Owner();
            var r = Engine(o).Mutate("o | " + set);
            Assert.Equal("readonly-member", r.Diagnostics[0].Code);
            Assert.Equal((1, 1, 1, 1, 1, 0, 1, 1), (o.Open[0], o.List[0], o.Array[0], o.Map["k"], o.Deep["k"][0], o.Held.N, o.Held.Items[0], o.Bags["k"].Items[0]));
            Assert.Single(o.Map);
            Assert.NotNull(o.Leaves[0]);
        }

        // What only cannot be assigned, and objects that a denied member names.
        [Theory]
        [InlineData("set Open[0] = 5")]
        [InlineData("set Props[\"new\"] = 5")]
        [InlineData("set Got.Items[0] = 5")]
        [InlineData("set Leaf.X = 5")]
        [InlineData("set Leaf.Own[0] = 5")]
        [InlineData("set Leaves[0].X = 5")]
        [InlineData("set Leaves[0].Own[0] = 5")]
        [InlineData("get Props | set Value = 5")]
        [InlineData("set Named[\"k\"].X = 5")]
        public void NotDenied(string set)
        {
            var r = Engine(new Owner()).Mutate("o | " + set);
            Assert.True(r.Ok, string.Join("; ", r.Diagnostics.Select(d => d.Message)));
        }

        [Fact]
        public void ByTheHost()
        {
            foreach (var member in new[] { "Open", "Props", "Got" })
                foreach (var denied in new[] { true, false })
                {
                    var o = new Owner();
                    var e = Engine(o);
                    e.Mutations.CanWrite = (_, m) => !denied || m.Name != member;
                    var set = member == "Open" ? "set Open[0] = 5" : member == "Props" ? "set Props[\"k\"] = 5" : "set Got.Items[0] = 5";
                    var r = e.Mutate("o | " + set);
                    Assert.Equal(denied ? "permission-denied" : null, r.Diagnostics.FirstOrDefault()?.Code);

                    o = new Owner();
                    e = Engine(o);
                    e.AddAdapter(new Denies(denied ? member : "Leaf"));
                    Assert.Equal(denied ? "readonly-member" : null, e.Mutate("o | " + set).Diagnostics.FirstOrDefault()?.Code);
                }
        }

        private sealed class Denies : RqlTypeAdapter
        {
            private readonly string _member;
            public Denies(string member) : base(typeof(Owner)) { _member = member; }
            public override void ConfigureMembers(MemberTable table)
            {
                table.ReadOnly(_member);
                table.AddMap<int>("View", _ => new[] { "k" }, (_, _) => 1, (_, _, _) => throw new InvalidOperationException("written"));
                table.ReadOnly("View");
            }
        }

        [Fact]
        public void AMapOfAnAdapter()
        {
            var e = Engine(new Owner());
            e.AddAdapter(new Denies("Leaf"));
            Assert.Equal("readonly-member", e.Mutate("o | set View[\"k\"] = 5").Diagnostics[0].Code);
            Assert.Equal("readonly-member", e.Mutate("o | get View | set Value = 5").Diagnostics[0].Code);
        }
    }
}
