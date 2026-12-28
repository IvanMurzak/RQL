using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;

namespace Rql.Execution
{
    public enum AccessorMode
    {
        /// <summary>Compile getters to delegates with System.Linq.Expressions (fast; needs JIT).</summary>
        Compiled,
        /// <summary>Plain PropertyInfo/FieldInfo.GetValue (AOT/IL2CPP safe).</summary>
        Reflection,
    }

    public enum TypeKind { Scalar, Enum, Object, Struct, List, Map }

    public sealed class MemberAccessor
    {
        internal MemberAccessor(MemberInfo member, Type type, LazyGetter getter, bool canWrite, bool owning, int order)
        {
            Member = member; Name = member.Name; Type = type; _getter = getter; CanWrite = canWrite; Owning = owning; Order = order;
            DeclaringType = member.DeclaringType!;
            Description = LoadedAttributes.Get<RqlDescriptionAttribute>(member)?.Text;
            WriteDenied = LoadedAttributes.Has<RqlReadOnlyAttribute>(member, unknown: true);
        }

        private MemberAccessor(MemberAccessor m, Func<object, object?>? getter = null)
        {
            Member = m.Member; Name = m.Name; Type = m.Type; _getter = getter != null ? new LazyGetter(getter) : m._getter; CanWrite = m.CanWrite; Owning = m.Owning; Order = m.Order;
            DeclaringType = m.DeclaringType; Description = m.Description; ExplicitOnly = m.ExplicitOnly; Setter = m.Setter; Validate = m.Validate;
            CopyOnRead = m.CopyOnRead; WriteDenied = m.WriteDenied; CanRead = m.CanRead;
            Stored = m.Stored; InitOnly = m.InitOnly;
            IgnoredBy = m.IgnoredBy; JsonName = m.JsonName; LiteralOnly = m.LiteralOnly; Conversion = m.Conversion;
            HasHostGetter = m.HasHostGetter;
            _wrapped = m._wrapped;
        }

        /// <param name="get">Null: a write-only member (spec §3).</param>
        internal static MemberAccessor Virtual(string name, Type type, Type declaring, Func<object, object?>? get, Action<object, object?>? set,
            Func<object, object?, string?>? validate, string? description, bool owning, int order)
        {
            var m = new MemberAccessor(name, type, declaring, get ?? Unreadable(name), order)
            {
                Setter = set, CanWrite = set != null, Validate = validate, Description = description, Owning = owning, CanRead = get != null, HasHostGetter = get != null,
            };
            return m;
        }

        private MemberAccessor(string name, Type type, Type declaring, Func<object, object?> get, int order)
        {
            Name = name; Type = type; DeclaringType = declaring; _getter = new LazyGetter(get); Order = order;
        }

        /// <summary>The getter of a write-only member (a set-only property): reading one is always a caller's mistake.</summary>
        internal static Func<object, object?> Unreadable(string name) =>
            _ => throw new InvalidOperationException($"member '{name}' is write-only");

        internal MemberAccessor With(bool? canWrite = null, bool? owning = null, bool? explicitOnly = null, string? description = null,
            bool? copyOnRead = null, Func<object, object?>? getter = null, bool? writeDenied = null)
        {
            return new MemberAccessor(this, getter)
            {
                CanWrite = canWrite ?? CanWrite,
                WriteDenied = writeDenied ?? WriteDenied,
                Owning = owning ?? Owning,
                ExplicitOnly = explicitOnly ?? ExplicitOnly,
                Description = description ?? Description,
                CopyOnRead = copyOnRead ?? CopyOnRead,
                Stored = getter != null ? Stored ?? Getter : Stored,
            };
        }

        /// <summary>The same member with other accessors (<see cref="MemberTable.Wrap"/>); null: the member's own.</summary>
        internal MemberAccessor Wrapped(Func<object, object?>? get, Action<object, object?>? set, Func<object, object?, string?>? validate)
        {
            var own = Validate;
            return new MemberAccessor(this, CanRead ? get : null)
            {
                Setter = set ?? Setter,
                Validate = validate == null || own == null ? validate ?? own : (o, v) => validate(o, v) ?? own(o, v),
                // A failed change reads and restores through the wrapper too.
                Stored = CanRead && get != null ? null : Stored,
                HasHostGetter = HasHostGetter || (CanRead && get != null),
                _wrapped = _wrapped || get != null,
            };
        }

        public string Name { get; }
        /// <summary>The reflected field/property; null for adapter-defined virtual members.</summary>
        public MemberInfo? Member { get; }
        public Type DeclaringType { get; }
        public Type Type { get; }
        /// <summary>Reads the member; throws <see cref="InvalidOperationException"/> when <see cref="CanRead"/> is false.</summary>
        public Func<object, object?> Getter => _getter.Read;
        private readonly LazyGetter _getter;
        private bool _wrapped;
        /// <summary>No value of it was read yet, so nothing was compiled.</summary>
        internal bool IsGetterPending => _getter.IsPending;
        /// <summary>Reads what is stored, destroyed objects included, so a failed change can put it back; null: the same as <see cref="Getter"/>.</summary>
        internal Func<object, object?>? Stored { get; private set; }
        /// <summary>For hosts that only look at a value: reads the member without asking whether what it holds is alive (<see cref="Getter"/> asks the host).</summary>
        public Func<object, object?> StoredGetter => Stored ?? Getter;
        /// <summary>An adapter reads the member (a virtual member, a wrapped getter): reading it runs the host's code.</summary>
        public bool HasHostGetter { get; private set; }
        /// <summary>
        /// False for a write-only member (a property with a public setter only, spec §3): it can be set and is never read,
        /// so it is no <see cref="TypeInfo.ImplicitMembers">implicit member</see>.
        /// </summary>
        public bool CanRead { get; internal set; } = true;
        public bool CanWrite { get; private set; }
        /// <summary>
        /// Read-only by decision ([RqlReadOnly], an adapter), not by the type's shape (no public setter): such a member is not set
        /// through a constructor parameter either (spec §4.5).
        /// </summary>
        internal bool WriteDenied { get; private set; }
        /// <summary>False for [RqlReference] members — not followed by generic recurse.</summary>
        public bool Owning { get; private set; }
        /// <summary>Read only when a path names it: skipped by generic recurse, inline encoding and snapshots (spec §13).</summary>
        public bool ExplicitOnly { get; internal set; }
        /// <summary>
        /// The getter returns a copy (e.g. Unity's Renderer.sharedMaterials): writes into the value are assigned back through
        /// the setter, like value types (spec §13).
        /// </summary>
        public bool CopyOnRead { get; private set; }
        public int Order { get; }
        public string? Description { get; private set; }
        /// <summary>
        /// The attribute that keeps the member out of literals ("[JsonIgnore]"), null: none. Such a member is explicit-only and
        /// may still be set by path (spec §13 "Serializer attributes").
        /// </summary>
        internal string? IgnoredBy { get; private set; }
        /// <summary>The other name a literal may use for the member ([JsonPropertyName]); null: none.</summary>
        internal string? JsonName { get; private set; }
        /// <summary>Whether a key of an object literal may set the member (§4.5); <see cref="CanWrite"/> is about paths.</summary>
        public bool InLiterals => IgnoredBy == null && (CanWrite || ((LiteralOnly || InitOnly) && !WriteDenied));
        /// <summary>The setter is init-only: the member is set while a value is built (a literal), never afterwards (spec §4.5).</summary>
        internal bool InitOnly { get; set; }
        /// <summary>A literal sets it, a path does not: the identity of a plain object, a setter that is not public but [JsonInclude] opens.</summary>
        internal bool LiteralOnly { get; set; }
        /// <summary>The class of the member's own System.Text.Json converter (<see cref="TypeInfo.JsonConverterName"/>); null: none.</summary>
        public string? JsonConverterName => Conversion?.Name;
        /// <summary>For hosts that write members themselves: the JSON the member's own converter writes of <paramref name="value"/>; null without one.</summary>
        public System.Text.Json.JsonElement? ToJson(object value, System.Text.Json.JsonSerializerOptions options) => Conversion?.Write(options, value);
        /// <summary>The member's own converter; null: that of its value's type, if any.</summary>
        internal JsonConversion? Conversion { get; private set; }

