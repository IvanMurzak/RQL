using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Rql.Execution
{
    /// <summary>
    /// What serializer attributes say of a member (spec §13 "Serializer attributes"). Those of other libraries are matched by
    /// name: no dependency.
    /// </summary>
    internal sealed class SerializerMarks
    {
        private static readonly SerializerMarks None = new SerializerMarks();

        /// <summary>The attribute that keeps the member out of JSON ("[JsonIgnore]"); null: none.</summary>
        public string? Ignored { get; private set; }
        /// <summary>The member's name in JSON; null: its own.</summary>
        public string? Name { get; private set; }
        public bool Included { get; private set; }
        public JsonConversion? Conversion { get; private set; }

        public static SerializerMarks Of(MemberInfo member, Type type)
        {
            SerializerMarks? marks = null;
            foreach (var a in Attributes(member))
            {
                string? ignored = null, name = null;
                JsonConversion? conversion = null;
                bool included = false;
                switch (a)
                {
                    case JsonIgnoreAttribute i: ignored = i.Condition == JsonIgnoreCondition.Always ? "[JsonIgnore]" : null; break;
                    case JsonPropertyNameAttribute n: name = n.Name; break;
                    case JsonIncludeAttribute _: included = true; break;
                    case JsonConverterAttribute c: conversion = JsonConversion.OfMember(c, type); break;
                    case Attribute foreign when JsonConversion.IsForeign(foreign): conversion = JsonConversion.OfForeign(type); break;
                    default:
                        switch (a.GetType().FullName)
                        {
                            case "Newtonsoft.Json.JsonIgnoreAttribute": ignored = "[JsonIgnore]"; break;
                            case "System.Runtime.Serialization.IgnoreDataMemberAttribute": ignored = "[IgnoreDataMember]"; break;
                            case "Newtonsoft.Json.JsonPropertyAttribute": name = Text(a, "PropertyName"); break;
                        }
                        break;
                }
                if (ignored == null && string.IsNullOrEmpty(name) && !included && conversion == null) continue;
                marks ??= new SerializerMarks();
                marks.Ignored ??= ignored;
                if (!string.IsNullOrEmpty(name)) marks.Name ??= name;
                marks.Included |= included;
                marks.Conversion ??= conversion;
            }
            return marks ?? None;
        }

        /// <summary>The attributes of a type or member that load.</summary>
        internal static IEnumerable<Attribute> Attributes(MemberInfo member)
        {
            try { return member.GetCustomAttributes(false).OfType<Attribute>(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            // Another attribute that does not load, or throws, must not cost these.
            try { return member.GetCustomAttributes(typeof(JsonAttribute), false).OfType<Attribute>(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return Array.Empty<Attribute>(); }
        }

        private static string? Text(Attribute a, string property)
        {
            try { return a.GetType().GetProperty(property)?.GetValue(a) as string; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
        }

        /// <summary>The converter of a Newtonsoft attribute on a type that is not run (spec §13); null: none, or one RQL does not need.</summary>
        internal static string? ConverterNotRun(Type type)
        {
            foreach (var a in Attributes(type))
            {
                if (a.GetType().FullName != "Newtonsoft.Json.JsonConverterAttribute") continue;
                string name;
                try { name = (a.GetType().GetProperty("ConverterType")?.GetValue(a) as Type)?.Name ?? "a converter"; }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { name = "a converter"; }
                return type.IsEnum && name == "StringEnumConverter" ? null : name;
            }
            return null;
        }
    }

    /// <summary>The derived types a type's author named ([JsonDerivedType], spec §13).</summary>
    internal sealed class Discriminators
    {
        private readonly Dictionary<string, Type> _types = new Dictionary<string, Type>(StringComparer.Ordinal);

        /// <summary>The key [JsonPolymorphic] names instead of "$type"; null: "$type".</summary>
        public string? Key { get; private set; }

        public Type? Find(string text) => _types.TryGetValue(text, out var t) ? t : null;

        public static Discriminators? Of(Type type)
        {
            Discriminators? found = null;
            string? key = null;
            foreach (var a in SerializerMarks.Attributes(type))
            {
                if (a is JsonPolymorphicAttribute p && !string.IsNullOrEmpty(p.TypeDiscriminatorPropertyName)) key = p.TypeDiscriminatorPropertyName;
                if (a is JsonDerivedTypeAttribute d && d.TypeDiscriminator != null && type.IsAssignableFrom(d.DerivedType))
                    (found ??= new Discriminators())._types[Compiler.ToText(d.TypeDiscriminator)] = d.DerivedType;
            }
            if (found != null && key != "$type") found.Key = key;
            return found;
        }
    }
}
