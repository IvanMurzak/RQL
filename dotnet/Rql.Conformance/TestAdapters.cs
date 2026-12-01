using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rql.Execution;

namespace Rql.Conformance
{
    /// <summary>The test adapter set specified in fixtures/adapters/cases.json ("adapters"); every runtime implements the same behaviour.</summary>
    public static class TestAdapters
    {
        public static void Register(RqlEngine engine)
        {
            engine.AddAdapter(new Vec2Adapter());
            engine.AddAdapter(new NodeAdapter());
            engine.AddAdapter(new SpecialAdapter());
            engine.Mutations.ValidateBatch = ValidateBatch;
        }

        /// <summary>The fixture's batch validator ("engine" in fixtures/adapters/cases.json).</summary>
        private static string? ValidateBatch(IReadOnlyList<MutationRecord> batch)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            double bump = 0;
            foreach (var r in batch)
            {
                if (r.Method == null && r.Member == "Name" && r.New is string n && !names.Add(n)) return $"duplicate Name '{n}'";
                if (r.Method != null && r.Method.Name == "bump") bump += (double)r.Args[0]!;
            }
            return bump > 100 ? $"bump total {Num(bump)} exceeds 100" : null;
        }

        private static string Num(double d) => d.ToString("R", CultureInfo.InvariantCulture);

        private static string AsciiCase(string s, bool upper)
        {
            var c = s.ToCharArray();
            for (int i = 0; i < c.Length; i++)
            {
                if (upper && c[i] >= 'a' && c[i] <= 'z') c[i] = (char)(c[i] - 32);
                else if (!upper && c[i] >= 'A' && c[i] <= 'Z') c[i] = (char)(c[i] + 32);
            }
            return new string(c);
        }

        public sealed class Vec2Adapter : RqlTypeAdapter<Vec2>
        {
            private static readonly Regex Text = new Regex(@"^\(\s*([-+0-9.eE]+)\s*,\s*([-+0-9.eE]+)\s*\)$", RegexOptions.CultureInvariant);

            public override string Description => "Vec2: write as \"(x, y)\" or [x, y]";

            public override JsonNode? LiteralSchema => JsonNode.Parse(
                "{\"oneOf\":[{\"type\":\"string\"},{\"type\":\"array\",\"items\":{\"type\":\"number\"},\"minItems\":2,\"maxItems\":2},"
                + "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"number\"},\"y\":{\"type\":\"number\"}}}]}");

            protected override void Members(MemberTable<Vec2> members) =>
                members.Add("len", v => Length(v), description: "vector length sqrt(x*x+y*y)");

            protected override JsonNode? Encode(Vec2 v, EncodeContext context) => JsonValue.Create("(" + Num(v.x) + ", " + Num(v.y) + ")");

            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                reason = null;
                result = null;
                // Object literals {x, y} are left to the default construction (spec §4.5).
                if (value is ObjectValue) return AdapterOutcome.NotHandled;
                if (TryVec(value, out var v)) { result = v; return AdapterOutcome.Ok; }
                result = null;
                reason = "expected (x, y) or [x, y]";
                return AdapterOutcome.Failed;
            }

            protected override bool? Equal(Vec2 value, object? other, RqlKernel kernel) =>
                TryVec(other, out var o) ? Math.Abs(value.x - o.x) <= 1e-9 && Math.Abs(value.y - o.y) <= 1e-9 : (bool?)null;

            protected override int? Order(Vec2 value, object? other, RqlKernel kernel) =>
                TryVec(other, out var o) ? Length(value).CompareTo(Length(o)) : (int?)null;

            // Component-wise arithmetic (spec §4.2): components [x, y].
            protected override double[]? Components(Vec2 value) => new[] { value.x, value.y };

            protected override object? FromComponents(double[] components) =>
                components.Length == 2 ? new Vec2 { x = components[0], y = components[1] } : (object?)null;

            private static double Length(Vec2 v) => Math.Sqrt(v.x * v.x + v.y * v.y);

