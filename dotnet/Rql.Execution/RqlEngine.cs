using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Rql.Execution
{
    public sealed class SourceRegistration
    {
        internal SourceRegistration(string name, Func<object?> getter, string? description, Type? declaredType = null)
        {
            Name = name; Getter = getter; Description = description; DeclaredType = declaredType;
        }
        public string Name { get; }
        public Func<object?> Getter { get; }
        public string? Description { get; }

        /// <summary>
        /// The type the host declares for the source's value (spec §8 known names), or null. Known member names never evaluate a
        /// source; a source no query has read yet contributes only this type.
        /// </summary>
        public Type? DeclaredType { get; }
    }

    /// <summary>Per-item evaluator handed to extension stages: evaluates an argument expression with $ = item.</summary>
    public delegate object? ArgEvaluator(object? item);

    public delegate IEnumerable<object?> StageHandler(IEnumerable<object?> input, IReadOnlyList<ArgEvaluator> args, IReadOnlyDictionary<string, ArgEvaluator> named);

    /// <summary>One change made (or about to be made) by <c>set</c> or <c>call</c>, as seen by host hooks.</summary>
    public sealed class MutationRecord
    {
        internal MutationRecord(object item, object owner, string member, object? oldValue, object? newValue, CallableMethod? method,
                                IReadOnlyList<object>? owners = null, IReadOnlyList<object?>? args = null, bool oldKnown = true)
        {
            Item = item; Owner = owner; Member = member; Old = oldValue; New = newValue; Method = method;
            Owners = owners ?? new[] { owner };
            Args = args ?? Array.Empty<object?>();
            OldKnown = oldKnown;
        }

        /// <summary>The coerced arguments of a <c>call</c> (defaults filled in); empty for <c>set</c>.</summary>
        public IReadOnlyList<object?> Args { get; }

        /// <summary>
        /// Every object enclosing the change, nearest first, ending with the stream item — e.g. a plain view object, then the
        /// engine object that holds it. Hosts whose undo / dirty tracking works on specific types (Unity: UnityEngine.Object)
        /// take the first one they can record.
        /// </summary>
        public IReadOnlyList<object> Owners { get; }

        /// <summary>The mutation target (a stream item).</summary>
        public object Item { get; }
        /// <summary>
        /// The object whose state changes: the last reference object on the written path (for <c>set Renderer.sharedMaterial.color</c>
        /// it is the Material, not the Renderer). Hosts mark it dirty / record it for undo.
        /// </summary>
        public object Owner { get; }
        /// <summary>The written path (<c>set</c>) or the method signature (<c>call</c>).</summary>
        public string Member { get; }
        /// <summary>The value before the change; null when <see cref="OldKnown"/> is false.</summary>
        public object? Old { get; }
        /// <summary>
        /// False when the written member is write-only (spec §3): there is no old value, so this change cannot be undone by
        /// writing it back (hosts use their own undo).
        /// </summary>
        public bool OldKnown { get; }
        public object? New { get; }
        /// <summary>The invoked method for <c>call</c>; null for <c>set</c>.</summary>
        public CallableMethod? Method { get; }
    }

    public sealed class MutationPolicy
    {
        /// <summary>
        /// Batch validation (spec §8): sees every planned change of a set / call stage at once (targets, members or methods,
        /// coerced values or arguments) after each target passed its own checks and before anything is written or called,
        /// <b>on dry runs too</b>. Return a reason to refuse the whole stage (→ invalid-value, nothing changed), or null.
        /// A throw counts as a refusal. Use it for rules that span targets (two calls saving to the same file; a component
        /// whose dependency is removed in the same call).
        /// </summary>
        public Func<IReadOnlyList<MutationRecord>, string?>? ValidateBatch { get; set; }

        /// <summary>
        /// Replaces the mutation-limit hint (spec §10): receives the stage (<c>set</c> / <c>call</c>) and the target limit;
        /// null keeps the built-in hint. Hosts whose tools take their own limit argument name it here.
        /// </summary>
        public Func<string, int, string?>? LimitHint { get; set; }

        /// <summary>
        /// Host text coercion (spec §8): converts a string written to a struct or object type that no type adapter coerces,
        /// e.g. an engine's own text form <c>"(Minimum=(X=0.5,Y=0),Maximum=(X=0.5,Y=0))"</c>. Return the value, or null when
        /// the type is not handled (the built-in rules then report the failure); throw to refuse with the message as reason.
        /// </summary>
        public Func<Type, string, object?>? CoerceText { get; set; }

        /// <summary>
        /// Whether an object literal may build a value of a type (spec §4.5): true or false decides, null keeps the default.
        /// The default builds plain data (structs, records, settings objects) and never an engine object, i.e. a type with an
        /// identity or a liveness adapter (spec §13). Return false for types only the engine may create or whose constructors
        /// have side effects (Unity's UnityEngine.Object, Godot's GodotObject): a literal written to such a type is then
        /// coercion-failed and nothing is constructed, on dry runs and during overload resolution alike. Hosts that mark
        /// liveness only through <see cref="RqlEngine.IsAlive"/> (no adapter) get no default protection and set this hook.
        /// </summary>
        public Func<Type, bool?>? CanConstructFromLiteral { get; set; }

        /// <summary>
        /// The literal kind of a type (spec §4.5, §13 "Literal construction"), asked before the adapters: engine (never built
        /// from an object literal), value (built fresh: plain data, value-like assets such as Godot resources) or instanced
        /// (built as a subobject of the object it is written into, its outer: Unreal's EditInlineNew objects); null keeps the
        /// adapters' answer or the default (identity / liveness adapter → engine, else value). <see cref="CanConstructFromLiteral"/>
        /// still applies afterwards (false → engine, true → an engine type becomes value).
        /// </summary>
        public Func<Type, LiteralKind?>? LiteralKindOf { get; set; }

        /// <summary>
        /// Builds an empty value of a concrete type for an object literal of kind value or instanced, given its outer (the
        /// owner of the written member, the call's target, or the object an enclosing literal builds; null outside any object):
        /// e.g. Unreal's <c>NewObject(outer, class)</c>, Unity's <c>ScriptableObject.CreateInstance</c>. Return null to defer
        /// to the adapters' factories, then the default constructor. Runs while the mutation is planned, dry runs included:
        /// create objects nothing references until the write.
        /// </summary>
        public Func<Type, object?, object?>? CreateForLiteral { get; set; }

        /// <summary>
        /// The advice that ends the engine-object refusal for a type (spec §4.5), replacing "pass an existing one (e.g.
        /// ref(\"…\"))", e.g. "use unity.find(…) or an asset path"; null or empty keeps the default. The refusal of an excluded
        /// type (<see cref="RqlEngine.ExcludeTypes"/>) ends with it as well, without any default.
        /// </summary>
        public Func<Type, string?>? LiteralRefusalHint { get; set; }

        /// <summary>
        /// Runs after planning and before anything is written (not on dry-run): e.g. Undo.RecordObjects on the owners.
        /// Throwing vetoes the whole mutation (→ permission-denied, nothing changed).
        /// </summary>
        public Action<IReadOnlyList<MutationRecord>>? BeforeWrite { get; set; }

        /// <summary>
        /// Runs after every write succeeded (not on dry-run or rollback): e.g. EditorUtility.SetDirty on the owners.
        /// An exception becomes a getter-threw warning; the writes stay applied.
        /// </summary>
        public Action<IReadOnlyList<MutationRecord>>? Committed { get; set; }

        /// <summary>Host-level switch. Requests must additionally set <see cref="QueryOptions.AllowMutation"/>.</summary>
        public bool Enabled { get; set; }
        /// <summary>Optional extra allow-check per (declaring object type, member).</summary>
        public Func<Type, MemberAccessor, bool>? CanWrite { get; set; }
        /// <summary>
        /// Default per-request target limit (spec §8 target limit): requests may raise it up to <see cref="HardMaxTargets"/>.
        /// It guards the breadth of a change, not its correctness (all-or-nothing, rollback and dry runs hold at any size):
        /// hosts that record a whole stage as one undo step (editors) should use a larger default, e.g. 200.
        /// </summary>
        public int MaxTargets { get; set; } = 20;
        /// <summary>Host ceiling no request can exceed (bounds one stage's planning, receipts and undo memory).</summary>
        public int HardMaxTargets { get; set; } = 1000;
        /// <summary>
        /// The name under which this host's callers raise the target limit, e.g. a tool argument <c>max_targets</c> that the
        /// host maps to <see cref="Budgets.MaxMutationTargets"/> (spec §10). The mutation-limit hint advises it whether or not
        /// <see cref="EngineDefaults.BudgetsAdjustable"/> is set. Null: <c>budgets.maxMutationTargets</c> when budgets are
        /// adjustable, otherwise callers cannot raise the limit and the hint only suggests narrowing or batches.
        /// </summary>
        public string? LimitArgument { get; set; }
    }

    public sealed class EngineDefaults
    {
        public int MaxVisited { get; set; } = 1_000_000;
        public int MaxRows { get; set; } = 50;
        public int MaxListItems { get; set; } = 20;
        public int MaxDepth { get; set; } = 16;
        public int TimeoutMs { get; set; } = 2_000;
        public int MaxOutputBytes { get; set; } = 65_536;

        /// <summary>
        /// The size of one value: a presented item, a query's item or cell (spec §6 "Size of a value"); what is longer is shortened,
        /// with a warning. The default, about 8 000 tokens, is twice what a result shows whole (<see cref="MaxFullResultBytes"/>,
        /// which a presented item may always have) and half of <see cref="MaxOutputBytes"/>, which bounds it too.
        /// A request's <see cref="Budgets.MaxOutputBytes"/> replaces it.
        /// </summary>
        public int MaxValueBytes { get; set; } = 32_768;

        /// <summary>
        /// The text up to which <see cref="RqlEngine.Present"/> shows a result whole: every element and every level (spec §6
        /// "Results"). A larger one has the limits of a query: 20 elements per nested list, three levels.
        /// </summary>
        public int MaxFullResultBytes { get; set; } = 16_384;

        public int DefaultRecurseDepth { get; set; } = 8;
        /// <summary>Hard caps applied after request budgets.</summary>
        public int HardMaxVisited { get; set; } = 5_000_000;
        public int HardMaxRows { get; set; } = 10_000;
        public int HardTimeoutMs { get; set; } = 30_000;
        /// <summary>
        /// Whether the host's callers can pass request budgets (`budgets.*`). Hosts whose tools expose no budgets argument set
        /// it to false, so error hints never advise raising a budget the caller cannot reach (spec §10). The target limit has
        /// its own switch, <see cref="MutationPolicy.LimitArgument"/>.
        /// </summary>
        public bool BudgetsAdjustable { get; set; } = true;
    }

    /// <summary>
    /// Host-facing RQL runtime over live CLR objects. Thread-safe for concurrent queries as long as the
    /// host's object graph is not mutated concurrently.
    /// </summary>
    public sealed class RqlEngine
    {
        private readonly Dictionary<string, SourceRegistration> _sources = new Dictionary<string, SourceRegistration>(StringComparer.Ordinal);
        private readonly Dictionary<string, Func<object?[], object?>> _functions = new Dictionary<string, Func<object?[], object?>>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _functionDescriptions = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, StageHandler> _stages = new Dictionary<string, StageHandler>(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<object, object> _handles = new ConditionalWeakTable<object, object>();
        private readonly Dictionary<long, WeakReference> _handleTargets = new Dictionary<long, WeakReference>();
        private long _nextHandle;

        public RqlEngine(AccessorMode accessors = AccessorMode.Compiled)
        {
            Types = accessors == AccessorMode.Compiled ? TypeModel.Shared : new TypeModel(accessors);
        }

        public TypeModel Types { get; private set; }

        /// <summary>The engine's own model, which it configures: the shared one is nobody's.</summary>
        private TypeModel OwnTypes() => ReferenceEquals(Types, TypeModel.Shared) ? Types = new TypeModel(Types.Mode) : Types;

        /// <summary>
        /// Never expose members whose type (or element / generic argument type) matches <paramref name="excluded"/>,
        /// e.g. <c>t => t.Assembly.GetName().Name == "Unity.TextMeshPro"</c> (spec §13), nor make such a
        /// type from what a query gives (§4.5). Configure before queries run.
        /// </summary>
        public RqlEngine ExcludeTypes(Func<Type, bool> excluded)
        {
            if (excluded == null) throw new ArgumentNullException(nameof(excluded));
            OwnTypes().ExcludeTypes(excluded);
            InvalidateKnownMembers();
            return this;
        }

        /// <summary>
        /// Configure every <see cref="IRqlModule"/> found in <paramref name="assemblies"/> (public, concrete, parameterless),
        /// ordered by <see cref="IRqlModule.Order"/> then full name. A module (or assembly) that fails is reported and skipped;
        /// the others still configure. <paramref name="skipAssembly"/> prunes assemblies from the scan (e.g. engine / BCL ones).
        /// </summary>
        public IReadOnlyList<RqlModuleReport> AddModulesFrom(IEnumerable<System.Reflection.Assembly> assemblies, Func<System.Reflection.Assembly, bool>? skipAssembly = null)
        {
            var reports = ModuleDiscovery.Configure(this, assemblies, skipAssembly);
            _modules.AddRange(reports);
            return reports;
        }

        /// <summary>
        /// Configure the given <see cref="IRqlModule"/> types (same rules as <see cref="AddModulesFrom"/>) — for hosts that
        /// already index types (e.g. Unity's TypeCache) and need no assembly scan.
        /// </summary>
        public IReadOnlyList<RqlModuleReport> AddModules(IEnumerable<Type> moduleTypes)
        {
            var reports = ModuleDiscovery.Configure(this, moduleTypes, new List<RqlModuleReport>());
            _modules.AddRange(reports);
            return reports;
        }

        private readonly List<RqlModuleReport> _modules = new List<RqlModuleReport>();

        /// <summary>What the module being configured registers (null outside module configuration): its report lists it.</summary>
        internal Registrations? Recording { get; set; }

        /// <summary>Every module configured on this engine so far, with failures.</summary>
        public IReadOnlyList<RqlModuleReport> Modules => _modules;

        /// <summary>
        /// Register a type adapter (spec §13): virtual/hidden members, methods, maps, encoding, coercion, comparison, identity,
        /// liveness. Register adapters before running queries; resolution order is deterministic (see <see cref="TypeModel.Explain"/>).
        /// </summary>
        public RqlEngine AddAdapter(RqlTypeAdapter adapter)
        {
            if (adapter == null) throw new ArgumentNullException(nameof(adapter));
            OwnTypes().AddAdapter(adapter);
            Recording?.Adapters.Add(adapter);
            InvalidateKnownMembers();
            return this;
        }

        /// <summary>
        /// Every type adapter registered on this engine, in registration order (modules' adapters included), e.g. for a host
        /// known-member hook that also accepts adapter-defined members. Per-type order: <see cref="TypeInfo.Adapters"/>.
        /// </summary>
        public IReadOnlyList<RqlTypeAdapter> Adapters => Types.Adapters;

        public EngineDefaults Defaults { get; } = new EngineDefaults();
        public MutationPolicy Mutations { get; } = new MutationPolicy();
        public string RuntimeName { get; set; } = "dotnet";

        /// <summary>
        /// The serializer options the [JsonConverter]s of types and members get (spec §13 "Serializer attributes"): the host's own,
        /// e.g. <c>() => reflector.JsonSerializerOptions</c>. Asked for each conversion; null (or a null answer): the serializer's defaults.
        /// </summary>
        public Func<System.Text.Json.JsonSerializerOptions?>? JsonOptions
        {
            get => Types.JsonOptions;
            set
            {
                OwnTypes().JsonOptions = value;
            }
        }

        /// <summary>
        /// Whether serializer attributes ([JsonConverter], [JsonIgnore], [JsonPropertyName], …, spec §13) apply; true by default.
        /// Set it before queries run.
        /// </summary>
        public bool SerializerAttributes
        {
            get => Types.SerializerAttributes;
            set
            {
                if (value == Types.SerializerAttributes) return;
                OwnTypes().SerializerAttributes = value;
                InvalidateKnownMembers();
            }
        }

        /// <summary>
        /// Told once per type, for the host's log, what RQL does not do with it (a Newtonsoft.Json converter, spec §13): the
        /// type and the text. May be called from any thread that meets a type; what it throws is ignored.
        /// </summary>
        public Action<Type, string>? TypeWarning
        {
            get => Types.TypeWarning;
            set
            {
                OwnTypes().TypeWarning = value;
            }
        }

        /// <summary>Liveness check for explicitly destroyed objects (Unity/Unreal style). Null = always alive.</summary>
        public Func<object, bool>? IsAlive
        {
            get => Types.HostAlive;
            set
            {
                OwnTypes().HostAlive = value;
            }
        }

        /// <summary>
        /// Alias names for enum entries (spec §8 enum name resolution), e.g. an editor's display names: alias → entry name
        /// for the given enum type, or null for none. Aliases resolve like entry names (exactly, then ignoring case) in
        /// writes, map keys and comparisons; encoding keeps the entry name. Called once per enum type and cached: return
        /// dictionaries that do not change afterwards (set the hook again to change them).
        /// </summary>
        public Func<Type, IReadOnlyDictionary<string, string>?>? EnumAliases
        {
            get => Types.EnumAliases;
            set
            {
                OwnTypes().EnumAliases = value;
            }
        }

        /// <summary>
        /// The host's display name of a type (spec §13 type display names), e.g. Godot's ClassDB name <c>GPUParticles3D</c> for
        /// the C# class <c>GpuParticles3D</c>; null (or empty) keeps the short CLR name. The display name is what <c>$type</c>,
        /// <c>$ref</c>, <c>describe</c>, schemas and hints show; <c>is T</c>, <c>ref("T#id")</c> and object-literal <c>$type</c>
        /// accept both names. Called once per type and cached: set it before queries run (setting it again clears the cache).
        /// </summary>
        public Func<Type, string?>? TypeDisplayName
        {
            get => Types.TypeDisplayName;
            set
            {
                OwnTypes().TypeDisplayName = value;
                InvalidateKnownMembers();
            }
        }

        /// <summary>Resolve "Type#id" (type short name, id string). Null result = not found. When unset, sources are searched.</summary>
        public Func<string, string, object?>? ResolveStableRef { get; set; }

        /// <summary>When false, $path tracking is computed only for plans that reference $path (default optimization).</summary>
        public bool AlwaysTrackPaths { get; set; }

        /// <summary>Disable the sort+first top-N optimization (benchmark ablation only).</summary>
        public bool DisableTopN { get; set; }

        public IReadOnlyDictionary<string, SourceRegistration> Sources => _sources;
        public IReadOnlyDictionary<string, Func<object?[], object?>> Functions => _functions;
        public IReadOnlyDictionary<string, StageHandler> Stages => _stages;

        public RqlEngine AddSource(string name, Func<object?> getter, string? description = null) => AddSource(name, getter, description, null);

        /// <summary>
        /// Register a source whose value has the declared type <paramref name="declaredType"/> (a list type for a source that
        /// yields many objects, e.g. <c>typeof(List&lt;Node&gt;)</c>): its members are known names before any query has read the
        /// source (spec §8), since known names never evaluate a source.
        /// </summary>
        public RqlEngine AddSource(string name, Func<object?> getter, string? description, Type? declaredType)
        {
            ValidateName(name, allowDots: true);
            _sources[name] = new SourceRegistration(name, getter, description, declaredType);
            if (Recording != null) Registrations.Note(Recording.Sources, name);
            lock (_sourceTypes) _sourceTypes.Remove(name);
            InvalidateKnownMembers();
            return this;
        }

        /// <summary>
        /// Register a source whose declared type (see <see cref="AddSource(string, Func{object}, string, Type)"/>) is the getter's
        /// return type <typeparamref name="T"/>, so the two cannot drift apart. A getter whose item type (a list's element type,
        /// else <typeparamref name="T"/>) is <c>object</c> or an interface, or that returns a list without an element type,
        /// declares nothing: such a type hides the runtime type, which is then learnt from the values as without a declared type.
        /// </summary>
        public RqlEngine AddSource<T>(string name, Func<T> getter, string? description = null)
        {
            if (getter == null) throw new ArgumentNullException(nameof(getter));
            var type = typeof(T);
            var element = type.IsArray ? type.GetElementType()
                : TypeModel.FindGeneric(type, typeof(IEnumerable<>))?.GetGenericArguments()[0];
            var info = TypeModel.Get(type);
            var item = !info.IsList && !info.IsMap ? type : element ?? typeof(object);
            bool untyped = item == typeof(object) || item.IsInterface;
            return AddSource(name, () => getter(), description, untyped ? null : type);
        }

        private HashSet<string>? _knownMembers;

        // Every type each source has produced so far (by source name). Known names come from these types, not from the
        // current values: a source that is null right now (no selection, no open prefab) keeps the types it had, and the
        // reachability walk reruns only when a source shows a new type (spec §8 known names).
        private readonly Dictionary<string, List<TypeRef>> _sourceTypes = new Dictionary<string, List<TypeRef>>(StringComparer.Ordinal);
        private int _knownVersion, _knownGeneration;

        private void InvalidateKnownMembers()
        {
            lock (_sourceTypes) { _knownMembers = null; _knownTypes = null; _knownVersion++; }
        }

        /// <summary>Records the type of a source's value (queries call it as they read a source); a new type clears the known names.</summary>
        internal void NoteSourceType(string source, object? value)
        {
            if (value == null) return;
            var t = value.GetType();
            lock (_sourceTypes)
            {
                if (!_sourceTypes.TryGetValue(source, out var types)) _sourceTypes[source] = types = new List<TypeRef>();
                if (types.Any(x => x.Type == t)) return;
                types.RemoveAll(x => x.Type == null);
                types.Add(new TypeRef(t));
                InvalidateKnownMembers();
            }
        }

        /// <summary>
        /// Every member name of every type statically reachable from the types the sources have produced and the types they
        /// declare (case-insensitive), cached by those types. Never evaluates a source (spec §8): a source getter may be
        /// expensive (a scene walk), and warnings must not run it for a query that never named the source.
        /// </summary>
        internal HashSet<string> KnownMemberNames() => Known().names;

        /// <summary>
        /// Reads a source the current query names once for its type when it has neither produced a value yet nor declares a type
        /// (a lazy stream such as <c>first 0</c> never pulled it); known names never evaluate any other source (spec §8).
        /// </summary>
        internal void EnsureSourceType(SourceRegistration s)
        {
            if (s.DeclaredType != null) return;
            lock (_sourceTypes) if (_sourceTypes.ContainsKey(s.Name)) return;
            try { NoteSourceType(s.Name, s.Getter()); } catch { /* no type yet */ }
        }

        /// <summary>The types each source has produced so far or declares, by source (registered sources only), without evaluating any.</summary>
        internal List<(string source, Type type)> SourceTypes()
        {
            var result = new List<(string, Type)>();
            lock (_sourceTypes)
            {
                foreach (var s in _sources.Values)
                {
                    if (s.DeclaredType != null) result.Add((s.Name, s.DeclaredType));
                    if (_sourceTypes.TryGetValue(s.Name, out var seen))
                        foreach (var t in seen.Select(x => x.Type)) if (t != null && t != s.DeclaredType) result.Add((s.Name, t));
                }
            }
            return result;
        }

        /// <summary>The known names and the reachable types they came from, as one consistent pair.</summary>
        private (HashSet<string> names, List<Type> types) Known()
        {
            lock (_sourceTypes)
                if (_knownMembers != null && _knownTypes != null && _knownGeneration == Types.Generation) return (_knownMembers, _knownTypes.Select(t => t.Type!).Where(t => t != null).ToList());
            int version, generation = Types.Generation;
            lock (_sourceTypes) version = _knownVersion;
            var roots = SourceTypes().Select(st => st.type).Distinct().ToList();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "key", "value", "count", "Count", "Length" };
            var reachable = Describe.Reachable(Types, roots, 1000);
            foreach (var t in reachable)
                foreach (var m in Types.Info(t).Members) known.Add(m.Name);
            // Adapters' target types count as known too (their virtual members included), reachable or not (spec §8): hosts add
            // only names of their own through IsKnownMember.
            foreach (var a in Types.Adapters)
            {
                if (a.Target.ContainsGenericParameters) continue;
                try { foreach (var m in Types.Info(a.Target).Members) known.Add(m.Name); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { /* a type the model cannot describe adds no names */ }
            }
            lock (_sourceTypes)
                if (version == _knownVersion) { _knownGeneration = generation; _knownMembers = known; _knownTypes = reachable.Select(t => new TypeRef(t)).ToList(); } // changed meanwhile: walk again next time
            return (known, reachable);
        }

        // The reachable types the cached names came from (set and cleared together with _knownMembers).
        private List<TypeRef>? _knownTypes;

        /// <summary>
        /// Names of the known object types (statically reachable from what the sources produced) that have a member of this name,
        /// at most <paramref name="max"/>, base types before their subclasses — for hints that suggest filtering a mixed stream
        /// (spec §10). Types in <paramref name="except"/> are skipped.
        /// </summary>
        internal List<string> TypesDeclaring(string member, IEnumerable<TypeInfo>? except = null, int max = 3)
        {
            var types = Known().types;
            var skip = new HashSet<TypeInfo>(except ?? Array.Empty<TypeInfo>());
            var hits = types.Select(t => Types.Info(t)).Where(i => i.IsObject || i.IsStruct).Where(i => !skip.Contains(i) && i.Find(member) != null).ToList();
            // A base type that has the member covers its subclasses: name the declaring (least derived) types.
            var names = hits.Where(i => !hits.Any(o => o != i && i.Type.IsSubclassOf(o.Type))).Select(i => i.ShortName).Distinct().Take(max).ToList();
            return names;
        }

        /// <summary>Register a namespaced host function (<c>ns.fn(args)</c>); it may also start a query (spec §2).</summary>
        public RqlEngine AddFunction(string name, Func<object?[], object?> fn, string? description = null)
        {
            ValidateName(name, allowDots: true);
            if (name.IndexOf('.') < 0) throw new ArgumentException("extension functions must be namespaced (ns.name)", nameof(name));
            _functions[name] = fn;
            if (Recording != null) Registrations.Note(Recording.Functions, name);
            if (description != null) _functionDescriptions[name] = description;
            else _functionDescriptions.Remove(name);
            return this;
        }

        /// <summary>Descriptions of the host functions that have one (for schema / help output).</summary>
        public IReadOnlyDictionary<string, string> FunctionDescriptions => _functionDescriptions;

        private readonly List<KeyValuePair<string, string>> _guides = new List<KeyValuePair<string, string>>();

        /// <summary>
        /// Add agent-facing guidance (markdown) under a topic, e.g. how a module's sources and types are queried. Hosts render
        /// the guides into their help / skill files; a later guide with the same topic replaces the earlier one.
        /// </summary>
        public RqlEngine AddGuide(string topic, string markdown)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentException("topic required", nameof(topic));
            _guides.RemoveAll(g => string.Equals(g.Key, topic, StringComparison.Ordinal));
            _guides.Add(new KeyValuePair<string, string>(topic, markdown ?? ""));
            if (Recording != null) Registrations.Note(Recording.Guides, topic);
            return this;
        }

        /// <summary>Registered guides (topic → markdown) in registration order.</summary>
        public IReadOnlyList<KeyValuePair<string, string>> Guides => _guides;

        public RqlEngine AddStage(string name, StageHandler handler)
        {
            ValidateName(name, allowDots: true);
            if (name.IndexOf('.') < 0) throw new ArgumentException("extension stages must be namespaced (ns.name)", nameof(name));
            _stages[name] = handler;
            if (Recording != null) Registrations.Note(Recording.Stages, name);
            return this;
        }

        private static void ValidateName(string name, bool allowDots)
        {
            if (string.IsNullOrEmpty(name)) throw new ArgumentException("name required");
            foreach (var part in name.Split('.'))
            {
                if (part.Length == 0 || !Parsing.Lexer.IsIdentStart(part[0]) || (!allowDots && name.Contains(".")))
                    throw new ArgumentException($"invalid name '{name}'");
            }
        }

        // ------------------------------------------------------------ execution

        /// <summary>
        /// Runs RQL text: one statement, or several separated by <c>;</c> (spec §14), which run in order, each with its own
        /// budgets and, in a mutation request, as its own all-or-nothing change; their results come back in
        /// <see cref="QueryResult.Statements"/>. Never throws for query errors (they become diagnostics).
        /// </summary>
        public QueryResult Execute(string text, Budgets? budgets = null, QueryOptions? options = null)
        {
            var statements = RqlParser.SplitStatements(text);
            if (statements.Count > 1) return RqlScript.Run(statements, options, plan => Execute(plan, budgets, options));
            // ";query;": drop what follows the statement and blank the separators before it, so positions stay the request's.
            var span = statements[0].Span;
            if (span.Start > 0 || span.End < text.Length) text = text.Substring(0, span.Start).Replace(';', ' ') + text.Substring(span.Start, span.End - span.Start);
            var sw = Stopwatch.StartNew();
            QueryPlan plan;
            try { plan = RqlParser.Parse(text); }
            catch (RqlException ex)
            {
                var fail = QueryResult.Fail(new[] { ex.ToDiagnostic() });
                fail.Stats.ElapsedMs = sw.Elapsed.TotalMilliseconds;
                return fail;
            }
            var r = Execute(plan, budgets, options);
            r.Stats.ElapsedMs = sw.Elapsed.TotalMilliseconds;
            return r;
        }

        public QueryResult Execute(QueryPlan plan, Budgets? budgets = null, QueryOptions? options = null)
        {
            var deep = PlanScan.AllExprs(plan).FirstOrDefault(e => e.Depth > Expr.MaxDepth);
            if (deep != null) return QueryResult.Fail(new[] { Diagnostic.Error("invalid-plan", $"expression deeper than {Expr.MaxDepth} levels") });
            var x = new Exec(this, budgets ?? new Budgets(), options ?? new QueryOptions(), plan);
            QueryResult result;
            try
            {
                using (x.Run()) result = new Pipeline(x).Run();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Last line of defence: untrusted queries must never crash the host with a raw exception.
                result = QueryResult.Fail(new[] { Diagnostic.Error("internal-error", $"{ex.GetType().Name}: {ex.Message}", "this is an RQL runtime bug (or a host type adapter threw); please report the query") });
            }
            result.Stats.Visited = x.Visited;
            result.Stats.MembersRead = x.MembersRead;
            result.Stats.ElapsedMs = x.Elapsed.TotalMilliseconds;
            return result;
        }

        /// <summary>
        /// Host API: run a query without a terminal stage and return the LIVE result objects (no encoding),
        /// e.g. for adapters that hand objects to existing tooling. Read-only; budgets apply.
        /// </summary>
        public IReadOnlyList<object?> EvaluateLive(string text, out IReadOnlyList<Diagnostic> diagnostics, Budgets? budgets = null)
        {
            QueryPlan plan;
            try { plan = RqlParser.Parse(text); }
            catch (RqlException ex)
            {
                diagnostics = new[] { ex.ToDiagnostic() };
                return Array.Empty<object?>();
            }
            var x = new Exec(this, budgets ?? new Budgets(), new QueryOptions(), plan);
            using var running = x.Run();
            var items = new Pipeline(x).LiveItems(x.MaxRows, out var diags);
            diagnostics = diags;
            return items;
        }

        /// <summary>
        /// Host API: evaluate ONE value expression outside a query — a literal (<c>{name: "Lamp", at: [1, 2, 3]}</c>,
        /// <c>"(1, 2, 3)"</c>), <c>ref("GameObject#12")</c> or a host function such as <c>unity.find("Player")</c> — and
        /// coerce it to <paramref name="target"/> with the same rules as <c>set</c> (adapters, <c>$type</c>, enums).
        /// A bare word (<c>Directional</c>, <c>$name</c>) reads as text, so enum values need no quotes. Used for tool arguments.
        /// </summary>
        public bool TryEvaluateValue(string text, Type target, out object? value, out string? error) => TryEvaluateValue(text, target, out value, out error, out _);

        /// <param name="thrown">What the host's code threw while the value was evaluated or coerced (<paramref name="error"/> tells it); null: it was refused.</param>
        public bool TryEvaluateValue(string text, Type target, out object? value, out string? error, out Exception? thrown)
        {
            thrown = null;
            value = null;
            error = null;
            Expr e;
            try { e = RqlParser.ParseValue(text); }
            catch (RqlException ex) { error = ex.Message; return false; }
            object? raw;
            e = BareWordsAsText(e);
            var x = new Exec(this, new Budgets(), new QueryOptions(), new QueryPlan(e, Array.Empty<Stage>())) { RefusesDead = true };
            using var running = x.Run();
            try { raw = new Compiler(x).Compile(e)(x); }
            catch (RqlException ex) { error = ex.Message; return false; }
            catch (Exception ex) when (V.Host(ex)) { error = ThrewText(thrown = ex); return false; }
            if (raw is RqlError err) { thrown = err.Thrown; error = err.Detail ?? err.Code; return false; }
            if (raw is Missing || raw is Unknown) { error = "the value is missing"; return false; }
            try
            {
                if (Coerce.TryTo(x.Kernel, raw, target, out value, out error)) return true;
                value = null;
                thrown = ThrownIn(raw);
                return false;
            }
            catch (RqlException ex) when (ex.Code != "permission-denied") { value = null; error = ex.Message; return false; }
            catch (Exception ex) when (V.Host(ex)) { value = null; error = ThrewText(thrown = ex); return false; }
        }

        /// <summary>The end of the reason when <see cref="TryEvaluateValue"/> refuses a value that names a destroyed object: such a text is no other value.</summary>
        public const string DestroyedValue = "was destroyed (a stale reference)";

        /// <summary>
        /// Host API: whether a text, given where <paramref name="target"/> is expected, is a reference as results show it (spec §7 "References as
        /// text") and so never another text, such as a name: it has an object's name in parentheses, or a type of the host's objects is called so.
        /// </summary>
        public bool IsReference(string text, Type target) => Coerce.IsReference(new RqlKernel(Types, Mutations), text, target);

        /// <summary>
        /// Host API: as <see cref="TryEvaluateValue"/> for a value that needs no evaluation, coerced as it is; a
        /// <see cref="System.Text.Json.JsonElement"/> reaches a type's converter, or a JSON value, with every digit it has.
        /// </summary>
        public bool TryConvertValue(object? raw, Type target, out object? value, out string? error) => TryConvertValue(raw, target, out value, out error, out _);

        /// <param name="thrown">What the host's code threw (<paramref name="error"/> tells it); null: the value was refused.</param>
        public bool TryConvertValue(object? raw, Type target, out object? value, out string? error, out Exception? thrown)
        {
            thrown = null;
            value = null;
            var x = new Exec(this, new Budgets(), new QueryOptions(), new QueryPlan(new LitExpr(null), Array.Empty<Stage>()));
            using var running = x.Run();
            try { return Coerce.TryTo(x.Kernel, raw, target, out value, out error); }
            catch (RqlException ex) when (ex.Code != "permission-denied") { value = null; error = ex.Message; return false; }
            catch (Exception ex) when (V.Host(ex)) { value = null; error = ThrewText(thrown = ex); return false; }
        }

        // What the host's code threw for an error a literal holds as a part ({X: f()}, [f()]): the literal is refused for it.
        private static Exception? ThrownIn(object? raw)
        {
            var parts = new Stack<object?>();
            parts.Push(raw);
            while (parts.Count > 0)
                switch (parts.Pop())
                {
                    case RqlError { Thrown: { } ex }: return ex;
                    case ObjectValue o: foreach (var v in o.Values) parts.Push(v); break;
                    case List<object?> l: foreach (var v in l) parts.Push(v); break;
                }
            return null;
        }

        // What the host's code threw, not how reflection reports it.
        private static string ThrewText(Exception ex)
        {
            ex = ex.GetBaseException();
            return ex.GetType().Name + ": " + ex.Message;
        }

        /// <summary>
        /// Host API: how object literals of <paramref name="type"/> may be written (spec §4.5), for texts that describe types to
        /// agents: the sets of keys a literal may name together, besides <c>"$type"</c>. One set, the writable members, for a type
        /// built by assigning members; one per constructor that adds keys otherwise (the more specific sets only). Any subset of a
        /// set is accepted, except that a type which also has a parameterless constructor needs a read-only member's key to use
        /// another one. Empty for types literals never build (engine objects, collections, scalars, types read by a converter).
        /// </summary>
        public IReadOnlyList<IReadOnlyList<LiteralKey>> LiteralShapes(Type type)
        {
            var info = Types.Info(Nullable.GetUnderlyingType(type) ?? type);
            bool constructors = BuiltByConstructor(info, out var kind);
            return (info.IsObject || info.IsStruct) && info.ReadConversion == null && !info.IsContent && kind != LiteralKind.Engine ? info.Construction.Shapes(info, constructors) : Array.Empty<IReadOnlyList<LiteralKey>>();
        }

        /// <summary>Whether literals of a type (or some of them) go through a constructor; one an adapter's factory builds does not.</summary>
        internal bool BuiltByConstructor(Rql.Execution.TypeInfo info, out LiteralKind kind)
        {
            kind = new RqlKernel(Types, Mutations).KindOf(info.Type);
            return kind == LiteralKind.Value && (info.IsObject || info.IsStruct) && info.ReadConversion == null && !info.IsContent && info.FactoryAdapters.Length == 0 && info.Construction.ByConstructor;
        }

        // A standalone value has no current item, so a bare word (an enum value such as Low), $ and $name can only mean their text.
        private static Expr BareWordsAsText(Expr e)
        {
            switch (e)
            {
                case PathExpr p when p.On == null && p.Segments.Count == 1 && p.Segments[0].Kind == SegmentKind.Member:
                    return new LitExpr(p.Segments[0].Name);
                case PathExpr m when m.On == null && m.Segments.Count == 1 && m.Segments[0].Kind == SegmentKind.Meta:
                    return new LitExpr("$" + m.Segments[0].Name);
                case PathExpr i when i.On == null && i.Segments.Count == 0:
                    return new LitExpr("$");
                case ObjectExpr o:
                    return new ObjectExpr(o.Entries.Select(kv => new KeyValuePair<string, Expr>(kv.Key, BareWordsAsText(kv.Value))).ToList());
                case ListExpr l:
                    return new ListExpr(l.Items.Select(BareWordsAsText).ToList());
                default:
                    return e;
            }
        }

        /// <summary>
        /// Host API: <paramref name="value"/> as a result (spec §6 "Results") — one item per element of a list, one item
        /// otherwise (scalars as a scalar result) — e.g. to show a tool's return value in the agent format. A result up to
        /// <see cref="EngineDefaults.MaxFullResultBytes"/> is written out whole, at most <paramref name="expand"/> levels deep; a larger
        /// one within the limits of a query, three levels deep. The host's own objects with an identity member are references; one whose
        /// identity only an adapter gives is a reference inside another value, and on its own or inside another host object shows its
        /// <c>$ref</c> and its members. Nested objects that <c>ref()</c> gives back are references; every other object shows its members.
        /// No item is longer than <see cref="EngineDefaults.MaxValueBytes"/>: what does not fit is counted in it (<c>"…+N"</c>) and reported
        /// by an <c>output-truncated</c> warning that says where, which texts made of the items alone should carry too.
        /// A sequence that is endless or too long to count within the default budgets is shown in part, without a <see cref="QueryResult.Total"/>.
        /// </summary>
        /// <param name="expand">0: the value as a query shows it (objects with an identity or a name are references).</param>
        public QueryResult Present(object? value, int expand = MaxPresentLevels) => Present(value, null, expand);

        /// <summary>
        /// As <see cref="Present(object, int)"/> for a value of a place declared as <paramref name="declared"/>, such as what a method returns: a
        /// value of another type shows its <c>"$type"</c> where that is data (spec §6 "Results"), as every member, element and entry does.
        /// </summary>
        public QueryResult Present(object? value, Type? declared, int expand = MaxPresentLevels)
        {
            var x = new Exec(this, new Budgets(), new QueryOptions(), new QueryPlan(new LitExpr(null), Array.Empty<Stage>()));
            using var running = x.Run();
            var enc = new Encoder(x, expand);
            value = Types.Live(value);
            var info = value == null ? null : Types.Info(value.GetType());
            if (info != null && (info.IsContent || info.WriteConversion != null))
            {
                try { if (enc.Presented(value!, info) is QueryResult presented) return presented; }
                catch (RqlException ex) { return QueryResult.Fail(new[] { ex.ToDiagnostic() }); }
                catch (Exception ex) when (info.IsContent && V.Host(ex)) { return QueryResult.Fail(new[] { V.ReadFailed(value!, ex).ToDiagnostic() }); } // a disposed document
            }
            if (value == null || info!.Kind == TypeKind.Scalar || info.Kind == TypeKind.Enum)
                return enc.Scalar(value);
            var r = info.Kind == TypeKind.List ? enc.Sequence(value, declared) : enc.Items(new List<object?> { value }, declared);
            r.CellErrors.AddRange(x.CellErrors);
            return r;
        }

        /// <summary>The levels <see cref="Present"/> writes out unless the caller says otherwise.</summary>
        internal const int MaxPresentLevels = 32;

        // ------------------------------------------------------------ references

        /// <summary>Whether <c>ref()</c> of the object's reference gives back this very object.</summary>
        internal bool Resolves(object o, TypeInfo info, SourceWalk walk)
        {
            try
            {
                if (!(StableIdOf(o, info) is string id)) return false;
                return walk.GivesBack(o, info, id);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; } // a source or the host's lookup failed: the data says more
        }

        /// <summary>Stable reference string for an object: "Type#id" or session handle "Type@n".</summary>
        public string RefOf(object o)
        {
            var info = Types.Info(o.GetType());
            var id = StableIdOf(o, info);
            if (id != null) return info.ShortName + "#" + id;
            return info.ShortName + "@" + HandleOf(o).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The "#id" part of a stable reference: adapter identity first, then the id member; null = none.</summary>
        internal static string? StableIdOf(object o, TypeInfo info)
        {
            foreach (var a in info.IdentityAdapters)
            {
                var sid = a.StableId(o);
                if (sid != null) return sid;
            }
            if (info.IdMember == null) return null;
            object? id;
            try { id = info.IdMember.Getter(o); } catch { id = null; }
            return id == null ? null : V.ScalarText(id) ?? (id is Enum e ? EnumNames.Text(e) : Convert.ToString(id, CultureInfo.InvariantCulture));
        }

        /// <summary>Liveness: the first adapter verdict, else the host <see cref="IsAlive"/> hook, else alive.</summary>
        internal bool Alive(object o) => Types.IsAlive(o);

        private long HandleOf(object o)
        {
            lock (_handleTargets)
            {
                if (_handles.TryGetValue(o, out var h)) return (long)h;
                long id = ++_nextHandle;
                _handles.Add(o, id);
                _handleTargets[id] = new WeakReference(o);
                if ((id & 4095) == 0)
                {
                    // Drop entries whose objects were collected so the table does not grow forever.
                    foreach (var dead in _handleTargets.Where(kv => !kv.Value.IsAlive).Select(kv => kv.Key).ToList()) _handleTargets.Remove(dead);
                }
                return id;
            }
        }

        /// <summary>Type descriptors of everything reachable from the registered sources (schema tool).</summary>
        public List<System.Text.Json.Nodes.JsonObject> DescribeTypes()
        {
            var roots = new List<Type>();
            foreach (var s in _sources.Values)
            {
                object? v;
                try { v = s.Getter(); } catch { continue; }
                if (v != null) roots.Add(v.GetType());
            }
            return Describe.Reachable(Types, roots, byConstructor: Mutations.Enabled ? i => BuiltByConstructor(i, out _) : (Func<TypeInfo, bool>?)null).Select(t => Describe.TypeDescriptor(this, t)).ToList();
        }

        /// <summary>
        /// How callers find an object by name on this host, e.g. <c>unity.find("Floor")</c>; ref() hints name it (spec §7).
        /// Null: the hints suggest a generic query.
        /// </summary>
        public string? FindHint { get; set; }

        /// <summary>
        /// How callers list types and their members on this host, e.g. <c>rql-schema</c> (a tool name); hints name it (spec §10).
        /// Null: the hints say "the schema tool".
        /// </summary>
        public string? SchemaHint { get; set; }

        internal string SchemaTool => string.IsNullOrEmpty(SchemaHint) ? "the schema tool" : SchemaHint!;

        /// <summary>
        /// How callers run a mutation on this host, e.g. <c>rql-mutate</c> (a tool name); the permission-denied hint of a
        /// <c>set</c> / <c>call</c> sent as a plain query names it (spec §10). Null: "the mutation tool".
        /// </summary>
        public string? MutateHint { get; set; }

        internal string MutateTool => string.IsNullOrEmpty(MutateHint) ? "the mutation tool" : MutateHint!;

        /// <summary>
        /// Whether some type the host knows has a member of this name (case-insensitive), beyond the types statically reachable from
        /// the sources, e.g. every component type of an engine. A name known here is never reported as a certain typo: neither by
        /// the static unknown-member check nor as the cause of an empty mutation (spec §8). Null: only the reachable types count.
        /// </summary>
        public Func<string, bool>? IsKnownMember { get; set; }

        /// <summary>The first registered source, shown as an example in hints (never an invented name).</summary>
        internal string? ExampleSource => _sources.Keys.FirstOrDefault();

        /// <summary>
        /// Sources whose value is a single object with a callable method of this name, as hint text
        /// ("; the source 'editor' has it: editor | call M(…)"), or "" (spec §10).
        /// </summary>
        internal string SourcesWithCallable(string method)
        {
            var names = SourceNamesWithCallable(method);
            if (names.Count == 0) return "";
            return names.Count == 1
                ? $"; the source '{names[0]}' has {method}: {names[0]} | call {method}(…) calls it once, {PerItemForm(names[0], method)} once per item"
                : $"; sources with {method}: {string.Join(", ", names)} (e.g. {names[0]} | call {method}(…) once, {PerItemForm(names[0], method)} once per item)";
        }

        private static string PerItemForm(string source, string method) => $"… | call {source}.{method}(… $ …)";

        /// <summary>The sources whose value is a single object with a callable method of this name.</summary>
        private List<string> SourceNamesWithCallable(string method)
        {
            var names = new List<string>();
            foreach (var s in _sources.Values)
            {
                object? v;
                try { v = Types.Live(s.Getter()); } catch { continue; }
                if (v == null) continue;
                var info = Types.Info(v.GetType());
                if (info.IsList || info.IsMap) continue;
                if (info.Callable.Any(m => string.Equals(m.Name, method, StringComparison.OrdinalIgnoreCase))) names.Add(s.Name);
            }
            return names;
        }

        /// <summary>
        /// The hint of an unqualified <c>call</c> on items that are not objects (numbers from range(), strings, structs): qualify the
        /// method with the source that has it, so it runs once per item (spec §8, §10).
        /// </summary>
        internal string PerItemCallHint(string method)
        {
            var names = SourceNamesWithCallable(method);
            if (names.Count > 0)
                return $"to run a source's method once per item, qualify it with the source: {PerItemForm(names[0], method)} ($ is the item)";
            return $"call runs a method of each item, and these items have none; to run a source's method once per item qualify it: "
                + $"… | call <source>.{method}(… $ …) ($ is the item; sources: {string.Join(" ", _sources.Keys)})";
        }

        /// <summary>The hint of a ref() that did not resolve: malformed text is usually a name, not a $ref.</summary>
        internal string RefHint(string reference)
        {
            var t = reference.Trim();
            int i = t.IndexOfAny(new[] { '#', '@' });
            var find = FindHint != null ? $"look it up with {FindHint}" : "look it up by name: … | where Name == \"…\"";
            return i <= 0 || i == t.Length - 1
                ? $"ref() takes a $ref from a query result (Type#id), not a name; {find}"
                : $"the object may be gone or its $ref stale; re-query it ({find}) to get a fresh $ref";
        }

        internal object? ResolveRef(string reference, out string? error, Exec? x = null) => ResolveRef(reference, out error, x, tolerant: true);

        /// <summary>As <see cref="ResolveRef(string, out string, Exec)"/> of nothing but the whole id (spec §7 "References as text").</summary>
        internal object? ResolveExactRef(string reference, out string? error, Exec x) => ResolveRef(reference, out error, x, tolerant: false);

        /// <summary>
        /// The object of a text that may be no reference at all: without a lookup of the host one walk of the sources for all such texts, within a time of
        /// its own, so that names cost nothing of the query.
        /// </summary>
        internal object? FindUnsure(string reference, Exec x)
        {
            reference = reference.Trim();
            int i = reference.IndexOf('#');
            if (ResolveStableRef != null || i <= 0 || reference.IndexOf('@') is >= 0 and var at && at < i) return ResolveExactRef(reference, out _, x);
            object? found;
            try { found = (x.TextRefs ??= new SourceWalk(x)).Find(reference.Substring(0, i), reference.Substring(i + 1)); }
            catch (Exception ex) when (V.Host(ex)) { return null; } // a source that cannot be read: a name needs none
            return found != null && Alive(found) ? found : null;
        }

        private object? ResolveRef(string reference, out string? error, Exec? x, bool tolerant)
        {
            error = null;
            reference = reference.Trim();
            int i = reference.IndexOfAny(Parsing.ReferenceText.Marks);
            if (i <= 0 || i == reference.Length - 1)
            {
                error = $"malformed reference '{reference}' (expected Type#id or Type@handle)";
                return null;
            }
            var type = reference.Substring(0, i);
            var id = reference.Substring(i + 1);
            // Ids may contain spaces / parentheses (asset paths), so the exact id is preferred; copied display forms such as
            // "Enemy#12(Goblin_0012)" or "Enemy#12 Goblin" still resolve through the id up to the first space / "(".
            int cut = id.IndexOfAny(new[] { ' ', '(', '\t' });
            string? display = cut > 0 && tolerant ? id.Substring(0, cut) : null;
            object? found = null;
            if (reference[i] == '@')
            {
                if (long.TryParse(display ?? id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                {
                    lock (_handleTargets)
                    {
                        if (_handleTargets.TryGetValue(h, out var wr)) found = wr.Target;
                    }
                }
            }
            else if (ResolveStableRef != null)
            {
                found = ResolveStableRef(type, id) ?? (display != null ? ResolveStableRef(type, display) : null);
            }
            else
            {
                found = SearchSources(type, id, display, x);
            }

            if (found == null || !Types.Info(found.GetType()).IsA(type))
            {
                error = $"reference '{reference}' does not resolve to a live object";
                return null;
            }
            if (!Alive(found))
            {
                error = $"reference '{reference}' points to a destroyed object";
                return null;
            }
            return found;
        }

        /// <summary>
        /// Fallback resolution: one bounded walk over owning members of all sources, preferring an exact id match over a
        /// display-form match. Nodes count toward the calling query's budgets; results are cached per query.
        /// </summary>
        private object? SearchSources(string type, string id, string? display, Exec? x)
        {
            var key = type + "#" + id + (display == null ? "" : "\n" + display);
            if (x != null && x.RefCache.TryGetValue(key, out var cached)) return cached;
            var found = SearchSourcesCore(type, id, display, x);
            if (x != null) x.RefCache[key] = found;
            return found;
        }

        private object? SearchSourcesCore(string type, string id, string? display, Exec? x)
        {
            object? displayMatch = null;
            foreach (var (o, info) in ReachableFromSources(x))
            {
                if (!info.IsA(type)) continue;
                var sid = StableIdOf(o, info);
                if (sid == id) return o;
                if (display != null && displayMatch == null && sid == display) displayMatch = o;
            }
            return displayMatch;
        }

        /// <summary>The objects ref() can find, in its order: one bounded walk over the owning members of all sources.</summary>
        internal IEnumerable<(object o, TypeInfo info)> ReachableFromSources(Exec? x)
        {
            var visited = new HashSet<object>(RefEq.Instance);
            var stack = new Stack<(object, int)>();
            foreach (var s in _sources.Values)
            {
                var v = s.Getter();
                if (v != null) stack.Push((v, 0));
            }
            int budget = Defaults.MaxVisited;
            while (stack.Count > 0 && budget-- > 0)
            {
                x?.Visit();
                var (o, depth) = stack.Pop();
                if (!visited.Add(o)) continue;
                var info = Types.Info(o.GetType());
                if (info.IsList || info.IsMap)
                {
                    int mark = stack.Count;
                    try
                    {
                        foreach (var e in V.Enumerate(o))
                        {
                            var ev = e is MapEntry me ? me.Value : e;
                            if (ev != null && !TypeModel.IsScalarType(ev.GetType())) stack.Push((ev, depth));
                        }
                    }
                    // Nobody named this collection: one that throws gives the elements before, an endless one none (they would use up
                    // the search), and the search goes on.
                    catch (RqlException ex) when (ex.Code == "getter-threw") { }
                    catch (RqlException ex) when (ex.Code == "budget-exceeded") { while (stack.Count > mark) stack.Pop(); }
                    continue;
                }
                if (!info.IsObject) continue;
                yield return (o, info);
                if (depth >= 32) continue;
                foreach (var m in info.ImplicitMembers)
                {
                    if (!m.Owning || TypeModel.IsScalarType(m.Type)) continue;
                    object? v;
                    try { v = m.Getter(o); } catch { continue; }
                    if (v != null && !v.GetType().IsValueType) stack.Push((v, depth + 1));
                }
            }
        }
    }

    /// <summary>
    /// What ref() gives back for the references of one result (spec §6 "Results"): the host's lookup, or one walk of the sources, only as
    /// far as a result asks and only once for it. Within a time of its own, a part of the result's: an object not answered by then counts as one
    /// ref() does not give back, and its data is shown.
    /// </summary>
    internal sealed class SourceWalk
    {
        private readonly Exec _x, _own;
        private readonly Dictionary<string, List<(object o, TypeInfo info)>> _found = new Dictionary<string, List<(object o, TypeInfo info)>>(StringComparer.Ordinal);
        private IEnumerator<(object o, TypeInfo info)>? _rest;
        private bool _ended;
        private long _left;

        public SourceWalk(Exec x)
        {
            _x = x;
            _own = new Exec(x.Engine, new Budgets(), x.Options, x.Plan);
            _left = Exec.Ticks(x.TimeoutMs) / 10;
        }

        public bool GivesBack(object o, TypeInfo info, string id)
        {
            if (_left <= 0) return false;
            // What it takes is not taken from reading the result's own sequences.
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            _own.ReadUntil(began + _left);
            using var running = _own.Run();
            try
            {
                return _x.Engine.ResolveStableRef is Func<string, string, object?> lookup ? ReferenceEquals(lookup(info.ShortName, id), o) : ReferenceEquals(First(info.ShortName, id), o);
            }
            finally
            {
                long spent = System.Diagnostics.Stopwatch.GetTimestamp() - began;
                _left -= spent;
                _x.ReadLater(spent);
            }
        }

        /// <summary>The object of the type with that id, which ref() finds too; null: none, or not found in time.</summary>
        public object? Find(string type, string id)
        {
            if (_left <= 0) return null;
            long began = System.Diagnostics.Stopwatch.GetTimestamp();
            _own.ReadUntil(began + _left);
            using var running = _own.Run();
            try { return First(type, id); }
            finally { _left -= System.Diagnostics.Stopwatch.GetTimestamp() - began; }
        }

        private object? First(string type, string id)
        {
            // The first object of the type with that id is the one ref() finds.
            if (_found.TryGetValue(id, out var known))
                foreach (var f in known)
                    if (f.info.IsA(type)) return f.o;
            if (_ended) return null;
            _ended = true; // also when the walk throws or its time is up: what is not found by now never is
            _rest ??= _x.Engine.ReachableFromSources(null).GetEnumerator();
            for (int n = 0; (n & 15) != 0 || !_own.ReadTimeUp; n++)
            {
                if (!_rest.MoveNext()) return null;
                var at = _rest.Current;
                if (!(RqlEngine.StableIdOf(at.o, at.info) is string found)) continue;
                if (!_found.TryGetValue(found, out var same)) _found[found] = same = new List<(object o, TypeInfo info)>();
                same.Add(at);
                if (found != id || !at.info.IsA(type)) continue;
                _ended = false;
                return at.o;
            }
            return null;
        }
    }

    /// <summary>Per-query execution state.</summary>
    internal sealed class Exec
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();

        public Exec(RqlEngine engine, Budgets budgets, QueryOptions options, QueryPlan plan)
        {
            Engine = engine;
            Types = engine.Types;
            Options = options;
            Plan = plan;
            var d = engine.Defaults;
            MaxVisited = Math.Min(budgets.MaxVisited ?? d.MaxVisited, d.HardMaxVisited);
            MaxRows = Math.Min(budgets.MaxRows ?? d.MaxRows, d.HardMaxRows);
            MaxListItems = budgets.MaxListItems ?? d.MaxListItems;
            MaxDepth = budgets.MaxDepth ?? d.MaxDepth;
            TimeoutMs = Math.Min(budgets.TimeoutMs ?? d.TimeoutMs, d.HardTimeoutMs);
            MaxOutputBytes = budgets.MaxOutputBytes ?? d.MaxOutputBytes;
            MaxValueBytes = Math.Max(Fit.Least, budgets.MaxOutputBytes ?? Math.Min(d.MaxValueBytes, d.MaxOutputBytes));
            _readDeadline = Deadline();
            // Requests may change the per-request limit, but never beyond the host's hard ceiling (an out-of-range request is
            // refused by the pipeline before anything runs, spec §8).
            RequestedMaxTargets = budgets.MaxMutationTargets;
            MaxMutationTargets = Math.Min(budgets.MaxMutationTargets ?? engine.Mutations.MaxTargets, engine.Mutations.HardMaxTargets);
        }

        /// <summary>
        /// The execution running on this thread, whose limits bound every collection that is read (spec §10), also where no
        /// execution is at hand (comparers, adapters' kernel calls). A host function may run a query of its own inside one.
        /// </summary>
        [ThreadStatic] internal static Exec? Running;

        /// <summary>Makes this the running execution until disposed.</summary>
        public Scope Run()
        {
            var scope = new Scope(Running);
            Running = this;
            return scope;
        }

        public readonly struct Scope : IDisposable
        {
            private readonly Exec? _outer;
            public Scope(Exec? outer) { _outer = outer; }
            public void Dispose() => Running = _outer;
        }

        /// <summary>The lists a member is read through, one in another.</summary>
        internal int MapDepth;

        private bool _outputBegan;
        private long _readDeadline;

        /// <summary>Output is not evaluation: what is read for it gets a time allowance of its own, once.</summary>
        public void BeginOutput()
        {
            if (_outputBegan) return;
            _outputBegan = true;
            _readDeadline = Deadline();
        }

        // In the clock's own ticks: it is read every few elements.
        private long Deadline() => Stopwatch.GetTimestamp() + Ticks(TimeoutMs);

        internal static long Ticks(int ms) => (long)(ms * (Stopwatch.Frequency / 1000.0));

        internal void ReadUntil(long deadline) => _readDeadline = deadline;

        /// <summary>Time spent on something else does not count.</summary>
        internal void ReadLater(long ticks) => _readDeadline += ticks;

        /// <summary>Whether the time for reading collections is up (the query's, or the output's once it began).</summary>
        public bool ReadTimeUp => Stopwatch.GetTimestamp() > _readDeadline;

        private long _reads;

        /// <summary>
        /// One element read: the clock is looked at often (a slow enumerator spends the time, not the count) and across all
        /// collections (nested small ones multiply).
        /// </summary>
        public void ReadTick()
        {
            if ((++_reads & 15) == 0 && ReadTimeUp) throw TimedOut();
        }

        /// <summary>The request's own target limit, when it set one.</summary>
        public int? RequestedMaxTargets { get; }

        /// <summary>The name under which callers raise the target limit (spec §10), or null when they cannot.</summary>
        public string? LimitArgument =>
            !string.IsNullOrEmpty(Engine.Mutations.LimitArgument) ? Engine.Mutations.LimitArgument : BudgetsAdjustable ? "budgets.maxMutationTargets" : null;

        /// <summary>A request target limit outside 1 … the host ceiling is refused, never clamped (spec §8).</summary>
        public void CheckTargetLimit()
        {
            if (!(RequestedMaxTargets is int n)) return;
            int ceiling = Engine.Mutations.HardMaxTargets;
            if (n >= 1 && n <= ceiling) return;
            var name = LimitArgument ?? "the target limit";
            throw new RqlException("invalid-value", $"{name} must be from 1 to {ceiling} (the host ceiling), got {n}; nothing was run", null,
                $"omit it for the host default of {Engine.Mutations.MaxTargets}, pass at most {ceiling}, or split a larger change into batches "
                + $"(… | first {ceiling} | set …, then … | skip {ceiling} | first {ceiling} | set …)");
        }

        public RqlEngine Engine { get; }
        public TypeModel Types { get; }

        private RqlKernel? _kernel;

        /// <summary>The kernel for this execution's writes: the engine's types and the host's write policy.</summary>
        public RqlKernel Kernel => _kernel ??= new RqlKernel(Types, Engine.Mutations);

        public QueryOptions Options { get; }
        public QueryPlan Plan { get; }
        public int MaxVisited { get; }
        public int MaxRows { get; }
        public int MaxListItems { get; }
        public int MaxDepth { get; }
        public int TimeoutMs { get; }
        public int MaxOutputBytes { get; }
        public int MaxValueBytes { get; }

        /// <summary>A destroyed object that is given is refused; else it converts as null.</summary>
        public bool RefusesDead { get; set; }

        public string DeadText(object v) => $"the {Types.Info(v.GetType()).ShortName} given {RqlEngine.DestroyedValue}";

        /// <summary>The search for texts that may be references.</summary>
        public SourceWalk? TextRefs;

        private Encoder? _keys;
        /// <summary>The encoder of map keys that are structs.</summary>
        public Encoder Keys => _keys ??= Encoder.ForKeys(this);
        public int MaxMutationTargets { get; }
        public bool TrackPaths { get; set; }

        // evaluation scope (mutable, saved/restored by nested scopes)
        public object? Current;
        public PathNode? CurrentPath;
        public int CurrentDepth = -1;
        /// <summary>Enclosing items while evaluating collection-method arguments (scope chain).</summary>
        public readonly List<object?> Outer = new List<object?>();
        public readonly List<IsSite> IsSites = new List<IsSite>();
        public readonly Dictionary<string, object?> RefCache = new Dictionary<string, object?>(StringComparer.Ordinal);
        public long Index;
        /// <summary>`$count` in a set value / call argument: the number of items entering the stage; -1 elsewhere (spec §3, §8).</summary>
        public long Count = -1;
        /// <summary>Inside has(): an absent map key reads as missing instead of null (spec §3, §4.3).</summary>
        public int KeyProbe;

        /// <summary>Evaluate against <paramref name="it"/>: `$`, `$path`, `$depth` and `$index` (its position in the stage's input).</summary>
        public void Enter(Item it, long index)
        {
            Current = it.Value;
            CurrentPath = it.Path;
            CurrentDepth = it.Depth;
            Index = index;
        }

        public long Visited;
        public long MembersRead;
        public int GetterErrors;
        public string? FirstGetterError;
        public readonly List<Diagnostic> Diagnostics = new List<Diagnostic>();

        /// <summary>Distinct "code: detail" texts of encoded error cells (at most 3), copied to <see cref="QueryResult.CellErrors"/>.</summary>
        public readonly List<string> CellErrors = new List<string>();
        public readonly List<MemberSite> Sites = new List<MemberSite>();

        public TimeSpan Elapsed => _sw.Elapsed;

        public bool BudgetsAdjustable => Engine.Defaults.BudgetsAdjustable;

        /// <summary>
        /// The mutation-limit hint (spec §10). When callers can raise the limit (<paramref name="argument"/> non-null) and the
        /// ceiling is above it: raise it to the <paramref name="matched"/> count (one all-or-nothing call), or — more matched
        /// than the ceiling — to the ceiling in batches of the ceiling. Otherwise: batches of <paramref name="limit"/>.
        /// </summary>
        public static string MutationLimitHint(string op, int limit, int? matched, string? argument, int ceiling)
        {
            const string narrow = "narrow the query (where / ref(...))";
            string Batches(int n) =>
                $"split the change into batches of {n}: … | first {n} | {op} …, then … | skip {n} | first {n} | {op} … "
                + $"(repeat plain first {n} instead when the change removes the items from your where)";
            if (argument == null || ceiling <= limit) return $"{narrow} or {Batches(limit)}";
            return matched is int c
                ? $"pass {argument} = {c} (host ceiling {ceiling}) to change all {c} in one all-or-nothing call (a dry run previews it); or {narrow}"
                : $"pass {argument} = {ceiling} (the host ceiling) and {Batches(ceiling)}; or {narrow}";
        }

        public void Visit()
        {
            if (++Visited > MaxVisited)
                throw new RqlException("budget-exceeded", $"visited more than {MaxVisited} objects", null,
                    "narrow the source (e.g. a specific scene), filter earlier or lower recurse max-depth"
                    + (BudgetsAdjustable ? ", or raise budgets.maxVisited" : ""));
            if ((Visited & 1023) == 0) CheckTime();
        }

        public void CheckTime()
        {
            if (_sw.ElapsedMilliseconds > TimeoutMs) throw TimedOut();
        }

        internal RqlException TimedOut() => new RqlException("timeout", $"query exceeded {TimeoutMs} ms", null,
            "narrow the query" + (BudgetsAdjustable ? " or raise budgets.timeoutMs" : ""));

        public void GetterThrew(string member, Exception ex)
        {
            if (GetterErrors++ == 0) FirstGetterError = $"getter '{member}' threw {ex.GetType().Name}: {ex.Message}";
        }

        /// <summary>A collection that was read without being named failed: counted like a getter that threw.</summary>
        public void ReadThrew(RqlException ex)
        {
            if (GetterErrors++ == 0) FirstGetterError = ex.Message;
        }

        private HashSet<string>? _warned;

        /// <summary>Adds a warning once per <paramref name="key"/> (default: code + message), however often it recurs.</summary>
        public void WarnOnce(string code, string message, string? key = null) => WarnOnce(code, message, null, key);

        public void WarnOnce(string code, string message, TextSpan? at, string? key = null)
        {
            _warned ??= new HashSet<string>(StringComparer.Ordinal);
            if (_warned.Add(key ?? code + "\n" + message)) Diagnostics.Add(new Diagnostic(DiagnosticSeverity.Warning, code, message, at));
        }
    }

    /// <summary>Statistics of one `x is T` test, used for the no-match diagnostic.</summary>
    internal sealed class IsSite
    {
        public IsSite(string typeName, TextSpan? span) { TypeName = typeName; Span = span; }
        public string TypeName { get; }
        public TextSpan? Span { get; }
        public long Evaluated;
        public long Matched;
        public readonly HashSet<TypeInfo> Seen = new HashSet<TypeInfo>();
    }

    /// <summary>Linked navigation path; rendered lazily for $path.</summary>
    internal sealed class PathNode
    {
        public PathNode(PathNode? parent, string text) { Parent = parent; Text = text; }
        public PathNode? Parent { get; }
        public string Text { get; }

        public PathNode Member(string name) => new PathNode(this, "." + name);
        public PathNode At(long i) => new PathNode(this, "[" + i.ToString(CultureInfo.InvariantCulture) + "]");
        public PathNode Key(object? key)
        {
            var text = key as string ?? V.ScalarText(key);
            if (text == null && key != null && !TypeModel.IsScalarType(key.GetType()) && Exec.Running is Exec x) text = Encoder.KeyOf(x.Types, key);
            return new PathNode(this, "[" + (text != null ? "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : key is Enum e ? EnumNames.Text(e) : Convert.ToString(key, CultureInfo.InvariantCulture)) + "]");
        }

        public override string ToString()
        {
            var parts = new List<string>();
            for (var n = this; n != null; n = n.Parent) parts.Add(n.Text);
            parts.Reverse();
            return string.Concat(parts);
        }
    }

    /// <summary>Per-path-segment statistics used for unknown-member diagnostics and a monomorphic inline cache.</summary>
    internal sealed class MemberSite
    {
        public MemberSite(string name, TextSpan? span) { Name = name; Span = span; }
        public string Name { get; }
        public TextSpan? Span { get; }
        public long Hits;
        public long Misses;
        public readonly HashSet<TypeInfo> MissTypes = new HashSet<TypeInfo>();
        public string[]? RowColumns;
        /// <summary>The rows that lacked the member were group-by rows (hint: aggregate their items).</summary>
        public bool GroupRows;
        /// <summary>First segment of a relative bare path (eligible for the static never-evaluated check).</summary>
        public bool Bare;
        /// <summary>The error of a write-only member that was named (spec §3).</summary>
        public RqlError? Refused;
        /// <summary>Read inside has(): a miss is the guard's answer, never the cause of an empty mutation (spec §8).</summary>
        public bool Guarded;
        public Type? CachedType;
        public TypeInfo? CachedInfo;
        public MemberAccessor? CachedMember;
    }
}
