using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>Spec §6, §10 "Reading collections": an endless, huge, slow or throwing collection never hangs or crashes (ADR-0016).</summary>
    public class ReadingCollectionsTests
    {
        public class Endless : IEnumerable<int>
        {
            public int Read { get; private set; }
            public IEnumerator<int> GetEnumerator() { for (int i = 0; ; i++) { Read++; yield return i; } }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public class EndlessMap : IReadOnlyDictionary<string, int>
        {
            public int this[string key] => 1;
            public IEnumerable<string> Keys => throw new NotSupportedException();
            public IEnumerable<int> Values => throw new NotSupportedException();
            public int Count => throw new NotSupportedException();
            public bool ContainsKey(string key) => false;
            public bool TryGetValue(string key, out int value) { value = 0; return false; }
            public IEnumerator<KeyValuePair<string, int>> GetEnumerator() { for (int i = 0; ; i++) yield return new KeyValuePair<string, int>("k" + i, i); }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>Says it has three elements and never ends.</summary>
        public class Lying : IReadOnlyCollection<int>
        {
            public int Count => 3;
            public IEnumerator<int> GetEnumerator() => new Endless().GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>A virtual list: int.MaxValue computed elements.</summary>
        public class Huge : IReadOnlyList<int>
        {
            public int Read { get; private set; }
            public int Count => int.MaxValue;
            public int this[int index] => index;
            public IEnumerator<int> GetEnumerator() { for (int i = 0; i < int.MaxValue; i++) { Read++; yield return i; } }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>Every element is a new endless list: the levels multiply.</summary>
        public class Tree : IEnumerable<Tree>
        {
            public IEnumerator<Tree> GetEnumerator() { while (true) yield return new Tree(); }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>The same with generic recurse's kind of children: objects.</summary>
        public class Endlessly { public IEnumerable<Endlessly> Children { get { while (true) yield return new Endlessly(); } } }

        public class BadObjects { public List<Holder> Good = new List<Holder> { new Holder() }; public IEnumerable<Holder> Bad => Throwing(1).Select(_ => new Holder()); }

        public class Box { public object? V; }

        public class Holder
        {
            public int Id = 1;
            public object? V;
            public int N = 5;
            public List<int> Copy = new List<int>();
        }

        private static IEnumerable<int> Throwing(int after)
        {
            for (int i = 0; i < after; i++) yield return i;
            throw new InvalidOperationException("boom");
        }

        private static IEnumerable<int> Slow()
        {
            for (int i = 0; ; i++) { Thread.Sleep(20); yield return i; }
        }

        private static RqlEngine Engine(object? v)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.Defaults.MaxVisited = 100_000; // keeps counting short; the default only takes longer
            e.Defaults.MaxFullResultBytes = 1; // results have the limits of one past its budget (ResultTests: within it)
            e.AddSource("h", () => new Holder { V = v });
            e.AddSource("s", () => v);
            return e;
        }

        private static readonly string Twenty = string.Join(",", Enumerable.Range(0, 20));
        private const string Failed = "{\"$error\":\"getter-threw\"}";

        // Written out: up to maxListItems elements and the number of the others, "?" where it is not known.
        public static IEnumerable<object[]> Cases => new (string name, Func<object> make, string json, string size)[]
        {
            ("endless", () => new Endless(), $"[{Twenty},\"…+?\"]", "?"),
            ("endless map", () => new EndlessMap(), "{" + string.Join(",", Enumerable.Range(0, 20).Select(i => $"\"k{i}\":{i}")) + ",\"…\":\"+?\"}", "?"),
            ("lying", () => new Lying(), $"[{Twenty},\"…+?\"]", "3"),
            ("huge", () => new Huge(), $"[{Twenty},\"…+{int.MaxValue - 20}\"]", $"{int.MaxValue}"),
            ("finite lazy", () => Enumerable.Range(0, 50).Where(_ => true), $"[{Twenty},\"…+30\"]", "50"),
            ("short lazy", () => Enumerable.Range(0, 3).Where(_ => true), "[0,1,2]", "3"),
            ("list", () => Enumerable.Range(0, 25).ToList(), $"[{Twenty},\"…+5\"]", "25"),
            ("map", () => Enumerable.Range(0, 21).ToDictionary(i => "k" + i), "{" + string.Join(",", Enumerable.Range(0, 20).Select(i => $"\"k{i}\":{i}")) + ",\"…\":\"+1\"}", "21"),
            ("throws at once", () => Throwing(0), Failed, "?"),
            ("throws later", () => Throwing(2), $"[0,1,{Failed}]", "?"),
            ("throws past the shown ones", () => Throwing(30), $"[{Twenty},{Failed}]", "?"),
            ("default immutable array", () => default(System.Collections.Immutable.ImmutableArray<int>), Failed, "?"),
        }.Select(c => new object[] { c.name, c.make, c.json, c.size });

        [Theory, MemberData(nameof(Cases))]
        public void Output(string name, Func<object> make, string json, string size)
        {
            var e = Engine(make());
            Assert.Equal((name, $"{{\"V\":{json}}}"), (name, InTime(() => Json(e.Present(new Box { V = make() }).Items![0]))));
            // Two in one result: an endless one must not add up, and does not change what a list shows.
            Assert.Equal((name, $"[{json},[1]]"), (name, InTime(() => Json(e.Present(new object[] { new object[] { make(), new[] { 1 } } }).Items![0]))));
            Assert.Equal((name, json), (name, InTime(() => Json(e.Execute("h | select V").Rows![0][0]))));
            // Not written out: the size only.
            var text = InTime(() => Json(e.Present(new Box { V = make() }, expand: 0).Items![0]));
            Assert.True(text.EndsWith($"[{size}]\"}}", StringComparison.Ordinal), name + ": " + text);
        }

        // One value of Present: its elements are the items; a total only when it is known.
        [Fact]
        public void PresentedSequences()
        {
            (int items, long? total, bool truncated, string codes, string header) Shape(object v, int timeout = 2000)
            {
                var e = Engine(null);
                e.Defaults.TimeoutMs = timeout;
                var r = InTime(() => e.Present(v));
                var lines = AgentFormat.Render(r, OutputFormat.Table).Split('\n');
                return (r.Items!.Count, r.Total, r.Truncated, string.Join(" ", r.Diagnostics.Select(d => d.Code)), lines.First(l => !l.StartsWith("warning", StringComparison.Ordinal)));
            }
            Assert.Equal((3, 3L, false, "", "3 results"), Shape(new[] { 1, 2, 3 }));
            Assert.Equal((3, 3L, false, "", "3 results"), Shape(Enumerable.Range(0, 3).Where(_ => true)));
            var big = Shape(Enumerable.Range(0, 60_000).Where(_ => true));
            Assert.Equal((60_000L, true, "output-truncated"), (big.total!.Value, big.truncated, big.codes));
            Assert.Equal($"{big.items} of 60000 (truncated; page with skip N | first M, or count)", big.header);
            var endless = Shape(new Endless());
            Assert.Equal(((long?)null, true, "output-truncated output-truncated"), (endless.total, endless.truncated, endless.codes));
            Assert.Equal($"{endless.items} of an unknown total (truncated)", endless.header);
            Assert.Equal((2, null, true, "getter-threw", "2 of an unknown total (truncated)"), Shape(Throwing(2)));
            var slow = Shape(Slow(), timeout: 300);
            Assert.True(slow.items > 0 && slow.total == null && slow.truncated && slow.codes == "output-truncated");
            Assert.Equal((long)int.MaxValue, Shape(new Huge()).total);
            Assert.Equal((1, null, false, "", "1 result"), Shape(new EndlessMap()));
            Assert.True(InTime(() => Json(Engine(null).Present(new Tree()).Items![0])).Length < 5_000_000);
        }

        // Queries: what is read to its end fails with the budget that stopped it, what needs a part only reads that part.
        [Theory]
        [InlineData("s | first 3 | select $", "0 1 2")]
        [InlineData("s | skip 5 | first 1 | select $", "5")]
        [InlineData("h | select V[2]", "2")]
        [InlineData("h | select V.any($ > 10)", "True")]
        [InlineData("h | select r = (V contains 7)", "True")]
        [InlineData("h | select r = (7 in V)", "True")]
        [InlineData("h | select r = (V == [1, 2])", "False")]
        [InlineData("h | select V.first($ > 2)", "3")]
        [InlineData("h | get V | first 2 | select $", "0 1")]
        [InlineData("s | count", "!budget-exceeded")]
        [InlineData("s | sum $", "!budget-exceeded")]
        [InlineData("s | sort $ | first 1", "!budget-exceeded")]
        [InlineData("s | describe", "!budget-exceeded")]
        [InlineData("h | select V.Count", "!budget-exceeded")]
        [InlineData("h | select V.count()", "!budget-exceeded")]
        [InlineData("h | select len(V)", "!budget-exceeded")]
        [InlineData("h | select V[-1]", "!budget-exceeded")]
        [InlineData("h | select V.any($ < 0)", "!budget-exceeded")]
        [InlineData("h | select r = (V contains -1)", "!budget-exceeded")]
        [InlineData("h | select r = (V == V.first() or V == h)", "!budget-exceeded|")]
        [InlineData("h | select append(V, 1)", "!budget-exceeded")]
        [InlineData("h | select r = (V * 2)", "!budget-exceeded")]
        [InlineData("h | select V.sum()", "!budget-exceeded")]
        [InlineData("h | distinct V", "!budget-exceeded")]
        [InlineData("h | group-by V", "!budget-exceeded")]
        [InlineData("h | set Copy = V", "!budget-exceeded")]
        public void EndlessInQueries(string query, string expected)
        {
            var e = Engine(new Endless());
            var r = InTime(() => e.Execute(query, options: new QueryOptions { AllowMutation = query.Contains("set") }));
            if (expected.EndsWith("|", StringComparison.Ordinal)) { Assert.DoesNotContain(r.Diagnostics, d => d.Code == "internal-error"); return; } // only: it ends
            var actual = !r.Ok ? "!" + r.Diagnostics[0].Code
                : string.Join(" ", r.Rows != null ? r.Rows.Select(row => row[0]!.ToString()) : r.Items!.Select(i => i!.ToString()));
            Assert.Equal((query, expected.ToLowerInvariant()), (query, actual.ToLowerInvariant()));
            if (!r.Ok) Assert.Contains(query.StartsWith("s", StringComparison.Ordinal) ? "visited more than 100000" : "more than 100000", r.Diagnostics[0].Message);
        }

        // A collection that throws: an error naming it when the query named it, the getter-threw warning when recurse found it.
        [Fact]
        public void ThrowingInQueries()
        {
            foreach (var query in new[] { "s", "h | get V", "h | select V.count()", "h | select r = (V contains 9)", "h | set Copy = V", "h | select V[-1]" })
            {
                var r = InTime(() => Engine(Throwing(2)).Execute(query, options: new QueryOptions { AllowMutation = query.Contains("set") }));
                Assert.Equal((query, false, "getter-threw"), (query, r.Ok, r.Diagnostics[0].Code));
                Assert.EndsWith("failed: InvalidOperationException: boom", r.Diagnostics[0].Message);
            }
            var e = Engine(null);
            e.AddSource("b", () => new BadObjects());
            var walked = InTime(() => e.Execute("b | recurse | select $type"));
            Assert.Equal((true, 3L), (walked.Ok, walked.Total));
            Assert.Contains("boom", walked.Diagnostics.Single(d => d.Code == "getter-threw").Message);
            Assert.Equal("budget-exceeded", InTime(() => Engine(new Endlessly()).Execute("s | recurse Children")).Diagnostics[0].Code);
            Assert.Equal("budget-exceeded", InTime(() => Engine(new Endlessly()).Execute("s | recurse")).Diagnostics[0].Code);
        }

        // ref() searches the sources by itself: an endless or throwing one ends there, the object behind another is found.
        [Fact]
        public void RefSearchIsBounded()
        {
            foreach (var bad in new object[] { new Endless(), Throwing(1), new EndlessMap(), new Endlessly().Children })
            {
                var r = InTime(() => Engine(bad).Execute("ref(\"Holder#1\") | select N"));
                Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
                Assert.Equal("5", r.Rows![0][0]!.ToString());
            }
        }

        [Fact]
        public void SlowOnesEndInTimeout()
        {
            var e = Engine(Slow());
            e.Defaults.TimeoutMs = 300;
            foreach (var query in new[] { "s | count", "h | select V.Count", "h | select r = (V contains -1)" })
                Assert.Equal((query, "timeout"), (query, InTime(() => e.Execute(query)).Diagnostics[0].Code));
            // The output has an allowance of its own: elements are shown, then it stops.
            Assert.EndsWith("\"…+?\"]", InTime(() => Json(e.Execute("h | select V").Rows![0][0])));
        }

        // Tool arguments: a value that reads an endless collection is refused, not awaited; outside a query the kernel is bounded too.
        [Fact]
        public void ValuesAndKernel()
        {
            var e = Engine(null);
            e.AddFunction("t.endless", _ => new Endless());
            Assert.False(InTime(() => e.TryEvaluateValue("t.endless()", typeof(List<int>), out _, out var why) || !why!.Contains("more than 100000")));
Assert.Equal("budget-exceeded", InTime(() => Assert.Throws<RqlException>(() => e.Types.ReadKernel.Equal(new Endless(), new Endless())).Code));
        }

        /// <summary>Three fresh ones each time: no list is long, 3^32 pairs.</summary>
        public class Branching : IEnumerable<Branching>
        {
            public IEnumerator<Branching> GetEnumerator() { for (int i = 0; i < 3; i++) yield return new Branching(); }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        // Small collections that nest multiply: the time bounds them all together, stored ones included.
        [Theory]
        [InlineData("h | distinct V")]
        [InlineData("h | group-by V")]
        [InlineData("h | select r = (V == W)")]
        public void NestedSmallOnesEndInTimeout(string query)
        {
            object Shared()
            {
                object v = new object[] { 1 };
                for (int i = 0; i < 30; i++) v = new[] { v, v };
                return v;
            }
            foreach (var make in new Func<object>[] { () => new Branching(), Shared })
            {
                var e = new RqlEngine();
                e.Defaults.TimeoutMs = 300;
                e.AddSource("h", () => new Pair { V = make(), W = make() });
                Assert.Equal((query, "timeout"), (query, InTime(() => e.Execute(query)).Diagnostics.FirstOrDefault()?.Code));
            }
        }

        public class Pair { public object? V; public object? W; }

        public class Growing
        {
            public static List<Growing>? All;
            public int Seen { get { All!.Add(new Growing()); return 1; } }
        }

        // A getter that changes the stored list being shown: shown as it was; streamed, it may grow.
        [Fact]
        public void ListsThatChangeWhileRead()
        {
            foreach (var collection in new Func<List<Growing>, object>[] { l => l, l => new System.Collections.ObjectModel.Collection<Growing>(l) })
            {
                Growing.All = new List<Growing> { new Growing(), new Growing() };
                var e = Engine(collection(Growing.All));
                Assert.True(InTime(() => e.Execute("h | get V | first 5 | select Seen")).Ok);
            }
            Growing.All = new List<Growing> { new Growing(), new Growing() };
            var shown = InTime(() => Engine(null).Present(Growing.All));
            Assert.Equal((2, 2L), (shown.Items!.Count, shown.Total));
            Growing.All = new List<Growing> { new Growing(), new Growing() };
            Assert.Equal($"{{\"V\":[{{\"Seen\":1}},{Failed}]}}", InTime(() => Data(Engine(null).Present(new Box { V = Growing.All }, 5).Items![0])));
        }

        public class OneShot : IEnumerable<int>
        {
            private readonly Queue<int> _left = new Queue<int>(new[] { 1, 2, 3 });
            public IEnumerator<int> GetEnumerator() { while (_left.Count > 0) yield return _left.Dequeue(); }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public class BadDispose : IEnumerable<int>, IEnumerator<int>
        {
            public IEnumerator<int> GetEnumerator() => this;
            IEnumerator IEnumerable.GetEnumerator() => this;
            private int _at;
            public int Current => _at;
            object IEnumerator.Current => _at;
            public bool MoveNext() => ++_at <= 2;
            public void Reset() { }
            public void Dispose() => throw new InvalidOperationException("dispose");
        }

        [Fact]
        public void OddEnumerators()
        {
            Assert.Equal("3", Json(Engine(new OneShot()).Execute("h | select V[-1]").Rows![0][0]));
            Assert.Equal("null", Json(Engine(new OneShot()).Execute("h | select V[-4]").Rows![0][0]));
            Assert.Equal("[1,2]", Json(Engine(null).Present(new Box { V = new BadDispose() }).Items![0]!["V"]));
            Assert.Equal("2", Json(Engine(new BadDispose()).Execute("h | select V.count()").Rows![0][0]));
            var offset = Array.CreateInstance(typeof(int), new[] { 3 }, new[] { 5 });
            offset.SetValue(7, 6);
            Assert.Equal("[[0,7,0],7,0,3]", "[" + string.Join(",", Engine(offset).Execute("h | select V V[1] V[-1] V.Count").Rows![0].Select(Json)) + "]");
        }

        private sealed class EndlessKeys : RqlTypeAdapter<Holder>
        {
            protected override void Members(MemberTable<Holder> m) =>
                m.Map("Vm", _ => new Endless().Select(i => "k" + i), (_, k) => 1);
        }

        [Fact]
        public void EndlessVirtualMap()
        {
            var e = Engine(null);
            e.AddAdapter(new EndlessKeys());
            var shown = InTime(() => Json(e.Execute("h | select Vm").Rows![0][0]));
            Assert.StartsWith("{\"k0\":1,", shown);
            Assert.EndsWith("\"…\":\"+?\"}", shown);
            Assert.True(InTime(() => e.Present(new Pair { V = new Holder() }, 3)).Ok);
        }

        // Nothing is read beyond what is needed.
        [Fact]
        public void ReadsOnlyWhatItNeeds()
        {
            var huge = new Huge();
            Engine(null).Present(new Box { V = huge });
            Assert.Equal(21, huge.Read);
            // Counting shares one allowance per result: many endless ones do not add up.
            var many = Enumerable.Range(0, 10).Select(_ => new Endless()).ToList();
            Engine(null).Present(new Box { V = many });
            Assert.InRange(many.Sum(m => m.Read), 100_000, 101_000);
            var endless = new Endless();
            Engine(endless).Execute("s | first 3");
            Assert.Equal(3, endless.Read);
        }
    }
}