            private static bool TryVec(object? value, out Vec2 v)
            {
                v = default;
                switch (value)
                {
                    case Vec2 already:
                        v = already;
                        return true;
                    case string s:
                    {
                        var m = Text.Match(s);
                        if (!m.Success) return false;
                        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) return false;
                        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var y)) return false;
                        v = new Vec2 { x = x, y = y };
                        return true;
                    }
                    case IList<object?> list when list.Count == 2 && list[0] is double lx && list[1] is double ly:
                        v = new Vec2 { x = lx, y = ly };
                        return true;
                    default:
                        return false;
                }
            }
        }

        public sealed class NodeAdapter : RqlTypeAdapter<Node>
        {
            public override string Description => "Node: a conformance graph node";

            protected override void Members(MemberTable<Node> members) =>
                members
                    .Add("childCount", n => n.Children.Count, description: "number of direct children")
                    .Add("title", n => AsciiCase(n.Name, upper: true), (n, v) =>
                        {
                            if (n.Id == 3) throw new InvalidOperationException("node 3 is locked");
                            n.Name = AsciiCase(v, upper: false);
                        },
                        validate: (n, v) => string.IsNullOrEmpty(v) ? "title must not be empty" : null,
                        description: "upper-cased Name; assigning sets Name lower-cased")
                    .AddWriteOnly<string>("command", (n, v) =>
                        {
                            if (v == "refuse") throw new InvalidOperationException("command refused");
                            n.Value = v.Length;
                        },
                        validate: (n, v) => string.IsNullOrEmpty(v) ? "command must not be empty" : null,
                        description: "sets Value to the length of the text")
                    .Hide("Note")
                    .ExplicitOnly("Children")
                    .Map("stats", n => n.Props.Keys, (n, k) => n.Props[k], (n, k, v) => n.Props[k] = v,
                        validate: (n, k, v) => !n.Props.ContainsKey(k) ? $"unknown stat '{k}'" : v < 0 ? "stats must be non-negative" : null,
                        description: "Props as a validated map")
                    .Map("labels", n => Labels, (n, k) => k == "name" ? n.Name : n.Kind.ToString(), description: "read-only labels")
                    .Function<string, string>("greet", (n, who) => "hi " + who + ", I am " + n.Name, "who", "a greeting (no state change)")
                    .Function<string, string>("fail", (n, why) => throw new InvalidOperationException(why), "why", "always throws (call-threw)")
                    .Add("tagsCopy", n => new List<string>(n.Tags), (n, v) => n.Tags = v, description: "a copy of Tags (copy-on-read)")
                    .CopyOnRead("tagsCopy")
                    .Untyped.AddMixedMap("fields", n => FieldNames, (n, k) => FieldType(k),
                        (n, k) => k == "Name" ? ((Node)n).Name : k == "Value" ? ((Node)n).Value : (object)((Node)n).Enabled,
                        (n, k, v) => { var node = (Node)n; if (k == "Name") node.Name = (string)v!; else if (k == "Value") node.Value = (double)v!; else node.Enabled = (bool)v!; },
                        description: "Name / Value / Enabled with per-key types")
                    .AddMethod("bump", new[] { new CallableParameter("by", typeof(double), true, 1.0) }, typeof(double),
                        (o, args) => { var n = (Node)o; n.Value += (double)args[0]!; return n.Value; }, "Value += by; returns the new Value",
                        (o, args) => (double)args[0]! < 0 ? "by must be non-negative" : ((Node)o).Id == 5 ? "node 5 is frozen" : null)
                    .AddMethod("spawn", new[] { new CallableParameter("name", typeof(string)) }, typeof(Node),
                        (o, args) => Spawn((Node)o, (string)args[0]!), "append a new child node named name; returns it",
                        (o, args) => string.IsNullOrEmpty((string?)args[0]) ? "name must not be empty" : null)
                    // Overloads (spec §8): an object literal never builds a Node (an engine object here: it has a liveness
                    // adapter), so probe({x: 1, y: 2}) resolves to the Vec2 overload without constructing anything.
                    .AddMethod("probe", new[] { new CallableParameter("peer", typeof(Node)) }, typeof(double),
                        (o, args) => (double)((Node)args[0]!).Id, "the peer's Id")
                    .AddMethod("probe", new[] { new CallableParameter("at", typeof(Vec2)), new CallableParameter("scale", typeof(double), true, 1.0) }, typeof(double),
                        (o, args) => (((Vec2)args[0]!).x + ((Vec2)args[0]!).y) * (double)args[1]!, "(at.x + at.y) * scale")
                    .AddMethod("pin", new[] { new CallableParameter("peer", typeof(Node)) }, typeof(double),
                        (o, args) => (double)((Node)args[0]!).Id, "the peer's Id")
                    // Literal kinds (spec §4.5): a Special literal is an instanced subobject built for the call's target.
                    .AddMethod("adopt", new[] { new CallableParameter("child", typeof(Node)) }, typeof(string),
                        (o, args) => ((Node)args[0]!).Parent?.Name, "the Name of the child's Parent (no state change)")
                    // Arguments by name: place({name: "box", side: "up"}).
                    .AddMethod("place", new[]
                        {
                            new CallableParameter("name", typeof(string)), new CallableParameter("side", typeof(string), true, "left"),
                            new CallableParameter("weight", typeof(double), true, 1.0),
                        }, typeof(string),
                        (o, args) => (string)args[0]! + "/" + (string)args[1]!, "name/side",
                        (o, args) => (double)args[2]! < 0 ? "weight must be non-negative" : null)
                    .AddMethod("scale", new[] { new CallableParameter("by", typeof(Vec2)) }, typeof(double),
                        (o, args) => ((Vec2)args[0]!).x * ((Vec2)args[0]!).y, "by.x * by.y")
                    .AddMethod("scale", new[] { new CallableParameter("x", typeof(double)), new CallableParameter("y", typeof(double)) }, typeof(double),
                        (o, args) => (double)args[0]! + (double)args[1]!, "x + y")
                    // They change nothing: a call of them may be followed by read stages (spec §8 "Reading call results").
                    .AddMethod("echo", new[] { new CallableParameter("node", typeof(Node)) }, typeof(Node), (o, args) => args[0], "the node itself")
                    .ReadOnlyMethods("greet", "probe", "echo");

            /// <summary>The fixture's creation method: a child with Id = parent Id * 100 + its position (from 1).</summary>
            private static Node Spawn(Node parent, string name)
            {
                var child = new Node { Id = parent.Id * 100 + parent.Children.Count + 1, Name = name, Kind = NodeKind.Alpha, Enabled = true, Parent = parent };
                parent.Children.Add(child);
                return child;
            }

            private static readonly string[] Labels = { "name", "kind" };
            private static readonly string[] FieldNames = { "Name", "Value", "Enabled" };
            private static Type FieldType(string k) => k == "Name" ? typeof(string) : k == "Value" ? typeof(double) : typeof(bool);

            // Destroyed nodes (Tags contain "destroyed") read as null (spec §13 liveness).
            protected override bool? Alive(Node n) => !n.Tags.Contains("destroyed");
        }

        public sealed class SpecialAdapter : RqlTypeAdapter<Special>
        {
            protected override void Members(MemberTable<Special> members) =>
                members.Add("powerLevel", s => s.Power / 1000.0, description: "Power / 1000").Display("title");

            // Literal kinds (spec §4.5, §13): a Special is an instanced subobject although Node is an engine object (liveness
            // adapter); the factory makes it a child of its outer (Parent = the owning Node).
            public override LiteralKind? LiteralKindOf(Type type) => LiteralKind.Instanced;

            public override object? CreateForLiteral(Type type, object? outer) =>
                new Special { Parent = outer as Node, Kind = NodeKind.Alpha, Enabled = true };
        }
    }
}
