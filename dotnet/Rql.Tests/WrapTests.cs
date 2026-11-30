using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Rql.Execution;
using Xunit;
using static Rql.Tests.Shown;

namespace Rql.Tests
{
    /// <summary>MemberTable.Wrap (spec §13 "Members"): other accessors, the same rules.</summary>
    public class WrapTests
    {
        public class Body
        {
            public bool Gone { get; set; }
            public float Mass { get; set; } = 1;
            [RqlReadOnly] public int Kind { get; set; } = 3;
            [RqlDescription("how fast"), JsonPropertyName("v")] public float Speed { get; set; } = 2;
            public int Made { get; init; } = 4;
            public string Command { set => Got = value; }
            [RqlIgnore] public string? Got;
            public Body? Parent { get; set; }
            [RqlReference] public Body? Target { get; set; }
            public int[] Copies { get; set; } = { 1, 2 };
            public int Loud { get; set; } = 6;
        }

        public struct Handle
        {
            [RqlIgnore] public int Ptr;
            public float X { get; set; }
            public int Y { get; set; }
            public override string ToString() => "handle";
        }

        public readonly struct Fixed
        {
            public Fixed(int size, int kind) { Size = size; Kind = kind; }
            public int Size { get; }
            [RqlReadOnly] public int Kind { get; }
        }

        public class Root { public Body Body { get; } = new Body(); public Handle Handle { get; set; } = new Handle { Ptr = 1, X = 5, Y = 6 }; public Fixed Fixed { get; set; } = new Fixed(1, 2); public int Fails { get => 0; set => throw new InvalidOperationException("no"); } }

        /// <summary>Rules first, as a less specific adapter sets them.</summary>
        private sealed class Rules : RqlTypeAdapter<Body>
        {
            public Rules() : base(1) { }
            protected override void Members(MemberTable<Body> m) => m.ReadOnly("Made").ExplicitOnly("Loud").CopyOnRead("Copies");
        }

        private sealed class Guard : RqlTypeAdapter<Body>
        {
            public int Reads, Writes;
            protected override void Members(MemberTable<Body> members)
            {
                members.Wrap<float>("Mass", validate: (o, v) => v < 0 ? "own" : null);
                foreach (var m in members.Untyped.Members.Where(m => m.Name != "Gone").ToList())
                    members.Untyped.Wrap(m.Name,
                        o => { Reads++; return ((Body)o).Gone ? null : m.Getter(o); },
                        (o, v) => { Writes++; m.SetValue(o, v); },
                        (o, v) => ((Body)o).Gone ? "gone" : null);
            }
        }

        private sealed class Handles : RqlTypeAdapter<Handle>
        {
            protected override void Members(MemberTable<Handle> members)
            {
                foreach (var m in members.Untyped.Members.ToList())
                    members.Untyped.Wrap(m.Name, o => ((Handle)o).Ptr == 0 ? null : m.Getter(o), (o, v) => m.SetValue(o, v), (o, v) => ((Handle)o).Ptr == 0 ? "null handle" : null);
            }
        }

        private sealed class FixedRules : RqlTypeAdapter<Fixed>
        {
            protected override void Members(MemberTable<Fixed> m) => m.Wrap<int>("Size", validate: (o, v) => o.Size > 10 ? "too large" : null).Wrap<int>("Kind", get: o => o.Kind + 100);
        }

        private static readonly QueryOptions Mutate = new QueryOptions { AllowMutation = true };

        private static (RqlEngine e, Root root, Guard guard) Engine(AccessorMode mode)
        {
            var root = new Root();
            var guard = new Guard();
            var e = new RqlEngine(mode);
            e.AddAdapter(guard);
            e.AddAdapter(new Rules());
            e.AddAdapter(new Handles());
            e.AddAdapter(new FixedRules());
            e.Mutations.Enabled = true;
            e.AddSource("root", () => root);
            return (e, root, guard);
        }

        private static string Error(RqlEngine e, string rql) => e.Execute(rql, options: Mutate).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code + ": " + d.Message).FirstOrDefault() ?? "";

