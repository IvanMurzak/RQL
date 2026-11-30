using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>What a value given is taken as: numbers of enums, destroyed objects and handles, members that only a literal sets.</summary>
    public class ArgumentTests
    {
        [Flags] public enum NoZero { A = 1, B = 2 }
        public enum Plain { X = 1, Y = 2 }
        public enum Tiny : sbyte { Low = -1 }

        public class Node { public bool Gone; public int N { get; set; } = 1; public string Id = "n"; }
        public struct Handle { public int Value; public int X { get; set; } }
        public struct Other { public int Value; }
        public sealed class NodeAdapter : RqlTypeAdapter<Node> { protected override bool? Alive(Node n) => !n.Gone; }
        public sealed class HandleAdapter : RqlTypeAdapter<Handle> { protected override bool? Alive(Handle h) => h.Value != 0; }

        public class Owner
        {
            public List<object?> Things { get; } = new List<object?>();
            public Handle H { get; set; }
            public Handle? Maybe { get; set; }
            public Other O { get; set; }
            public List<Handle> Handles { get; } = new List<Handle> { default, new Handle { Value = 3 } };
            public Dictionary<string, Handle> Map { get; } = new Dictionary<string, Handle> { ["dead"] = default };
            public Node? Target { get; set; }
            public List<Node> Nodes { get; } = new List<Node> { new Node { Gone = true }, new Node() };
            public int Fails { get => 0; set => throw new InvalidOperationException("no"); }
            public NoZero Flags { get; set; } = NoZero.A;
            public Plain Mode { get; set; } = Plain.X;
            public Dictionary<Plain, int> ByMode { get; } = new Dictionary<Plain, int> { [(Plain)9] = 5 };

            public string? Got;
            [RqlCallable] public void Take(Node? node) => Got = node == null ? "null" : "node";
            [RqlCallable] public void TakeMany(List<Node?> nodes) => Got = string.Join(",", nodes.Select(n => n == null ? "null" : "node"));
            [RqlCallable] public void TakeBox(Box box) => Got = box.Node == null ? "null" : "node";
            [RqlCallable] public void TakeHandle(Handle h) => Got = "handle";
            [RqlCallable] public void TakeMaybe(Handle? h) => Got = h == null ? "null" : "handle";
            [RqlCallable] public void Over(Plain mode) => Got = "enum";
            [RqlCallable] public void Over(double number) => Got = "number";
        }

        public class Box { public Node? Node { get; set; } }

        private static RqlEngine Engine(Owner o, AccessorMode mode = AccessorMode.Compiled)
        {
            var e = new RqlEngine(mode);
            e.AddAdapter(new NodeAdapter());
            e.AddAdapter(new HandleAdapter());
            e.IsAlive = v => !(v is ValueType) ? true : throw new InvalidOperationException("the host is asked about objects only");
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            e.AddFunction("test.gone", _ => new Node { Gone = true });
            e.AddFunction("test.owner", _ => o);
            e.AddFunction("test.node", _ => new Node());
            e.AddFunction("test.dead", _ => default(Handle));
            e.AddFunction("test.handle", _ => new Handle { Value = 7 });
            return e;
        }

        private static QueryResult Run(RqlEngine e, string q, bool dry = false) => e.Execute(q, options: new QueryOptions { AllowMutation = true, DryRun = dry });

        // What results show of an enum is taken: any number of its type; names stay checked.
        [Theory]
        [InlineData(typeof(NoZero), "0", "0"), InlineData(typeof(NoZero), "\"0\"", "0"), InlineData(typeof(NoZero), "8", "8"), InlineData(typeof(NoZero), "3", "A, B"), InlineData(typeof(NoZero), "\"A, B\"", "A, B"), InlineData(typeof(NoZero), "-1", "-1")]
        [InlineData(typeof(Plain), "9", "9"), InlineData(typeof(Plain), "\"9\"", "9"), InlineData(typeof(Plain), "\" -9 \"", "-9"), InlineData(typeof(Plain), "2", "Y"), InlineData(typeof(Plain?), "9", "9")]
        [InlineData(typeof(Tiny), "-128", "-128"), InlineData(typeof(Tiny), "127", "127")]
        [InlineData(typeof(Tiny), "128", "!expected one of Low"), InlineData(typeof(Tiny), "\"128\"", "!expected one of Low"), InlineData(typeof(Plain), "3000000000", "!expected one of X, Y"), InlineData(typeof(Plain), "1e300", "!expected one of X, Y")]
        [InlineData(typeof(Plain), "1.5", "!expected one of X, Y"), InlineData(typeof(Plain), "\"1.5\"", "!expected one of X, Y"), InlineData(typeof(Plain), "Z", "!expected one of X, Y"), InlineData(typeof(NoZero), "\"A, C\"", "!expected one of A, B"), InlineData(typeof(Plain), "true", "!expected one of X, Y")]
        public void NumbersOfEnums(Type type, string text, string expected)
        {
            var e = Engine(new Owner());
            Assert.Equal(expected, e.TryEvaluateValue(text, type, out var v, out var error) ? v!.ToString() : "!" + error);
            // Also as a key, and what is shown is taken again.
            var map = typeof(Dictionary<,>).MakeGenericType(Nullable.GetUnderlyingType(type) ?? type, typeof(int));
            var key = text.Trim('"');
            if (expected[0] == '!') { Assert.False(e.TryEvaluateValue($"{{\"{key}\": 1}}", map, out _, out error)); return; }
            Assert.True(e.TryEvaluateValue($"{{\"{key}\": 1}}", map, out var m, out error), error);
            Assert.Equal($"{{\"{expected}\":1}}", Json(e.Present(m).Items![0]));
            Assert.True(e.TryEvaluateValue(Json(e.Present(v).Value), type, out var again, out error), error);
            Assert.Equal(v, again);
        }

        [Fact]
        public void NumbersOfEnumsAreSetAndChooseNoOverload()
        {
            var o = new Owner();
            var e = Engine(o);
            Assert.True(Run(e, "o | set Flags = 0, Mode = 9").Ok);
            Assert.Equal(((NoZero)0, (Plain)9), (o.Flags, o.Mode));
            Assert.Equal("coercion-failed", Run(e, "o | set Mode = \"Z\"").Diagnostics[0].Code);
            Assert.Equal("5", Json(e.Execute("o | select ByMode[9]").Rows![0][0]));
            Assert.Equal("null", Json(e.Execute("o | select ByMode[9.5]").Rows![0][0]));
            // A number without an entry is the enum's only where nothing else takes it.
            foreach (var (call, got) in new[] { ("Over(1)", "enum"), ("Over(9)", "number"), ("Over(9.5)", "number"), ("Over(\"9\")", "enum") })
            {
                Assert.True(Run(e, "o | call " + call).Ok, call);
                Assert.Equal((call, got), (call, o.Got));
            }
        }

        // A dead handle reads as null like a destroyed object, wherever it is met; other structs are never asked about.
        [Theory, InlineData(AccessorMode.Compiled), InlineData(AccessorMode.Reflection)]
        public void StructsHaveLiveness(AccessorMode mode)
        {
            var o = new Owner { H = default, Maybe = default(Handle), O = default };
            var e = Engine(o, mode);
            string Cells(string q) { var r = e.Execute("o | select " + q); Assert.True(r.Ok, r.Diagnostics.FirstOrDefault()?.Message); return string.Join(" ", r.Rows![0].Select(Json)); }
            Assert.Equal("null null true true null {\"Value\":0}", Cells("H Maybe a = (H == null) b = (Maybe is null) c = H.Value O"));
            Assert.Equal("[null,{\"Value\":3,\"X\":0}] null {\"dead\":null} null", Cells("Handles a = Handles[0] Map b = Map.dead"));
            Assert.Equal("1", Json(e.Execute("o | where H == null and Handles.any($ == null) | count").Value));
            Assert.Equal("{\"H\":null}", Json(e.Present(new { H = default(Handle) }).Items![0]));
            o.H = new Handle { Value = 5 };
            Assert.Equal("{\"Value\":5,\"X\":0} false 5", Cells("H a = (H == null) b = H.Value"));
            Assert.True(Run(e, "o | set H.X = 2").Ok);
            Assert.Equal(2, o.H.X);
            // Nothing is written into a dead one; a failed change puts back what was there.
            o.H = new Handle { X = 4 };
            Assert.Equal("coercion-failed", Run(e, "o | set H.X = 2").Diagnostics[0].Code);
            Assert.Contains("rolled back", Run(e, "o | set H = test.handle(), Fails = 1").Diagnostics[0].Message);
            Assert.Equal(4, o.H.X);
            Assert.True(Run(e, "o | set H = test.handle()").Ok);
            Assert.Equal(7, o.H.Value);
        }

        // A destroyed object handed over by the host is null to the method, as to a read; where null is no value it is refused.
        [Theory]
        [InlineData("Take(test.gone())", "null"), InlineData("Take(test.node())", "node"), InlineData("TakeMany([test.gone(), test.node()])", "null,node"), InlineData("TakeMany(Nodes)", "node,node")] // the host's own list is passed as it is
        [InlineData("TakeBox({Node: test.gone()})", "null"), InlineData("TakeHandle(test.handle())", "handle"), InlineData("TakeHandle(test.dead())", "!null is not allowed for Handle"), InlineData("TakeMaybe(test.dead())", "null")]
        public void DestroyedArguments(string call, string got)
        {
            foreach (var dry in new[] { true, false })
            {
                var o = new Owner();
                var r = Run(Engine(o), "o | call " + call, dry);
                if (got[0] == '!') { Assert.Contains(got.Substring(1), r.Diagnostics[0].Message); Assert.Null(o.Got); }
                else Assert.Equal((true, dry ? null : got), (r.Ok, o.Got));
            }
        }

        [Fact]
        public void DestroyedValuesOfTheHost()
        {
            var o = new Owner { Target = new Node() };
            var e = Engine(o);
            // Given to a tool it is stale: null would be another argument.
            foreach (var (text, type) in new[] { ("test.gone()", typeof(Node)), ("{Node: test.gone()}", typeof(Box)), ("test.gone()", typeof(object)), ("{a: [test.gone()]}", typeof(object)), ("[test.gone()]", typeof(List<Node>)), ("{a: test.gone()}", typeof(Dictionary<string, Node>)), ("{$ref: test.gone()}", typeof(Node)), ("{a: test.gone()}", typeof(System.Text.Json.JsonElement)), ("[test.gone()]", typeof(System.Text.Json.Nodes.JsonNode)), ("( test.gone() )", typeof(Node)) })
            {
                Assert.False(e.TryEvaluateValue(text, type, out var none, out var why), text);
                Assert.Null(none);
                Assert.EndsWith("the Node given was destroyed (a stale reference)", why);
            }
            Assert.False(e.TryEvaluateValue("test.dead()", typeof(Handle), out _, out var error));
            Assert.Equal("the Handle given was destroyed (a stale reference)", error);
            Assert.False(e.TryEvaluateValue("test.dead()", typeof(Handle?), out _, out _));
            // A host's own list is read, not given.
            o.Things.Add(new Node { Gone = true });
            foreach (var type in new[] { typeof(object), typeof(List<object>), typeof(Node[]), typeof(List<Node>) }) Assert.True(e.TryEvaluateValue("test.owner().Things", type, out _, out var why), why);
            // Null is null.
            Assert.True(e.TryEvaluateValue("null", typeof(Node), out var v, out _));
            Assert.Null(v);
            Assert.True(e.TryEvaluateValue("{Node: null}", typeof(Box), out v, out _));
            Assert.Null(((Box)v!).Node);
            Assert.True(e.TryEvaluateValue("null", typeof(Handle?), out v, out _));
            Assert.True(e.TryEvaluateValue("test.node()", typeof(Node), out v, out _));
            Assert.NotNull(v);
            Assert.True(Run(e, "o | set Target = test.gone()").Ok);
            Assert.Null(o.Target);
            Assert.Equal("coercion-failed", Run(e, "o | set Nodes[0].N = 5").Diagnostics[0].Code); // not written into
            Assert.True(Run(e, "o | set Nodes[1].N = 5").Ok);
        }

        public struct Port { public int N; }
        public class Ports { public Port A { get; set; } public Handle H { get; set; } }
        private sealed class PortAdapter : RqlTypeAdapter
        {
            public bool Takes;
            public PortAdapter() : base(typeof(Port)) { }
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                (result, reason) = (Takes ? new Port { N = 9 } : null, value == null && !Takes ? "a port is not null" : null);
                return result != null ? AdapterOutcome.Ok : reason != null ? AdapterOutcome.Failed : AdapterOutcome.NotHandled;
            }
        }

        // Null for a struct: what its adapter says, else that the key can be left out.
        [Fact]
        public void NullForAStructIsItsAdaptersMatter()
        {
            var e = new RqlEngine();
            var ports = new PortAdapter();
            e.AddAdapter(ports);
            Assert.False(e.TryEvaluateValue("{A: null}", typeof(Ports), out _, out var error));
            Assert.Equal("'A': null is not allowed for Port: a port is not null (leave the key out)", error);
            Assert.False(e.TryEvaluateValue("{H: null}", typeof(Ports), out _, out error));
            Assert.Equal("'H': null is not allowed for Handle (leave the key out)", error);
            Assert.False(e.TryEvaluateValue("null", typeof(Handle), out _, out error));
            Assert.Equal("null is not allowed for Handle", error);
            ports.Takes = true;
            Assert.True(e.TryEvaluateValue("{A: null}", typeof(Ports), out var v, out _));
            Assert.Equal(9, ((Ports)v!).A.N);
        }

        public class Money { public decimal D { get; set; } public decimal? Maybe { get; set; } public System.Numerics.BigInteger B { get; set; } public double F { get; set; } public Dictionary<decimal, int> ByAmount { get; } = new Dictionary<decimal, int> { [0.1234567890123456789m] = 5 }; [RqlCallable] public string Take(decimal d) => d.ToString(System.Globalization.CultureInfo.InvariantCulture); }

        // Every digit of a literal reaches a decimal and a wide integer: alone, nested, as a key, in a plan, negative, in an argument.
        [Theory]
        [InlineData("0.1234567890123456789"), InlineData("79228162514264337593543950335"), InlineData("-79228162514264337593543950335"), InlineData("1234567890.123456789"), InlineData("-0.0000000000000000000000000001"), InlineData("12345678901234567890.12345678"), InlineData("18446744073709551616"), InlineData("-18446744073709551615"), InlineData("0.12345678901234567"), InlineData("1e-28"), InlineData("7.5"), InlineData("9007199254740993.5"), InlineData("7.9228162514264337593543950335e28")]
        public void DecimalsKeepTheirDigits(string text)
        {
            var exact = decimal.Parse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
            var o = new Money();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            Assert.True(e.TryEvaluateValue(text, typeof(decimal), out var v, out var error), error);
            Assert.Equal(exact, v);
            Assert.True(e.TryEvaluateValue($"[{{D: {text}, Maybe: {text}}}]", typeof(List<Money>), out v, out error), error);
            Assert.Equal((exact, exact), (((List<Money>)v!)[0].D, ((List<Money>)v)[0].Maybe));
            Assert.True(e.TryEvaluateValue($"{{\"{text}\": 1}}", typeof(Dictionary<decimal, int>), out v, out error), error);
            Assert.Equal(exact, ((Dictionary<decimal, int>)v!).Keys.Single());
            // Shown and taken again: as a value and as a key.
            Assert.True(e.TryEvaluateValue(Json(e.Present(exact).Value), typeof(decimal), out v, out error), error);
            Assert.Equal(exact, v);
            Assert.True(e.TryEvaluateValue(Json(e.Present(new Dictionary<decimal, int> { [exact] = 1 }).Items![0]), typeof(Dictionary<decimal, int>), out v, out error), error);
            Assert.Equal(exact, ((Dictionary<decimal, int>)v!).Keys.Single());
            var plan = PlanCodec.Deserialize(PlanCodec.Serialize(RqlParser.Parse($"o | set D = {text}, Maybe = {text}")));
            Assert.True(e.Execute(plan, options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal((exact, exact), (o.D, o.Maybe));
            Assert.Equal(exact, decimal.Parse((string)Run(e, $"o | call Take({text})").Rows![0][2]!, System.Globalization.CultureInfo.InvariantCulture));
            // As a number it is the double it always was.
            Assert.True(Run(e, $"o | set F = {text}").Ok);
            Assert.Equal(double.Parse(text, System.Globalization.CultureInfo.InvariantCulture), o.F);
            Assert.Equal("1", Json(e.Execute($"o | where D == {text} and D <= {text} and D in [{text}] | count").Value));
            if (Math.Abs(exact) < 9007199254740992m) Assert.Equal("1", Json(e.Execute($"o | where F == {text} and F >= {text} and D == {text} | count").Value)); // else integers by their own value (§1.1)
        }

        [Fact]
        public void WideIntegersKeepTheirDigitsInLiterals()
        {
            const string big = "123456789012345678901234567890123456789012345";
            var e = new RqlEngine();
            Assert.True(e.TryEvaluateValue($"[{{B: {big}}}, {{B: -{big}}}]", typeof(Money[]), out var v, out var error), error);
            Assert.Equal((big, "-" + big), (((Money[])v!)[0].B.ToString(), ((Money[])v)[1].B.ToString()));
            Assert.True(e.TryEvaluateValue($"[170141183460469231731687303715884105727, -170141183460469231731687303715884105728]", typeof(Int128[]), out v, out error), error);
            Assert.Equal(new[] { Int128.MaxValue, Int128.MinValue }, v);
            Assert.False(e.TryEvaluateValue(big, typeof(decimal), out _, out error));
            Assert.Equal("out of range for decimal", error);
        }

        // What a result shows of a number equals it; leading zeros and digits that are no integer.
        [Fact]
        public void ShownNumbersAreEqual()
        {
            var o = new Money { F = 1.2345678901234567E+30, B = BigInteger.Parse("12345678901234568790017") };
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            foreach (var f in new[] { 1.2345678901234567E+30, 1.2345678901234567E+19, 0.1 + 0.2, 1e300, 9007199254740993d, -5.5 })
            {
                o.F = f;
                Assert.Equal("1", Json(e.Execute($"o | where F == {Json(e.Present(f).Value)} and F <= {Json(e.Present(f).Value)} and F in [{Json(e.Present(f).Value)}] | count").Value));
                Assert.Equal(1, Run(e, $"o | set F = {Json(e.Present(f).Value)}").Unchanged);
            }
            Assert.Equal("1", Json(e.Execute("o | where B == 12345678901234568790017 and not (B < 12345678901234568790017) | count").Value));
            Assert.True(e.Execute(PlanCodec.Deserialize(PlanCodec.Serialize(RqlParser.Parse("o | where D == 00.12345678901234567890 or D == -001234567890123456.5 | count")))).Ok);
            Assert.True(e.TryEvaluateValue("00.12345678901234567890", typeof(System.Text.Json.JsonElement), out var json, out var error), error);
            Assert.Equal("0.12345678901234567890", json!.ToString());
            foreach (var type in new[] { typeof(int), typeof(long), typeof(BigInteger), typeof(Int128) })
                foreach (var text in new[] { "1.0000000000000001", "0.99999999999999999999" })
                {
                    Assert.False(e.TryEvaluateValue(text, type, out _, out error));
                    Assert.Equal("expected an integer", error);
                }
        }

        public class Anything { public object? V { get; set; } [RqlCallable] public string Take(object? v) => v!.GetType().Name; [RqlCallable] public string Wide(BigInteger v) => "wide"; [RqlCallable] public string Wide(double v) => "double"; }

        // The digits are for where they are written to: hosts, adapters and the rest of the language see the number they always saw.
        [Fact]
        public void DigitsChangeNothingElse()
        {
            var o = new Anything();
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            e.AddFunction("host.type", a => a[0] is List<object?> l ? "[" + string.Join(",", l.Select(i => i!.GetType().Name)) + "]" : a[0]!.GetType().Name);
            foreach (var text in new[] { "0.30000000000000004", "-10.100000000000001", "9007199254740992", "100000000000000000000", "2.0000000000000000" })
            {
                Assert.Equal((text, "\"Double\" \"[Double]\""), (text, string.Join(" ", e.Execute($"o | select a = host.type({text}) b = host.type([{text}])").Rows![0].Select(Json))));
                Assert.Equal((text, "Double"), (text, (string?)Run(e, $"o | call Take({text})").Rows![0][2]));
                foreach (var (value, type) in new[] { ($"{{V: {text}}}", typeof(Anything)), ($"[{text}]", typeof(object[])), (text, typeof(object)) })
                {
                    Assert.True(e.TryEvaluateValue(value, type, out var v, out _));
                    Assert.IsType<double>(v is Anything a ? a.V : v is object[] l ? l[0] : v);
                }
            }
            Assert.Equal("double", (string?)Run(e, "o | call Wide(100000000000000000000)").Rows![0][2]); // as before: the wide type only where nothing else fits
            Assert.Equal("[1,5,2] [1,5,2] 2", string.Join(" ", e.Execute("o | select a = insert([1, 2], 1.0000000000000000, 5) b = insert([1, 2], 1, 5) c = [1, 2][1.0000000000000000]").Rows![0].Select(Json)));
            Assert.True(e.Execute("o | first 2.0000000000000000").Ok);
        }

        public struct Point { public int X { get; init; } public int Y { get; set; } }
        public class SetOnly { private int _x; public int X { init => _x = value; } public int Read() => _x; }

        [Fact]
        public void AnInitOnlyPropertyWithoutAGetterIsSetByLiterals()
        {
            Assert.True(new RqlEngine().TryEvaluateValue("{X: 5}", typeof(SetOnly), out var v, out var error), error);
            Assert.Equal(5, ((SetOnly)v!).Read());
        }

        public class Picky { private Node? _target; public Picky(Node n) { _target = n; } public Node? Target { get => _target; set => _target = value?.Gone == true ? throw new InvalidOperationException("gone") : value; } public int Fails { get => 0; set => throw new InvalidOperationException("no"); } }

        // A setter that refuses the destroyed object it held gets the null it reads as.
        [Fact]
        public void RollbackOfADestroyedValue()
        {
            var e = Engine(new Owner());
            e.AddSource("p", () => new Picky(new Node { Gone = true }));
            Assert.Contains("1 earlier write(s) were rolled back", Run(e, "p | set Target = null, Fails = 1").Diagnostics[0].Message);
        }

        public class Own { public int Id { get; set; } public int N { get; set; } }
        private sealed class Owns : RqlTypeAdapter<Own> { protected override void Members(MemberTable<Own> m) => m.Identity("Id"); public override LiteralKind? LiteralKindOf(Type type) => LiteralKind.Value; }
        public readonly record struct Pair(int A, int B);
        public record Rec { public int X { get; init; } public Point P { get; init; } public Point Q { get; set; } [RqlReadOnly] public int R { get; init; } public int Id { get; init; } }
        public class Holder { public Point P { get; set; } public Pair Two { get; set; } public Rec Rec { get; set; } = new Rec(); }

        private sealed class NoX : RqlTypeAdapter<Rec> { protected override void Members(MemberTable<Rec> m) => m.ReadOnly("X"); }

        // Init-only members are set while a value is built, not afterwards.
        [Theory, InlineData(AccessorMode.Compiled), InlineData(AccessorMode.Reflection)]
        public void InitOnlyMembers(AccessorMode mode)
        {
            var h = new Holder();
            var e = new RqlEngine(mode);
            e.Mutations.Enabled = true;
            e.AddSource("h", () => h);
            foreach (var (set, code, text) in new[]
            {
                ("P.X = 1", "readonly-member", "'P.X' on Holder@1 is not writable (init-only member: set the whole value)"), ("P.Y = 1", "", ""), ("Rec.X = 1", "readonly-member", "(init-only member: set the whole value)"),
                ("Rec.P.Y = 1", "readonly-member", "must be written back through a non-writable member (init-only member: set the whole value)"), ("Rec.Q.Y = 1", "", ""), ("Two.A = 1", "readonly-member", "init-only"),
                ("P = {X: 5, Y: 6}", "", ""), ("Two = {A: 5, B: 6}", "", ""), ("Rec = {X: 5, P: {X: 6}}", "", ""), ("Rec = {R: 1}", "coercion-failed", "member 'R' of Rec is read-only"), ("Rec.Id = 1", "readonly-member", "'Rec.Id' on Holder@1 is not writable (read-only member)"), ("Rec = {X: 5, P: {X: 6}, Id: 9}", "", ""),
            })
            {
                var r = Run(e, "h | set " + set);
                Assert.Equal((set, code), (set, r.Diagnostics.FirstOrDefault()?.Code ?? ""));
                if (code != "") Assert.Contains(text, r.Diagnostics[0].Message);
            }
            Assert.Equal((5, 6, 5, 6, 5, 6, 9), (h.P.X, h.P.Y, h.Two.A, h.Two.B, h.Rec.X, h.Rec.P.X, h.Rec.Id));
            Assert.Equal("struct Point {X int ro (literals set it), Y int}", AgentFormat.TypeSchema(e, typeof(Point)));
            Assert.Equal(new[] { "X", "Y" }, e.LiteralShapes(typeof(Point))[0].Select(k => k.Name));
            // A new object has no identity yet: a literal gives it one, unless the host does.
            Assert.True(e.TryEvaluateValue("{Id: 7, N: 1}", typeof(Own), out var own, out _));
            Assert.Equal(7, ((Own)own!).Id);
            e.AddAdapter(new Owns());
            Assert.False(e.TryEvaluateValue("{Id: 7, N: 1}", typeof(Own), out _, out var ownError));
            Assert.Equal("member 'Id' of Own is read-only", ownError);
            e.AddAdapter(new NoX());
            Assert.Contains("member 'X' of Rec is read-only", Run(e, "h | set Rec = {X: 5}").Diagnostics[0].Message);
        }

        public enum Pace { Slow = 1, Fast = 2 }
        public struct Throws { public override bool Equals(object? o) => throw new InvalidOperationException("no"); public override int GetHashCode() => throw new InvalidOperationException("no"); }
        public class Mix
        {
            public decimal D { get; set; } = 12345678901234567890m; public long L { get; set; } = 9007199254740993; public BigInteger B { get; set; } = BigInteger.Parse("1234567890123456789012"); public double F { get; set; } = 1234567890123456789012d;
            public Pace Fast => Pace.Fast; public Throws T1; public Throws T2;
            public System.Text.Json.JsonElement J3 { get; } = System.Text.Json.JsonDocument.Parse("3").RootElement; public System.Text.Json.JsonElement JFast { get; } = System.Text.Json.JsonDocument.Parse("\"Fast\"").RootElement; public System.Text.Json.JsonElement None { get; }
        }

        // A literal's digits against an exact number, its double against a double, whichever way an integer is written.
        [Theory]
        [InlineData("D == 12345678901234567890.0 and D <= 12345678901234567890.0 and D in [12345678901234567890.0]")]
        [InlineData("D == 1.2345678901234567890e19 and 1.2345678901234567890e19 == D")]
        [InlineData("not (D == 12345678901234567891.0) and D < 12345678901234567891.0")]
        [InlineData("L == 9007199254740993.0 and not (L == 9007199254740992.0)")]
        [InlineData("B == 1234567890123456789012.0 and B == 1.234567890123456789012e21 and B != 1234567890123456789013")]
        [InlineData("F == 1234567890123456789012 and F == 1234567890123456789012.0 and F == 1.234567890123456789012e21")]
        [InlineData("Fast < J3 and J3 > Fast and Fast <= JFast and not (Fast < JFast)")]
        [InlineData("None == null and null == None")]
        public void ExactAgainstExact(string condition)
        {
            var e = new RqlEngine();
            e.AddSource("m", () => new Mix());
            var r = e.Execute($"m | where {condition} | count");
            Assert.Equal("1", Json(r.Value));
        }

        [Fact]
        public void TheEqualityOfValuesWithoutMembersIsGuarded()
        {
            var e = new RqlEngine();
            e.AddSource("m", () => new Mix());
            e.AddSource("all", () => new[] { new Throws(), new Throws() });
            foreach (var (q, shown) in new[] { ("m | where T1 == T2 | count", "0"), ("all | distinct | count", "2"), ("all | group-by $ | count", "2") })
                Assert.Equal((q, shown), (q, Json(e.Execute(q).Value)));
        }

        // The nearest double of a wide integer, in time for long ones too.
        [Fact]
        public void WideIntegersAsDoubles()
        {
            var r = new Random(5);
            for (int i = 0; i < 20_000; i++)
            {
                var bytes = new byte[r.Next(1, 130)];
                r.NextBytes(bytes);
                var v = new BigInteger(bytes);
                if (i % 3 == 0) v = (BigInteger.One << r.Next(1030)) + r.Next(-1, 2);
                if (i % 5 == 0) v = -v;
                Assert.True(V.TryNumber(v, out double d, out _));
                Assert.Equal(double.Parse(v.ToString(), System.Globalization.CultureInfo.InvariantCulture), d);
            }
            var e = new RqlEngine();
            var many = Enumerable.Range(0, 50).Select(i => BigInteger.Pow(10, 100_000) + i).ToList();
            e.AddSource("many", () => many);
            Assert.Equal("50", Json(e.Execute("many | distinct | count").Value));
        }
    }
}
