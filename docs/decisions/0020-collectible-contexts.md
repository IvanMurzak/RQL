# ADR-0020: RQL keeps no collectible context alive

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins). .NET only: the other runtimes unload nothing.

## Problem

The Godot editor loads the project's C# assemblies, and the libraries they use, into a collectible `AssemblyLoadContext` and unloads it on
every build. Since ADR-0017 that failed ("Failed to unload assemblies… Giving up"). The bisected line was
`static readonly ConditionalWeakTable<Type, JsonConversion?[]>`.

An entry of such a table is a *dependent handle*: the value lives as long as its **key**, not as long as the table. RQL asks for the
converter of every type, also `int`, whose `Type` never dies. Its value is an array of an RQL type, which keeps RQL's context; the
context keeps the static; the handle is freed by the finalizer of the table, which therefore never runs. The usual advice for caches
by type (weak keys) is what leaks here, and the usual mistake (a static dictionary) is right: it goes with RQL.

With RQL **outside** (a host that loads plugins or snippets into collectible contexts) it is the other way round: every static
dictionary by type or member kept the plugin, `TypeModel.Shared` first of all.

## Decisions

1. **`TypeCache<T>`** is the one way to keep something per type: a dictionary, from which the types of another collectible context
   are taken when that context says it unloads (`AssemblyLoadContext.Unloading`, which a context that is only dropped raises too, from its
   finalizer). Types that live as long as RQL (not collectible, or of RQL's own context) stay in it; a constructed type (`List<PluginType>`) counts
   as its parts do. Then they move to a weak table, where they stay known while something uses them;
   so does what is met only later (a context that `AssemblyLoadContext.All` no longer lists) and a dynamic assembly that is collectible itself. No weak
   table before that: in a `TypeModel` of an engine it is the same trap again, the value (a type's info) refers to the model that owns the
   table, so every engine that met a plugin's type lived as long as the plugin. Lookups cost one dictionary lookup, as before.
2. **Types as values are weak where they may be unloaded first** (`TypeRef`): the subtypes of `"$type"` for a base outside, the types a
   long-lived engine's sources produced. The subtype index is made again when the set of loaded assemblies changes, not only their number.
3. **Converters run without the serializer's reflection.** System.Text.Json keeps what it finds by reflection (constructors, members) in
   process-wide caches; serializing one plugin type with a fresh `JsonSerializerOptions` keeps the plugin alive, without RQL. For a
   collectible type with a converter of its own RQL gives the serializer the metadata (`CreateValueInfo`), which needs no reflection; other
   types, and runtimes without collectible contexts, take the path they took. Copies of options are kept by the model and the converter's type,
   never by the options: `JsonSerializerOptions.Default` outlives everything.
4. **A test unloads real contexts** (`UnloadTests`): RQL inside; RQL outside with a long-lived engine of the host; a snippet's context beside
   the collectible one RQL is in. Each part (reading in both accessor modes, adapters, results, converters, literals, mutations, schemas, kinds,
   failures) runs alone, so a failure names what keeps the context. The same without `Unload`, only dropped, and engines that are collected while a plugin stays.

## Audited

| State | Was | Is |
|---|---|---|
| converters by type, declared kinds, inline arrays, enum entries, compiled getters, subtypes | static table or dictionaries | `TypeCache` |
| `TypeModel`: type infos, aliases, enum texts, warnings; adapters by type | dictionaries of the model (`Shared` is static) | `TypeCache` |
| enum texts by host aliases | static memo that kept the aliases | not memoized there (comparisons are, per engine) |
| copies of serializer options | weak table by options in each conversion | by model and converter's type |
| types of sources, known types of an engine | sets and lists | `TypeRef` |
| digits of literals, handles of objects | weak tables with strings and numbers as values | unchanged: these values keep no context |
| thread statics (kernel frames, running execution, ambient outer) | reset when left | unchanged |
| regexes | by pattern, bounded, no types | unchanged |
| event handlers, timers, threads | none | none |
| the list of models | weak references | unchanged |

## Not done

* A converter that calls the serializer for other types of its context, and a *member's* converter for a collectible type (the serializer wants
  metadata of that type too), fill the serializer's caches; so does user code that calls System.Text.Json itself.
* An engine keeps its adapters, hooks and sources: a host that lives longer than a plugin must not register the plugin's in its engine.
* With RQL itself in a collectible context, another collectible context whose types it met keeps RQL's alive until it unloads (its event).
* The netstandard build (Unity) has no collectible contexts and uses dictionaries only.
