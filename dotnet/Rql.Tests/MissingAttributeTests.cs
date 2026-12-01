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
    }
}
#endif
