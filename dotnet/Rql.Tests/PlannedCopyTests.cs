using System;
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

        public sealed class Host
        {
            public string Name { get; set; } = "h";
            public List<string?> Stored = new List<string?> { "a", "b" };
            public Range[] StoredRanges = { new Range { Min = 0, Max = 1 }, new Range { Min = 5, Max = 9, Marks = new[] { 6, 7 } } };
            public Range StoredRange = new Range { Min = 0, Max = 1 };
            public Node[] StoredNodes = { new Node() };
        }

        private sealed class HostAdapter : RqlTypeAdapter<Host>
        {
            private static string? Bad(Range r) => r.Min > r.Max ? $"{r.Min} > {r.Max}" : r.Marks != null && r.Marks.Any(m => m < 0) ? "a mark below 0" : null;

            // The setters check too, like a host whose setter throws: they say what the real run does.
            private static void Check(string? reason) { if (reason != null) throw new ArgumentException(reason); }

            private static string? Bad(List<string?> items) => items.IndexOf(null) is var i && i >= 0 ? $"[{i}] is empty" : null;

            protected override void Members(MemberTable<Host> m) =>
                m.Hide("Stored", "StoredRanges", "StoredRange", "StoredNodes")
                 .Add("Items", h => h.Stored.ToList(), (h, v) => { Check(Bad(v)); h.Stored = v; }, (h, v) => Bad(v))
                 .Add("Ranges", h => h.StoredRanges.ToArray(), (h, v) => { foreach (var r in v) Check(Bad(r)); h.StoredRanges = v; },
                     (h, v) => v.Select(Bad).FirstOrDefault(r => r != null))
                 .Add("Range", h => h.StoredRange, (h, v) => { Check(Bad(v)); h.StoredRange = v; }, (h, v) => Bad(v))
                 .Add("Nodes", h => h.StoredNodes.ToArray(), (h, v) => { Check(v.Any(n => n.Value < 0) ? "negative" : null); h.StoredNodes = v; },
                     (h, v) => v.Any(n => n.Value < 0) ? "negative" : null)
                 .CopyOnRead("Items", "Ranges", "Nodes");
        }

        private static (Host host, QueryResult result) Run(string set, bool dryRun)
        {
            var host = new Host();
            var e = new RqlEngine().AddSource("h", () => host).AddAdapter(new HostAdapter());
            e.Mutations.Enabled = true;
            return (host, e.Execute("h | set " + set, options: new QueryOptions { AllowMutation = true, DryRun = dryRun }));
        }

        [Theory]
        [InlineData("Items[0] = null", "[0] is empty")]
        [InlineData("Items[-1] = null", "[1] is empty")]
        [InlineData("Items[0] = \"x\", Items[1] = null", "[1] is empty")]
        [InlineData("Ranges[0].Min = 2", "2 > 1")]
        [InlineData("Ranges[1].Marks[0] = -1", "a mark below 0")]
        [InlineData("Range.Min = 2", "2 > 1")]
        [InlineData("Range = {Min: 1, Max: 3}, Range.Min = 4", "4 > 3")]
        [InlineData("Range.Max = 3, Range.Min = 4", "4 > 3")]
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
            var (host, r) = Run("Items[0] = \"x\", Ranges[1].Marks[0] = 8, Range.Max = 5, Nodes[0].Value = 5", dryRun: true);
            Assert.True(r.Ok, r.ToJson(includeStats: false));
            Assert.Equal(new[] { "a", "b" }, host.Stored);
            Assert.Equal(6, host.StoredRanges[1].Marks[0]);
            Assert.Equal(1, host.StoredRange.Max);
            Assert.Equal(1, host.StoredNodes[0].Value);
        }

        /// <summary>An object in the copy may be the host's own: it is not changed to ask, so the write itself fails and is put back.</summary>
        [Fact]
        public void AChangeInsideAnObjectIsCheckedByTheWrite()
        {
            Assert.True(Run("Nodes[0].Value = -1", dryRun: true).result.Ok);
            var (host, r) = Run("Name = \"new\", Nodes[0].Value = -1", dryRun: false);
            Assert.Equal("coercion-failed", r.Diagnostics[0].Code);
            Assert.Equal("h", host.Name);
            Assert.Equal(1, host.StoredNodes[0].Value);
        }

        /// <summary>The planned change does not leak into what the host's batch check and hooks are shown.</summary>
        [Fact]
        public void HostsSeeTheOldAndTheNewValue()
        {
            var host = new Host();
            var e = new RqlEngine().AddSource("h", () => host).AddAdapter(new HostAdapter());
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
