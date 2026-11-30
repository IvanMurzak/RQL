using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>Spec §1.1 "Enumerable objects" and §3 (ADR-0016): which enumerable types are objects, which members exist and how they are read.</summary>
    [Collection("process-wide kinds")] // TreatAsObject clears every model
    public class TypeShapeTests
    {
        public abstract class Items : IEnumerable<int>
        {
            public IEnumerator<int> GetEnumerator() { yield return 1; }
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        public class Readable : Items { public int Size => 1; }
        public class Settable : Items { public int Capacity { get; set; } public string Label = ""; }
        public class Inherited : Settable { }
        public class InitOnly : Items { public readonly int Fixed = 1; public int Private { get; private set; } }
        public class Hooked : Items { public Action? Changed { get; set; } public event Action? Evt { add { } remove { } } }
        public class Ignored : Items { [RqlIgnore] public int Hidden { get; set; } [RqlReadOnly] public int Ro { get; set; } }
        public class WithAdd : Items { public int Capacity { get; set; } public void Add(int i) { } }
        public class Indexed : Items { public int Capacity { get; set; } public int this[int i] => i; }
        public class Keyed : Items { public int Capacity { get; set; } public int this[string key] => 0; }
        public class Counted : Items, IReadOnlyCollection<int> { public int Capacity { get; set; } public int Count => 1; }
        public class Legacy : ArrayList { public int Extra { get; set; } }
        public class Cursor : Settable, IEnumerator { public object Current => 1; public bool MoveNext() => false; public void Reset() { } }
        public class Untyped : IEnumerable { public int N { get; set; } public IEnumerator GetEnumerator() => new[] { 1, 2 }.GetEnumerator(); }
        [RqlKind(RqlKind.List)] public class ForcedList : Settable { }
        public class BelowForcedList : ForcedList { }
        [RqlKind(RqlKind.Object)] public class ForcedObject : Readable { }
        [RqlKind(RqlKind.Object)] public class ForcedMap : Dictionary<string, int> { public int N { get; set; } }
        public class DeclaredList : Settable { }
        public class DeclaredObject : Readable { }
        public struct SettableStruct : IEnumerable<int> { public int A; public IEnumerator<int> GetEnumerator() { yield return 1; } IEnumerator IEnumerable.GetEnumerator() => GetEnumerator(); }

        [Fact]
        public void EnumerableObjects()
        {
            TypeModel.TreatAsList(typeof(DeclaredList));
            TypeModel.TreatAsObject(typeof(DeclaredObject));
            var expected = new Dictionary<Type, TypeKind>
            {
                [typeof(Readable)] = TypeKind.List, [typeof(Settable)] = TypeKind.Object, [typeof(Inherited)] = TypeKind.Object,
                [typeof(InitOnly)] = TypeKind.List, [typeof(Hooked)] = TypeKind.List, [typeof(Ignored)] = TypeKind.List,
                [typeof(WithAdd)] = TypeKind.List, [typeof(Indexed)] = TypeKind.List, [typeof(Keyed)] = TypeKind.Object,
                [typeof(Counted)] = TypeKind.List, [typeof(Legacy)] = TypeKind.List, [typeof(Cursor)] = TypeKind.List, [typeof(Untyped)] = TypeKind.Object,
                [typeof(ForcedList)] = TypeKind.List, [typeof(BelowForcedList)] = TypeKind.List, [typeof(ForcedObject)] = TypeKind.Object, [typeof(ForcedMap)] = TypeKind.Object,
                [typeof(DeclaredList)] = TypeKind.List, [typeof(DeclaredObject)] = TypeKind.Object, [typeof(SettableStruct)] = TypeKind.Struct,
                [Iterator(1).GetType()] = TypeKind.List, [typeof(string)] = TypeKind.Scalar, [typeof(int[])] = TypeKind.List, [typeof(Dictionary<string, int>)] = TypeKind.Map,
            };
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
            {
                var model = new TypeModel(mode);
                foreach (var (type, kind) in expected) Assert.Equal((type, kind), (type, model.Info(type).Kind));
            }
        }

        // Its parameter copy is a public field.
        private static IEnumerable<int> Iterator(int start) { yield return start; }

        [Fact]
        public void EnumerableObjectsAreBuiltSetAndShown()
        {
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            Assert.True(e.TryEvaluateValue("{Capacity: 3, Label: \"x\"}", typeof(Settable), out var v, out var error), error);
            Assert.Equal((3, "x"), (((Settable)v!).Capacity, ((Settable)v).Label));
            Assert.Equal("{\"Label\":\"x\",\"Capacity\":3}", e.Present(v).Items!.Single()!.ToJsonString());
            e.AddSource("s", () => (Settable)v);
            Assert.True(e.Execute("s | set Capacity = 4", options: new QueryOptions { AllowMutation = true }).Ok);
            Assert.Equal(4, ((Settable)v).Capacity);
            e.AddSource<Settable>("t", () => throw new InvalidOperationException("never read"));
            Assert.Equal(typeof(Settable), e.Sources["t"].DeclaredType);
        }

        /// <summary>
        /// Every public enumerable type of the base library the rule makes an object; all others stay lists. XML nodes list their
        /// children only (a text node is an empty list, its value lost); a typed table is a DataTable, which is an object.
        /// </summary>
        [Fact]
        public void BaseLibraryTypesThatAreObjects()
        {
            var model = new TypeModel(AccessorMode.Reflection);
            var objects = Directory.GetFiles(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "*.dll")
                .SelectMany(f => { try { return TypeModel.LoadableTypes(Assembly.Load(Path.GetFileNameWithoutExtension(f))); } catch (Exception ex) when (ex is BadImageFormatException || ex is IOException) { return Type.EmptyTypes; } })
                .Where(t => t.IsVisible && typeof(IEnumerable).IsAssignableFrom(t) && t != typeof(string))
                .Where(t => model.Info(t).Kind is TypeKind.Object or TypeKind.Struct)
                .Where(t => !typeof(System.Xml.XmlNode).IsAssignableFrom(t))
                .Select(t => t.FullName!).Distinct().ToList();
            Assert.Equal(new[] { "System.Data.TypedTableBase`1" }, objects);
            Assert.True(model.Info(typeof(System.Xml.XmlElement)).IsObject);
        }

        // ------------------------------------------------------------ members and accessors

        public unsafe class Odd
        {
            private int _x = 5;
            public ref int Ref => ref _x;
            public ref readonly int RefReadonly => ref _x;
            public Span<int> Span => default;
            public ReadOnlySpan<char> Chars => default;
            public int* Pointer { get; set; }
            public void* VoidPointer;
            public delegate*<int> FunctionPointer;
            public delegate*<int>[]? FunctionPointers;
            public Action? Callback { get; set; }
            public Func<int> Field = () => 1;
            public event Action? Raised { add { } remove { } }
            public static int Static { get; set; }
            public static int StaticField;
            public const int Constant = 1;
            public int this[int i] => i;
            public FixedBuffer Buffer;
            public int N { get; set; } = 1;
        }

        public unsafe struct FixedBuffer { public fixed byte Data[4]; public int Length; }

        public ref struct Stack { public int A { get; set; } public int B; }

        private class Private { public int A { get; set; } = 3; }
        public class OfPrivate { private Private P = new Private(); internal object Value => P; }
        public interface IShape { static abstract int Count { get; } int Sides { get; } int Corners => Sides; }
        public class Square : IShape { public static int Count => 0; public int Sides => 4; int IShape.Corners => 9; }
        public readonly struct Frozen { public Frozen(int a) { A = a; } public int A { get; } public readonly int B => A + 1; }
        public class Generic<T> { public T Value { get; set; } = default!; public virtual T Twice => Value; }
        public class Base { public virtual int V { get; set; } = 1; public int F = 2; public int Shadowed { get; set; } = 3; public virtual int HalfGet { get; set; } = 4; public virtual int HalfSet { get; set; } = 5; public virtual int Gone { get; set; } public object Wide => "base"; }
        public class Derived : Base
        {
            public override int V { get; set; } = 10;
            public new int F = 20;
            public new string Shadowed = "field";
            public override int HalfGet { get => 40; }
            public override int HalfSet { set => base.HalfSet = value * 2; }
            [RqlIgnore] public override int Gone { get; set; }
            public new int Wide { set => F = value; }
        }

        private static string Names(Type t, AccessorMode mode = AccessorMode.Compiled) => string.Join(" ", new TypeModel(mode).Info(t).Members.Select(m => m.Name));

        // Values of these types do not exist for RQL: such members are never read, in any accessor mode.
        [Fact]
        public void MemberShapes()
        {
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
            {
                Assert.Equal("FunctionPointers Buffer N", Names(typeof(Odd), mode));
                Assert.Equal("Length", Names(typeof(FixedBuffer), mode));
                Assert.Equal("", Names(typeof(Stack), mode));
                Assert.Equal("Sides", Names(typeof(Square), mode));
                Assert.Equal("", Names(typeof(TypedReference), mode));
                var e = new RqlEngine(mode);
                Assert.Equal("{\"FunctionPointers\":null,\"Buffer\":{\"Length\":0},\"N\":1}", e.Present(new Odd()).Items![0]!.ToJsonString());
                Assert.Equal("{\"A\":1,\"B\":2}", e.Present(new Frozen(1)).Items![0]!.ToJsonString());
                Assert.Equal("{\"Value\":{\"Value\":3,\"Twice\":3},\"Twice\":{\"Value\":3,\"Twice\":3}}", e.Present(new Generic<Generic<int>> { Value = new Generic<int> { Value = 3 } }).Items![0]!.ToJsonString());
                Assert.Equal("{\"A\":3}", e.Present(new OfPrivate().Value).Items![0]!.ToJsonString());
                Assert.Equal("{\"a\":1}", e.Present(new { a = 1 }).Items![0]!.ToJsonString());
            }
        }

        // The most derived declaration of a name is the member (C# lookup); an override of one accessor keeps the other.
        [Fact]
        public void HiddenAndOverriddenMembers()
        {
            foreach (var mode in new[] { AccessorMode.Compiled, AccessorMode.Reflection })
            {
                var d = new Derived();
                var e = new RqlEngine(mode);
                e.Mutations.Enabled = true;
                e.AddSource("d", () => d);
                Assert.Equal("{\"F\":20,\"V\":10,\"Shadowed\":\"field\",\"HalfGet\":40,\"HalfSet\":5}", e.Present(d).Items![0]!.ToJsonString());
                Assert.True(e.Execute("d | set F = 21, V = 11, Shadowed = \"s\", HalfSet = 6, HalfGet = 7", options: new QueryOptions { AllowMutation = true }).Ok);
                Assert.Equal((21, 2, 11, "s", 3, 12), (d.F, ((Base)d).F, d.V, d.Shadowed, ((Base)d).Shadowed, d.HalfSet));
                Assert.True(e.Execute("d | set Wide = 33", options: new QueryOptions { AllowMutation = true }).Ok);
                Assert.Equal(33, d.F);
                Assert.Equal("{\"$error\":\"writeonly-member\"}", e.Execute("d | select Wide").Rows![0][0]!.ToJsonString());
            }
        }

        public class VirtualBase { public virtual VirtualBase? Ref { get; set; } public virtual string Key { get; set; } = "k"; public virtual int D { get; set; } public virtual int S { get; set; } }

        public class Annotated : VirtualBase
        {
            [RqlReference] public override VirtualBase? Ref { get => base.Ref; }
            [RqlId] public override string Key { get => base.Key; }
            [RqlDescription("derived")] public override int D { get => base.D + 1; }
            [RqlReadOnly] public override int S { set => base.S = value; }
        }

        // The override is the member: its attributes decide, although the other accessor is its base's.
        [Fact]
        public void OverridesOfOneAccessorKeepTheirAttributes()
        {
            var info = new TypeModel(AccessorMode.Compiled).Info(typeof(Annotated));
            var d = info.Find("D")!;
            Assert.Equal((false, "Key", false, "derived", typeof(Annotated)), (info.Find("Ref")!.Owning, info.IdMember?.Name, info.Find("Key")!.CanWrite, d.Description, d.Member!.DeclaringType));
            Assert.Equal((true, false), (info.Find("S")!.CanRead, info.Find("S")!.CanWrite));
            var a = new Annotated();
            d.SetValue(a, 4);
            Assert.Equal(5, d.Getter(a));
        }

        /// <summary>A member of a runtime without metadata tokens (NativeAOT).</summary>
        private sealed class Tokenless : MemberInfo
        {
            public Tokenless(string name) { Name = name; }
            public override string Name { get; }
            public override int MetadataToken => throw new InvalidOperationException("There is no metadata token available for the given member.");
            public override Type? DeclaringType => null;
            public override Type? ReflectedType => null;
            public override MemberTypes MemberType => MemberTypes.Custom;
            public override object[] GetCustomAttributes(bool inherit) => Array.Empty<object>();
            public override object[] GetCustomAttributes(Type attributeType, bool inherit) => Array.Empty<object>();
            public override bool IsDefined(Type attributeType, bool inherit) => false;
        }

        [Fact]
        public void DeclarationOrderNeedsNoMetadataTokens()
        {
            Assert.Equal("b a", string.Join(" ", TypeModel.InDeclarationOrder(new MemberInfo[] { new Tokenless("b"), new Tokenless("a") }).Select(m => m.Name)));
            Assert.Equal("V Shadowed HalfGet HalfSet Gone Wide", string.Join(" ", TypeModel.InDeclarationOrder(typeof(Base).GetProperties().Cast<MemberInfo>().Reverse().ToArray()).Select(m => m.Name)));
        }

        /// <summary>
        /// Enumerating types (schemas, hosts that walk every type of an engine) runs neither a getter nor the expression compiler,
        /// whatever the type: on Mono compiling some getters of internal engine types has crashed the process.
        /// </summary>
        [Fact]
        public void DescribingTypesCompilesNothing()
        {
            var types = new[] { typeof(object), typeof(Odd), typeof(System.Xml.XmlNode), typeof(System.Linq.Expressions.Expression), typeof(System.Net.Http.HttpClient) }
                .Select(t => t.Assembly).Distinct().SelectMany(a => TypeModel.LoadableTypes(a)).ToList();
            Assert.True(types.Count > 5000);
            var model = new TypeModel(AccessorMode.Compiled);
            foreach (var t in types) Assert.All(model.Info(t).Members, m => Assert.False(m.Type.IsByRef || m.Type.IsPointer || m.Type.IsByRefLike, t + "." + m.Name));
            // Other tests read values meanwhile, so only members declared nowhere else count.
            Assert.DoesNotContain(model.Info(typeof(Uncompiled)).Members, m => Compiled(m));
            Assert.Equal(1, model.Info(typeof(Uncompiled)).Find("A")!.Getter(new Uncompiled()));
            Assert.True(Compiled(model.Info(typeof(Uncompiled)).Find("A")!));
        }

        public class Uncompiled { public int A => 1; }

        private static bool Compiled(MemberAccessor m)
        {
            var closure = m.Getter.Target!;
            return closure.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).Single(f => f.FieldType == typeof(Func<object, object?>)).GetValue(closure) != null;
        }

        [Theory]
        [InlineData(typeof(Derived), "V", true)]
        [InlineData(typeof(Derived), "F", true)]
        [InlineData(typeof(Frozen), "A", true)]
        [InlineData(typeof(Generic<int>), "Value", true)]
        [InlineData(typeof(Generic<>), "Value", false)]
        [InlineData(typeof(Private), "A", false)]
        [InlineData(typeof(Stack), "A", false)]
        public void CompilableMembers(Type type, string member, bool compilable)
        {
            var m = type.GetMember(member)[0];
            Assert.Equal(compilable, TypeModel.IsCompilable(m));
        }
    }
}
