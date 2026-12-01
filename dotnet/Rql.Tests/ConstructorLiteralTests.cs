using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>ADR-0015: object literals build types through a public constructor, parameters bound by name (spec §4.5).</summary>
    public class ConstructorLiteralTests
    {
        public struct Vec { public float x, y, z; }
        public enum Mode { Low, High }

        public class CtorOnly
        {
            public static int Constructed;
            public CtorOnly(Vec position) { Constructed++; Position = position; }
            public Vec Position { get; }
            public string Label { get; set; } = "none";
        }

        public record Positional(Vec Position, Mode Tint = Mode.High, int? Count = 3);
        public record Derived(Vec Position, string Name) : Positional(Position);
        public record Nested(Positional Inner, List<Positional> More, Dictionary<string, Positional>? ByName = null, Positional[]? Array = null);

        public readonly struct Span
        {
            public Span(int min, int max) { Min = min; Max = max; }
            public int Min { get; }
            public int Max { get; }
        }

        public readonly record struct Cell(int X, int Y);

        public class Box<T> { public Box(T value) { Value = value; } public T Value { get; } }

        public class Mixed
        {
            public Mixed(int size) { Size = size; }
            public int Size { get; }
            public int Level { get; init; }
            public required string Title { get; set; }
            public readonly int Fixed = 7;
        }

        /// <summary>Buildable today; `Seed` can only come from the constructor.</summary>
        public class Optional
        {
            public static int Parameterless;
            public Optional() { Parameterless++; }
            public Optional(int seed, string name = "ctor") { Seed = seed; Name = name; }
            public int Seed { get; }
            public string Name { get; set; } = "default";
            public int Fixed { get; } = 1;
        }

        public class Several
        {
            public string Used = "";
            public Several(int a) { Used = "a"; A = a; }
            public Several(int a, int b) { Used = "ab"; A = a; B = b; }
            public Several(int a, string c, bool d = true) { Used = "acd"; A = a; C = c; }
            public int A { get; }
            public int B { get; set; }
            public string? C { get; }
        }

        public class Tied
        {
            public Tied(int value) { Used = "int"; }
            public Tied(double value) { Used = "double"; }
            public Tied(string value) { Used = "string"; }
            public string Used { get; }
        }

        public class Marked
        {
            public Marked(int a) { Used = "a"; }
            [JsonConstructor] public Marked(int a, int b) { Used = "ab"; }
            public string Used { get; }
        }

        public class Throws { public Throws(int value) { throw new ArgumentOutOfRangeException(nameof(value), "must be positive"); } }
        public class PrivateOnly { private PrivateOnly(int a) { } }
        public class ByRef { public ByRef(ref int a) { } }
        public class ByIn { public ByIn(in Vec at) { At = at; } public Vec At { get; } }
        public ref struct Window<T> { }
        public class StackOnly { public StackOnly(System.ReadOnlySpan<int> data, int n = 0) { } public StackOnly(Window<int> data) { } public StackOnly(int count) { Count = count; } public int Count { get; } }
        public class SpanOnly { public SpanOnly(System.Span<int> data) { } }
        public class UndefinedDefault { public UndefinedDefault(int id, Mode? mode = (Mode)77, DayOfWeek? day = DayOfWeek.Friday) { Seen = (mode, day); } public (Mode?, DayOfWeek?) Seen { get; } }
        public class CopyOnly { public CopyOnly(CopyOnly other) { } }
        public class Link { public Link(Link? next) { Next = next; } public Link? Next { get; } }
        public class CaseClash { public CaseClash(int ab, int AB) { First = ab; Second = AB; } public int First { get; } public int Second { get; } }

        public class Defaults
        {
            public Defaults(Vec at, Vec? maybe, string text, Mode mode = Mode.High, Mode? other = Mode.High, decimal money = 1.5m, DateTime when = default, Action? done = null, long n = 5)
            { At = at; Maybe = maybe; Text = text; Mode = mode; Other = other; Money = money; N = n; Done = done; }
            public Vec At { get; }
            public Vec? Maybe { get; }
            public string Text { get; }
            public Mode Mode { get; }
            public Mode? Other { get; }
            public decimal Money { get; }
            public long N { get; }
            public Action? Done { get; }
        }

        public class Guarded
        {
            public Guarded(int open, int locked, int hidden, int shadow, int readOnly) { Open = open; Locked = locked; Hidden = hidden; Shadow = shadow; ReadOnly = readOnly; }
            public int Open { get; }
            [RqlReadOnly] public int Locked { get; }
            [RqlIgnore] public int Hidden { get; }
            public int Shadow { get; }
            public int ReadOnly { get; }
        }

        public class Validated
        {
            public Validated(int hp, int raw) { Hp = hp; Raw = raw; }
            public int Hp { get; private set; }
            public int Raw { get; }
            public void Store(int hp) => Hp = hp;
        }

        public class ValidatedAdapter : RqlTypeAdapter<Validated>
        {
            protected override void Members(MemberTable<Validated> m) =>
                m.Add("Hp", v => v.Hp, (v, hp) => v.Store(hp), (v, hp) => hp > 100 ? "at most 100" : null);
        }

        public class GuardedAdapter : RqlTypeAdapter<Guarded>
        {
            protected override void Members(MemberTable<Guarded> m)
            {
                m.Hide("Shadow");
                m.Untyped.ReadOnly("ReadOnly");
            }
        }

        public class Loose { public Loose(int secret) { Kept = secret; } public int Kept { get; } }
        public class Secretive { public Secretive(Stream? secret, int n) { S = secret; N = n; } public Stream? S { get; } public int N { get; } }
        public class Disposable : IDisposable { public Disposable(int a) { } public void Dispose() { } }

        public class Scene { public Scene(int x) { Constructed++; X = x; } public static int Constructed; public int X { get; } }
        public class SceneAdapter : RqlTypeAdapter<Scene> { protected override bool? Alive(Scene value) => true; }

        public abstract class Shape { public string? Tag { get; set; } }
        public class Circle : Shape { public Circle(float radius) { Radius = radius; } public float Radius { get; } }

        public class Part { }
        public class Owner { public Owner(Part? part) { Part = part; } public Part? Part { get; } public Part? Later { get; set; } }

        public class Target
        {
            public int Id => 1;
            public CtorOnly? Only { get; set; }
            public List<string> Log { get; } = new List<string>();
            [RqlCallable] public string Take(CtorOnly only, int n) => "only";
            [RqlCallable] public string Take(Span span, int n) => "span " + span.Min + ".." + span.Max;
        }

        private static RqlEngine Engine(AccessorMode mode = AccessorMode.Compiled, Action<RqlEngine>? configure = null)
        {
            var e = new RqlEngine(mode);
            e.Mutations.Enabled = true;
            configure?.Invoke(e);
            return e;
        }

        private static T Build<T>(string text, Action<RqlEngine>? configure = null)
        {
            object? last = null;
            foreach (var mode in new[] { AccessorMode.Reflection, AccessorMode.Compiled })
            {
                Assert.True(Engine(mode, configure).TryEvaluateValue(text, typeof(T), out last, out var error), error);
            }
            return (T)last!;
        }

        private static string Fails<T>(string text, Action<RqlEngine>? configure = null)
        {
            Assert.False(Engine(configure: configure).TryEvaluateValue(text, typeof(T), out _, out var error));
            return error!;
        }

        [Fact]
        public void ConstructorOnlyClass()
        {
            var v = Build<CtorOnly>("{Position: {x: 1, y: 2, z: 3}, Label: \"a\"}");
            Assert.Equal((2f, "a"), (v.Position.y, v.Label));
            Assert.Equal("none", Build<CtorOnly>("{position: {x: 1}}").Label);
            Assert.Equal(0f, Build<CtorOnly>("{}").Position.x);
        }

        [Fact]
        public void Records()
        {
            Assert.Equal(new Positional(new Vec { x = 1 }, Mode.Low, null), Build<Positional>("{Position: {x: 1}, Tint: \"Low\", Count: null}"));
            Assert.Equal(new Positional(default), Build<Positional>("{}"));
            Assert.Equal(new Derived(new Vec { x = 4 }, "n") { Count = 9 }, Build<Derived>("{Position: {x: 4}, Name: \"n\", Count: 9}"));
            Assert.Equal(new Cell(1, 2), Build<Cell>("{X: 1, Y: 2}"));
        }

        [Fact]
        public void ReadonlyStructs()
        {
            Assert.Equal((3, 4), (Build<Span>("{Min: 3, max: 4}").Min, Build<Span>("{Min: 3, max: 4}").Max));
            Assert.Equal(0, Build<Span>("{Max: 4}").Min);
            Assert.Equal(0, Build<Span>("{}").Max);
            Assert.Equal(5, Build<Span?>("{Min: 5}")!.Value.Min);
            Assert.Null(Build<Span?>("null"));
            Assert.Equal("v", Build<KeyValuePair<string, int>>("{Key: \"v\", Value: 2}").Key);
            Assert.Equal(2, Build<Tuple<string, int>>("{Item1: \"v\", Item2: 2}").Item2);
        }

        [Fact]
        public void NestedValuesListsGenericsAndEnums()
        {
            var v = Build<Nested>("{Inner: {Tint: \"Low\"}, More: [{Count: 1}, {Count: 2}], ByName: {a: {Count: 5}}, Array: [{Count: 6}]}");
            Assert.Equal(Mode.Low, v.Inner.Tint);
            Assert.Equal(new int?[] { 1, 2 }, v.More.Select(x => x.Count));
            Assert.Equal((5, 6), (v.ByName!["a"].Count, v.Array![0].Count));
            Assert.Equal(new[] { 1, 2 }, Build<Box<List<int>>>("{Value: [1, 2]}").Value);
            Assert.Equal(3, Build<Box<Span>>("{value: {Max: 3}}").Value.Max);
            Assert.Null(Build<Link>("{Next: {Next: null}}").Next!.Next);
            Assert.Equal("'Inner': 'Count': expected a number", Fails<Nested>("{Inner: {Count: \"x\"}}"));
        }

        [Fact]
        public void InitRequiredAndReadOnlyMembersBesideTheConstructor()
        {
            var v = Build<Mixed>("{Size: 2, Level: 3, Title: \"t\"}");
            Assert.Equal((2, 3, "t"), (v.Size, v.Level, v.Title));
            Assert.Null(Build<Mixed>("{Size: 2}").Title); // missing values are zeros, required or not
            Assert.Equal("member 'Fixed' of Mixed is read-only; constructors: Mixed(int size); members: Level Title", Fails<Mixed>("{Size: 1, Fixed: 2}"));
        }

        [Fact]
        public void BuildableTypesKeepTheirParameterlessConstructor()
        {
            Optional.Parameterless = 0;
            Assert.Equal(("n", 0), (Build<Optional>("{Name: \"n\"}").Name, Build<Optional>("{}").Seed));
            Assert.Equal(4, Optional.Parameterless);
            // A read-only member some constructor takes.
            var v = Build<Optional>("{Seed: 5, Name: \"n\"}");
            Assert.Equal((5, "n", 4), (v.Seed, v.Name, Optional.Parameterless));
            Assert.Equal("ctor", Build<Optional>("{Seed: 5}").Name);
            Assert.Equal("member 'Fixed' of Optional is read-only", Fails<Optional>("{Fixed: 5}"));
            Assert.Equal("no member 'sead' on Optional", Fails<Optional>("{sead: 5}"));
        }

        [Fact]
        public void ConstructorIsChosenByTheKeys()
        {
            Assert.Equal("a", Build<Several>("{a: 1}").Used);
            Assert.Equal("ab", Build<Several>("{A: 1, B: 2}").Used);
            Assert.Equal("acd", Build<Several>("{A: 1, C: \"c\"}").Used);
            var v = Build<Several>("{A: 1, B: 2, C: \"c\"}");
            Assert.Equal(("acd", 2), (v.Used, v.B));
            Assert.Equal("a", Build<Several>("{}").Used);
            Assert.Equal("ab", Build<Marked>("{a: 1}").Used);
            Assert.Equal("string", Build<Tied>("{value: \"x\"}").Used);
            Assert.Equal("the keys fit 3 constructors of Tied equally well: Tied(int value) | Tied(double value) | Tied(string value); name the parameters of one", Fails<Tied>("{}"));
            Assert.StartsWith("the keys fit 3 constructors", Fails<Tied>("{value: 1}"));
        }

        [Fact]
        public void UnknownAndRepeatedKeys()
        {
            Assert.Equal("no parameter or member 'Positon' on CtorOnly (did you mean 'Position'?); constructors: CtorOnly(Vec position); members: Label", Fails<CtorOnly>("{Positon: {}}"));
            Assert.StartsWith("parameter 'position' is named twice", Fails<CtorOnly>("{Position: {}, position: {}}"));
            Assert.Equal((1, 2), (Build<CaseClash>("{ab: 1, AB: 2}").First, Build<CaseClash>("{ab: 1, AB: 2}").Second));
            Assert.StartsWith("no parameter or member 'aB'", Fails<CaseClash>("{aB: 1}"));
        }

        [Fact]
        public void DefaultsFillWhatIsNotNamed()
        {
            var v = Build<Defaults>("{N: 6}");
            Assert.Equal((0f, (Vec?)null, (string?)null, Mode.High, (Mode?)Mode.High, 1.5m, 6L), (v.At.x, v.Maybe, v.Text, v.Mode, v.Other, v.Money, v.N));
            Assert.Null(v.Done);
            Assert.StartsWith("no parameter or member 'Done'", Fails<Defaults>("{Done: null}"));
            Assert.Equal(2f, Build<ByIn>("{At: {y: 2}}").At.y);
            Assert.Equal(((Mode?)77, (DayOfWeek?)DayOfWeek.Friday), Build<UndefinedDefault>("{id: 1}").Seen);
            Assert.Equal((null, (DayOfWeek?)DayOfWeek.Monday), Build<UndefinedDefault>("{mode: null, day: Monday}").Seen);
        }

        [Fact]
        public void TypesWithoutAUsableConstructorAreRefusedAsBefore()
        {
            Assert.StartsWith("cannot construct PrivateOnly", Fails<PrivateOnly>("{a: 1}"));
            Assert.StartsWith("cannot construct ByRef", Fails<ByRef>("{a: 1}"));
            Assert.StartsWith("cannot construct SpanOnly", Fails<SpanOnly>("{data: [1]}"));
            Assert.Equal(0, Build<StackOnly>("{}").Count);
            Assert.Equal("no parameter or member 'data' on StackOnly; constructors: StackOnly(int count)", Fails<StackOnly>("{data: [1]}"));
            Assert.StartsWith("cannot construct CopyOnly", Fails<CopyOnly>("{other: null}"));
            Assert.Equal("the constructor Throws(int value) failed: must be positive (Parameter 'value')", Fails<Throws>("{value: 1}"));
        }

        [Fact]
        public void ResourcesAreNeverOpenedByALiteral()
        {
            var path = Path.Combine(Path.GetTempPath(), "rql-ctor-" + Guid.NewGuid().ToString("N"));
            Assert.StartsWith("cannot construct", Fails<FileStream>("{path: \"" + path.Replace("\\", "/") + "\", mode: \"Create\"}"));
            Assert.StartsWith("cannot construct", Fails<TextWriter>("{\"$type\": \"StreamWriter\", path: \"" + path.Replace("\\", "/") + "\"}"));
            Assert.StartsWith("cannot construct", Fails<FileInfo>("{fileName: \"a\"}"));
            Assert.StartsWith("cannot construct", Fails<Disposable>("{a: 1}"));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void DeniedMembersAreNotWritableThroughAParameter()
        {
            void Configure(RqlEngine e) => e.AddAdapter(new GuardedAdapter());
            Assert.Equal((1, 0, 0), (Build<Guarded>("{Open: 1}", Configure).Open, Build<Guarded>("{}", Configure).Locked, Build<Guarded>("{}", Configure).Hidden));
            foreach (var key in new[] { "Locked", "locked", "ReadOnly", "readOnly" })
                Assert.Contains("is read-only", Fails<Guarded>("{Open: 1, " + key + ": 5}", Configure));
            foreach (var key in new[] { "Hidden", "hidden", "Shadow", "shadow" })
                Assert.StartsWith("no parameter or member '" + key + "'", Fails<Guarded>("{Open: 1, " + key + ": 5}", Configure));
        }

        [Fact]
        public void WritePolicyCoversMembersAndParameters()
        {
            Action<RqlEngine> deny(params string[] names) => e => e.Mutations.CanWrite = (t, m) => !names.Contains(m.Name);
            void Denied<T>(string text, Action<RqlEngine> configure) =>
                Assert.Equal("permission-denied", Assert.Throws<RqlException>(() => Engine(configure: configure).TryEvaluateValue(text, typeof(T), out _, out _)).Code);
            Denied<CtorOnly>("{position: {}}", deny("Position"));
            Denied<CtorOnly>("{Label: \"x\"}", deny("Label"));
            Denied<Loose>("{secret: 1}", deny("secret"));
            Denied<Span>("{Min: 1}", deny("Min"));
            Denied<Nested>("{Inner: {Tint: \"Low\"}}", deny("Tint"));
            Assert.Equal(1, Build<Loose>("{secret: 1}", deny("Kept")).Kept);
        }

        public class Inner { public int A { get; set; } }
        public class NeedsInner { public NeedsInner(Inner inner) { } public int N { get; set; } }
        private sealed class NeedsInnerFactory : RqlTypeAdapter<NeedsInner>
        {
            public override object? CreateForLiteral(Type type, object? outer) => new NeedsInner(new Inner());
        }

        // The schema lists the parameter types of constructors that literals bind, not of any constructor there is.
        [Fact]
        public void SchemaListsParametersOfBoundConstructorsOnly()
        {
            bool Listed(Action<RqlEngine>? configure)
            {
                var e = Engine(configure: configure);
                e.AddSource("n", () => new NeedsInner(new Inner()));
                return e.DescribeTypes().Any(t => t["name"]!.GetValue<string>() == "Inner");
            }
            Assert.True(Listed(null));
            Assert.False(Listed(e => e.Mutations.Enabled = false));
            Assert.False(Listed(e => e.Mutations.CanConstructFromLiteral = t => t == typeof(NeedsInner) ? false : (bool?)null));
            Assert.False(Listed(e => e.Mutations.LiteralKindOf = t => t == typeof(NeedsInner) ? LiteralKind.Instanced : (LiteralKind?)null));
            Assert.False(Listed(e => e.AddAdapter(new NeedsInnerFactory())));
        }

        [Fact]
        public void MemberValidatorsStillRun()
        {
            void Configure(RqlEngine e) => e.AddAdapter(new ValidatedAdapter());
            var v = Build<Validated>("{Hp: 50, Raw: 2}", Configure);
            Assert.Equal((50, 2), (v.Hp, v.Raw));
            Assert.Equal("'Hp': at most 100", Fails<Validated>("{hp: 500, Raw: 2}", Configure));
        }

        [Fact]
        public void ExcludedTypesAndEngineObjectsStayRefused()
        {
            Assert.StartsWith("no parameter or member 'S'", Fails<Secretive>("{S: null}", e => e.ExcludeTypes(t => t == typeof(Stream))));
            Assert.Equal(1, Build<Secretive>("{N: 1}", e => e.ExcludeTypes(t => t == typeof(Stream))).N);
            Assert.StartsWith("Loose is excluded by the host", Fails<Loose>("{secret: 1}", e => e.ExcludeTypes(t => t == typeof(Loose))));
            Assert.Equal("Loose is excluded by the host; name it", Fails<Loose>("{secret: 1}", e => e.ExcludeTypes(t => t == typeof(Loose)).Mutations.LiteralRefusalHint = t => t == typeof(Loose) ? "name it" : null));
            Assert.Equal("Loose is excluded by the host; name it", Fails<Loose>("{$type: \"Loose\", secret: 1}", e => e.ExcludeTypes(t => t == typeof(Loose)).Mutations.LiteralRefusalHint = t => "name it"));
            Assert.Equal("Loose is excluded by the host", Fails<Loose>("{secret: 1}", e => e.ExcludeTypes(t => t == typeof(Loose)).Mutations.LiteralRefusalHint = t => ""));
            Scene.Constructed = 0;
            Assert.Contains("is an engine object", Fails<Scene>("{x: 1}", e => e.AddAdapter(new SceneAdapter())));
            Assert.Contains("is an engine object", Fails<Loose>("{secret: 1}", e => e.Mutations.CanConstructFromLiteral = t => t == typeof(Loose) ? false : (bool?)null));
            Assert.Equal(0, Scene.Constructed);
            Assert.StartsWith("Loose is an instanced", Fails<Loose>("{secret: 1}", e => e.Mutations.LiteralKindOf = t => LiteralKind.Instanced));
        }

        [Fact]
        public void FactoriesWinOverConstructors()
        {
            object? factory(Type t, object? outer) => t == typeof(CtorOnly) ? new CtorOnly(new Vec { x = 42 }) : null;
            Assert.Equal(42f, Build<CtorOnly>("{Label: \"f\"}", e => e.Mutations.CreateForLiteral = factory).Position.x);
            Assert.Equal("member 'Position' of CtorOnly is read-only", Fails<CtorOnly>("{Position: {x: 1}}", e => e.Mutations.CreateForLiteral = factory));
            Assert.Equal(1, Build<Positional>("{Count: 1}", e => e.Mutations.CreateForLiteral = factory).Count); // not answered
        }

        [Fact]
        public void PolymorphicLiterals()
        {
            var c = (Circle)Build<Shape>("{\"$type\": \"Circle\", Radius: 2, Tag: \"t\"}");
            Assert.Equal((2f, "t"), (c.Radius, c.Tag));
        }

        [Fact]
        public void ValuesOfParametersHaveNoOuter()
        {
            object? made = null;
            void Configure(RqlEngine e)
            {
                e.Mutations.LiteralKindOf = t => t == typeof(Part) ? LiteralKind.Instanced : (LiteralKind?)null;
                e.Mutations.CreateForLiteral = (t, outer) => { if (t == typeof(Part)) { made = outer; return new Part(); } return null; };
            }
            Assert.Contains("Part is an instanced subobject", Fails<Owner>("{Part: {}}", Configure));
            var o = Build<Owner>("{Part: null, Later: {}}", Configure);
            Assert.Same(o, made);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OverloadsAreProbedWithoutConstructing(bool factory)
        {
            var target = new Target();
            var e = Engine();
            if (factory) e.Mutations.CreateForLiteral = (t, outer) => null;
            e.AddSource("target", () => target);
            var mutate = new QueryOptions { AllowMutation = true };
            CtorOnly.Constructed = 0;
            var r = e.Execute("target | call Take({Min: 1, Max: 2}, 3)", null, mutate);
            Assert.True(r.Ok, string.Join("; ", r.Diagnostics.Select(d => d.Message)));
            Assert.Equal(0, CtorOnly.Constructed);
            Assert.Equal("span 1..2", r.Rows![0][2]!.GetValue<string>());
            r = e.Execute("target | call Take({Position: {x: 1}}, 3)", null, mutate);
            Assert.Equal((true, 1), (r.Ok, CtorOnly.Constructed));
            r = e.Execute("target | set Only = {Position: {x: 9}, Label: \"w\"}", null, mutate);
            Assert.True(r.Ok);
            Assert.Equal((9f, "w"), (target.Only!.Position.x, target.Only.Label));
        }

        [Fact]
        public void DeepTiesStayCheap()
        {
            var text = string.Concat(Enumerable.Repeat("{Next: ", 29)) + "null" + string.Concat(Enumerable.Repeat("}", 29));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Contains("equally well", Fails<TiedLink>(text));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        }

        public class TiedLink
        {
            public TiedLink(TiedLink? next, int a) { Next = next; }
            public TiedLink(TiedLink? next, string b) { Next = next; }
            public TiedLink? Next { get; }
        }

        [Fact]
        public void SchemasShowHowToBuildTheType()
        {
            var e = Engine();
            Assert.Equal("CtorOnly {Position Vec ro, Label string} constructors: CtorOnly(Vec position)", AgentFormat.TypeSchema(e, typeof(CtorOnly)));
            Assert.Contains("constructors: Positional(Vec Position, Mode Tint = High, int? Count = 3)", AgentFormat.TypeSchema(e, typeof(Positional)));
            Assert.Contains("constructors: Span(int min, int max)", AgentFormat.TypeSchema(e, typeof(Span)));
            foreach (var t in new[] { typeof(Cell), typeof(Vec), typeof(FileInfo), typeof(Shape) }) Assert.DoesNotContain("constructors", AgentFormat.TypeSchema(e, t));
            e.Mutations.Enabled = false;
            Assert.DoesNotContain("constructors", AgentFormat.TypeSchema(e, typeof(CtorOnly)));
            Assert.DoesNotContain("constructors", AgentFormat.TypeSchema(e, typeof(MyDelegate)));
        }

        [Fact]
        public void LiteralShapesListKeysThatGoTogether()
        {
            var e = Engine();
            string Keys(Type t) => string.Join(" or ", e.LiteralShapes(t).Select(s => string.Join(", ", s.Select(k => k.Name + " " + TypeModel.FriendlyName(k.Type) + (k.Parameter != null ? "*" : "")))));
            Assert.Equal("Position Vec*, Label string", Keys(typeof(CtorOnly)));
            Assert.Equal("Min int*, Max int*", Keys(typeof(Span)));
            Assert.Equal("Min int*, Max int*", Keys(typeof(Span?)));
            Assert.Equal("Seed int*, Name string*", Keys(typeof(Optional)));
            Assert.Equal("secret int*", Keys(typeof(Loose)));
            Assert.Equal("x float, y float, z float", Keys(typeof(Vec)));
            Assert.Equal("A int*, C string*, d bool*, Used string, B int", Keys(typeof(Several)));
            Assert.Equal("value int* or value double* or value string*", Keys(typeof(Tied)));
            Assert.Equal("", Keys(typeof(List<int>)));
            foreach (var kind in new[] { LiteralKind.Engine, LiteralKind.Instanced })
            {
                e.Mutations.LiteralKindOf = t => kind;
                Assert.Equal(kind == LiteralKind.Engine ? "" : "Label string", Keys(typeof(CtorOnly)));
                Assert.DoesNotContain("constructors", AgentFormat.TypeSchema(e, typeof(CtorOnly)));
            }
        }

        [Fact]
        public void SchemasIncludeParameterTypes()
        {
            var e = Engine();
            e.AddSource("holder", () => new PartHolder());
            Assert.Contains(e.DescribeTypes(), d => d["name"]!.GetValue<string>() == nameof(Extra));
            e.Mutations.Enabled = false;
            Assert.DoesNotContain(e.DescribeTypes(), d => d["name"]!.GetValue<string>() == nameof(Extra));
        }

        public class Extra { public int N { get; set; } }
        public class NeedsExtra { private readonly Extra _e; public NeedsExtra(Extra extra) { _e = extra; } }
        public class PartHolder { public NeedsExtra? Needs { get; set; } }

        public delegate void MyDelegate(int a);
        public class Pointers { public IntPtr Ptr => new IntPtr(0x1234); public int Id => 1; public MyDelegate? Last; [RqlCallable] public void Run(MyDelegate a) { } }
        public class PointerHolder { public PointerHolder(IntPtr handle, nint size = 5) { Size = size; } public nint Size { get; } }

        [Fact]
        public void DelegatesAndNativePointersAreNeverBuilt()
        {
            var e = Engine();
            e.AddSource("h", () => new Pointers());
            foreach (var arg in new[] { "{method: Ptr}", "{}" })
                Assert.Contains("cannot construct MyDelegate", e.Execute("h | call Run(" + arg + ")", null, new QueryOptions { AllowMutation = true, DryRun = true }).Diagnostics[0].Message);
            Assert.Equal((nint)5, Build<PointerHolder>("{}").Size);
            Assert.StartsWith("no parameter or member 'handle'", Fails<PointerHolder>("{handle: 1}"));
        }

        public class Live { public int Id => 7; public float Speed { get; set; } }
        public struct Handle { public Handle(Live owner) { Owner = owner; } public Live? Owner { get; } public float Speed { get => Owner!.Speed; set => Owner!.Speed = value; } }
        public class HandleAdapter : RqlTypeAdapter<Handle> { protected override void Members(MemberTable<Handle> m) => m.WritesThrough(); }

        [Fact]
        public void HandlesAreNotBoundToLiveObjects()
        {
            Assert.Equal("member 'Owner' of Handle is read-only", Fails<Handle>("{Owner: null, Speed: 9}", e => e.AddAdapter(new HandleAdapter())));
        }

        public class Priv { public Priv(int secret, int kept, int plain) { this.secret = secret; this.kept = kept; hp = plain; } [RqlIgnore] private int secret; [RqlReadOnly] private int kept; private int hp; public int Plain => hp + secret + kept; }
        public class Twin { public int owner; [RqlIgnore] public int Owner; public Twin(int Owner) { this.Owner = Owner; } }
        public class Serialized { private int hp; public Serialized(int hp) { this.hp = hp; } public int Read() => hp; }
        public class SerializedAdapter : RqlTypeAdapter<Serialized>
        {
            protected override void Members(MemberTable<Serialized> m) { m.Untyped.IncludeFields(f => true); m.Hide("hp"); }
        }
        public class AsyncResource : IAsyncDisposable { public AsyncResource(string path) { } public System.Threading.Tasks.ValueTask DisposeAsync() => default; }

        [Fact]
        public void HiddenMembersOfAnyVisibilityStayHidden()
        {
            foreach (var key in new[] { "secret", "Secret", "kept" }) Assert.StartsWith("no parameter or member", Fails<Priv>("{" + key + ": 5}"));
            Assert.Equal(5, Build<Priv>("{plain: 5}").Plain);
            Assert.StartsWith("no parameter or member", Fails<Twin>("{Other: 5}"));
            Assert.Equal((5, 0), (Build<Twin>("{Owner: 5}").owner, Build<Twin>("{Owner: 5}").Owner)); // the visible `owner`, assigned
            Assert.Equal(5, Build<Serialized>("{hp: 5}").Read());
            Assert.StartsWith("no parameter or member", Fails<Serialized>("{hp: 5}", e => e.AddAdapter(new SerializedAdapter())));
            Assert.StartsWith("cannot construct", Fails<AsyncResource>("{path: \"a\"}"));
        }

        public class InCopy { public InCopy(in InCopy other) { } public InCopy(int x) { X = x; } public int X { get; } }
        public class Entity { public Entity() { } public Entity(int id) { Id = id; } public int Id { get; set; } }

        [Fact]
        public void CopyConstructorsByReferenceAndIdentity()
        {
            Assert.Equal(0, Build<InCopy>("{}").X);
            Assert.Equal(4, Build<Entity>("{Id: 4}").Id); // a new object's identity is chosen, not changed
        }

        public class Anchor : IEnumerable<int> { public int Id => 1; public IEnumerator<int> GetEnumerator() { yield return 1; } System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator(); }
        public class Follow { public Follow(Anchor target) { Used = "anchor"; } public Follow(Vec target) { Used = "vec"; } public string Used { get; } }
        public class Scenery { public int Id => 1; public Anchor Anchor { get; } = new Anchor(); public Follow? F { get; set; } }

        [Fact]
        public void TiesAreBrokenByTheValuesKind()
        {
            var s = new Scenery();
            var e = Engine();
            e.AddSource("s", () => s);
            var r = e.Execute("s | set F = {target: Anchor}", null, new QueryOptions { AllowMutation = true });
            Assert.True(r.Ok, string.Join("; ", r.Diagnostics.Select(d => d.Message)));
            Assert.Equal("anchor", s.F!.Used);
            Assert.Equal("anchor", Build<Follow>("{target: null}").Used);
            Assert.Equal("vec", Build<Follow>("{target: {x: 1}}").Used);
            Assert.StartsWith("the keys fit 2", Fails<Follow>("{}"));
        }

        public class AdapterFactory : RqlTypeAdapter<CtorOnly>
        {
            public override object? CreateForLiteral(Type type, object? outer) => new CtorOnly(new Vec { x = 3 });
        }

        [Fact]
        public void AdapterFactoriesShowNoConstructors()
        {
            var e = Engine();
            e.AddAdapter(new AdapterFactory());
            Assert.DoesNotContain("constructors", AgentFormat.TypeSchema(e, typeof(CtorOnly)));
            Assert.Equal(new[] { "Label" }, e.LiteralShapes(typeof(CtorOnly)).Single().Select(k => k.Name));
        }

        public class InnerHolder { public int Id => 1; public Inst? I { get; set; } public StructHolder S { get; set; } }
        public class Inst { public Inst(int a) { A = a; } public int A { get; } }
        public class Sub { }
        public readonly struct StructHolder { public StructHolder(Sub? sub) { Sub = sub; } public Sub? Sub { get; } }

        [Fact]
        public void InstancedTypesAndOuters()
        {
            var h = new InnerHolder();
            object? outerSeen = null;
            var e = Engine();
            e.AddSource("h", () => h);
            e.Mutations.LiteralKindOf = t => t == typeof(Inst) || t == typeof(Sub) ? LiteralKind.Instanced : (LiteralKind?)null;
            e.Mutations.CreateForLiteral = (t, outer) => { if (t != typeof(Sub)) return null; outerSeen = outer; return new Sub(); };
            var mutate = new QueryOptions { AllowMutation = true };
            Assert.Contains("cannot construct Inst", e.Execute("h | set I = {A: 1}", null, mutate).Diagnostics[0].Message);
            Assert.True(e.Execute("h | set S = {Sub: {}}", null, mutate).Ok);
            Assert.Same(h, outerSeen); // a struct passes its own outer on
        }

        public class Calls
        {
            public int Id => 1;
            [RqlCallable] public string Tag(CtorOnly? only = null, string label = "d") => (only != null ? "only " : "none ") + label;
            [RqlCallable] public string Def(CtorOnly? only = null) => only != null ? "only" : "none";
            [RqlCallable] public string Pick(CtorOnly only) => "only";
            [RqlCallable] public string Pick(Entity entity, int n = 0) => "entity " + entity.Id;
            [RqlCallable] public string One(CtorOnly only) => only.Label;
            [RqlCallable] public string OddDefault([System.Runtime.InteropServices.Optional, System.Runtime.CompilerServices.DateTimeConstant(5)] long odd) => "odd " + odd;
            [RqlCallable] public string NullableEnum(int n, Mode? mode = Mode.High, in int m = 5, long l = 6, Vec v = default) => n + " " + mode + " " + m + l + v.x;
        }

        [Theory]
        [InlineData("Tag({label: \"x\"})", "none x")]
        [InlineData("Def({})", "none")]
        [InlineData("Pick({})", "entity 0")]
        [InlineData("Pick({Position: {x: 1}})", "only")]
        [InlineData("Tag({Position: {x: 1}})", "only d")]
        [InlineData("One({Label: \"l\"})", "l")]
        [InlineData("NullableEnum(3)", "3 High 560")]
        [InlineData("OddDefault()", "odd 0")]
        [InlineData("One({only: {Label: \"l\"}})", "l")]
        public void CallsThatResolvedBeforeResolveTheSameWay(string call, string expected)
        {
            var e = Engine();
            e.AddSource("c", () => new Calls());
            var r = e.Execute("c | call " + call, null, new QueryOptions { AllowMutation = true });
            Assert.True(r.Ok, string.Join("; ", r.Diagnostics.Select(d => d.Message)));
            Assert.Equal(expected, r.Rows![0][2]!.GetValue<string>());
        }

        public class BadAttribute : Attribute { public BadAttribute() { throw new InvalidOperationException("boom"); } }
        public class BadlyMarked { public BadlyMarked() { } [Bad] public BadlyMarked(int a) { A = a; } public int A { get; } public int B { get; set; } }

        [Fact]
        public void TypesBuiltByAssigningMembersNeverLookUpTheirConstructors()
        {
            var e = Engine();
            foreach (var type in new[] { typeof(BadlyMarked), typeof(Span) }) Assert.True(e.TryEvaluateValue("{}", type, out _, out var error), error);
            Assert.True(e.TryEvaluateValue("{B: 2}", typeof(BadlyMarked), out _, out _));
            Assert.False(e.TryEvaluateValue("{Nope: 2}", typeof(BadlyMarked), out _, out _));
            Assert.False(e.Types.Info(typeof(BadlyMarked)).HasConstruction);
            Assert.False(e.Types.Info(typeof(Span)).HasConstruction);
            Assert.True(e.TryEvaluateValue("{A: 3}", typeof(BadlyMarked), out _, out _));
            Assert.True(e.Types.Info(typeof(BadlyMarked)).HasConstruction);
        }

        [Fact]
        public void MetadataThatDoesNotLoadIsIgnored()
        {
            Assert.Equal(2, Build<BadlyMarked>("{B: 2}").B);
            Assert.Equal(3, Build<BadlyMarked>("{A: 3}").A);
        }
    }
}
