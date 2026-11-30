using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Rql.Execution
{
    /// <summary>A key an object literal of a type may name (spec §4.5), see <see cref="RqlEngine.LiteralShapes"/>.</summary>
    public sealed class LiteralKey
    {
        internal LiteralKey(string name, Type type, MemberAccessor? member, ParameterInfo? parameter)
        {
            Name = name; Type = type; Member = member; Parameter = parameter;
        }

        /// <summary>The member's name, or the parameter's when no member corresponds to it.</summary>
        public string Name { get; }
        /// <summary>The type the key's value is coerced to.</summary>
        public Type Type { get; }
        /// <summary>The member the key sets, directly or through a constructor; null for a parameter without one.</summary>
        public MemberAccessor? Member { get; }
        /// <summary>The class of the member's own System.Text.Json converter, which reads the key's value; null: none (spec §13 "Serializer attributes").</summary>
        public string? JsonConverterName => Member?.JsonConverterName;
        /// <summary>The constructor parameter the key is passed to; null for a member that is assigned.</summary>
        public ParameterInfo? Parameter { get; }
    }

    /// <summary>One parameter of a constructor that object literals may bind (spec §4.5 "Constructors").</summary>
    internal sealed class ConstructorParameter
    {
        internal ConstructorParameter(ParameterInfo info, TypeModel model, TypeInfo owner)
        {
            Info = info;
            Name = info.Name ?? "";
            Type = info.ParameterType.IsByRef ? info.ParameterType.GetElementType()! : info.ParameterType;
            Member = owner.Find(Name);
            // A member the host made read-only or hid stays unwritable, and one it defined (an adapter's virtual member) is set by
            // its own setter and validator; a name that does not say which member it stands for cannot be checked. Delegates,
            // native pointers and excluded types are never values.
            Nameable = Name.Length > 0 && !typeof(Delegate).IsAssignableFrom(Type) && Type != typeof(IntPtr) && Type != typeof(UIntPtr) && !model.IsExcludedType(Type)
                && (Member != null ? Member.Member != null && !Member.WriteDenied && Member.IgnoredBy == null : !owner.ByNameCI.ContainsKey(Name))
                && (Member?.Name == Name || !IsHidden(owner, Name));
            HasDefault = ParameterDefault.TryGet(info, out var value);
            Default = value;
        }

        public ParameterInfo Info { get; }
        public string Name { get; }
        public Type Type { get; }
        /// <summary>The member of the same name (exact, else the single case-insensitive one).</summary>
        public MemberAccessor? Member { get; }
        /// <summary>Whether a literal key may name it; the others always take their default.</summary>
        public bool Nameable { get; internal set; }
        /// <summary>The C# default; null (for a value type its zero value) without one.</summary>
        public object? Default { get; }
        public bool HasDefault { get; }
        public string Label => Member?.Name ?? Name;

        private MemberAccessor? _policyMember;

        /// <summary>What the host's write policy is asked about: the member, or for a parameter without one a stand-in with its name and type.</summary>
        public MemberAccessor PolicyMember => Member ?? (_policyMember ??= MemberAccessor.Virtual(Name, Type, Info.Member.DeclaringType!,
            _ => null, (_, __) => { }, null, null, false, 0));

        /// <summary>
        /// A member of this name (any case) was kept from RQL: a public one that is not in the member table, one an adapter
        /// removed, or a non-public one marked [RqlIgnore] / [RqlReadOnly].
        /// </summary>
        private static bool IsHidden(TypeInfo owner, string name)
        {
            if (owner.HiddenNames != null && owner.HiddenNames.Contains(name)) return true;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly | BindingFlags.IgnoreCase;
            for (var t = owner.Type; t != null && t != typeof(object); t = t.BaseType)
                foreach (var m in t.GetMember(name, MemberTypes.Field | MemberTypes.Property, flags))
                {
                    bool shown = m is FieldInfo f ? f.IsPublic : ((PropertyInfo)m).GetAccessors().Length > 0;
                    if (shown ? !owner.ByName.ContainsKey(m.Name) : m.IsDefined(typeof(RqlIgnoreAttribute)) || m.IsDefined(typeof(RqlReadOnlyAttribute))) return true;
                }
            return false;
        }
    }

    /// <summary>The declared defaults of parameters, as values the parameter takes.</summary>
    internal static class ParameterDefault
    {
        /// <summary>Whether <paramref name="p"/> has a default, and the default as its type (null: the zero value).</summary>
        internal static bool TryGet(ParameterInfo p, out object? value)
        {
            value = null;
            var type = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
            // Some runtimes throw for defaults they cannot represent (a struct's `= default`), and attributes may declare one of another type: the zero value.
            try
            {
                if (!p.HasDefaultValue) return false;
                // Not read where the runtime reads a wrong value: the parameter is then null, as without a default.
                if (Nullable.GetUnderlyingType(type)?.IsEnum != true || ReadsNullableEnumDefaults.Value) value = ToType(p.DefaultValue, type);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            return true;
        }

        private enum KnownEnum { Value = 0x5A17 }

        private static void KnownDefault(KnownEnum? value = KnownEnum.Value) { }

        /// <summary>
        /// Unity 2022.3 IL2CPP reads the default of a nullable enum parameter as part of an address, a different number in every
        /// run. A known default tells whether this runtime does.
        /// </summary>
        private static readonly Lazy<bool> ReadsNullableEnumDefaults = new Lazy<bool>(() =>
        {
            try { return Convert.ToInt64(((Action<KnownEnum?>)KnownDefault).Method.GetParameters()[0].DefaultValue) == (long)KnownEnum.Value; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; }
        });

        /// <summary>A declared default as the runtime's reflection gives it (an enum's or native integer's raw number), as the parameter's type.</summary>
        private static object? ToType(object? value, Type type)
        {
            if (value == null || value is DBNull || value == Type.Missing) return null;
            var under = Nullable.GetUnderlyingType(type) ?? type;
            if (under.IsInstanceOfType(value)) return value;
            if (under.IsEnum) return Enum.ToObject(under, value);
            if (under == typeof(IntPtr)) return new IntPtr(Convert.ToInt64(value));
            if (under == typeof(UIntPtr)) return new UIntPtr(Convert.ToUInt64(value));
            return Convert.ChangeType(value, under, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    /// <summary>A public constructor object literals may bind by parameter name.</summary>
    internal sealed class ConstructorCandidate
    {
        internal ConstructorCandidate(ConstructorInfo info, ConstructorParameter[] parameters)
        {
            Info = info;
            Parameters = parameters;
            foreach (var same in parameters.Where(p => p.Member != null).GroupBy(p => p.Member))
                foreach (var p in same.Where(p => same.Count() > 1 && p.Name != same.Key!.Name)) p.Nameable = false;
        }

        public ConstructorInfo Info { get; }
        public ConstructorParameter[] Parameters { get; }

        /// <summary>The parameter a literal key names: the one of the member the key names, else the one of that name.</summary>
        public int Find(string key, MemberAccessor? member)
        {
            if (member != null) return Array.FindIndex(Parameters, p => p.Nameable && ReferenceEquals(p.Member, member));
            int found = Array.FindIndex(Parameters, p => p.Nameable && p.Name == key);
            if (found >= 0) return found;
            for (int i = 0; i < Parameters.Length; i++)
            {
                if (!Parameters[i].Nameable || !string.Equals(Parameters[i].Name, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (found >= 0) return -1;
                found = i;
            }
            return found;
        }

        /// <summary>The parameter a key of a literal names, and the member it names: a member's or parameter's own name before a JSON name.</summary>
        public int FindKey(TypeInfo info, string key, out MemberAccessor? member)
        {
            member = info.Find(key);
            int p = Find(key, member);
            if (p >= 0 || member != null) return p;
            member = info.FindKey(key);
            return member == null ? -1 : Find(key, member);
        }

        /// <summary>C#-like text: <c>Marker(Vector3 position, Color tint = …)</c>; parameters a literal cannot name are left out.</summary>
        public string Signature(TypeModel model) => model.NameOf(Info.DeclaringType!) + "("
            + string.Join(", ", Parameters.Where(p => p.Nameable).Select(p => model.FriendlyNameOf(p.Type) + " " + p.Name + (p.HasDefault ? " = " + DefaultText(p.Default) : ""))) + ")";

        private static string DefaultText(object? value) => value switch
        {
            null => "default",
            string s => "\"" + s + "\"",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "default",
        };

        public object Invoke(object?[] args)
        {
            try { return Info.Invoke(args); }
            catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
        }
    }

    /// <summary>How values of one type are constructed for object literals (spec §4.5), computed once per type and model.</summary>
    internal sealed class Construction
    {
        internal Construction(TypeModel model, TypeInfo info)
        {
            var t = info.Type;
            var constructors = Array.Empty<ConstructorInfo>();
            Parameterless = info.Parameterless;
            if (info.ConstructorsUnreadable) return;
            // Signatures that do not load (a missing assembly) must not stop a type built without those constructors.
            try
            {
                // A handle's setters write live state, which a constructor could point at any object.
                if (Allowed(t) && !info.WritesThrough && !model.IsExcludedType(t)) constructors = t.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return; }
            var found = new List<ConstructorCandidate>();
            foreach (var c in TypeModel.InDeclarationOrder(constructors))
            {
                try
                {
                    var ps = c.GetParameters();
                    if (ps.Length == 0 || ps.Any(Unbindable)) continue;
                    // The copy constructor; a parameter that is a member's value (a linked node's `next`) is not one.
                    if (ps.Length == 1 && (ps[0].ParameterType == t || ps[0].ParameterType == t.MakeByRefType()) && info.Find(ps[0].Name ?? "") == null) continue;
                    found.Add(new ConstructorCandidate(c, ps.Select(p => new ConstructorParameter(p, model, info)).ToArray()));
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            }
            // A type that tells System.Text.Json / Newtonsoft which constructor to use means the same one here. By name: no dependency.
            var marked = found.Where(IsMarked).ToList();
            Candidates = (marked.Count == 1 ? marked : found).ToArray();
            TakesReadOnly = Candidates.Any(c => c.Parameters.Any(p => p.Nameable && p.Member != null && !p.Member.InLiterals));
        }

        /// <summary>Built without a constructor argument (value types, a public parameterless constructor).</summary>
        public bool Parameterless { get; }
        /// <summary>The constructors a literal may bind, in declaration order; empty: the type is never built by one.</summary>
        public ConstructorCandidate[] Candidates { get; } = Array.Empty<ConstructorCandidate>();
        /// <summary>Some candidate sets a member that cannot be assigned.</summary>
        public bool TakesReadOnly { get; }

        /// <summary>
        /// The sets of keys a literal may name together: the writable members, and per constructor its parameters with the
        /// remaining writable members. A set another one contains is left out.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<LiteralKey>> Shapes(TypeInfo info, bool constructors)
        {
            var members = info.Members.Where(m => m.InLiterals).ToList();
            var plain = members.Select(m => new LiteralKey(m.Name, m.Type, m, null)).ToList();
            if (!constructors || !ByConstructor) return new[] { plain };
            var shapes = new List<List<LiteralKey>>();
            if (Parameterless) shapes.Add(plain);
            foreach (var c in Candidates)
            {
                var ps = c.Parameters.Where(p => p.Nameable).ToList();
                // A struct or class with a parameterless constructor uses the others for read-only members only.
                if (Parameterless && !ps.Any(p => p.Member != null && !p.Member.InLiterals)) continue;
                shapes.Add(ps.Select(p => new LiteralKey(p.Label, p.Type, p.Member, p.Info))
                    .Concat(plain.Where(k => ps.All(p => !ReferenceEquals(p.Member, k.Member)))).ToList());
            }
            static bool Covers(List<LiteralKey> all, List<LiteralKey> some) => some.All(s => all.Any(a => a.Name == s.Name && a.Type == s.Type));
            return shapes.Where((s, i) => !shapes.Where((o, j) => j != i && Covers(o, s) && (!Covers(s, o) || j < i)).Any()).ToList();
        }

        /// <summary>Whether a literal builds (some values of) the type through a constructor with parameters.</summary>
        public bool ByConstructor => Candidates.Length > 0 && (!Parameterless || TakesReadOnly);

        private static bool IsMarked(ConstructorCandidate c)
        {
            try { return c.Info.GetCustomAttributes(false).Any(a => a.GetType().Name == "JsonConstructorAttribute"); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; } // an attribute that does not load
        }

        private static bool Unbindable(ParameterInfo p)
        {
            var type = p.ParameterType;
            if (type.IsByRef)
            {
                if (!p.IsIn || p.IsOut) return true; // ref / out; `in` is passed like a value
                type = type.GetElementType()!;
            }
            return type.IsPointer || IsByRefLike(type);
        }

        /// <summary>IL2CPP answers false for a constructed type such as Span&lt;int&gt;; its definition is right everywhere.</summary>
        internal static bool IsByRefLike(Type t) => t.IsByRefLike || (t.IsGenericType && t.GetGenericTypeDefinition().IsByRefLike);

        /// <summary>
        /// Constructors with arguments may acquire resources while a mutation is only planned (<c>new FileStream(path, mode)</c>),
        /// so disposable types and the base class library's classes are never built by one, "$type" included; nor are delegates
        /// (a constructor of a raw function pointer) and RQL's own types.
        /// </summary>
        private static bool Allowed(Type t)
        {
            if (t.IsAbstract || t.IsInterface || IsByRefLike(t) || t.ContainsGenericParameters || typeof(Delegate).IsAssignableFrom(t)
                || t.Assembly == typeof(Construction).Assembly || IsResource(t)) return false;
            if (t.IsValueType || (t.IsGenericType && t.FullName!.StartsWith("System.Tuple`", StringComparison.Ordinal))) return true;
            return !IsOfRuntime(t);
        }

        /// <summary>A type of the runtime's own libraries: no data of a game or a tool.</summary>
        internal static bool IsOfRuntime(Type t)
        {
            var asm = t.Assembly;
            if (asm == typeof(object).Assembly) return true;
            var name = asm.GetName().Name ?? "";
            return name == "System" || name == "mscorlib" || name == "netstandard"
                || name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal)
                || name == "Microsoft.CSharp" || name == "Microsoft.VisualBasic" || name.StartsWith("Microsoft.VisualBasic.", StringComparison.Ordinal)
                || name == "PresentationCore" || name == "PresentationUI" || name == "PresentationFramework" || name.StartsWith("PresentationFramework.", StringComparison.Ordinal) || name == "WindowsBase";
        }

        /// <summary>A type whose values hold something that is released.</summary>
        internal static bool IsResource(Type t) => typeof(IDisposable).IsAssignableFrom(t) || t.GetInterfaces().Any(i => i.FullName == "System.IAsyncDisposable");
    }
}
