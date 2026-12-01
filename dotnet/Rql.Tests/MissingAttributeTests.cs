#if NET9_0_OR_GREATER // PersistedAssemblyBuilder
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Rql.Execution;
using Xunit;

namespace Rql.Tests
{
    /// <summary>
    /// An attribute whose assembly is missing costs nothing but itself: the runtime then refuses every question about the attributes
    /// of that member, RQL's own among them.
    /// </summary>
    public class MissingAttributeTests
    {
        /// <summary>A type with such an attribute before RQL's on everything; its assembly is loaded without the attribute's.</summary>
        private static Type Broken(AssemblyLoadContext context)
        {
            var gone = new PersistedAssemblyBuilder(new AssemblyName("Rql.Tests.Gone"), typeof(object).Assembly);
            var attribute = gone.DefineDynamicModule("Rql.Tests.Gone").DefineType("Gone.FooAttribute", TypeAttributes.Public, typeof(Attribute));
            var foo = attribute.DefineDefaultConstructor(MethodAttributes.Public);
            attribute.CreateType();

            var broken = new PersistedAssemblyBuilder(new AssemblyName("Rql.Tests.Broken"), typeof(object).Assembly);
            var module = broken.DefineDynamicModule("Rql.Tests.Broken");
            CustomAttributeBuilder Missing() => new CustomAttributeBuilder(foo, Array.Empty<object>());
            CustomAttributeBuilder Own(Type type, params object[] args) => new CustomAttributeBuilder(type.GetConstructors()[0], args);

            var root = module.DefineType("Broken.Base", TypeAttributes.Public);
            Property(root, "Inherited", Own(typeof(RqlReadOnlyAttribute)));
            root.DefineDefaultConstructor(MethodAttributes.Public);
            var rootType = root.CreateType();

            var t = module.DefineType("Broken.Type", TypeAttributes.Public, rootType);
            t.SetCustomAttribute(Missing());
            t.SetCustomAttribute(Own(typeof(RqlDescriptionAttribute), "what it is"));
            Field("Plain");
            Field("Hidden", Own(typeof(RqlIgnoreAttribute)));
            Field("Fixed", Own(typeof(RqlReadOnlyAttribute)));
            Field("Number", Own(typeof(RqlIdAttribute)));
            Field("Told", Own(typeof(RqlDescriptionAttribute), "a text"));
            Field("Unserialized", Own(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute)));
            Property(t, "Inherited", Missing());
            Method("Callable", Own(typeof(RqlCallableAttribute), "calls"));
            Method("Reads", new CustomAttributeBuilder(typeof(RqlCallableAttribute).GetConstructors()[0], new object?[] { null }, new[] { typeof(RqlCallableAttribute).GetProperty("ReadOnly")! }, new object[] { true }));
            Method("NotCallable");
            t.DefineDefaultConstructor(MethodAttributes.Public);
            t.CreateType();

            using var bytes = new MemoryStream();
            broken.Save(bytes);
            bytes.Position = 0;
            return context.LoadFromStream(bytes).GetType("Broken.Type")!;

            void Field(string name, params CustomAttributeBuilder[] own)
            {
                var f = t.DefineField(name, typeof(int), FieldAttributes.Public);
                foreach (var a in own.Prepend(Missing())) f.SetCustomAttribute(a);
            }
            void Method(string name, params CustomAttributeBuilder[] own)
            {
                var m = t.DefineMethod(name, MethodAttributes.Public, typeof(int), Type.EmptyTypes);
                m.GetILGenerator().Emit(OpCodes.Ldc_I4_5);
                m.GetILGenerator().Emit(OpCodes.Ret);
                foreach (var a in own.Prepend(Missing())) m.SetCustomAttribute(a);
            }
            static void Property(TypeBuilder on, string name, CustomAttributeBuilder a)
            {
                var get = on.DefineMethod("get_" + name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName, typeof(int), Type.EmptyTypes);
                get.GetILGenerator().Emit(OpCodes.Ldc_I4_7);
                get.GetILGenerator().Emit(OpCodes.Ret);
                var set = on.DefineMethod("set_" + name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName, null, new[] { typeof(int) });
                set.GetILGenerator().Emit(OpCodes.Ret);
                var p = on.DefineProperty(name, PropertyAttributes.None, typeof(int), null);
                p.SetGetMethod(get);
                p.SetSetMethod(set);
                p.SetCustomAttribute(a);
            }
        }

