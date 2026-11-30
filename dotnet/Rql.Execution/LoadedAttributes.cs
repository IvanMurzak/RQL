using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
#if NET8_0_OR_GREATER
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
#endif

namespace Rql.Execution
{
    /// <summary>
    /// The attributes of a type or member, also beside one whose assembly is missing: CoreCLR then refuses every question about the
    /// attributes of that member, whichever was asked for, so they are read from the metadata one by one. Where that is not
    /// possible the caller's safe answer holds.
    /// </summary>
    internal static class LoadedAttributes
    {
        /// <param name="unknown">The answer when the attributes cannot be read.</param>
        public static bool Has<T>(MemberInfo member, bool inherit = true, bool unknown = false) where T : Attribute
        {
            try { return Attribute.IsDefined(member, typeof(T), inherit); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            return WithBases(member, inherit).Any(m => Read(m, out var names) is var read && read == null ? unknown : read!.OfType<T>().Any() || names.Contains(typeof(T).FullName!));
        }

        public static T? Get<T>(MemberInfo member, bool inherit = true) where T : Attribute
        {
            try { return (T?)Attribute.GetCustomAttribute(member, typeof(T), inherit); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            return WithBases(member, inherit).SelectMany(m => Read(m, out _) ?? Enumerable.Empty<Attribute>()).OfType<T>().FirstOrDefault();
        }

        /// <summary>The member's own ones that load.</summary>
        public static IEnumerable<Attribute> Of(MemberInfo member) => TryOf(member) ?? Enumerable.Empty<Attribute>();

        /// <summary>As <see cref="Of"/>; null: they cannot be read.</summary>
        private static IEnumerable<Attribute>? TryOf(MemberInfo member)
        {
            try { return member.GetCustomAttributes(false).OfType<Attribute>(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            if (Read(member, out _) is { } read) return read;
            // The serializer's alone may be readable.
            try { return member.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonAttribute), false).OfType<Attribute>(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        // A flag of the field, not an attribute in its metadata; the enum's name for it is obsolete.
        public static bool IsNotSerialized(MemberInfo member) => member is FieldInfo f && ((int)f.Attributes & 0x80) != 0;

        /// <summary>The member and, with <paramref name="inherit"/>, those it overrides (a type's bases).</summary>
        private static IEnumerable<MemberInfo> WithBases(MemberInfo member, bool inherit)
        {
            yield return member;
            if (!inherit) yield break;
            var accessor = member is PropertyInfo p ? p.GetMethod ?? p.SetMethod : member as MethodInfo;
            for (var t = (member is Type self ? self : member.DeclaringType)?.BaseType; t != null; t = t.BaseType)
            {
                if (member is Type) { yield return t; continue; }
                if (accessor == null || !accessor.IsVirtual) yield break;
                var root = accessor.GetBaseDefinition();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (var b in t.GetMember(member.Name, member.MemberType, flags))
                    if ((b is PropertyInfo q ? q.GetMethod ?? q.SetMethod : b as MethodInfo)?.GetBaseDefinition() is MethodInfo same && same.Module == root.Module && same.MetadataToken == root.MetadataToken)
                        yield return b;
            }
        }

#if NET8_0_OR_GREATER
        /// <summary>The attributes of one member that load, and the names of all of RQL's on it; null: the metadata cannot be read.</summary>
        private static unsafe List<Attribute>? Read(MemberInfo member, out HashSet<string> names)
        {
            names = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                var module = member.Module;
                if (!module.Assembly.TryGetRawMetadata(out byte* blob, out int length)) return null;
                var reader = new MetadataReader(blob, length);
                var found = new List<Attribute>();
                foreach (var handle in reader.GetCustomAttributes(MetadataTokens.EntityHandle(member.MetadataToken)))
                {
                    try
                    {
                        var record = reader.GetCustomAttribute(handle);
                        var name = NameOf(reader, record);
                        if (name.StartsWith("Rql.", StringComparison.Ordinal)) names.Add(name);
                        if (Make(module, record) is Attribute a) found.Add(a);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // this one does not load; the others do
                }
                GC.KeepAlive(module);
                return found;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        private static string NameOf(MetadataReader reader, CustomAttribute record)
        {
            var parent = record.Constructor.Kind == HandleKind.MemberReference
                ? reader.GetMemberReference((MemberReferenceHandle)record.Constructor).Parent
                : reader.GetMethodDefinition((MethodDefinitionHandle)record.Constructor).GetDeclaringType();
            switch (parent.Kind)
            {
                case HandleKind.TypeReference:
                    var r = reader.GetTypeReference((TypeReferenceHandle)parent);
                    return reader.GetString(r.Namespace) + "." + reader.GetString(r.Name);
                case HandleKind.TypeDefinition:
                    var d = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                    return reader.GetString(d.Namespace) + "." + reader.GetString(d.Name);
                default: return "";
            }
        }

        private static Attribute? Make(Module module, CustomAttribute record)
        {
            var ctor = (ConstructorInfo)module.ResolveMethod(MetadataTokens.GetToken(record.Constructor))!;
            var value = record.DecodeValue(new Types(module));
            var ps = ctor.GetParameters();
            var made = ctor.Invoke(value.FixedArguments.Select((a, i) => Plain(a.Value, ps[i].ParameterType)).ToArray()) as Attribute;
            if (made == null) return null;
            foreach (var n in value.NamedArguments)
            {
                var type = made.GetType();
                if (n.Kind == CustomAttributeNamedArgumentKind.Field) { var f = type.GetField(n.Name!)!; f.SetValue(made, Plain(n.Value, f.FieldType)); }
                else { var p = type.GetProperty(n.Name!)!; p.SetValue(made, Plain(n.Value, p.PropertyType)); }
            }
            return made;
        }

        private static object? Plain(object? value, Type type)
        {
            if (value is System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<Type>> items)
            {
                var array = Array.CreateInstance(type.GetElementType() ?? typeof(object), items.Length);
                for (int i = 0; i < items.Length; i++) array.SetValue(Plain(items[i].Value, array.GetType().GetElementType()!), i);
                return array;
            }
            return value != null && type.IsEnum ? Enum.ToObject(type, value) : value;
        }

        private sealed class Types : ICustomAttributeTypeProvider<Type>
        {
            private readonly Module _module;
            public Types(Module module) { _module = module; }

            public Type GetPrimitiveType(PrimitiveTypeCode code) => code switch
            {
                PrimitiveTypeCode.Boolean => typeof(bool), PrimitiveTypeCode.Byte => typeof(byte), PrimitiveTypeCode.SByte => typeof(sbyte),
                PrimitiveTypeCode.Char => typeof(char), PrimitiveTypeCode.Int16 => typeof(short), PrimitiveTypeCode.UInt16 => typeof(ushort),
                PrimitiveTypeCode.Int32 => typeof(int), PrimitiveTypeCode.UInt32 => typeof(uint), PrimitiveTypeCode.Int64 => typeof(long),
                PrimitiveTypeCode.UInt64 => typeof(ulong), PrimitiveTypeCode.Single => typeof(float), PrimitiveTypeCode.Double => typeof(double),
                PrimitiveTypeCode.String => typeof(string), _ => typeof(object),
            };
            public Type GetSystemType() => typeof(Type);
            public bool IsSystemType(Type type) => type == typeof(Type);
            public Type GetSZArrayType(Type element) => element.MakeArrayType();
            public Type GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => _module.ResolveType(MetadataTokens.GetToken(handle));
            public Type GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => _module.ResolveType(MetadataTokens.GetToken(handle));
            public Type GetTypeFromSerializedName(string name) => _module.Assembly.GetType(name)
                ?? Type.GetType(name, n => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(_module.Assembly)!.LoadFromAssemblyName(n), null, throwOnError: true)!;
            public PrimitiveTypeCode GetUnderlyingEnumType(Type type) => Type.GetTypeCode(Enum.GetUnderlyingType(type)) switch
            {
                TypeCode.Byte => PrimitiveTypeCode.Byte, TypeCode.SByte => PrimitiveTypeCode.SByte, TypeCode.Int16 => PrimitiveTypeCode.Int16,
                TypeCode.UInt16 => PrimitiveTypeCode.UInt16, TypeCode.UInt32 => PrimitiveTypeCode.UInt32, TypeCode.Int64 => PrimitiveTypeCode.Int64,
                TypeCode.UInt64 => PrimitiveTypeCode.UInt64, TypeCode.Boolean => PrimitiveTypeCode.Boolean, TypeCode.Char => PrimitiveTypeCode.Char, _ => PrimitiveTypeCode.Int32,
            };
        }
#else
        private static List<Attribute>? Read(MemberInfo member, out HashSet<string> names)
        {
            names = new HashSet<string>();
            return null;
        }
#endif
    }
}