        [Theory, InlineData(AccessorMode.Compiled), InlineData(AccessorMode.Reflection)]
        public void AWrappedMemberKeepsItsRules(AccessorMode mode)
        {
            var (e, root, guard) = Engine(mode);
            var plain = new RqlEngine(mode);
            plain.AddAdapter(new Rules());
            foreach (var m in e.Types.Info(typeof(Body)).Members)
            {
                var own = plain.Types.Info(typeof(Body)).Find(m.Name)!;
                Assert.Equal((own.Name, own.Type, own.CanRead, own.CanWrite, own.Owning, own.ExplicitOnly, own.CopyOnRead, own.InitOnly, own.InLiterals, own.Description, own.JsonName, own.Order, own.Member, own.WriteDenied),
                    (m.Name, m.Type, m.CanRead, m.CanWrite, m.Owning, m.ExplicitOnly, m.CopyOnRead, m.InitOnly, m.InLiterals, m.Description, m.JsonName, m.Order, m.Member, m.WriteDenied));
            }
            Assert.StartsWith("readonly-member", Error(e, "root | set Body.Kind = 1"));
            Assert.StartsWith("readonly-member", Error(e, "root | set Body.Made = 1"));
            Assert.Equal("", Error(e, "root | set Body.Mass = 7, Body.Speed = 8, Body.Command = \"go\", Body.Copies[0] = 9"));
            Assert.Equal((7, 8, "go", 9), (root.Body.Mass, root.Body.Speed, root.Body.Got, root.Body.Copies[0]));
            Assert.True(guard.Reads > 0 && guard.Writes >= 4);
            // Both validations: the wrapper's first, the member's own where it accepts.
            Assert.Contains("own", Error(e, "root | set Body.Mass = -1"));
            root.Body.Gone = true;
            Assert.Contains("gone", Error(e, "root | set Body.Mass = -1"));
            Assert.Contains("gone", Error(e, "root | set Body.Speed = 1"));
            Assert.Equal("[null,null]", Json(new System.Text.Json.Nodes.JsonArray(e.Execute("root | select Body.Mass Body.Speed").Rows![0].Select(c => c?.DeepClone()).ToArray())));
        }

        [Fact]
        public void AFailedChangeReadsAndRestoresThroughTheWrapper()
        {
            var (e, root, guard) = Engine(AccessorMode.Compiled);
            Assert.Contains("rolled back", Error(e, "root | set Body.Mass = 7, Fails = 1"));
            Assert.Equal((1, 2), (root.Body.Mass, guard.Writes));
            Assert.Contains("rolled back", Error(e, "root | set Handle.X = 7, Fails = 1"));
            Assert.Equal(5, root.Handle.X);
        }

        // A plain struct: the setter gets the copy that is written back.
        [Fact]
        public void APlainStructIsWrapped()
        {
            var (e, root, _) = Engine(AccessorMode.Compiled);
            Assert.False(e.Types.Info(typeof(Handle)).WritesThrough);
            Assert.Equal("", Error(e, "root | set Handle.X = 7, Handle.Y = 8"));
            Assert.Equal((1, 7, 8), (root.Handle.Ptr, root.Handle.X, root.Handle.Y));
            root.Handle = default;
            Assert.Contains("null handle", Error(e, "root | set Handle.X = 7"));
            Assert.Equal("null", Json(e.Execute("root | select Handle.X").Rows![0][0]));
            Assert.Contains("Wrap", Assert.Throws<ArgumentException>(() => new RqlEngine().AddAdapter(new Typed()).Types.Info(typeof(Handle))).Message);
        }

        private sealed class Typed : RqlTypeAdapter<Handle> { protected override void Members(MemberTable<Handle> m) => m.Wrap<float>("X", set: (o, v) => { }); }
        private sealed class Misspelt : RqlTypeAdapter<Handle> { protected override void Members(MemberTable<Handle> m) => m.Wrap<float>("Z"); }

        // A literal built by a constructor: what the host denies stays denied, the validation holds for the new value.
        [Fact]
        public void ConstructorsKeepTheRules()
        {
            var (e, root, _) = Engine(AccessorMode.Compiled);
            Assert.Equal("", Error(e, "root | set Fixed = {Size: 5}"));
            Assert.Equal(5, root.Fixed.Size);
            Assert.Contains("too large", Error(e, "root | set Fixed = {Size: 50}"));
            Assert.Contains("read-only", Error(e, "root | set Fixed = {Size: 5, Kind: 1}"));
            Assert.Equal(5, root.Fixed.Size);
            Assert.True(e.TryEvaluateValue("{Made: 9, v: 3}", typeof(Body), out var made, out var error) is false && error!.Contains("Made"), error); // ReadOnly by the host
            Assert.True(e.TryEvaluateValue("{v: 3, Mass: 2}", typeof(Body), out made, out error), error);
            Assert.Equal((3, 2), (((Body)made!).Speed, ((Body)made).Mass));
            Assert.Throws<ArgumentException>(() => new RqlEngine().AddAdapter(new Misspelt()).Types.Info(typeof(Handle)));
        }

        private sealed class NullGuard : RqlTypeAdapter<Body> { protected override void Members(MemberTable<Body> m) { var own = m.Untyped.Members.Single(x => x.Name == "Mass"); m.Untyped.Wrap("Mass", o => ((Body)o).Gone ? null : own.Getter(o)); } }

        // A value that reads as null could not be put back.
        [Fact]
        public void AMemberWithoutAValueIsNotSet()
        {
            var root = new Root { Body = { Gone = true, Mass = 5 } };
            var e = new RqlEngine();
            e.AddAdapter(new NullGuard());
            e.Mutations.Enabled = true;
            e.AddSource("root", () => root);
            Assert.StartsWith("invalid-value", Error(e, "root | set Body.Mass = 7, Fails = 1"));
            Assert.Equal(5, root.Body.Mass);
            root.Body.Gone = false;
            Assert.Equal("", Error(e, "root | set Body.Mass = 7"));
        }