        [Fact]
        public void OnlyThatAttributeIsLost()
        {
            var context = new AssemblyLoadContext("broken", isCollectible: true);
            var type = Broken(context);
            Assert.ThrowsAny<IOException>(() => type.GetField("Plain")!.IsDefined(typeof(RqlIgnoreAttribute)));
            var o = Activator.CreateInstance(type)!;
            var e = new RqlEngine();
            e.Mutations.Enabled = true;
            e.AddSource("o", () => o);
            var info = e.Types.Info(type);
            Assert.True(info.IsObject);
            Assert.Equal("what it is", info.Description);
            Assert.Equal(new[] { "Inherited:False", "Plain:True", "Fixed:False", "Number:False", "Told:True", "Unserialized:True" }, info.Members.Select(m => m.Name + ":" + m.CanWrite));
            Assert.Equal("a text", info.Find("Told")!.Description);
            Assert.True(info.Find("Unserialized")!.ExplicitOnly);
            Assert.Equal("Type#0", e.RefOf(o));
            Assert.True(e.Mutate("o | set Plain = 3").Ok);
            foreach (var name in new[] { "Fixed", "Inherited" }) Assert.Equal("readonly-member", e.Mutate($"o | set {name} = 3").Diagnostics[0].Code);
            Assert.Equal("unknown-member", e.Mutate("o | set Hidden = 3").Diagnostics[0].Code);
            foreach (var name in new[] { "Callable", "Reads" }) Assert.True(e.Mutate($"o | call {name}()").Ok);
            Assert.True(e.Mutate("o | call Reads() | where result == 5").Ok);
            Assert.False(e.Mutate("o | call Callable() | where result == 5").Ok);
            Assert.False(e.Mutate("o | call NotCallable()").Ok);
            context.Unload();
        }

        private static Type[] BrokenEnums(AssemblyLoadContext context)
        {
            var gone = new PersistedAssemblyBuilder(new AssemblyName("Rql.Tests.Gone"), typeof(object).Assembly);
            var attribute = gone.DefineDynamicModule("Rql.Tests.Gone").DefineType("Gone.FooAttribute", TypeAttributes.Public, typeof(Attribute));
            var foo = attribute.DefineDefaultConstructor(MethodAttributes.Public);
            attribute.CreateType();

            var broken = new PersistedAssemblyBuilder(new AssemblyName("Rql.Tests.BrokenEnums"), typeof(object).Assembly);
            var module = broken.DefineDynamicModule("Rql.Tests.BrokenEnums");
            Define("Mode", typeof(short), null, ("Off", (short)0), ("On", (short)1), ("None", (short)0), ("Lost", (short)-2));
            Define("Sides", typeof(ulong), new CustomAttributeBuilder(typeof(FlagsAttribute).GetConstructors()[0], Array.Empty<object>()), ("None", 0UL), ("Left", 1UL), ("Right", 2UL), ("Top", 1UL << 63));
            var converter = typeof(System.Text.Json.Serialization.JsonConverterAttribute).GetConstructor(new[] { typeof(Type) })!;
            Define("Converted", typeof(int), new CustomAttributeBuilder(converter, new object[] { typeof(System.Text.Json.Serialization.JsonStringEnumConverter) }), ("A", 0), ("B", 1));
            using var bytes = new MemoryStream();
            broken.Save(bytes);
            bytes.Position = 0;
            var loaded = context.LoadFromStream(bytes);
            return new[] { "Mode", "Sides", "Converted" }.Select(n => loaded.GetType("Broken." + n)!).ToArray();

            void Define(string name, Type underlying, CustomAttributeBuilder? own, params (string name, object value)[] entries)
            {
                var t = module.DefineType("Broken." + name, TypeAttributes.Public | TypeAttributes.Sealed, typeof(Enum));
                t.DefineField("value__", underlying, FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName);
                foreach (var e in entries) t.DefineField(e.name, t, FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal).SetConstant(e.value);
                t.SetCustomAttribute(new CustomAttributeBuilder(foo, Array.Empty<object>()));
                if (own != null) t.SetCustomAttribute(own);
                t.CreateType();
            }
        }

        public class Holder<T> { public T Value { get; set; } = default!; public T Given(T value) => value; }

        private enum ModeHere : short { Off = 0, On = 1, None = 0, Lost = -2 }
        [Flags] private enum SidesHere : ulong { None = 0, Left = 1, Right = 2, Top = 1UL << 63 }

