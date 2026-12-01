using System;

namespace Rql
{
    /// <summary>Hide a member from RQL entirely.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class RqlIgnoreAttribute : Attribute { }

    /// <summary>The member is the object's stable id; used to build <c>$ref</c> = "Type#id".</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class RqlIdAttribute : Attribute { }

    /// <summary>The member is readable but never writable through <c>set</c>.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class RqlReadOnlyAttribute : Attribute { }

    /// <summary>
    /// A non-owning reference (parent link, target, shared asset). Readable, but generic
    /// <c>recurse</c> (without explicit members) does not follow it.
    /// </summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class RqlReferenceAttribute : Attribute { }

    /// <summary>The member is the display name included in object summaries.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    public sealed class RqlDisplayAttribute : Attribute { }

    /// <summary>Method may be invoked with the <c>call</c> mutation stage (when mutations are allowed).</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class RqlCallableAttribute : Attribute
    {
        public RqlCallableAttribute(string? description = null) { Description = description; }
        public string? Description { get; }

        /// <summary>
        /// The method changes nothing (a measurement, a lookup): a <c>call</c> of read-only methods may be followed by
        /// where / sort / first / skip / select over its rows (spec §8 "Reading call results").
        /// </summary>
        public bool ReadOnly { get; set; }
    }

    /// <summary>
    /// How a type that implements <c>IEnumerable</c> is seen, overriding the rule of spec §1.1 "Enumerable objects" for it and its
    /// subclasses: an object with members, or a list of its elements.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
    public sealed class RqlKindAttribute : Attribute
    {
        public RqlKindAttribute(RqlKind kind) { Kind = kind; }
        public RqlKind Kind { get; }
        internal bool IsObject => Kind == RqlKind.Object;
    }

    /// <summary>The kinds <see cref="RqlKindAttribute"/> chooses between.</summary>
    public enum RqlKind { Object, List }

    /// <summary>Optional human description of a type or member, surfaced by schema/describe.</summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Enum)]
    public sealed class RqlDescriptionAttribute : Attribute
    {
        public RqlDescriptionAttribute(string text) { Text = text; }
        public string Text { get; }
    }
}