        internal void Mark(SerializerMarks marks)
        {
            IgnoredBy = marks.Ignored;
            JsonName = marks.Name;
            Conversion = marks.Conversion;
            LiteralOnly = marks.Included && !CanWrite && Member is PropertyInfo { SetMethod: { IsPublic: false } };
            if (IgnoredBy != null) ExplicitOnly = true;
        }
        internal Action<object, object?>? Setter { get; set; }
        /// <summary>Adapter validation of a coerced value before any write; returns a rejection reason or null.</summary>
        internal Func<object, object?, string?>? Validate { get; private set; }

        /// <summary>A field or property of a value type that has no null: one read as null has no value to restore.</summary>
        internal bool IsNeverNull => (Member != null || _wrapped) && CanRead && Type.IsValueType && Nullable.GetUnderlyingType(Type) == null;

        internal bool IsDefined<T>() where T : Attribute => Member != null && LoadedAttributes.Has<T>(Member);

        /// <summary>Setting it changes the object it is set on and runs no code of the host: a field or an auto-property.</summary>
        internal bool IsPlainData => Setter == null && (Member is FieldInfo
            || Member is PropertyInfo p && p.GetSetMethod(true)?.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false) == true);

        public void SetValue(object target, object? value)
        {
            if (Setter != null) { Setter(target, value); return; }
            if (Member == null || !CanWriteReflected) throw new InvalidOperationException($"member '{Name}' is read-only");
            Assign(Member, target, value);
        }

        internal static void Assign(MemberInfo member, object target, object? value)
        {
            try
            {
                if (member is PropertyInfo p) p.SetValue(target, value);
                else ((FieldInfo)member).SetValue(target, value);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }

        private bool CanWriteReflected => Member is FieldInfo f ? !f.IsInitOnly && !f.IsLiteral : ((PropertyInfo)Member!).SetMethod != null;
    }

    /// <summary>A getter that may be compiled when a value is first read; from then on it is called directly.</summary>
    internal sealed class LazyGetter
    {
        public LazyGetter(Func<object, object?> read) { Read = read; }

        /// <param name="make">Makes the getter; called once, by the first read (or by two that race).</param>
        public LazyGetter(Func<Func<object, object?>> make)
        {
            IsPending = true;
            Read = o =>
            {
                // Also for a caller that kept this delegate.
                if (!IsPending) return Read!(o);
                var read = make();
                Read = read;
                IsPending = false;
                return read(o);
            };
        }

        public Func<object, object?> Read { get; private set; }

        /// <summary>Nothing was read yet.</summary>
        public bool IsPending { get; private set; }
    }

    public sealed class TypeInfo
    {
        private readonly TypeModel _model;

        internal TypeInfo(Type type, TypeModel model) { Type = type; _model = model; }

        public Type Type { get; }
        public TypeKind Kind { get; internal set; }
        public string ShortName { get; internal set; } = "";
        public string FriendlyName { get; internal set; } = "";
        public string? Description { get; internal set; }
        /// <summary>JSON Schema of accepted literals, from the most specific adapter that provides one.</summary>
        public System.Text.Json.Nodes.JsonNode? LiteralSchema { get; internal set; }
        public IReadOnlyList<MemberAccessor> Members { get; internal set; } = Array.Empty<MemberAccessor>();
        /// <summary>Members read implicitly (inline encoding, generic recurse, ref search, snapshots): all but explicit-only and write-only ones.</summary>
        public IReadOnlyList<MemberAccessor> ImplicitMembers { get; internal set; } = Array.Empty<MemberAccessor>();
        internal Dictionary<string, MemberAccessor> ByName { get; set; } = new Dictionary<string, MemberAccessor>();
        internal Dictionary<string, MemberAccessor?> ByNameCI { get; set; } = new Dictionary<string, MemberAccessor?>(StringComparer.OrdinalIgnoreCase);
        /// <summary>A key of an object literal: a member's name, else the only member with it as its JSON name.</summary>
        internal MemberAccessor? FindKey(string key) => Find(key) ?? (JsonNames != null && JsonNames.TryGetValue(key, out var m) ? m : null);
        internal Dictionary<string, MemberAccessor?>? JsonNames { get; set; }
        /// <summary>The converter that reads literals of the type (spec §13 "Serializer attributes").</summary>
        internal JsonConversion? ReadConversion { get; set; }
        /// <summary>The converter that writes values of the type.</summary>
        internal JsonConversion? WriteConversion { get; set; }
        /// <summary>
        /// The class of the System.Text.Json converter that reads literals of the type: what it accepts is the converter's own
        /// business, so texts that describe the type cannot list keys. Null: none.
        /// </summary>
        public string? JsonConverterName => ReadConversion?.Name;
        /// <summary>
        /// The texts a converter writes for an enum's entries, in order, so what an agent may give; null for an enum without a
        /// converter (its names) or one whose entries are not all text.
        /// </summary>
        public IReadOnlyList<string>? EnumTexts => Written.texts;

        /// <summary>An enum's entries by the text or number its converter writes them as; null without one, or when it fails.</summary>
        internal Dictionary<string, object?>? EntriesByText => Written.entries;

        private (string[]? texts, Dictionary<string, object?>? entries) Written
        {
            get
            {
                if (_written != null) return _written.Item1;
                var written = Type.IsEnum && ReadConversion != null ? WriteEntries() : default;
                if (written.Item2 != null || ReadConversion == null) _written = Tuple.Create(written); // a converter that failed may succeed later
                return written;
            }
        }
        private Tuple<(string[]?, Dictionary<string, object?>?)>? _written;
        internal Discriminators? Discriminators { get; set; }
        /// <summary>Shown as the content it holds (<see cref="Content"/>), not by its members.</summary>
        internal bool IsContent { get; set; }
        /// <summary><see cref="TypeModel.IsExcludedType"/>, the host asked once.</summary>
        internal bool IsExcluded => (_excluded != 0 ? _excluded : _excluded = _model.IsExcludedType(Type) ? 1 : 2) == 1;
        private int _excluded;
        /// <summary>The form of a text scalar (a date, an id, a URI …), e.g. <c>2026-01-31T12:30:00Z</c>; null for other types.</summary>
        public string? TextExample => V.TextExample(Type);
        /// <summary>The value is a text, taken as it is: a buffer of characters (StringBuilder).</summary>
        public bool IsTextBuffer => Content.IsText(Type);
        /// <summary>A JSON value (JsonElement, JsonNode, JsonDocument).</summary>
        public bool IsJsonValue => Content.IsJson(Type);
        /// <summary>The element type of a memory (<c>Memory&lt;T&gt;</c>), which is written as a list; null for other types.</summary>
        public Type? MemoryElementType => IsContent && !IsTextBuffer && !IsJsonValue ? Type.GetGenericArguments()[0] : null;

        private (string[]?, Dictionary<string, object?>?) WriteEntries()
        {
            var entries = new Dictionary<string, object?>(StringComparer.Ordinal);
            bool allText = true;
            try
            {
                foreach (var value in EnumNames.Values(Type))
                {
                    var json = ReadConversion!.Write(_model, value);
                    allText &= json.ValueKind == System.Text.Json.JsonValueKind.String;
                    var text = json.ValueKind == System.Text.Json.JsonValueKind.String ? json.GetString()! : json.ValueKind == System.Text.Json.JsonValueKind.Number ? json.GetRawText() : null;
                    if (text != null && !entries.ContainsKey(text)) entries[text] = value; // two names of one value
                }
            }
            catch (RqlException) { return default; }
            return (allText ? entries.Keys.ToArray() : null, entries);
        }

