using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// A collectible AssemblyLoadContext unloads after RQL worked with it: with RQL inside it (Godot loads the project's assemblies and
    /// their libraries so and unloads them on every build), and with RQL outside and only the user's types inside (snippets, plugins).
    /// The test assembly is loaded a second time, so its types are the user's.
    /// </summary>
    [Collection("process-wide kinds")]
    public class UnloadTests
    {
        public enum Layout { Inside, Outside }

        public static IEnumerable<object[]> Cases =>
            from layout in new[] { Layout.Inside, Layout.Outside }
            from part in UnloadScenario.Parts.Keys.Append("")
            select new object[] { layout, part };

        public static IEnumerable<object[]> PartNames => UnloadScenario.Parts.Keys.Append("").Select(p => new object[] { p });

        [Theory, MemberData(nameof(Cases))]
        public void ItUnloads(Layout layout, string part)
        {
            // What lives longer: RQL's own statics outside, and an engine of the host.
            var host = new RqlEngine();
            object? current = null;
            host.AddSource("plugin", () => current);
            var died = Run(layout, part, host, v => current = v);
            current = null;
            Collect(died);
            Assert.False(died.IsAlive, $"{layout}: {(part == "" ? "everything" : part)} keeps the context alive");
            Assert.True(host.Execute("plugin").Ok);
        }

        // A context that is never asked to unload, only dropped.
        [Theory, MemberData(nameof(Cases))]
        public void ADroppedContextUnloads(Layout layout, string part)
        {
            var host = new RqlEngine();
            object? current = null;
            host.AddSource("plugin", () => current);
            var died = Run(layout, part, host, v => current = v, unload: false);
            current = null;
            Collect(died);
            Assert.False(died.IsAlive, $"{layout}: {part}");
        }

        // Met only after its context began to unload, or was dropped: nothing says so any more.
        [Theory, InlineData(true), InlineData(false)]
        public void AContextMetLateUnloads(bool unload)
        {
            var host = new RqlEngine();
            var own = new RqlEngine(AccessorMode.Reflection);
            var died = Late(unload, host, own);
            Collect(died);
            Assert.False(died.IsAlive);
            GC.KeepAlive(host);
            GC.KeepAlive(own);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Late(bool unload, RqlEngine host, RqlEngine own)
        {
            var (type, context) = Leaving(unload);
            if (!unload) Collect(context);
            var thing = Activator.CreateInstance(type)!;
            foreach (var e in new[] { host, own }) e.Present(thing);
            return new WeakReference(type);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (Type, WeakReference) Leaving(bool unload)
        {
            var context = new Context(Layout.Outside);
            var type = context.LoadFromAssemblyPath(typeof(UnloadTests).Assembly.Location).GetType(typeof(UnloadScenario.Thing).FullName!)!;
            if (unload) context.Unload();
            return (type, new WeakReference(context));
        }

        // What the host declared of a type holds while its values are used.
        [Fact]
        public void DeclarationsOutliveTheUnloading()
        {
            var context = new Context(Layout.Outside);
            var type = context.LoadFromAssemblyPath(typeof(UnloadTests).Assembly.Location).GetType(typeof(UnloadScenario.Grid).FullName!)!;
            TypeModel.TreatAsList(type);
            Assert.Equal(TypeKind.List, TypeModel.Get(type).Kind);
            context.Unload();
            Assert.Equal(TypeKind.List, new TypeModel(AccessorMode.Reflection).Info(type).Kind);
            GC.KeepAlive(context);
        }

        // An assembly that is collectible itself, in a context that stays.
        [Fact]
        public void ADynamicAssemblyIsCollected()
        {
            var context = new Context(Layout.Outside);
            var died = Dynamic(context);
            Collect(died);
            Assert.False(died.IsAlive);
            context.Unload();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Dynamic(Context context)
        {
            using var within = context.EnterContextualReflection();
            var type = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Emitted"), System.Reflection.Emit.AssemblyBuilderAccess.RunAndCollect)
                .DefineDynamicModule("m").DefineType("Emitted", TypeAttributes.Public).CreateType()!;
            new RqlEngine().Present(Activator.CreateInstance(type)!);
            return new WeakReference(type);
        }

        [Fact]
        public void OneOfManyAdds()
        {
            for (int i = 0; i < 200; i++)
            {
                var cache = new TypeCache<object>();
                int added = 0;
                System.Threading.Tasks.Parallel.For(0, 8, _ => { if (cache.TryAdd(typeof(UnloadTests), V.True)) System.Threading.Interlocked.Increment(ref added); });
                Assert.Equal(1, added);
            }
        }

        // An engine goes while the plugin it met stays.
        [Fact]
        public void AnEngineIsCollectedWhileAPluginStays()
        {
            var context = new Context(Layout.Outside);
            var engines = Enumerable.Range(0, 20).Select(_ => Meet(context)).ToList();
            foreach (var e in engines) Collect(e);
            Assert.Equal(0, engines.Count(e => e.IsAlive));
            context.Unload();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Meet(Context context)
        {
            var e = new RqlEngine();
            e.AddAdapter(new VectorAdapter());
            var assembly = context.LoadFromAssemblyPath(typeof(UnloadTests).Assembly.Location);
            e.Present(Activator.CreateInstance(assembly.GetType(typeof(UnloadScenario.Thing).FullName!)!));
            return new WeakReference(e.Types);
        }

        // A snippet's context beside the one RQL is in: the snippet goes first, RQL's afterwards.
        [Theory, MemberData(nameof(PartNames))]
        public void ASnippetUnloadsBesideRql(string part)
        {
            var (rql, snippet) = Beside(part);
            Collect(snippet);
            Assert.False(snippet.IsAlive, "the snippet's context");
            Assert.True(rql.IsAlive);
            Unload();
            Collect(rql);
            Assert.False(rql.IsAlive, "RQL's context");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static (WeakReference rql, WeakReference snippet) Beside(string part)
        {
            var rql = _rqls = new Context(Layout.Inside);
            var snippet = new Context(Layout.Inside, rql);
            Use(rql, part);
            Use(snippet, part);
            snippet.Unload();
            return (new WeakReference(rql), new WeakReference(snippet));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Unload()
        {
            _rqls!.Unload();
            _rqls = null;
        }

        private static Context? _rqls;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Use(Context context, string part)
        {
            var run = context.LoadFromAssemblyPath(typeof(UnloadTests).Assembly.Location).GetType(typeof(UnloadScenario).FullName!)!.GetMethod(nameof(UnloadScenario.Run))!;
            try { run.Invoke(null, new object?[] { part, null, (Action<object?>)(_ => { }) }); }
            catch (TargetInvocationException ex) { throw new InvalidOperationException(ex.InnerException!.ToString()); }
        }

        private static void Collect(WeakReference died)
        {
            for (int i = 0; died.IsAlive && i < 30; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference Run(Layout layout, string part, RqlEngine host, Action<object?> source, bool unload = true)
        {
            var context = new Context(layout);
            var assembly = context.LoadFromAssemblyPath(typeof(UnloadTests).Assembly.Location);
            var rql = assembly.GetType(typeof(UnloadScenario).FullName!)!.GetMethod(nameof(UnloadScenario.Run))!;
            try { rql.Invoke(null, new object?[] { part, layout == Layout.Outside ? host : null, source }); }
            catch (TargetInvocationException ex) { throw new InvalidOperationException(ex.InnerException!.ToString()); } // not the exception, which is of the context
            if (unload) context.Unload();
            return new WeakReference(context);
        }

        private sealed class Context : AssemblyLoadContext
        {
            private readonly Layout _layout;
            private readonly Context? _rql;
            public Context(Layout layout, Context? rql = null) : base(isCollectible: true) { _layout = layout; _rql = rql; }
            protected override Assembly? Load(AssemblyName name)
            {
                if (_rql != null && name.Name!.StartsWith("Rql.", StringComparison.Ordinal)) return _rql.Load(name);
                if (_layout == Layout.Outside || !name.Name!.StartsWith("Rql.", StringComparison.Ordinal)) return null;
                var path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
                return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
            }
        }
    }

    /// <summary>What runs inside the context.</summary>
    public static class UnloadScenario
    {
        public enum Tone { Low, High }
        [JsonConverter(typeof(JsonStringEnumConverter<Named>))] public enum Named { One, Two }
        [JsonConverter(typeof(CoinConverter))] public class Coin { public int Cents { get; set; } }
        public sealed class CoinConverter : JsonConverter<Coin>
        {
            public override Coin Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new Coin { Cents = reader.GetInt32() };
            public override void Write(Utf8JsonWriter writer, Coin value, JsonSerializerOptions options) => writer.WriteNumberValue(value.Cents);
        }
        public sealed class SecondsConverter : JsonConverter<TimeSpan>
        {
            public override TimeSpan Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => TimeSpan.FromSeconds(reader.GetInt32());
            public override void Write(Utf8JsonWriter writer, TimeSpan value, JsonSerializerOptions options) => writer.WriteNumberValue((int)value.TotalSeconds);
        }
        public interface IShape { }
        public class Circle : IShape { public float Radius { get; set; } }
        public class Ring<T> : IShape { public T? Inner { get; set; } }
        public class Square : IShape { public float Side { get; set; } }
        public record Built(int A, string B = "b");
        public struct Cell { public int X { get; set; } public int Y { get; set; } }
        public class Grid : IEnumerable<Cell> { public int Size { get; set; } public IEnumerator<Cell> GetEnumerator() { yield return new Cell(); } IEnumerator IEnumerable.GetEnumerator() => GetEnumerator(); }
        [InlineArray(2)] public struct Two { private int _first; }
        public class Thing
        {
            public int Id { get; set; } = 1;
            public string Name { get; set; } = "thing";
            public Tone Tone { get; set; } = Tone.High;
            public Named Named { get; set; } = Named.Two;
            public Coin? Coin { get; set; } = new Coin { Cents = 5 };
            [JsonConverter(typeof(SecondsConverter))] public TimeSpan Time { get; set; } = TimeSpan.FromSeconds(3);
            public Cell Cell { get; set; }
            public Vector3 At { get; set; }
            public Two Two { get; set; }
            public IShape? Shape { get; set; } = new Circle();
            public object? Any { get; set; } = new Square();
            public List<Thing> Children { get; } = new List<Thing>();
            public Dictionary<Cell, Tone> Map { get; } = new Dictionary<Cell, Tone> { [new Cell { X = 1 }] = Tone.Low };
            public Dictionary<string, Coin> Coins { get; } = new Dictionary<string, Coin> { ["a"] = new Coin { Cents = 2 } };
            public Built? Built { get; set; }
            public Grid Grid { get; } = new Grid();
            public JsonElement Json { get; } = JsonDocument.Parse("{\"a\":[1,2]}").RootElement.Clone();
            [RqlCallable] public string Take(Cell c) => "cell";
            [RqlCallable] public string Take(IShape s) => "shape";
            [RqlCallable] public Coin Pay(Coin c) => c;
        }

        private sealed class ThingAdapter : RqlTypeAdapter<Thing>
        {
            protected override void Members(MemberTable<Thing> m) => m.Add("double", t => t.Id * 2).Wrap<string>("Name", validate: (t, v) => v == "" ? "empty" : null);
            protected override string? Id(Thing t) => t.Id.ToString();
            protected override bool? Alive(Thing t) => t.Id >= 0;
        }

        private sealed class CellAdapter : RqlTypeAdapter<Cell>
        {
            protected override JsonNode? Encode(Cell v, EncodeContext c) => $"({v.X}, {v.Y})";
            protected override bool? Equal(Cell v, object? other, RqlKernel kernel) => other is Cell c ? c.X == v.X && c.Y == v.Y : (bool?)null;
            protected override int? Order(Cell v, object? other, RqlKernel kernel) => other is Cell c ? v.X.CompareTo(c.X) : (int?)null;
            public override AdapterOutcome TryCoerce(object? value, Type target, RqlKernel kernel, out object? result, out string? reason)
            {
                result = null;
                reason = null;
                if (value is string s && s.Length > 0 && s[0] == '(') { result = new Cell { X = s[1] - '0' }; return AdapterOutcome.Ok; }
                if (value is string && kernel.TryCoerce(5, typeof(int), out _, out _)) { reason = "no"; return AdapterOutcome.Failed; }
                return AdapterOutcome.NotHandled;
            }
        }

        private sealed class Vec : NumericTupleAdapter<Vector3>
        {
            protected override string Expected => "(x, y, z)";
            protected override int Width => 3;
            protected override float Part(Vector3 v, int i) => i == 0 ? v.X : i == 1 ? v.Y : v.Z;
            protected override Vector3? Make(float[] f) => f.Length == 3 ? new Vector3(f[0], f[1], f[2]) : null;
        }

        private static Thing[] Things() => new[] { new Thing(), new Thing { Id = 2, Name = "other", Tone = Tone.Low, Children = { new Thing { Id = 3 } } } };

        private static void Queries(RqlEngine e, Action<object?>? source, params string[] queries)
        {
            var things = Things();
            e.AddSource("things", () => things);
            e.Mutations.Enabled = true;
            foreach (var q in queries)
            {
                var r = e.Execute(q, options: new QueryOptions { AllowMutation = q.Contains("| set") || q.Contains("| call") });
                if (!r.Ok) throw new InvalidOperationException(q + ": " + r.Diagnostics[0].Message);
                AgentFormat.Render(r, OutputFormat.Table);
                r.ToJson();
            }
        }

        private static readonly string[] Reads =
        {
            "things", "things | select Name Tone Cell At Map Coins Time Json Shape.Radius Grid.Size Two", "things | where Tone == \"High\" and Name matches \"th.*g\" | count",
            "things | sort Cell | group-by Tone", "things | distinct Cell | count", "things | recurse | count", "things | get Coin", "things | where Shape is Circle | select $ref $type $path", "things | select Map[\"(1, 0)\"] Coins.a", "things | where Named == \"Two\" | count",
            "things | where Nam == 1 | count", "things | select c=(Coin == 5) t=(Tone in [\"Low\"]) Time",
        };

        private static void Literal(RqlEngine e, Type type, params string[] texts)
        {
            foreach (var text in texts)
                if (!e.TryEvaluateValue(text, type, out _, out var error)) throw new InvalidOperationException(text + ": " + error);
        }

        /// <summary>One part each, so a failure names what keeps the context.</summary>
        public static readonly Dictionary<string, Action<RqlEngine, Action<object?>>> Parts = new Dictionary<string, Action<RqlEngine, Action<object?>>>
        {
            ["load only"] = (e, s) => { },
            ["read, compiled"] = (e, s) => Queries(new RqlEngine(), s, Reads),
            ["read, reflection"] = (e, s) => Queries(new RqlEngine(AccessorMode.Reflection), s, Reads),
            ["read, the host's engine"] = (e, s) =>
            {
                s(Things());
                foreach (var q in new[] { "plugin", "plugin | select Name Tone Cell", "plugin | where Nme == 1 | count", "plugin | describe", "plugin | where Tone == \"High\" | count" }) e.Execute(q);
                e.DescribeTypes();
                AgentFormat.Schema(e);
            },
            ["adapters"] = (e, s) =>
            {
                var own = new RqlEngine();
                own.AddAdapter(new ThingAdapter());
                own.AddAdapter(new CellAdapter());
                own.AddAdapter(new Vec());
                own.EnumAliases = t => t == typeof(Tone) ? new Dictionary<string, string> { ["loud"] = "High" } : null;
                own.TypeWarning = (t, text) => { };
                Queries(own, s, Reads.Concat(new[] { "things | select double", "things | where Tone == \"loud\" | set Cell = \"(3)\"", "things | select $ref | first 1", "things | where Name == \"thing\" | set Name = \"b\"" }).ToArray());
            },
            ["present"] = (e, s) =>
            {
                foreach (var v in new object[] { new Thing(), Things(), new Cell(), Tone.High, Named.One, new Coin(), new[] { new Coin() }, new Two(), new Grid(), new Dictionary<Cell, Thing> { [new Cell()] = new Thing() }, new Built(1), typeof(Thing), typeof(Thing).GetMethods()[0], Task(), (new Cell(), new Thing()) })
                    foreach (var engine in new[] { e, new RqlEngine(AccessorMode.Reflection) })
                        AgentFormat.Render(engine.Present(v), OutputFormat.Table);
            },
            ["converters"] = (e, s) =>
            {
                Literal(e, typeof(Coin), "5");
                Literal(e, typeof(List<Coin>), "[1, 2]");
                Literal(e, typeof(Named), "\"One\"", "Two");
                Literal(e, typeof(Dictionary<string, Coin>), "{a: 1}");
                Literal(e, typeof(Thing), "{Coin: 7, Time: 9}");
                e.Present(new Thing());
                e.Present(new Coin());
            },
            ["converters, the host's options"] = (e, s) =>
            {
                foreach (var options in new[] { JsonSerializerOptions.Default, JsonSerializerOptions.Web, new JsonSerializerOptions(JsonSerializerDefaults.Web) })
                {
                    var own = new RqlEngine { JsonOptions = () => options };
                    Literal(own, typeof(Coin), "5");
                    Literal(own, typeof(Thing), "{Coin: 7, Time: 9}");
                    own.Present(new Thing());
                }
            },
            ["literals"] = (e, s) =>
            {
                Literal(e, typeof(Thing), "{Name: \"a\", Tone: Low, Cell: {X: 1}, Built: {A: 1}, Shape: {\"$type\": \"Circle\", Radius: 2}, Any: 5}");
                Literal(e, typeof(IShape), "{\"$type\": \"Square\", Side: 2}");
                Literal(e, typeof(IShape), "{\"$type\": \"Ring<int>\", Inner: 3}");
                Literal(e, typeof(IComparable), "5");
                Literal(e, typeof(Built), "{A: 1, B: \"x\"}");
                Literal(e, typeof(Dictionary<Cell, Tone>), "{\"{\\\"X\\\":1}\": \"Low\"}");
                Literal(e, typeof(List<Cell>), "[{X: 1}, {Y: 2}]");
                Literal(e, typeof(Cell?), "{X: 1}");
                Literal(e, typeof(Two), "[1, 2]");
                Literal(e, typeof(Tone), "low", "High", "1");
                e.LiteralShapes(typeof(Built));
            },
            ["types named in the host's own"] = (e, s) =>
            {
                // "$type" for a base that lives outside: its index must not keep the types inside.
                e.TryEvaluateValue("{\"$type\": \"" + nameof(Grid) + "\"}", typeof(IEnumerable), out _, out _);
                e.TryEvaluateValue("{\"$type\": \"Nothing\"}", typeof(Exception), out _, out _);
                e.TryEvaluateValue("{\"$type\": \"Failed\"}", typeof(Exception), out _, out _);
            },
            ["mutations"] = (e, s) => Queries(new RqlEngine(), s, "things | set Name = \"x\", Tone = \"Low\", Cell.X = 5, Coin = 3", "things | call Take({X: 1})", "things | call Pay(5)", "things | call Take({\"$type\": \"Circle\"})", "things | first 1 | set Shape = {\"$type\": \"Square\", Side: 3}, Map[\"{\\\"X\\\":1,\\\"Y\\\":0}\"] = \"High\""),
            ["describe"] = (e, s) =>
            {
                Queries(new RqlEngine(), s, "things | describe", "things | get Cell | describe", "things | get Coin | describe");
                foreach (var t in new[] { typeof(Thing), typeof(Cell), typeof(Tone), typeof(Coin), typeof(List<Thing>), typeof(Built) }) Describe.TypeDescriptor(e, t);
                AgentFormat.TypeSchema(e, typeof(Thing));
            },
            ["kinds"] = (e, s) =>
            {
                TypeModel.TreatAsList(typeof(Grid));
                e.Present(new Grid());
                TypeModel.TreatAsObject(typeof(Grid));
                e.Present(new Grid());
            },
            ["failures"] = (e, s) =>
            {
                var own = new RqlEngine();
                own.AddSource("f", () => throw new Failed());
                own.AddSource("g", () => new Throws());
                own.Execute("f");
                own.Execute("g");
                own.Execute("g | select V");
                own.Present(new Throws());
            },
        };

        public class Failed : Exception { }
        public class Throws { public int V => throw new Failed(); }
        private static async System.Threading.Tasks.Task<Thing> Task() { await System.Threading.Tasks.Task.CompletedTask; return new Thing(); }

        public static void Run(string part, object? engine, Action<object?> source)
        {
            var e = engine as RqlEngine ?? new RqlEngine();
            foreach (var p in Parts)
                if (part == "" || p.Key == part) p.Value(e, source);
        }
    }
}
