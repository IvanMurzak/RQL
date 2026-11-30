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
    }
}
