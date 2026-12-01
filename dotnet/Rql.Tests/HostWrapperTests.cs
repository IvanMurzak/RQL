using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>What an engine's binding needs of adapters: values that are wrappers, variants that have a null, generic types.</summary>
    public class HostWrapperTests
    {
        public class NodePath { public string Text = ""; public Part Value { get; } = new Part(); }
        public class Part { public bool IsEmpty => true; }
        public class Duration { public int Seconds = 3; }
        public class Names : List<string> { }
        public class Script { public NodePath Path { get; } = new NodePath { Text = "/root" }; public Duration Wait { get; } = new Duration(); public Names Names { get; } = new Names { "a", "b" }; public object Any { get; } = new NodePath { Text = "x" }; public int Speed { get; } = 4; }
        public class Outer { public Script Script { get; } = new Script(); }

        private sealed class Paths : RqlTypeAdapter<NodePath> { protected override JsonNode? Encode(NodePath v, EncodeContext c) => v.Text; }
        private sealed class Durations : RqlTypeAdapter<Duration> { protected override JsonNode? Encode(Duration v, EncodeContext c) => v.Seconds + "s"; }
        private sealed class AllNames : RqlTypeAdapter<Names> { protected override JsonNode? Encode(Names v, EncodeContext c) => string.Join("+", v); }

        [Fact]
        public void AdaptersShowMembersOfObjects()
        {
            var e = new RqlEngine();
            foreach (var a in new RqlTypeAdapter[] { new Paths(), new Durations(), new AllNames() }) e.AddAdapter(a);
            var o = new Outer();
            e.AddSource("o", () => o);
            const string script = "{\"Path\":\"/root\",\"Wait\":\"3s\",\"Names\":\"a+b\",\"Any\":\"x\",\"Speed\":4}";
            foreach (var shown in new[] { e.Execute("o | select Script").Rows![0][0], e.Execute("o | get Script").Items![0], e.Present(o.Script).Items![0], e.Present(o.Script, expand: 0).Items![0], e.Present(o).Items![0]!["Script"] })
                Assert.Equal(script, Json(shown));
            Assert.Equal($"{{\"Script\":{script}}}", Json(e.Execute("o").Items![0]));
        }

        public struct Variant { public string Text; }
        public struct Plain { public int X; }
        public class Takes { public List<Variant> Many { get; set; } = new List<Variant>(); public Variant One { get; set; } public Plain Plain { get; set; } public string? Got; [RqlCallable] public void Take(Variant v) => Got = "variant " + v.Text; [RqlCallable] public void Take(string? s) => Got = "text " + s; }

        private sealed class Variants : RqlTypeAdapter<Variant>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                reason = null;
                result = new Variant { Text = value?.ToString() ?? "nil" };
                return AdapterOutcome.Ok;
            }
        }

        private sealed class Throwing : RqlTypeAdapter<Plain>
        {
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                result = null;
                reason = value!.ToString();
                return AdapterOutcome.Failed;
            }
        }

        // An adapter may have a null for its struct; one that fails at it has none.
        [Fact]
        public void AnAdapterMayTakeNull()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Variants());
            e.AddAdapter(new Throwing());
            e.Mutations.Enabled = true;
            var o = new Takes();
            e.AddSource("o", () => o);
            var mutate = new QueryOptions { AllowMutation = true };
            Assert.True(e.TryEvaluateValue("[null, 5]", typeof(List<Variant>), out var v, out var error), error);
            Assert.Equal(new[] { "nil", "5" }, ((List<Variant>)v!).Select(x => x.Text));
            Assert.True(e.Execute("o | set One = null, Many = [null]", options: mutate).Ok);
            Assert.Equal(("nil", "nil"), (o.One.Text, o.Many[0].Text));
            Assert.Contains("null is not allowed for Plain", e.Execute("o | set Plain = null", options: mutate).Diagnostics[0].Message);
            Assert.True(e.TryEvaluateValue("null", typeof(Variant?), out v, out _));
            Assert.Null(v);
            // A call that took null before still does.
            Assert.True(e.Execute("o | call Take(null)", options: mutate).Ok);
            Assert.Equal("text ", o.Got);
        }

        /// <summary>Like an engine's array: a new wrapper on every read. It holds itself twice.</summary>
        public class Wrapper : IReadOnlyList<object>
        {
            [ThreadStatic] public static int Reads;
            public int Count => 2;
            public object this[int i] => new Wrapper();
            public IEnumerator<object> GetEnumerator() { Reads++; yield return new Wrapper(); yield return new Wrapper(); }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class Wrappers : RqlTypeAdapter<Wrapper>
        {
            protected override JsonNode? Encode(Wrapper v, EncodeContext c) => new JsonArray(v.Select(x => c.EncodeValue(x)).ToArray());
        }

        [Theory, InlineData(false), InlineData(true)]
        public void WrappersOfThemselvesEnd(bool adapter)
        {
            var e = new RqlEngine();
            if (adapter) e.AddAdapter(new Wrappers());
            e.Defaults.TimeoutMs = 300;
            e.AddSource("w", () => new { A = new Wrapper(), B = new Wrapper() });
            foreach (var q in new[] { "w", "w | select A", "w | recurse | count", "w | where A == B | count", "w | distinct A", "w | sort A", "w | select A.contains(B)" })
                Ends(() => e.Execute(q));
            Ends(() => e.Present(new Wrapper()));
            Ends(() => e.Present(new { A = new Wrapper() }));
            // A host that compares outside of a query, where there is no time to run out.
            Assert.Null(InTime(() => e.Types.ReadKernel.Equal(new Wrapper(), new Wrapper())));

            static void Ends(Func<QueryResult> f) => Assert.DoesNotContain(InTime(f).Diagnostics, d => d.Code == "internal-error");
        }

        public interface IShape { }
        public class Pair<A, B> : IShape { public A? First { get; set; } public B? Second { get; set; } }
        public class Only<T> : IShape where T : struct { public T Value { get; set; } }
        public interface IBox<T> { }
        public class Box<T> : IBox<T> { public T? In { get; set; } }

        [Theory]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<int, string>\", First: 5, Second: \"b\"}", typeof(Pair<int, string>))]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<List<Duration>, float?>\", Second: 1.5}", typeof(Pair<List<Duration>, float?>))]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<int[], Pair<Rql.Tests.HostWrapperTests+Duration,Guid>>\"}", typeof(Pair<int[], Pair<Duration, Guid>>))]
        [InlineData(typeof(IShape), "{\"$type\": \"Rql.Tests.HostWrapperTests+Only<int>\", Value: 3}", typeof(Only<int>))]
        [InlineData(typeof(IBox<string>), "{\"$type\": \"Box<string>\", In: \"a\"}", typeof(Box<string>))]
        [InlineData(typeof(IBox<string>), "{\"$type\": \"Box<int>\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"Only<string>\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<int>\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<int, Nothing>\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<int, string\"}", null)]
        [InlineData(typeof(ValueType), "{\"$type\": \"KeyValuePair<int, int>?\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"Pair<>\"}", null)]
        [InlineData(typeof(IShape), "{\"$type\": \"<int>\"}", null)]
        public void GenericTypesAreNamed(Type target, string literal, Type? made)
        {
            var e = new RqlEngine();
            Assert.Equal(made != null, e.TryEvaluateValue(literal, target, out var v, out var error));
            Assert.Equal(made, v?.GetType());
            if (made == null) Assert.StartsWith("no concrete type named", error);
            e = new RqlEngine();
            e.ExcludeTypes(t => t == typeof(int));
            if (made == typeof(Only<int>)) Assert.False(e.TryEvaluateValue(literal, target, out _, out _));
        }

        private sealed class HidesFirst : RqlTypeAdapter<object> { protected override void Members(MemberTable<object> m) { if (m.Untyped.Type == typeof(Duration)) m.Untyped.Hide("Seconds"); } }
        private sealed class HidesAgain : RqlTypeAdapter<Duration> { protected override void Members(MemberTable<Duration> m) => m.Hide("Seconds").ReadOnly("Seconds").ExplicitOnly("Seconds").Reference("Seconds").Describe("Seconds", "x").Wrap<int>("Seconds"); }
        private sealed class Misspells : RqlTypeAdapter<Duration> { protected override void Members(MemberTable<Duration> m) => m.Hide("Secondz"); }

        [Fact]
        public void ARemovedMemberIsConfigured()
        {
            var e = new RqlEngine();
            e.AddAdapter(new HidesFirst());
            e.AddAdapter(new HidesAgain());
            Assert.Null(e.Types.Info(typeof(Duration)).Find("Seconds"));
            e = new RqlEngine();
            e.AddAdapter(new HidesFirst());
            e.AddAdapter(new Misspells());
            Assert.Throws<ArgumentException>(() => e.Types.Info(typeof(Duration)));
        }
    }
}
