using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using Rql.Execution;
using Rql.Parsing;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>What the parts of ADR-0016 to ADR-0021 do together: policies, rollback and budgets hold across all of them.</summary>
    public class BatchReviewTests
    {
        public class Base { public int Id { get; set; } public virtual int X { get; set; } }
        public class Open : Base { }
        public class Locked : Base { }
        public class Fixed : Base { [RqlReadOnly] public override int X { get; set; } }
        public class Holder
        {
            public Base? Cur { get; set; }
            public Base? Same => Cur;
            public int Boom { get => 0; set => throw new InvalidOperationException("boom"); }
            public IEnumerable<int>? Seq { get; set; }
            private int[] _slow = { 9, 9, 9 };
            public int[] Slow { get => _slow; set { Thread.Sleep(20); _slow = value; } }
            public Tree? T { get; set; }
            public JsonNode? Json { get; set; }
            public List<List<object>>? Lists { get; set; }
            public SetOnly? W { get; set; }
            public Bad? B { get; set; }
            public List<int> L { get; set; } = new List<int> { 1 };
        }
        public class SetOnly { public int Got; public int P { set => Got = value; } }
        public class Tree : List<Tree> { }
        public class Bad { public int N; }

        private static RqlEngine Engine(Holder h, params Base[] all)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("h", () => h);
            e.AddSource("all", () => all);
            return e;
        }

        // A parent assigned in the same set: what is written through it is another object than the one that was checked.
        [Theory]
        [InlineData("set Cur = ref(\"Locked#7\"), Cur.X = 5", "Locked")]
        [InlineData("set Cur = ref(\"Fixed#7\"), Cur.X = 5", "Fixed")]
        [InlineData("set Cur = ref(\"Locked#7\"), $[\"Cur\"].X = 5", "Locked")]
        [InlineData("set Cur = ref(\"Locked#7\"), Same.X = 5", "Locked")]
        [InlineData("set Cur = ref(\"Open#7\"), Cur.X = 5, Boom = 1", "Open")]
        public void WhatIsWrittenIsWhatWasChecked(string set, string type)
        {
            Base other = type == "Locked" ? new Locked() : type == "Fixed" ? new Fixed() : new Open();
            (other.Id, other.X) = (7, 100);
            var first = new Open { Id = 2, X = 1 };
            var h = new Holder { Cur = first };
            var e = Engine(h, first, other);
            e.Mutations.CanWrite = (t, m) => t != typeof(Locked) || m.Name != "X";
            foreach (var dry in new[] { true, false })
            {
                var r = e.Mutate("h | " + set, dry);
                Assert.True(!r.Ok || (dry && set.Contains("Same")), set); // an alias shows only when it is written
                Assert.Equal((1, 100), (first.X, other.X));
                Assert.Same(first, h.Cur);
            }
        }

        public struct Pos { public int X { get; set; } }
        public class Ob { public Pos P { get; set; } = new Pos { X = 9 }; public int Hp { get; set; } = 9; public List<int> L { get; set; } = new List<int> { 9 }; }
        public class LockOb : Ob { }
        public class Scene2 { public List<Ob> All { get; set; } = new List<Ob>(); public int Sel { get; set; } public Ob Cur => All[Sel]; public int Boom { get => 0; set => throw new InvalidOperationException("boom"); } public Dictionary<string, Ob> M { get; set; } = new Dictionary<string, Ob> { ["a"] = new Ob(), ["A"] = new Ob() }; }

        // Whatever lies between: a struct's copy, a list.
        [Theory, InlineData("Cur.Hp"), InlineData("Cur.P.X"), InlineData("Cur.L[0]")]
        public void WhatMovedIsCheckedAndPutBack(string path)
        {
            var s = new Scene2 { All = { new Ob { P = new Pos { X = 1 }, Hp = 1, L = { [0] = 1 } }, new Ob() } };
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("s", () => s);
            Assert.False(e.Mutate($"s | set Sel = 1, {path} = 5, Boom = 1").Ok);
            Assert.Equal("{\"P\":{\"X\":1},\"Hp\":1,\"L\":[1]} {\"P\":{\"X\":9},\"Hp\":9,\"L\":[9]} 0", $"{Json(e.Present(s.All[0]).Items![0])} {Json(e.Present(s.All[1]).Items![0])} {s.Sel}");
            if (path.EndsWith("]", StringComparison.Ordinal)) return; // elements have no policy of their own
            s.All[1] = new LockOb();
            e.Mutations.CanWrite = (t, m) => t != typeof(LockOb);
            Assert.False(e.Mutate($"s | set Sel = 1, {path} = 5").Ok);
            Assert.Equal((9, 9, 0), (s.All[1].P.X, s.All[1].Hp, s.Sel));
        }

        [Fact]
        public void SiblingsAreNoParts()
        {
            var s = new Scene2 { All = { new Ob(), new Ob() } };
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("s", () => s);
            foreach (var set in new[] { "All[0] = Cur, All[-1].Hp = 4", "M[\"a\"] = Cur, M[\"A\"].Hp = 3" }) Assert.Empty(e.Mutate("s | set " + set).Diagnostics);
            Assert.Equal("invalid-plan", e.Mutate("s | set All[1] = Cur, All[-1].Hp = 4").Diagnostics[0].Code);
        }

        public class Preset : Dictionary<string, int> { public Preset() { this["speed"] = 1; } }
        public class Generic { public List<List<List<List<List<List<List<int>>>>>>>? Deep { get; set; } }

        [Fact]
        public void WhatWorkedWorks()
        {
            var e = new RqlEngine();
            Assert.True(e.TryEvaluateValue("{speed: 5}", typeof(Preset), out var preset, out var error), error);
            Assert.Equal(5, ((Preset)preset!)["speed"]);
            Assert.True(e.TryEvaluateValue("{Deep: [[[[[[[1]]]]]]]}", typeof(Generic), out var deep, out error), error);
            Assert.Equal("{\"Deep\":[[[[[[[1]]]]]]]}", Json(e.Present(deep).Items![0]));
            var plan = RqlParser.Parse("s | where " + string.Concat(Enumerable.Repeat("not ", 29)) + "true");
            Assert.Equal(PlanCodec.Serialize(plan), PlanCodec.Serialize(PlanCodec.Deserialize(PlanCodec.Serialize(plan))));
        }

        [Theory, InlineData("W.P = 1, $[\"W\"] = t.o()"), InlineData("$[\"W\"].P = 1, W = t.o()"), InlineData("W.P = 1, W = t.o()")]
        public void AWriteOnlyMemberIsNotWrittenIntoAnother(string set)
        {
            var h = new Holder { W = new SetOnly() };
            var other = new SetOnly();
            var e = Engine(h);
            e.AddFunction("t.o", _ => other);
            Assert.Equal("invalid-plan", e.Mutate("h | set " + set).Diagnostics[0].Code);
            Assert.Equal((0, 0), (h.W.Got, other.Got));
        }

        private sealed class Throws : RqlTypeAdapter<Bad>
        {
            protected override JsonNode? Encode(Bad v, EncodeContext c) => v.N > 0 ? throw new InvalidOperationException("no") : JsonValue.Create(v.N);
            protected override bool? Equal(Bad v, object? other, RqlKernel kernel) => v.N > 0 ? throw new InvalidOperationException("no") : (bool?)null;
        }

        private static IEnumerable<int> Endless() { while (true) yield return 1; }
        private static IEnumerable<int> Failing() { yield return 1; throw new InvalidOperationException("no"); }

        // What was written is reported as written, however long it took and whatever its receipt shows.
        [Theory, InlineData("slow"), InlineData("endless"), InlineData("failing"), InlineData("encode")]
        public void AChangeThatWasMadeIsReported(string how)
        {
            var hs = Enumerable.Range(0, how == "slow" ? 40 : 1).Select(_ => new Holder { Seq = Endless(), B = new Bad() }).ToList();
            var e = Engine(hs[0]);
            e.AddAdapter(new Throws());
            e.AddSource("hs", () => hs);
            e.AddFunction("t.endless", _ => Endless());
            e.AddFunction("t.failing", _ => Failing());
            e.AddFunction("t.bad", _ => new Bad { N = 1 });
            int committed = 0;
            e.Mutations.Committed = _ => committed++;
            var set = how switch { "slow" => "Slow = [0, 1, 2]", "endless" => "Seq = t.endless()", "failing" => "Seq = t.failing()", _ => "B = t.bad()" };
            var r = InTime(() => e.Execute("hs | set " + set, new Budgets { TimeoutMs = 500, MaxMutationTargets = 100 }, new QueryOptions { AllowMutation = true }));
            Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
            Assert.Equal((hs.Count, 1), (r.Rows!.Count, committed));
            r.ToJson();
        }

        public class Maker { [RqlCallable] public Made Make() { Count++; return new Made(); } public int Count; }
        public class Made { }
        private sealed class Nameless : RqlTypeAdapter<Made>
        {
            protected override string? Id(Made v) => throw new InvalidOperationException("no id");
        }

        [Fact]
        public void CallsThatWereMadeAreReported()
        {
            var m = new Maker();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddAdapter(new Nameless());
            e.AddSource("m", () => m);
            int committed = 0;
            e.Mutations.Committed = r => committed += r.Count;
            var made = e.Mutate("range(0, 2) | call m.Make()");
            Assert.True(made.Ok, made.Diagnostics.FirstOrDefault()?.Message);
            Assert.Equal((2, 2), (m.Count, committed));
        }

        public sealed class Doubled : JsonConverter<Converted>
        {
            public override Converted Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) { using var d = JsonDocument.ParseValue(ref r); return new Converted { V = 2 * d.RootElement.GetProperty("V").GetInt32() }; }
            public override void Write(Utf8JsonWriter w, Converted v, JsonSerializerOptions o) { w.WriteStartObject(); w.WriteNumber("V", v.V); w.WriteEndObject(); }
        }
        [JsonConverter(typeof(Doubled))] public class Converted { public int V { get; set; } }
        public class Guarded { public int V { get; set; } }
        private sealed class Guard : RqlTypeAdapter<Guarded>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                (result, reason) = (null, "refused by the adapter");
                return value is ObjectValue ? AdapterOutcome.Failed : AdapterOutcome.NotHandled;
            }
        }

        // A type named where any value is taken is made as anywhere else: by its adapters and its converter.
        [Fact]
        public void ANamedTypeIsMadeByItsOwnCode()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Guard());
            Assert.True(e.TryEvaluateValue($"{{\"$type\": \"{typeof(Converted).FullName}\", V: 1}}", typeof(object), out var v, out var error), error);
            Assert.Equal(2, Assert.IsType<Converted>(v).V);
            Assert.False(e.TryEvaluateValue($"{{\"$type\": \"{typeof(Guarded).FullName}\", V: 1}}", typeof(object), out _, out error));
            Assert.Contains("refused by the adapter", error);
        }

        // Nothing given by a host ends the process or never ends.
        [Fact]
        public void ListsOfTheHostsThatHoldThemselves()
        {
            var loop = new List<object?>();
            loop.Add(loop);
            var dag = new List<object?> { 1 };
            for (int i = 0; i < 30; i++) dag = new List<object?> { dag, dag };
            var e = Engine(new Holder());
            e.AddFunction("t.loop", _ => loop);
            e.AddFunction("t.dag", _ => dag);
            Assert.Contains("nested deeper", InTime(() => e.Mutate("h | set T = t.loop()", dry: true)).Diagnostics[0].Message);
            foreach (var member in new[] { "Json", "T" })
                Assert.False(InTime(() => e.Execute($"h | set {member} = t.dag()", new Budgets { TimeoutMs = 300 }, new QueryOptions { AllowMutation = true, DryRun = true })).Ok);
        }

        public class Speeds { public int Speed { get; set; } [JsonPropertyName("spd")] public int Other { get; set; } }

        [Theory]
        [InlineData("{Speed: 1, speed: 2}", typeof(Speeds))] [InlineData("{Other: 1, spd: 2}", typeof(Speeds))]
        [InlineData("{Monday: 1, monday: 2}", typeof(Dictionary<DayOfWeek, int>))] [InlineData("{\"1\": 1, \"01\": 2}", typeof(Dictionary<int, int>))]
        public void OneMemberOrKeyNamedTwice(string text, Type type)
        {
            Assert.False(new RqlEngine().TryEvaluateValue(text, type, out _, out var error));
            Assert.Contains("twice", error);
        }

        [Theory]
        [InlineData("9007199254740993.5", typeof(long))] [InlineData("9007199254740993.5", typeof(Int128))]
        [InlineData("1.00000000000000000001", typeof(int))] [InlineData("1.00000000000000000001", typeof(DayOfWeek))]
        public void AFractionIsNoInteger(string digits, Type type)
        {
            var e = new RqlEngine();
            Assert.False(e.TryConvertValue(decimal.Parse(digits, System.Globalization.CultureInfo.InvariantCulture), type, out var v, out _), v?.ToString());
            Assert.False(e.TryEvaluateValue(digits, type, out v, out _), v?.ToString());
        }

        [Fact]
        public void AnImmutableListIsNotMadeByAdding() =>
            Assert.False(new RqlEngine().TryEvaluateValue("[]", typeof(ImmutableArray<int>), out _, out _));

        public enum Big : ulong { A = 9007199254740992, B = 9007199254740993 }
        public class Values
        {
            public Big A { get; set; } = Big.A;
            public Big B { get; set; } = Big.B;
            public List<object> Any { get; set; } = new List<object>();
            public Dictionary<long, int> Map { get; set; } = new Dictionary<long, int> { [1] = 2 };
            public System.Numerics.BigInteger Wide { get; set; }
            public System.Text.StringBuilder Text { get; set; } = new System.Text.StringBuilder("abc");
            public List<int> Long { get; set; } = Enumerable.Range(0, 3_000_000).ToList();
            public List<SetOnly> Parts { get; set; } = new List<SetOnly> { new SetOnly(), new SetOnly() };
        }

        private static RqlEngine Over(Values v)
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("v", () => v);
            return e;
        }

        [Theory]
        [InlineData("A < B", true)] [InlineData("A >= B", false)] [InlineData("B > 9007199254740992", true)] [InlineData("9007199254740992 < B", true)] [InlineData("A == 9007199254740992", true)]
         [InlineData("[B, A].min() == A", true)]
        public void OrderIsExact(string test, bool holds) => Assert.Equal(holds ? 1 : 0, Over(new Values()).Execute("v | where " + test).Items!.Count);

        // A query ends in its time, whatever it compares, parses or reads through.
        [Fact]
        public void EveryQueryEnds()
        {
            var v = new Values();
            v.Any.Add(v.Any);
            var e = Over(v);
            var digits = Enumerable.Range(0, 6).Aggregate("\"1\"", (s, _) => $"replace({s}, \"1\", \"1111111111\")");
            e.AddSource("docs", () => Enumerable.Range(0, 1000).Select(i => JsonDocument.Parse("{\"id\":" + i + ",\"t\":\"" + new string('x', 7000) + "\"}").RootElement).ToList());
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var q in new[] { $"range(0, 200) | where v.Map[{digits}] == 1 | count", "range(0, 2000) | where v.Long contains -1 | count", "range(0, 2000) | where -1 in v.Long | count", "v | select Any.X", "v | select Any.$type", "v | select Any.X.Y" })
                InTime(() => e.Execute(q, new Budgets { TimeoutMs = 1000 }));
            Assert.False(InTime(() => e.Mutate("v | set Wide = " + digits)).Ok);
            var groups = InTime(() => e.Execute("docs | group-by $ | count"));
            Assert.Equal("1000", Json(groups.Value));
            Assert.True(watch.ElapsedMilliseconds < 25_000, watch.ElapsedMilliseconds.ToString());
        }

        [Fact]
        public void JsonGroupsByContent()
        {
            var e = new RqlEngine();
            e.AddSource("d", () => new[] { "{\"a\":1,\"b\":[1,{\"c\":2}]}", "{\"b\":[1.0,{\"c\":2}],\"a\":1.0}", "{\"a\":2}" }.Select(t => JsonDocument.Parse(t).RootElement).ToList());
            Assert.Equal("2", Json(e.Execute("d | group-by $ | count").Value));
        }

        // Whatever System.Text.Json the host has: null is unknown.
        [Theory]
        [InlineData("[1]", "[1.0]", true)] [InlineData("[1]", "[1e0]", true)] [InlineData("[-120]", "[-1.2E+2]", true)] [InlineData("[0]", "[-0.0e5]", true)]
        [InlineData("[0.010]", "[1e-2]", true)] [InlineData("[1]", "[-1]", false)] [InlineData("[10]", "[1]", false)] [InlineData("[0.1]", "[0.01]", false)] [InlineData("[1e-400]", "[0]", false)]
        [InlineData("[100000000000000000000000000000001]", "[100000000000000000000000000000001.0]", true)] [InlineData("[100000000000000000000000000000001]", "[100000000000000000000000000000002]", false)]
        [InlineData("[1e2147483647]", "[10e2147483646]", true)] [InlineData("[1e2147483648]", "[1e2147483648]", true)] [InlineData("[1e2147483648]", "[10e2147483648]", null)] [InlineData("[13545.434565953085000e+12]", "[13545.434565953085e+12]", true)]
        [InlineData("[13545434565953085000e-3]", "[13545.434565953085e+12]", true)]
        [InlineData("{\"a\":1,\"b\":{\"c\":2}}", "{\"b\":{\"c\":2.0},\"a\":1}", true)] [InlineData("{\"a\":null}", "{\"b\":null}", false)] [InlineData("{\"a\":null}", "{\"a\":0}", false)] [InlineData("{\"a\":1}", "{\"a\":1,\"b\":1}", false)]
        [InlineData("{\"a\":1,\"a\":2}", "{\"a\":1,\"a\":2}", null)] [InlineData("[1,2]", "[2,1]", false)] [InlineData("[1]", "[\"1\"]", false)] [InlineData("[]", "{}", false)] [InlineData("[true]", "[false]", false)]
        [InlineData("[null]", "[null]", true)] [InlineData("[\"\\u0061\"]", "[\"a\"]", true)] [InlineData("[\"a\"]", "[\"A\"]", false)]
        public void JsonIsTheSameByContent(string a, string b, bool? same)
        {
            JsonElement x = JsonDocument.Parse(a).RootElement, y = JsonDocument.Parse(b).RootElement;
            Assert.Equal(same, Content.Same(x, y));
            Assert.Equal(same, Content.Same(y, x));
            if (same == true) Assert.Equal(Content.Hash(x), Content.Hash(y));
        }

        [Fact]
        public void JsonDeeperThanAParserReadsIsUnknown()
        {
            JsonElement Deep(int depth) => JsonDocument.Parse(new string('[', depth) + new string(']', depth), new JsonDocumentOptions { MaxDepth = 100 }).RootElement;
            Assert.True(Content.Same(Deep(64), Deep(64)));
            Assert.Null(Content.Same(Deep(65), Deep(65)));
        }

        [Fact]
        public void ATextBufferIsSetAsAWhole()
        {
            var v = new Values();
            Assert.Equal("readonly-member", Over(v).Mutate("v | set Text.Length = 1").Diagnostics[0].Code);
            Assert.Equal("abc", v.Text.ToString());
        }

        [Fact]
        public void AnIndexIsThePlaceItMeans() =>
            Assert.Equal("invalid-plan", Over(new Values()).Mutate("v | set Parts[0].P = 4, Parts[-2] = Parts[1]").Diagnostics[0].Code);

        // ------------------------------------------------------------ output

        public class Odd { public int Kind; }
        private sealed class OddJson : RqlTypeAdapter<Odd>
        {
            private static readonly JsonNode Cached = new JsonArray(1, 2);
            protected override JsonNode? Encode(Odd v, EncodeContext c)
            {
                switch (v.Kind)
                {
                    case 0: throw new InvalidOperationException("boom");
                    case 1: return new JsonArray(JsonValue.Create(float.NaN), JsonValue.Create(double.PositiveInfinity));
                    case 2: return JsonNode.Parse("{\"a\":1,\"a\":2}");
                    case 3: return Cached;
                    default:
                        JsonNode deep = new JsonArray();
                        for (int i = 0; i < 60_000; i++) deep = new JsonArray(deep);
                        return deep;
                }
            }
        }

        // Whatever an adapter writes, the result around it is there, and can be written.
        [Theory]
        [InlineData(0, "{\"$error\":\"getter-threw\"}")] [InlineData(1, "[\"NaN\",\"Infinity\"]")] [InlineData(2, "{\"a\":2}")] [InlineData(3, "[1,2]")] [InlineData(4, null)]
        public void AnAdaptersJsonIsNoWayOut(int kind, string? shown)
        {
            var e = new RqlEngine();
            e.AddAdapter(new OddJson());
            e.AddSource("s", () => new { V = new Odd { Kind = kind }, W = new Odd { Kind = kind } });
            foreach (var r in new[] { e.Execute("s | select V W"), e.Present(new Odd { Kind = kind }), e.Present(new List<Odd> { new Odd { Kind = kind }, new Odd { Kind = kind } }) })
            {
                Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message);
                r.ToJson();
                AgentFormat.Render(r, OutputFormat.Table);
                if (shown != null) Assert.Equal(shown, Json(r.Rows != null ? r.Rows[0][1] : r.Items![0]));
            }
        }

        public class Nest<T> { public int A => 1; public Nest<(T, T)> Next => new Nest<(T, T)>(); }
        public struct KeyOfKeys { public Dictionary<KeyOfKeys, int>? D; }

        [Fact]
        public void WhatGrowsByItselfEnds()
        {
            var e = new RqlEngine();
            Assert.Contains("…", Json(InTime(() => e.Present(new Nest<int>())).Items![0]));
            var key = new KeyOfKeys();
            for (int i = 0; i < 30; i++) key = new KeyOfKeys { D = new Dictionary<KeyOfKeys, int> { [key] = 1 } };
            Assert.InRange(Json(InTime(() => e.Present(key)).Items![0]).Length, 10, 100_000);
        }

        public record Titled(string Name, [property: RqlIgnore] string Secret);
        public record struct Sealed([property: RqlIgnore] string Secret);
        public class Mortal { public bool Dead; public int Asked; public int Id { get { Asked++; return 7; } } }

        [Fact]
        public void KeysShowNoMoreThanValues()
        {
            var e = new RqlEngine();
            Assert.DoesNotContain("S3CRET", Json(e.Present(new Dictionary<Titled, int> { [new Titled("a", "S3CRET")] = 1 }).Items![0]));
            Assert.Equal("{\"{}\":1}", Json(e.Present(new Dictionary<Sealed, int> { [new Sealed("S3CRET")] = 1 }).Items![0]));
            var gone = new Mortal { Dead = true };
            e.IsAlive = o => !(o is Mortal { Dead: true });
            Assert.Equal("{\"null\":1}", Json(e.Present(new Dictionary<Mortal, int> { [gone] = 1 }).Items![0]));
            Assert.Equal(0, gone.Asked);
        }

        [Fact]
        public void AMapIsNoReferenceByItsKeysAlone() =>
            Assert.Contains("q", AgentFormat.Cell(JsonNode.Parse("{\"$ref\":\"X#1\",\"name\":{\"q\":1}}")));

        [Fact]
        public void DeepTextOnASmallStack()
        {
            bool? taken = null;
            var t = new Thread(() => taken = new RqlEngine().TryEvaluateValue(new string('[', 95) + "1" + new string(']', 95), typeof(object), out _, out _), 160 * 1024);
            t.Start();
            t.Join();
            Assert.NotNull(taken);
        }

        // ------------------------------------------------------------ types and adapters

        public class Native { public int Secret { get; set; } = 42; }
        public class Private { private Native _n = new Native(); [NonSerialized] private int _ns = 3; private int _x = 1; public int Sum() => _x + _ns + _n.Secret; }
        private sealed class Fields : RqlTypeAdapter { public Fields() : base(typeof(Private)) { } public override void ConfigureMembers(MemberTable t) => t.IncludeFields(_ => true); }
        public class Visible { public int A { get; set; } }
        public class Sub : Visible { public int Hidden { get; set; } }
        public class Lists { public List<Visible> L { get; set; } = new List<Visible>(); }

        [Fact]
        public void ExcludedTypesStayExcluded()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Fields());
            e.ExcludeTypes(t => t == typeof(Native) || t == typeof(Sub));
            e.AddSource<Lists>("l", () => new Lists());
            Assert.Equal(new[] { "_x" }, e.Types.Info(typeof(Private)).Members.Select(m => m.Name));
            Assert.False(e.TryEvaluateValue("{Secret: 1}", typeof(Native), out _, out var error));
            Assert.Contains("excluded", error);
            Assert.DoesNotContain(e.DescribeTypes(), t => (string?)t["name"] == "Sub");
        }

        public interface IShape { }
        public class Ring<T> : IShape { public T? Inner { get; set; } }

        // The base library's types are named through a generic one as little as by themselves.
        [Theory]
        [InlineData("Ring<System.Timers.Timer>", false)] [InlineData("Ring<System.Collections.Generic.List<System.Diagnostics.Process>>", false)]
        [InlineData("Ring<int>", true)] [InlineData("Ring<System.Collections.Generic.List<Rql.Tests.BatchReviewTests+Visible>>", true)] [InlineData("Ring<System.Guid>", true)]
        public void GenericArgumentsAreData(string name, bool taken) =>
            Assert.Equal(taken, new RqlEngine().TryEvaluateValue($"{{\"$type\": \"{name}\"}}", typeof(IShape), out _, out _));

        public class Life { public int Hp = 5; public int Fails { get => 0; set => throw new InvalidOperationException("boom"); } }
        private sealed class Adds : RqlTypeAdapter { public Adds() : base(typeof(Life)) { } public override void ConfigureMembers(MemberTable t) => t.Add("life", typeof(int), o => ((Life)o).Hp, (o, v) => ((Life)o).Hp = v is int n ? n : -999); }
        private sealed class Wraps : RqlTypeAdapter { public Wraps() : base(typeof(Life), 10) { } public override void ConfigureMembers(MemberTable t) => t.Wrap("life", get: _ => null); }

        [Fact]
        public void AWrappedVirtualMemberWithoutValueIsNotSet()
        {
            var life = new Life();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddAdapter(new Adds());
            e.AddAdapter(new Wraps());
            e.AddSource("l", () => life);
            var r = e.Mutate("l | set life = 9, Fails = 1");
            Assert.Equal(("invalid-value", 5), (r.Diagnostics[0].Code, life.Hp));
        }

        public class Owned { [RqlId, JsonPropertyName("key")] public int Ident { get; set; } }
        private sealed class OwnedId : RqlTypeAdapter<Owned>
        {
            protected override string? Id(Owned v) => v.Ident.ToString();
            public override LiteralKind? LiteralKindOf(Type t) => LiteralKind.Value;
        }

        [Fact]
        public void AJsonNameIsTheMemberItNames()
        {
            var e = new RqlEngine();
            e.AddAdapter(new OwnedId());
            foreach (var key in new[] { "Ident", "key" })
            {
                Assert.False(e.TryEvaluateValue($"{{{key}: 5}}", typeof(Owned), out _, out var error));
                Assert.Contains("read-only", error);
            }
        }

        public class Animal { }
        public class Cat : Animal { }
        public class Hides { [RqlIgnore] public virtual Animal? Secret => null; public virtual int Shown => 1; }
        public class Overrides : Hides { public override Cat? Secret => null; }

        [Fact]
        public void AnIgnoredMemberStaysIgnored() => Assert.Equal(new[] { "Shown" }, new RqlEngine().Types.Info(typeof(Overrides)).Members.Select(m => m.Name));

        // A host's own failures are reasons, not exceptions.
        private sealed class Explodes : RqlTypeAdapter<Guarded>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason) => throw new InvalidOperationException("adapter");
        }

        [Fact]
        public void AFailingAdapterIsAReason()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Explodes());
            Assert.False(e.TryEvaluateValue("5", typeof(Guarded), out _, out var error));
            Assert.Contains("adapter", error);
            Assert.False(e.TryConvertValue(5, typeof(Guarded), out _, out error));
            Assert.Contains("adapter", error);
        }
    
        // What the host's code threw is told, not how reflection reports it.
        [Fact]
        public void TheErrorIsWhatWasThrown()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Wrapped());
            Assert.False(e.TryConvertValue("x", typeof(Bad), out _, out var error));
            Assert.Equal("InvalidOperationException: why", error);
            Assert.False(e.TryEvaluateValue("\"x\"", typeof(Bad), out _, out error, out var thrown));
            Assert.Equal("InvalidOperationException: why", error);
            Assert.Equal("why", thrown!.GetBaseException().Message);
            Assert.False(e.TryConvertValue("x", typeof(Bad), out _, out error, out thrown));
            Assert.Equal("why", thrown!.GetBaseException().Message);
            Assert.False(e.TryConvertValue(5, typeof(DateTime), out _, out error, out thrown));
            Assert.Null(thrown);
        }

        // DEV-357: what a host function throws while the value is evaluated is told as thrown too, not as a refusal.
        [Fact]
        public void WhatTheHostThrowsWhileEvaluatingIsThrown()
        {
            var e = new RqlEngine();
            e.AddFunction("t.throws", _ => throw new InvalidOperationException("host"));
            Assert.False(e.TryEvaluateValue("t.throws()", typeof(object), out _, out var error, out var thrown));
            Assert.Equal("t.throws() threw InvalidOperationException: host", error);
            Assert.Equal("host", thrown!.GetBaseException().Message);
            foreach (var (text, type) in new[] { ("{N: t.throws()}", typeof(Bad)), ("[1, [t.throws()]]", typeof(object)), ("[t.throws()]", typeof(int[])) })
            {
                Assert.False(e.TryEvaluateValue(text, type, out _, out _, out thrown), text);
                Assert.Equal("host", thrown!.GetBaseException().Message);
            }
            e.AddFunction("t.reads", _ => new Reads());
            foreach (var text in new[] { "t.reads().Value", "{N: t.reads().Value}" })
            {
                Assert.False(e.TryEvaluateValue(text, typeof(Bad), out _, out _, out thrown), text);
                Assert.Equal("getter", thrown!.GetBaseException().Message);
            }
            Assert.False(e.TryEvaluateValue("t.missing()", typeof(object), out _, out _, out thrown));
            Assert.Null(thrown);
            Assert.False(e.TryEvaluateValue("{N: \"x\"}", typeof(Bad), out _, out _, out thrown));
            Assert.Null(thrown);
        }

        public sealed class Reads { public int Value => throw new InvalidOperationException("getter"); }

        private sealed class Wrapped : RqlTypeAdapter<Bad>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason) => throw new System.Reflection.TargetInvocationException(new InvalidOperationException("why"));
        }
    }
}