        public class Timer { public Timer(string seconds) { Seconds = int.TryParse(seconds, out var n) ? n : -1; } public int Seconds { get; } }
        public class Sized { public Sized(int? size) { Size = size ?? 3; } public int Size { get; } }
        private sealed class Checked : RqlTypeAdapter
        {
            private readonly string _name;
            public List<object?> Seen { get; } = new List<object?>();
            public Checked(Type t, string name) : base(t) { _name = name; }
            public override void ConfigureMembers(MemberTable m) => m.Wrap(_name, validate: (o, v) => { Seen.Add(v); return Equals(v, 13) ? "unlucky" : null; });
        }

        // A constructor may make the member's value of another type: what it made is checked.
        [Theory]
        [InlineData(typeof(Timer), "Seconds", "{Seconds: \"abc\"}", -1, null), InlineData(typeof(Sized), "Size", "{Size: null}", 3, null), InlineData(typeof(Sized), "Size", "{Size: 13}", 13, "unlucky"), InlineData(typeof(Timer), "Seconds", "{Seconds: \"13\"}", 13, "unlucky")]
        public void ConstructedValuesAreCheckedAsTheyAre(Type type, string member, string literal, int seen, string? refused)
        {
            var adapter = new Checked(type, member);
            var e = new RqlEngine();
            e.AddAdapter(adapter);
            Assert.Equal(refused == null, e.TryEvaluateValue(literal, type, out _, out var error));
            Assert.Contains(refused ?? "", error ?? "");
            Assert.Equal(new object?[] { seen }, adapter.Seen);
        }

        public class Late { private readonly List<string> _names; public Late(IEnumerable<string> names) { _names = names.ToList(); } public List<string> Names => throw new InvalidOperationException("later"); }

        // What cannot be read cannot be checked.
        [Fact]
        public void AValueThatCannotBeCheckedIsRefused()
        {
            var e = new RqlEngine();
            e.AddAdapter(new Checked(typeof(Late), "Names"));
            Assert.False(e.TryEvaluateValue("{Names: [\"bad\"]}", typeof(Late), out _, out var error));
            Assert.Contains("cannot be checked", error);
        }

        public class Plain { public int A { get; set; } public int B { get; set; } public object? C { get; set; } }
        private sealed class AnyMembers : RqlTypeAdapter
        {
            public AnyMembers(Type target) : base(target) { }
            public override string Description => "described";
            public override void ConfigureMembers(MemberTable m)
            {
                if (m.Type == typeof(Plain)) m.Wrap("A", validate: (_, _) => null).Wrap("B", get: _ => 7).Add("D", typeof(int), _ => 8);
            }
        }
        private sealed class AnyAlive : RqlTypeAdapter { public AnyAlive() : base(typeof(Plain)) { } public override bool? IsAlive(object value) => false; }
        private sealed class AnyId : RqlTypeAdapter<Plain> { protected override string? Id(Plain value) => "1"; }
        private sealed class AnyTuple : NumericTupleAdapter<Pair> { protected override string Expected => ""; protected override int Width => 1; protected override float Part(Pair v, int i) => v.X; protected override Pair? Make(float[] f) => null; }
        public struct Pair { public float X; }

        [Fact]
        public void AdaptersOfMembersDoNotAnswerForValues()
        {
            var e = new RqlEngine();
            e.AddAdapter(new AnyMembers(typeof(object))).AddAdapter(new AnyMembers(typeof(ValueType)));
            foreach (var t in new[] { typeof(int), typeof(string), typeof(DayOfWeek), typeof(List<int>), typeof(Plain), typeof(Pair) })
            {
                Assert.NotEmpty(e.Types.Info(t).Adapters);
                Assert.Empty(e.Types.Info(t).ValueAdapters);
            }
            e.AddAdapter(new AnyAlive()).AddAdapter(new AnyId()).AddAdapter(new AnyTuple());
            Assert.Equal(2, e.Types.Info(typeof(Plain)).ValueAdapters.Count);
            Assert.IsType<AnyTuple>(Assert.Single(e.Types.Info(typeof(Pair)).ValueAdapters));
            Assert.Empty(e.Types.Info(typeof(int)).ValueAdapters);
        }

        [Fact]
        public void MembersThatAnAdapterReadsAreKnown()
        {
            var e = new RqlEngine();
            e.AddAdapter(new AnyMembers(typeof(object))).AddAdapter(new AnyAlive());
            var members = e.Types.Info(typeof(Plain)).Members.ToDictionary(m => m.Name);
            Assert.Equal(new[] { "B", "D" }, members.Values.Where(m => m.HasHostGetter).Select(m => m.Name).OrderBy(n => n));
            // Whether it is alive is asked of the host.
            var dead = new Plain();
            Assert.Null(members["C"].Getter(new Plain { C = dead }));
            Assert.Same(dead, members["C"].StoredGetter(new Plain { C = dead }));
            Assert.Equal(7, members["B"].StoredGetter(dead));
        }
    }
}