        [Fact]
        public void EnumsWork()
        {
            var context = new AssemblyLoadContext("broken enums", isCollectible: true);
            var types = BrokenEnums(context);
            foreach (var t in types) Assert.ThrowsAny<IOException>(() => Enum.GetNames(t));
            var (mode, sides, converted) = (types[0], types[1], types[2]);

            // As the runtime answers for the same enum without the attribute.
            foreach (var (type, here, numbers) in new[] { (mode, typeof(ModeHere), new object[] { (short)0, (short)1, (short)-2, (short)7, (short)-1 }), (sides, typeof(SidesHere), new object[] { 0UL, 1UL, 3UL, 4UL, 5UL, (1UL << 63) | 2, ulong.MaxValue }) })
            {
                Assert.Equal(Enum.GetNames(here), EnumNames.Names(type));
                Assert.Equal(Enum.GetNames(here), EnumNames.Names(here));
                Assert.Equal(type == sides, EnumNames.IsFlags(type));
                Assert.Equal(type == sides, EnumNames.IsFlags(here));
                foreach (var n in numbers)
                {
                    var (there, it) = ((Enum)Enum.ToObject(type, n), (Enum)Enum.ToObject(here, n));
                    Assert.Equal(it.ToString(), EnumNames.Text(there));
                    Assert.Equal(it.ToString(), EnumNames.Text(it));
                    Assert.Equal(Enum.IsDefined(here, it), EnumNames.IsDefined(type, there));
                    Assert.Equal(Enum.IsDefined(here, it), EnumNames.IsDefined(here, it));
                }
            }

            RqlEngine With(Type type, object value, out object holder)
            {
                var o = Activator.CreateInstance(typeof(Holder<>).MakeGenericType(type))!;
                o.GetType().GetProperty("Value")!.SetValue(o, Enum.ToObject(type, value));
                var e = new RqlEngine();
                e.Mutations.Enabled = true;
                e.AddAdapter(new Calls(o.GetType()));
                e.AddSource("o", () => o);
                holder = o;
                return e;
            }
            string Now(object o) => EnumNames.Text((Enum)o.GetType().GetProperty("Value")!.GetValue(o)!);
            string Show(RqlEngine e, string q) => e.Execute(q) is { Ok: true } r ? (r.Rows?[0][0] ?? r.Value)!.ToJsonString() : "failed: " + string.Join("; ", e.Execute(q).Diagnostics.Select(d => d.Message));

            var e = With(mode, (short)-2, out var o);
            Assert.Equal("\"Lost\"", Show(e, "o | select Value"));
            Assert.Equal("1", Show(e, "o | where Value == \"lost\" | count"));
            Assert.Equal("\"Lost\"", Show(e, "o | group-by Value"));
            Assert.True(e.Mutate("o | set Value = \"on\"").Ok);
            Assert.Equal("On", Now(o));
            Assert.Contains("expected one of Off, None, On, Lost", e.Mutate("o | set Value = \"Nope\"").Diagnostics[0].Message);
            Assert.True(e.Mutate("o | set Value = 7").Ok);
            Assert.Equal("7", Now(o));
            Assert.True(e.Mutate("o | call Given(\"Off\")").Ok);
            Assert.True(e.TryConvertValue("Lost", mode, out _, out _));
            Assert.True(e.TryEvaluateValue("{On: 1}", typeof(System.Collections.Generic.Dictionary<,>).MakeGenericType(mode, typeof(int)), out _, out _));
            Assert.Contains(e.DescribeTypes(), t => t["values"]?.ToJsonString() == "[\"Off\",\"None\",\"On\",\"Lost\"]");

            e = With(sides, 1UL | (1UL << 63), out o);
            Assert.Equal("\"Left, Top\"", Show(e, "o | select Value"));
            Assert.Equal("1", Show(e, "o | where Value == \"Top,Left\" | count"));
            Assert.True(e.Mutate("o | set Value = \"Left, Right\"").Ok);
            Assert.Equal("Left, Right", Now(o));

            // The serializer's converter fails for it: its entries' names.
            e = With(converted, 1, out o);
            Assert.Equal("\"B\"", Show(e, "o | select Value"));
            Assert.True(e.Mutate("o | set Value = \"A\"").Ok);
            Assert.Equal("A", Now(o));
            Assert.True(e.TryConvertValue(Enum.ToObject(converted, 1), typeof(System.Text.Json.JsonElement), out var json, out var error) || error!.Contains("does not write"));
            context.Unload();
        }

        private sealed class Calls : RqlTypeAdapter
        {
            public Calls(Type type) : base(type) { }
            public override void ConfigureMembers(MemberTable t) => t.Expose("Given");
        }
    }
}
#endif