        public MemberAccessor? IdMember { get; internal set; }
        /// <summary>
        /// The host says what identifies the type's objects or when they are alive (an identity or liveness adapter, an adapter that
        /// chose the identity member): results show them as references (spec §6). An identity member found by name or attribute says neither.
        /// </summary>
        internal bool HasHostIdentity { get; set; }
        /// <summary>An identity or liveness adapter: an engine object unless its literal kind says otherwise (spec §13).</summary>
        internal bool IsHostIdentified => IdentityAdapters.Length > 0 || LivenessAdapters.Length > 0;
        public MemberAccessor? DisplayMember { get; internal set; }
        public IReadOnlyCollection<string> TypeNames { get; internal set; } = Array.Empty<string>();
        public Type? ElementType { get; internal set; }
        public Type? KeyType { get; internal set; }
        internal Func<object, int>? CountGetter { get; set; }
        /// <summary>The elements of an inline array, which is a list where the runtime can read them; 0: no inline array.</summary>
        internal int InlineLength { get; set; }
        /// <summary>One of reflection's own types (<see cref="TypeModel.IsReflectionType"/>).</summary>
        internal bool IsReflection { get; set; }
        /// <summary>An array, <c>List&lt;T&gt;</c>, <c>HashSet&lt;T&gt;</c> or <c>Dictionary&lt;K, V&gt;</c>: finite, and reading it runs no code of the host.</summary>
        internal bool IsStored { get; set; }
        /// <summary>Methods the <c>call</c> stage may invoke: [RqlCallable] plus adapter-defined / exposed methods (spec §13).</summary>
        public IReadOnlyList<CallableMethod> Callable { get; internal set; } = Array.Empty<CallableMethod>();
        /// <summary>Applicable type adapters, most specific first (spec §13).</summary>
        public IReadOnlyList<RqlTypeAdapter> Adapters => AdapterArray;
        internal RqlTypeAdapter[] AdapterArray = Array.Empty<RqlTypeAdapter>();
        /// <summary>
        /// Those of <see cref="Adapters"/> that override a capability about values (encoding, coercion, equality, ordering, identity, liveness,
        /// arithmetic, literals), whose code runs when one is shown, written or compared. The others only configure members or describe the type.
        /// </summary>
        public IReadOnlyList<RqlTypeAdapter> ValueAdapters { get; internal set; } = Array.Empty<RqlTypeAdapter>();
        // Per-capability subsets, so lookups only visit adapters that answer.
        internal RqlTypeAdapter[] EncodeAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] CoerceAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] EqualityAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] OrderingAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] IdentityAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] LivenessAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] ArithmeticAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] LiteralAdapters = Array.Empty<RqlTypeAdapter>();
        internal RqlTypeAdapter[] FactoryAdapters = Array.Empty<RqlTypeAdapter>();

        private Construction? _construction;
        private int _parameterless; // 0: not looked up, 1: yes, 2: no, 3: the lookup failed

        /// <summary>Built without a constructor argument (value types, a public parameterless constructor).</summary>
        internal bool Parameterless
        {
            get
            {
                if (_parameterless == 0)
                {
                    // Signatures that do not load (a missing assembly) must not stop a type built without those constructors.
                    try { _parameterless = Type.IsValueType || Type.GetConstructor(Type.EmptyTypes) != null ? 1 : 2; }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { _parameterless = 3; }
                }
                return _parameterless != 2;
            }
        }

        internal bool ConstructorsUnreadable => Parameterless && _parameterless == 3;

        internal bool HasConstruction => _construction != null;

        /// <summary>How object literals construct the type (objects and structs), found on first use.</summary>
        internal Construction Construction => _construction ??= new Construction(_model, this);

        /// <summary>Names (any case) of members adapters removed; null: none.</summary>
        internal HashSet<string>? HiddenNames { get; set; }

        public bool IsList => Kind == TypeKind.List;
        public bool IsMap => Kind == TypeKind.Map;
        /// <summary>A value type whose copies write through to shared state (handles, e.g. Unity's ParticleSystem.MainModule): no write-back.</summary>
        public bool WritesThrough { get; internal set; }
        public bool IsStruct => Kind == TypeKind.Struct;
        public bool IsObject => Kind == TypeKind.Object;

        /// <summary>Exact ordinal match, then unique case-insensitive match (spec §3).</summary>
        public MemberAccessor? Find(string name)
        {
            if (ByName.TryGetValue(name, out var m)) return m;
            return ByNameCI.TryGetValue(name, out var ci) ? ci : null;
        }

        public bool IsA(string typeName) => TypeNames.Contains(typeName);
    }

    /// <summary>Cached, policy-filtered reflection metadata per CLR type.</summary>
    public sealed class TypeModel
    {
        // Every live model, so a process-wide kind change (TreatAsObject) invalidates them all. Declared before Shared:
        // static initializers run in textual order and Shared's constructor registers itself here.
        private static readonly List<WeakReference<TypeModel>> Models = new List<WeakReference<TypeModel>>();

        public static readonly TypeModel Shared = new TypeModel(AccessorMode.Compiled);


        private readonly TypeCache<TypeInfo> _cache = new TypeCache<TypeInfo>();
        private RqlKernel? _readKernel;

        /// <summary>The kernel for read-only work (comparisons): no write policy. Kernels are immutable, so one is shared.</summary>
        internal RqlKernel ReadKernel => _readKernel ??= new RqlKernel(this, null);

        private readonly Func<Type, TypeInfo> _build;
        private readonly AdapterRegistry _adapters = new AdapterRegistry();

        public TypeModel(AccessorMode mode)
        {
            Mode = mode;
            _build = BuildCurrent;
            lock (Models)
            {
                Models.RemoveAll(w => !w.TryGetTarget(out _));
                Models.Add(new WeakReference<TypeModel>(this));
            }
        }

        private void Forget()
        {
            _generation++;
            _cache.Clear();
            _enumTexts.Clear();
            ConverterOptions.Clear();
        }

        // What was configured while a type was looked at is not missed.
        private TypeInfo BuildCurrent(Type t)
        {
            for (int tries = 0; ; tries++)
            {
                int generation = Volatile.Read(ref _generation);
                var info = Build(t);
                if (generation == Volatile.Read(ref _generation) || tries == 3) return info;
            }
        }

        /// <summary>Changes whenever what is known of types may have changed.</summary>
        internal int Generation => Volatile.Read(ref _generation);

        private Func<Type, bool>? _excluded;

        /// <summary>
        /// Exclude member types (spec §13): members whose type, element type or generic argument matches are dropped from
        /// every type (e.g. delegates, native handles, assemblies that must never be touched).
        /// </summary>
        internal void ExcludeTypes(Func<Type, bool> excluded)
        {
            if (ReferenceEquals(this, Shared)) throw new InvalidOperationException("the shared type model cannot be configured");
            var prev = _excluded;
            _excluded = prev == null ? excluded : t => prev(t) || excluded(t);
            Forget();
        }

        /// <summary>Whether <paramref name="t"/> is an excluded type (spec §13 exclusion); such types are never constructed either.</summary>
        internal bool IsExcludedType(Type t) => _excluded != null && IsExcluded(t);

        // Element and generic-argument types form a finite tree (no cycles), so plain recursion suffices.
        private bool IsExcluded(Type t) =>
            _excluded!(t)
            || (t.IsArray && IsExcluded(t.GetElementType()!))
            || (t.IsGenericType && t.GetGenericArguments().Any(IsExcluded));

        public AccessorMode Mode { get; }

        internal bool HasAdapters => _adapters.Any;

        /// <summary>Every registered type adapter in registration order (spec §13).</summary>
        public IReadOnlyList<RqlTypeAdapter> Adapters => _adapters.All;

        /// <summary>Union of the registered adapters' capabilities: adapter-free (or capability-free) paths are one check.</summary>
        internal AdapterCaps Caps => _adapters.Caps;

        private Func<Type, IReadOnlyDictionary<string, string>?>? _enumAliases;
        private readonly TypeCache<AliasNames> _aliasCache = new TypeCache<AliasNames>();

        private sealed class AliasNames { public IReadOnlyDictionary<string, string>? Names; }

        /// <summary>The engine's EnumAliases hook (spec §8 enum name resolution): alias → entry name per enum type.</summary>
        internal Func<Type, IReadOnlyDictionary<string, string>?>? EnumAliases
        {
            get => _enumAliases;
            set { _enumAliases = value; _aliasCache.Clear(); _generation++; _enumTexts.Clear(); }
        }

        /// <summary>The host's alias names of <paramref name="enumType"/>'s entries (cached), or null.</summary>
        internal IReadOnlyDictionary<string, string>? AliasesOf(Type enumType)
        {
            var hook = _enumAliases;
            return hook == null ? null : _aliasCache.GetOrAdd(enumType, t => new AliasNames { Names = hook(t) }).Names;
        }

        // What texts mean for an enum, null: nothing; bounded per enum.
        private readonly TypeCache<ConcurrentDictionary<string, object?>> _enumTexts = new TypeCache<ConcurrentDictionary<string, object?>>();

        private int _generation;

        /// <summary>
        /// The value of an enum that a text stands for in a comparison: the text it is shown as, an entry's name or alias, for a flags enum what
        /// its converter reads; null: none. Compared once per item, so resolved once per text.
        /// </summary>
        internal object? EnumText(Type type, string text)
        {
            var texts = _enumTexts.GetOrAdd(type, _ => new ConcurrentDictionary<string, object?>());
            if (texts.TryGetValue(text, out var value)) return value;
            int generation = _generation;
            var info = Info(type);
            if (info.EntriesByText?.TryGetValue(text, out value) != true
                && EnumNames.Resolve(type, text, AliasesOf(type), out value, out _) != EnumNames.Outcome.Found)
            {
                value = null;
                if (info.ReadConversion != null && text.IndexOf(',') >= 0 && EnumNames.IsFlags(type)
                    && info.ReadConversion.TryRead(this, text, type, nullable: false, out var read, out _)) value = read;
            }
            if (texts.Count >= 4096) texts.Clear();
            if (generation == _generation) texts[text] = value; // not what was resolved with other aliases meanwhile
            return value;
        }

        private Func<Type, string?>? _displayName;

        /// <summary>The engine's TypeDisplayName hook (spec §13 type display names): the host's name of a type, or null.</summary>
        internal Func<Type, string?>? TypeDisplayName
        {
            get => _displayName;
            set { _displayName = value; Forget(); }
        }

        /// <summary>The name a type is shown by: the host's display name (a hook that throws or answers empty counts as none), else its short name.</summary>
        public string NameOf(Type t)
        {
            var hook = _displayName;
            if (hook != null)
            {
                string? name;
                try { name = hook(t); } catch { name = null; }
                if (!string.IsNullOrEmpty(name)) return name!;
            }
            return ShortName(t);
        }

        /// <summary><see cref="FriendlyName(Type)"/> with the host's display names: List&lt;GPUParticles3D&gt;.</summary>
        public string FriendlyNameOf(Type t) => _displayName == null ? FriendlyName(t) : Friendly(t, NameOf);

        /// <summary>The engine's JsonOptions hook: the options its types' converters get; null: the serializer's default.</summary>
        internal Func<System.Text.Json.JsonSerializerOptions?>? JsonOptions
        {
            get => _jsonOptions;
            set { _jsonOptions = value; Forget(); } // the texts of enums
        }

        private Func<System.Text.Json.JsonSerializerOptions?>? _jsonOptions;

        /// <summary>The options its converters were last run with.</summary>
        internal readonly TypeCache<ConcurrentDictionary<JsonConversion, JsonConversion.Copied>> ConverterOptions = new TypeCache<ConcurrentDictionary<JsonConversion, JsonConversion.Copied>>();

        private bool _serializerAttributes = true;

        /// <summary>The engine's SerializerAttributes switch (spec §13 "Serializer attributes").</summary>
        internal bool SerializerAttributes
        {
            get => _serializerAttributes;
            set { _serializerAttributes = value; Forget(); }
        }

        private Action<Type, string>? _typeWarning;
        private readonly TypeCache<object> _warned = new TypeCache<object>();

        /// <summary>The engine's TypeWarning hook; types met before it was set are reported when it is.</summary>
        internal Action<Type, string>? TypeWarning
        {
            get => _typeWarning;
            set
            {
                _typeWarning = value;
                foreach (var t in _cache.Keys) Warn(t);
            }
        }

        private void Warn(Type t)
        {
            var hook = _typeWarning;
            if (hook == null || !_serializerAttributes || !(SerializerMarks.ConverterNotRun(t) is string converter) || _adapters.For(t).Length > 0 || !_warned.TryAdd(t, V.True)) return;
            try
            {
                hook(t, $"{FriendlyName(t)} has the Newtonsoft.Json converter {converter}, which is not run: its values are read and shown by their members. "
                    + "Add an RQL adapter for the type, or a System.Text.Json converter, to read and show it another way.");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // a host's logger never fails a query
        }

        private Func<object, bool>? _hostAlive;

        /// <summary>The engine's IsAlive hook; part of the one liveness definition (adapters first, then the hook).</summary>
        internal Func<object, bool>? HostAlive
        {
            get => _hostAlive;
            set { _hostAlive = value; Forget(); }
        }

        /// <summary>Any liveness source configured: the adapter-free, hook-free path is this one check.</summary>
        internal bool LivenessOn => (Caps & AdapterCaps.Liveness) != 0 || _hostAlive != null;

        /// <summary>The one liveness verdict: first adapter that answers, then the host hook, else alive.</summary>
        internal bool IsAlive(object o) => IsAlive(o, Info(o.GetType()));

        private bool IsAlive(object o, TypeInfo info) => AdapterVerdict(info, o) ?? (_hostAlive == null || _hostAlive(o));

        private static bool? AdapterVerdict(TypeInfo info, object o)
        {
            foreach (var a in info.LivenessAdapters)
            {
                var alive = a.IsAlive(o);
                if (alive.HasValue) return alive;
            }
            return null;
        }

        /// <summary>A destroyed object (e.g. Unity's fake-null) reads as null everywhere (spec §13).</summary>
        // Only objects (class instances, not collections, maps or scalars) and the structs an adapter covers (handles) have liveness,
        // so host hooks are only ever asked about host objects.
        internal bool IsDead(object o) => LivenessOn && !(o is string) && !o.GetType().IsPrimitive && IsDead(o, Info(o.GetType()));

        /// <param name="info">The type of <paramref name="o"/>.</param>
        internal bool IsDead(object o, TypeInfo info) =>
            info.IsObject ? !IsAlive(o, info) : info.IsStruct && AdapterVerdict(info, o) == false;

        /// <summary>Whether a value of a member's type may be dead: an object, or a struct that a liveness adapter covers.</summary>
        private bool MayDie(Type t)
        {
            if (IsScalarType(t)) return false;
            return !t.IsValueType || (Caps & AdapterCaps.Liveness) != 0 && _adapters.For(Nullable.GetUnderlyingType(t) ?? t).Any(a => (a.Caps & AdapterCaps.Liveness) != 0);
        }

        /// <summary>Applied where values enter expressions (member reads, elements, sources): destroyed objects become null.</summary>
        internal object? Live(object? v) => v != null && LivenessOn && IsDead(v) ? null : v;

        /// <summary>
        /// Register a type adapter (spec §13). Must not be called on <see cref="Shared"/>; engines own a model per adapter set.
        /// Clears cached metadata, so register adapters before queries run.
        /// </summary>
        internal void AddAdapter(RqlTypeAdapter adapter)
        {
            if (ReferenceEquals(this, Shared)) throw new InvalidOperationException("the shared type model has no adapters");
            _adapters.Add(adapter);
            Forget();
        }

        /// <summary>The ordered adapters applying to a type, most specific first, with their rank (diagnostics for hosts).</summary>
        public IReadOnlyList<string> Explain(Type t) =>
            _adapters.For(t).Select(a => $"{a.Name} (target {FriendlyName(a.Target)}, rank {AdapterRegistry.Rank(a.Target, t)}, priority {a.Priority})").ToList();

        public static TypeInfo Get(Type t) => Shared.Info(t);

        // Declared kinds of enumerable types: true = an object, false = a list.
        private static readonly TypeCache<object> DeclaredKinds = new TypeCache<object>();

        /// <summary>
        /// Declare that an enumerable type (and its subclasses) is an object with members, not a collection, where the rule of
        /// <see cref="IsObjectKind"/> decides otherwise. Process-wide, because a value's kind must be the same for every
        /// engine; register at startup, before queries run (spec §13). The last declaration for a type wins; the one for the
        /// most derived type applies.
        /// </summary>
        public static void TreatAsObject(Type type) => DeclareKind(type, true);

        /// <summary>Declare that an enumerable type (and its subclasses) is a list: the opposite of <see cref="TreatAsObject"/>.</summary>
        public static void TreatAsList(Type type) => DeclareKind(type, false);

        private static void DeclareKind(Type type, bool asObject)
        {
            if (type == null) throw new ArgumentNullException(nameof(type));
            if (DeclaredKinds.TryGetValue(type, out var known) && (bool)known == asObject) return;
            DeclaredKinds.Set(type, asObject ? V.True : V.False);
            lock (Models)
                foreach (var w in Models)
                    if (w.TryGetTarget(out var model)) model.Forget();
        }

        /// <summary>
        /// Whether an enumerable type is an object with members (spec §1.1 "Enumerable objects"): what the host declared
        /// (<see cref="TreatAsObject"/> / <see cref="TreatAsList"/>) or the type's author (<see cref="RqlKindAttribute"/>) for
        /// the type or its nearest base; else, for a type that is no collection by any of the usual signs, whether it has a
        /// public writable member, declared or inherited (Unity's Transform).
        /// </summary>
        private static bool IsObjectKind(Type t)
        {
            for (var b = t; b != null && b != typeof(object); b = b.BaseType)
            {
                if (DeclaredKinds.TryGetValue(b, out var declared)) return (bool)declared;
                var kind = LoadedAttributes.Get<RqlKindAttribute>(b, inherit: false);
                if (kind != null) return kind.IsObject;
            }
            try { return HasOwnState(t); }
            // Signatures that do not load (a missing assembly): as before, a list.
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; }
        }

        private static bool HasOwnState(Type t)
        {
            // The dictionary interfaces are collections too.
            if (typeof(ICollection).IsAssignableFrom(t) || typeof(IEnumerator).IsAssignableFrom(t)
                || FindGeneric(t, typeof(ICollection<>)) != null || FindGeneric(t, typeof(IReadOnlyCollection<>)) != null) return false;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
            if (t.GetMember("Add", MemberTypes.Method, flags).Length > 0) return false;
            if (t.GetProperties(flags).Any(p => p.GetIndexParameters() is ParameterInfo[] ps && ps.Length == 1 && ps[0].ParameterType == typeof(int))) return false;
            return DeclaredMembers(t).Any(m => Writable(m.member) || (m.overridden != null && !LoadedAttributes.Has<RqlReadOnlyAttribute>(m.member, unknown: true) && HasPublicSetter(m.overridden)));
        }

        /// <summary>The types met so far.</summary>
        internal Type[] Known() => _cache.Keys.ToArray();

        // Cached delegate: a method-group argument would allocate a new delegate on every lookup.
        public TypeInfo Info(Type t) => _cache.TryGetValue(t, out var info) ? info : _cache.GetOrAdd(t, _build);

        private static readonly HashSet<Type> ScalarTypes = new HashSet<Type>
        {
            typeof(string), typeof(char), typeof(bool), typeof(decimal), typeof(DateTime), typeof(DateTimeOffset),
            typeof(TimeSpan), typeof(Guid), typeof(Uri), typeof(Version), typeof(System.Numerics.BigInteger),
#if NET7_0_OR_GREATER
            typeof(Half), typeof(Int128), typeof(UInt128),
#endif
#if NET6_0_OR_GREATER
            typeof(DateOnly), typeof(TimeOnly),
#endif
        };

        /// <summary>
        /// Getters of the base library that run code, wait or allocate (a Lazy's factory, a Task that never ends): read only when
        /// named (spec §3).
        /// </summary>
        private static bool HasEffect(MemberInfo m)
        {
            var d = m.DeclaringType!;
            if (d.Assembly != typeof(object).Assembly && d.Namespace != "System.Threading") return false;
            if (m.Name == "WaitHandle") return d == typeof(System.Threading.CancellationToken);
            if (!d.IsGenericType) return false;
            var g = d.GetGenericTypeDefinition();
            return m.Name == "Value" ? g == typeof(Lazy<>) || g == typeof(System.Threading.ThreadLocal<>)
                : m.Name == "Result" && (g == typeof(System.Threading.Tasks.Task<>) || g == typeof(System.Threading.Tasks.ValueTask<>));
        }

        /// <summary>
        /// Reflection's own objects (types, methods, assemblies) and delegates: shown as text and never walked, since through them everything
        /// loaded, or all that a handler's owner holds, is reachable (spec §6). Their members can still be named.
        /// </summary>
        private static bool IsReflectionType(Type t) =>
            typeof(MemberInfo).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) || typeof(Module).IsAssignableFrom(t) || typeof(ParameterInfo).IsAssignableFrom(t) || typeof(Delegate).IsAssignableFrom(t);

        public static bool IsScalarType(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u.IsPrimitive || u.IsEnum || ScalarTypes.Contains(u);
        }

        private TypeInfo Build(Type t)
        {
            var adapters = _adapters.For(t);
            var info = new TypeInfo(t, this)
            {
                ShortName = NameOf(t),
                FriendlyName = FriendlyNameOf(t),
                Description = adapters.Select(a => a.Description).FirstOrDefault(d => d != null) ?? LoadedAttributes.Get<RqlDescriptionAttribute>(t)?.Text,
                AdapterArray = adapters,
                ValueAdapters = With(adapters, (AdapterCaps)~0),
                LiteralSchema = adapters.Select(a => a.LiteralSchema).FirstOrDefault(s => s != null),
                EncodeAdapters = With(adapters, AdapterCaps.Encode),
                CoerceAdapters = With(adapters, AdapterCaps.Coerce),
                EqualityAdapters = With(adapters, AdapterCaps.Equality),
                OrderingAdapters = With(adapters, AdapterCaps.Ordering),
                IdentityAdapters = With(adapters, AdapterCaps.Identity),
                LivenessAdapters = With(adapters, AdapterCaps.Liveness),
                ArithmeticAdapters = With(adapters, AdapterCaps.Arithmetic),
                LiteralAdapters = With(adapters, AdapterCaps.Literal),
                FactoryAdapters = With(adapters, AdapterCaps.Factory),
            };

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // `is T` and ref("T#id") accept the runtime short names and the host's display names (spec §13).
            for (var b = t; b != null && b != typeof(object); b = b.BaseType) { names.Add(ShortName(b)); names.Add(NameOf(b)); }
            foreach (var i in t.GetInterfaces()) { names.Add(ShortName(i)); names.Add(NameOf(i)); }
            info.TypeNames = names;

            if (_typeWarning != null) Warn(t);
            if (_serializerAttributes && (t.IsEnum || !IsScalarType(t))) FindConversions(info, t);
            if (t.IsEnum) { info.Kind = TypeKind.Enum; return info; }
            if (IsScalarType(t)) { info.Kind = TypeKind.Scalar; return info; }
            info.IsContent = Content.Is(t);

            if (InlineArrays.Length(t) is int length && length > 0)
            {
                info.InlineLength = length;
                if (InlineArrays.IsReadable(t))
                {
                    info.Kind = TypeKind.List;
                    info.ElementType = InlineArrays.Element(t);
                    info.CountGetter = _ => length;
                    return info;
                }
            }

            // An enumerable type may still be an object (Unity's Transform enumerates its children).
            bool asObject = !typeof(IEnumerable).IsAssignableFrom(t) || IsObjectKind(t);
            var dict = asObject ? null : FindGeneric(t, typeof(IDictionary<,>)) ?? FindGeneric(t, typeof(IReadOnlyDictionary<,>));
            if (asObject)
            {
                info.Kind = t.IsValueType ? TypeKind.Struct : TypeKind.Object;
            }
            else if (dict != null || typeof(IDictionary).IsAssignableFrom(t))
            {
                info.Kind = TypeKind.Map;
                info.KeyType = dict?.GetGenericArguments()[0];
                info.ElementType = dict?.GetGenericArguments()[1];
            }
            else
            {
                info.Kind = TypeKind.List;
                info.ElementType = t.IsArray ? ElementOf(t) : FindGeneric(t, typeof(IEnumerable<>))?.GetGenericArguments()[0];
            }

            if (info.Kind == TypeKind.List || info.Kind == TypeKind.Map)
            {
                var countProp = t.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance)
                                ?? FindGeneric(t, typeof(IReadOnlyCollection<>))?.GetProperty("Count")
                                ?? FindGeneric(t, typeof(ICollection<>))?.GetProperty("Count");
                if (countProp != null && countProp.PropertyType == typeof(int) && countProp.GetIndexParameters().Length == 0)
                {
                    var g = MakeGetter(countProp);
                    info.CountGetter = o => (int)g.Read(o)!;
                }
                info.IsStored = t.IsSZArray || (t.IsGenericType && t.GetGenericTypeDefinition() is Type def && (def == typeof(List<>) || def == typeof(HashSet<>) || def == typeof(Dictionary<,>)));
                // Collections expose no members: .Count/.Length are handled by the evaluator (spec §3).
                return info;
            }

            BuildMembers(info, t, adapters);
            return info;
        }

        private static void FindConversions(TypeInfo info, Type t)
        {
            var own = JsonConversion.OfType(t);
            var writes = JsonConversion.OfValues(t, own);
            info.Discriminators = Discriminators.Of(t);
            // Engine objects are never JSON; other adapters answer before the converter, one capability at a time.
            if ((own == null && writes == null) || info.IsHostIdentified) return;
            info.WriteConversion = writes;
            if (own == null || info.FactoryAdapters.Length > 0) return;
            foreach (var a in info.LiteralAdapters)
                if (a.LiteralKindOf(t) is LiteralKind kind) { if (kind != LiteralKind.Value) return; break; }
            info.ReadConversion = own;
        }

        /// <summary>The element type of an array; of a multi-dimensional one its rows' type (spec §1.1).</summary>
        private static Type ElementOf(Type array)
        {
            var element = array.GetElementType()!;
            int rank = array.GetArrayRank();
            return rank == 1 ? element : rank == 2 ? element.MakeArrayType() : element.MakeArrayType(rank - 1);
        }

        private static RqlTypeAdapter[] With(RqlTypeAdapter[] adapters, AdapterCaps cap)
        {
            if (adapters.Length == 0) return adapters;
            var subset = adapters.Where(a => (a.Caps & cap) != 0).ToArray();
            return subset.Length == 0 ? Array.Empty<RqlTypeAdapter>() : subset;
        }

        /// <summary>Declaring types from the root base down to <paramref name="t"/> (declaration order of members).</summary>
        private static List<Type> Chain(Type t)
        {
            var chain = new List<Type>();
            for (var b = t; b != null && b != typeof(object) && b != typeof(ValueType); b = b.BaseType) chain.Add(b);
            chain.Reverse();
            return chain;
        }

        private MemberAccessor Accessor(MemberInfo m, int order, bool reflection = false, PropertyInfo? overridden = null)
        {
            bool owning = !LoadedAttributes.Has<RqlReferenceAttribute>(m, unknown: true);
            // An override of one accessor reads or writes through the other one of the property it overrides.
            var getter = m is PropertyInfo p && !HasPublicGetter(p) ? overridden != null && HasPublicGetter(overridden) ? overridden : null : m;
            var setter = m is PropertyInfo q && !HasPublicSetter(q) && overridden != null && HasPublicSetter(overridden) ? overridden : null;
            bool writable = Writable(m) || (setter != null && !LoadedAttributes.Has<RqlReadOnlyAttribute>(m, unknown: true));
            bool initOnly = writable && (setter ?? m) is PropertyInfo { SetMethod: { } set } && IsInit(set);
            var accessor = new MemberAccessor(m, TypeOf(m), getter != null ? MakeGetter(getter) : new LazyGetter(MemberAccessor.Unreadable(m.Name)), writable && !initOnly, owning, order)
            {
                CanRead = getter != null,
                InitOnly = initOnly,
                ExplicitOnly = reflection || HasEffect(m),
                Setter = writable && setter != null ? (o, v) => MemberAccessor.Assign(setter, o, v) : (Action<object, object?>?)null,
            };
            if (_serializerAttributes) accessor.Mark(SerializerMarks.Of(m, TypeOf(m)));
            return accessor;
        }

        // `init` is a modifier of the setter's return type.
        private static bool IsInit(MethodInfo setter)
        {
            try
            {
                foreach (var modifier in setter.ReturnParameter.GetRequiredCustomModifiers())
                    if (modifier.FullName == "System.Runtime.CompilerServices.IsExternalInit") return true;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // a runtime without modifiers: an ordinary setter
            return false;
        }

        private static Type TypeOf(MemberInfo m) => m is PropertyInfo p ? p.PropertyType : ((FieldInfo)m).FieldType;

        private static bool HasPublicGetter(PropertyInfo p) => p.GetMethod != null && p.GetMethod.IsPublic;

        private static bool HasPublicSetter(PropertyInfo p) => p.SetMethod != null && p.SetMethod.IsPublic;

        private static bool Writable(MemberInfo m) => !LoadedAttributes.Has<RqlReadOnlyAttribute>(m, unknown: true)
            && (m is PropertyInfo p ? HasPublicSetter(p) : !((FieldInfo)m).IsInitOnly && !((FieldInfo)m).IsLiteral);

        /// <summary>
        /// The public fields and properties of a type that RQL can show: the most derived declaration of each name (C# lookup,
        /// so a <c>new</c> member hides the base's whatever its kind), in declaration order from the root base down. An override
        /// of one accessor keeps the other one of the property it overrides.
        /// </summary>
        private static List<(MemberInfo member, PropertyInfo? overridden)> DeclaredMembers(Type t)
        {
            var names = new List<string>();
            var byName = new Dictionary<string, (MemberInfo member, PropertyInfo? overridden)>(StringComparer.Ordinal);
            // Values of these types cannot be boxed, so they have no members.
            if (Construction.IsByRefLike(t) || t.IsPointer || t.IsByRef) return new List<(MemberInfo, PropertyInfo?)>();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (var decl in Chain(t))
            {
                FieldInfo[] fields;
                PropertyInfo[] properties;
                // A level whose signatures do not load (a missing assembly) has no members; the others keep theirs.
                try { (fields, properties) = (decl.GetFields(flags), decl.GetProperties(flags)); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { continue; }
                foreach (var f in InDeclarationOrder(fields)) Put(f, null);
                foreach (var p in InDeclarationOrder(properties))
                    if (IsProperty(p)) Put(p, byName.TryGetValue(p.Name, out var b) ? Other(b, p) : null);
            }
            return names.Select(n => byName[n]).Where(m => IsValueMember(m.member)).ToList();

            void Put(MemberInfo m, PropertyInfo? overridden)
            {
                if (!byName.TryGetValue(m.Name, out var known)) names.Add(m.Name);
                // An override of another type: reflection does not see that it inherits the attribute.
                else if (m is PropertyInfo { GetMethod: { IsVirtual: true } getter } && LoadedAttributes.Has<RqlIgnoreAttribute>(known.member, unknown: true)
                         && LoadedAttributes.Of(getter).Any(a => a.GetType().Name == "PreserveBaseOverridesAttribute")) return;
                byName[m.Name] = (m, overridden);
            }
        }

        /// <summary>
        /// Members in declaration order; a runtime without metadata tokens (NativeAOT throws for them) keeps the order it lists them in.
        /// </summary>
        internal static IReadOnlyList<T> InDeclarationOrder<T>(IReadOnlyList<T> members) where T : MemberInfo
        {
            try { return members.OrderBy(m => m.MetadataToken).ToArray(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is NotSupportedException || ex is NotImplementedException) { return members; }
        }

        private static bool IsProperty(PropertyInfo p) => (HasPublicGetter(p) || HasPublicSetter(p)) && p.GetIndexParameters().Length == 0;

        /// <summary>
        /// The property that has the accessor <paramref name="p"/> lacks, when it overrides the other one only; null: none. What the
        /// member is (attributes, declaring type) stays the override's.
        /// </summary>
        private static PropertyInfo? Other((MemberInfo member, PropertyInfo? overridden) known, PropertyInfo p)
        {
            var accessor = HasPublicGetter(p) ? p.GetMethod! : p.SetMethod!;
            if (!(known.member is PropertyInfo b) || !accessor.IsVirtual || (accessor.Attributes & MethodAttributes.NewSlot) != 0 || b.PropertyType != p.PropertyType) return null;
            foreach (var other in new[] { b, known.overridden })
                if (other != null && (!HasPublicGetter(p) && HasPublicGetter(other) || !HasPublicSetter(p) && HasPublicSetter(other))) return other;
            return null;
        }

        /// <summary>
        /// Whether a member is not hidden and of a type RQL has values of: no by-reference (ref-returning property), pointer, by-ref-like
        /// (Span), or delegate, and no fixed-size buffer. Such members are never read, whatever the accessor mode.
        /// </summary>
        private static bool IsValueMember(MemberInfo m)
        {
            // A compiler-generated public field (an iterator's parameter copy) is no member; one whose type does not load neither.
            if (m.Name.IndexOf('<') >= 0) return false;
            try
            {
                var type = TypeOf(m);
                return !LoadedAttributes.Has<RqlIgnoreAttribute>(m, unknown: true) && !type.IsByRef && !type.IsPointer && !IsFunctionPointer(type) && !Construction.IsByRefLike(type) && !IsDelegate(type)
                    && !UnboxableNames.Contains(type.FullName ?? "") && !LoadedAttributes.Has<System.Runtime.CompilerServices.FixedBufferAttribute>(m);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; }
        }

        // By-ref-like on every runtime, not marked so on some.
        private static readonly HashSet<string> UnboxableNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "System.TypedReference", "System.ArgIterator", "System.RuntimeArgumentHandle", "System.Void",
        };

        // Type.IsFunctionPointer (.NET 8); older runtimes show the type as IntPtr.
        private static readonly Func<Type, bool> IsFunctionPointer = FunctionPointerTest();

        private static Func<Type, bool> FunctionPointerTest()
        {
            try
            {
                if (typeof(Type).GetProperty("IsFunctionPointer")?.GetMethod is MethodInfo get) return (Func<Type, bool>)get.CreateDelegate(typeof(Func<Type, bool>));
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { } // a runtime that cannot bind it has no such types either
            return _ => false;
        }

        private void BuildMembers(TypeInfo info, Type t, RqlTypeAdapter[] adapters)
        {
            var members = new List<MemberAccessor>();
            info.IsReflection = IsReflectionType(t);
            // The members of a value shown as its content, or written by its converter, are read only when named.
            bool opaque = info.WriteConversion != null || info.ReadConversion != null;
            foreach (var (m, overridden) in DeclaredMembers(t))
                if (!_serializerAttributes || !LoadedAttributes.IsNotSerialized(m))
                    members.Add(Accessor(m, members.Count, info.IsReflection || info.IsContent || opaque, overridden));

            string? identityName = null, displayName = null;
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsGenericMethodDefinition)
                .Select(m => (method: m, callable: LoadedAttributes.Get<RqlCallableAttribute>(m)))
                .Where(c => c.callable != null)
                .Select(c => CallableMethod.FromReflection(c.method, c.callable!.Description, c.callable.ReadOnly))
                .ToList();
            if (_excluded != null) members.RemoveAll(m => IsExcluded(m.Type));
            if (adapters.Length > 0)
            {
                var table = new MemberTable(t, members, methods, IncludeNonPublicFields);
                for (int i = adapters.Length - 1; i >= 0; i--) adapters[i].ConfigureMembers(table);
                info.WritesThrough = table.IsWritesThrough;
                info.HiddenNames = table.Removed;
                if (table.IdentityName != null) identityName = table.IdentityName;
                info.HasHostIdentity = identityName != null || info.IsHostIdentified;
                if (table.DisplayName != null) displayName = table.DisplayName;
            }

            members.RemoveAll(m => !m.CanRead && !m.CanWrite && !m.InLiterals); // a set-only property made read-only is nothing

            // Liveness is applied once, at member reads: a destroyed value reads as null for every consumer (spec §13).
            if (LivenessOn)
            {
                for (int i = 0; i < members.Count; i++)
                {
                    var m = members[i];
                    if (!m.CanRead) continue;
                    if (!MayDie(m.Type)) continue;
                    members[i] = m.With(getter: o => Live(m.Getter(o)));
                }
            }

            info.Members = members;
            static bool Implicit(MemberAccessor m) => m.CanRead && !m.ExplicitOnly;
            info.ImplicitMembers = members.All(Implicit) ? (IReadOnlyList<MemberAccessor>)members : members.Where(Implicit).ToArray();
            info.ByName = members.ToDictionary(m => m.Name, StringComparer.Ordinal);
            var ci = new Dictionary<string, MemberAccessor?>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in members) ci[m.Name] = ci.ContainsKey(m.Name) ? null : m;
            info.ByNameCI = ci;

            // Identity and display are read implicitly (every $ref and summary), so never explicit-only or write-only members (spec §13).
            // What a serializer attribute made explicit-only may still be marked as one.
            bool Marked(MemberAccessor m) => Implicit(m) || (m.CanRead && (opaque || m.IgnoredBy != null));
            info.IdMember = identityName != null
                ? members.FirstOrDefault(m => Marked(m) && m.Name == identityName)
                : members.FirstOrDefault(m => Marked(m) && m.IsDefined<RqlIdAttribute>())
                  ?? members.FirstOrDefault(m => Implicit(m) && m.Name == "Id" && IsIdType(m.Type));
            // Stable identities never change through RQL (refs would silently break).
            if (info.IdMember != null && (info.IdMember.CanWrite || info.IdMember.LiteralOnly || info.IdMember.InitOnly))
            {
                var id = info.IdMember;
                var ro = id.With(canWrite: false);
                // A literal builds a new object, which has no reference yet; the host's own objects have theirs from the host.
                ro.InitOnly = false;
                ro.LiteralOnly = !info.HasHostIdentity;
                members[members.IndexOf(id)] = ro;
                if (!ReferenceEquals(info.ImplicitMembers, members))
                    info.ImplicitMembers = info.ImplicitMembers.Select(m => m == id ? ro : m).ToArray();
                info.ByName[ro.Name] = ro;
                info.ByNameCI[ro.Name] = info.ByNameCI.TryGetValue(ro.Name, out var prev) && prev == null ? null : ro;
                info.IdMember = ro;
            }
            foreach (var m in members)
            {
                // A member's name is never another member's JSON name; one that several have names none.
                if (m.JsonName == null || members.Any(o => string.Equals(o.Name, m.JsonName, StringComparison.OrdinalIgnoreCase))) continue;
                info.JsonNames ??= new Dictionary<string, MemberAccessor?>(StringComparer.OrdinalIgnoreCase);
                info.JsonNames[m.JsonName] = info.JsonNames.ContainsKey(m.JsonName) ? null : m;
            }

            info.DisplayMember = displayName != null
                ? members.FirstOrDefault(m => Marked(m) && m.Name == displayName)
                : members.FirstOrDefault(m => Marked(m) && m.IsDefined<RqlDisplayAttribute>())
                  ?? members.FirstOrDefault(m => Implicit(m) && m.Name == "Name" && m.Type == typeof(string));
            info.Callable = methods.OrderBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.Parameters.Count).ToArray();
        }

        /// <summary>Adds non-public instance fields of the type chain matching <paramref name="include"/> (MemberTable.IncludeFields).</summary>
        private void IncludeNonPublicFields(Type t, List<MemberAccessor> members, Func<FieldInfo, bool> include)
        {
            var seen = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
            int order = members.Count == 0 ? 0 : members.Max(m => m.Order) + 1;
            foreach (var decl in Chain(t))
                foreach (var f in InDeclarationOrder(decl.GetFields(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)))
                    // Compiler-generated backing fields ("<Name>k__BackingField") are no value members.
                    if (IsValueMember(f) && !IsExcludedType(f.FieldType) && !(_serializerAttributes && LoadedAttributes.IsNotSerialized(f)) && include(f) && seen.Add(f.Name)) members.Add(Accessor(f, order++));
        }

        /// <summary>The loadable types of an assembly (partial on load failures, which <paramref name="onError"/> reports).</summary>
        /// <summary>The types of an assembly that load (a broken type does not hide the rest of the assembly).</summary>
        public static Type[] LoadableTypes(Assembly asm, Action<string>? onError = null)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                onError?.Invoke($"{asm.GetName().Name}: some types failed to load ({ex.LoaderExceptions.FirstOrDefault()?.Message})");
                return ex.Types.Where(t => t != null).ToArray()!;
            }
            catch (Exception ex)
            {
                onError?.Invoke($"{asm.GetName().Name}: {ex.Message}");
                return Type.EmptyTypes;
            }
        }

        private static bool IsIdType(Type t)
        {
            var u = Nullable.GetUnderlyingType(t) ?? t;
            return u == typeof(int) || u == typeof(long) || u == typeof(string) || u == typeof(Guid) || u == typeof(uint) || u == typeof(ulong);
        }

        private static bool IsDelegate(Type t) => typeof(Delegate).IsAssignableFrom(t);

        // Compiled getters depend only on the member, so every model (one per engine with adapters) shares them.
        private static readonly TypeCache<ConcurrentDictionary<MemberInfo, LazyGetter>> CompiledGetters = new TypeCache<ConcurrentDictionary<MemberInfo, LazyGetter>>();

        private LazyGetter MakeGetter(MemberInfo m) =>
            // Compiled only when a value is read: describing or enumerating types never runs the expression compiler.
            Mode == AccessorMode.Compiled && IsCompilable(m) ? CompiledGetters.GetOrAdd(m.ReflectedType ?? m.DeclaringType!, _ => new ConcurrentDictionary<MemberInfo, LazyGetter>()).GetOrAdd(m, x => new LazyGetter(() => Compile(x))) : new LazyGetter(ReflectionGetter(m));

        /// <summary>
        /// Whether a getter may be an expression-tree delegate: the member, its declaring type and its type are visible and the
        /// declaring type is closed. Everything else is read by reflection, which needs no access-check bypass (Mono has crashed
        /// compiling getters of internal engine types, ADR-0016).
        /// </summary>
        internal static bool IsCompilable(MemberInfo m) =>
            m.DeclaringType is Type d && d.IsVisible && TypeOf(m).IsVisible && !d.ContainsGenericParameters && !Construction.IsByRefLike(d);

        private static Func<object, object?> Compile(MemberInfo m)
        {
            try
            {
                var obj = Expression.Parameter(typeof(object), "o");
                var decl = m.DeclaringType!;
                Expression target = decl.IsValueType ? Expression.Unbox(obj, decl) : (Expression)Expression.Convert(obj, decl);
                Expression access = m is PropertyInfo p ? Expression.Property(target, p) : Expression.Field(target, (FieldInfo)m);
                var body = Expression.Convert(access, typeof(object));
                return Expression.Lambda<Func<object, object?>>(body, obj).Compile();
            }
            // A shape the compiler refuses (the exception type differs per runtime): reflection reads it or reports why not.
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return ReflectionGetter(m); }
        }

        private static Func<object, object?> ReflectionGetter(MemberInfo m)
        {
            if (m is PropertyInfo pi)
            {
                return o =>
                {
                    try { return pi.GetValue(o); }
                    catch (TargetInvocationException ex) when (ex.InnerException != null) { throw ex.InnerException; }
                };
            }
            var fi = (FieldInfo)m;
            return o => fi.GetValue(o);
        }

        internal static Type? FindGeneric(Type t, Type generic)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == generic) return t;
            foreach (var i in t.GetInterfaces())
            {
                if (i.IsGenericType && i.GetGenericTypeDefinition() == generic) return i;
            }
            return null;
        }

        private static string Brackets(Type array) => "[" + new string(',', array.GetArrayRank() - 1) + "]";

        public static string ShortName(Type t)
        {
            if (t.IsArray) return ShortName(t.GetElementType()!) + Brackets(t);
            var n = t.Name;
            int tick = n.IndexOf('`');
            return tick >= 0 ? n.Substring(0, tick) : n;
        }

        private static readonly Dictionary<Type, string> Aliases = new Dictionary<Type, string>
        {
            [typeof(int)] = "int", [typeof(long)] = "long", [typeof(short)] = "short", [typeof(byte)] = "byte",
            [typeof(uint)] = "uint", [typeof(ulong)] = "ulong", [typeof(ushort)] = "ushort", [typeof(sbyte)] = "sbyte",
            [typeof(float)] = "float", [typeof(double)] = "double", [typeof(decimal)] = "decimal", [typeof(bool)] = "bool",
            [typeof(string)] = "string", [typeof(char)] = "char", [typeof(object)] = "object",
        };

        /// <summary>The type a C# keyword names; null: none.</summary>
        internal static Type? AliasOf(string name) => Aliases.FirstOrDefault(a => a.Value == name).Key;

        /// <summary>C#-like readable type name: List&lt;Component&gt;, int?, Vector3.</summary>
        public static string FriendlyName(Type t) => Friendly(t, n => n.Name);

        /// <summary>The readable name with <paramref name="leaf"/> naming the non-generic, non-alias types.</summary>
        private static string Friendly(Type t, Func<Type, string> leaf)
        {
            if (Aliases.TryGetValue(t, out var a)) return a;
            var u = Nullable.GetUnderlyingType(t);
            if (u != null) return Friendly(u, leaf) + "?";
            if (t.IsArray) return Friendly(t.GetElementType()!, leaf) + Brackets(t);
            // Virtual maps read like any other string-keyed map in schemas (spec §13).
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(VirtualMap<>))
                return "Dictionary<string, " + Friendly(t.GetGenericArguments()[0], leaf) + ">";
            if (InlineArrays.Length(t) is int n && n > 0) return Friendly(InlineArrays.Element(t), leaf) + "[" + n + "]";
            if (t.IsGenericType)
                return ShortName(t) + "<" + string.Join(", ", t.GetGenericArguments().Select(g => Friendly(g, leaf))) + ">";
            return leaf(t);
        }
    }
}
