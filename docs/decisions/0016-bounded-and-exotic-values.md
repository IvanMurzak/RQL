# ADR-0016: Every value is bounded, and unusual types have defined behaviour

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins, where RQL becomes the only value layer
for tool arguments and results). Implemented in the spec (§1.1, §3, §6, §8, §10, §12) and .NET; TypeScript and C++ where they
have a counterpart (see the feature matrix).

## Problems

`RqlEngine.Present` hung on an endless `IEnumerable`, and so did `.Count`, `contains`, `==`, keys and the `ref()` search; an
enumerator that threw was `internal-error`. Set-only properties were not members. `class Grid : IEnumerable<Cell> { public int
Size { get; set; } }` was a list, so a literal could not build it. Enumerating internal types of UnityEngine 6000.6 crashed
Mono inside getter compilation. A multi-dimensional array, an integer beyond 2^53, `Half`, `BigInteger`, a `Lazy` or a `Type`
crashed, lost their value or ran code nobody asked for.

## Decisions

1. **Evaluation fails, output says what it does not know.** An answer computed from a part of a collection is wrong, so a
   query that would need all of an endless one ends in `budget-exceeded` / `timeout`; output is shown up to its limits with
   `"…+?"` instead of a number. The bounds are the existing budgets (`maxVisited` per collection, `timeoutMs`), not new ones.
   Counting for the output shares one `maxVisited` allowance, and output has its own time allowance, so a query that used its
   time still shows its values. A collection's own count is trusted for the number only: what is read never exceeds the limit.
2. **One guard** (`V.Guard`, `guard.ts`) wraps every enumeration of host code; only the base library's arrays, lists, sets and
   dictionaries (TypeScript: arrays, typed arrays, `Set`, `Map`) are read directly.
   It finds the running execution in a thread-static (a module variable in TypeScript), because comparers and the adapters'
   kernel have none at hand. A blocking `MoveNext` is out of scope: host code is not interrupted.
3. **A failing enumeration** is `getter-threw`: it fails a query that named the collection (a `set` over half of a stream
   would be a partial change) and is a warning where recursion found it, like a throwing getter.
4. **Write-only members are members**, so agents find and set them, and reading one is an error *value* plus a warning, not a
   failure: in a mixed stream another type's member of that name is readable. They are written last and reported when they
   could not be restored; an honest message beats refusing them (a `set` that also moves the object they are reached through is
   refused: written last, they would reach another object than the planned one). Receipts show `"(write-only)"`, like `"(dry-run)"`; host
   records carry `OldKnown = false`, so an undo that writes old values back skips them.
5. **Enumerable objects**: public writable members, declared or inherited, and no sign of a collection (§1.1). `Add` and an `int` indexer keep
   lists that are enumerable without `ICollection` (`HttpHeaders`, Unity's `NativeList`, `NativeHashMap`, `DynamicBuffer`).
   Scanned: of the 702 enumerable non-map types of .NET 10, Newtonsoft.Json and GodotSharp 4.5.1, the rule makes objects of
   `XmlNode` and its subclasses, `TypedTableBase<T>` (a `DataTable`, which is an object already) and Newtonsoft's `JValue` /
   `JRaw` — as lists all of them showed nothing or `[]` in place of their value. No GodotSharp type changes (its collections are
   `ICollection`s). Unity, by reading the API documentation (no Unity here): `Transform` / `RectTransform` and `Animation` (hosts
   declared them with `TreatAsObject` before), the Input System's `InputActionMap` and `InputActionAsset` (`devices`,
   `bindingMask` settable; their actions are members); `NativeArray`, `NativeSlice`, `ReadOnlyArray`, `Spline` stay lists.
   `[RqlKind]`, `TypeModel.TreatAsObject` and the new `TypeModel.TreatAsList` override it.
6. **Getters compile on their first read**, and only when the member, its declaring type and its type are visible and the
   declaring type is closed; everything else uses reflection. Describing types therefore never runs the expression compiler
   (below). Members without values (by-reference, pointer, function pointer, stack-only, delegate, fixed buffers) do not exist.
7. **C# lookup**: the most derived declaration of a name is the member, whatever its kind (a `new` field over a property was
   ignored: reads and writes went to the hidden base member), and an override of one accessor keeps the other.
8. **No code runs unasked**: `Lazy<T>.Value`, `Task<T>.Result`, `ThreadLocal<T>.Value` and `CancellationToken.WaitHandle` are
   explicit-only; types, methods and assemblies encode as their name and are never walked.
9. **No silent rounding**: in .NET an integer literal no double holds stays a 64-bit integer in text and plans, integers
   compare, group, convert and encode by their own value. Dates, time spans, ids and URIs are written as the text they are
   shown as (ISO 8601 only: a culture's date order would swap day and month; a time span needs its colon). These conversions only
   decide where nothing else fits, so an overload or constructor that takes the text keeps it.
10. **The schema lists constructor parameter types** only for types a literal builds through a constructor
    (`BuiltByConstructor`), as `describe` and `LiteralShapes` do.
11. **Text scalars** (dates, times, ids, URIs, versions) have one text, used in cells, map keys and concatenation and accepted
   where one is written; `describe` shows kind `scalar` with the accepted literal. `Version`, `DateOnly` and `TimeOnly` were
   objects / structs with members before; like `DateTime` they have none now, members an adapter adds to them included (its
    encoding, coercion and comparison still apply). URIs compare by their text, since .NET's equality ignores the fragment.
12. **Mutual references do not multiply**: presented objects are cut at themselves and at 2 000 per item, and schemas do not
   follow generic types nested deeper than 6 (`class N<T> { N<(T, T)> Next; }` reaches types whose names double per step).
13. **No metadata tokens needed**: NativeAOT has none and throws, so members and constructors then keep the order reflection
   lists them in. A published NativeAOT program was run: present, literals (constructors included), set, schema, in both
   accessor modes.

## The Mono crash

Cause not confirmed here (no Unity). `TypeModel.Compile` ran for every member of every type that was only described. Shapes it
handed to the expression compiler, and what happens to them now:

| Shape | Before | Now |
|---|---|---|
| ref-returning property (`ref T P`) | `ArgumentException` out of `Info` on .NET | no member |
| by-ref-like property type (`Span<T>`) | excluded | excluded |
| property of a by-ref-like type (`ref struct`), `TypedReference` and alike | unbox of a type that cannot be boxed | the type has no members |
| pointer, function pointer | converted to object, reflection fallback | no member |
| fixed-size buffer | a struct with its first element | no member |
| open generic declaring type | compile attempt on an open type | never compiled (reflection, which no value reaches) |
| non-visible declaring or member type (internal engine types) | compiled, skipping access checks | reflection |
| static, static abstract, indexers, generic methods | never members | never members |
| value-type receiver | `Expression.Unbox` | the same, when visible and closed, on first read |
| interface default members | not members of the implementing class | the same |
| a member whose signature does not load | exception out of `Info` | no member |
| an attribute whose assembly is missing, beside others (CoreCLR then answers no question about any of them) | exception out of `Info`, or no member | only that attribute is lost: the others are read from the metadata (`LoadedAttributes`); before .NET 8 the member is hidden, read-only, not callable |

[`mono-accessor-probe.md`](../mono-accessor-probe.md) is the probe that names the member that crashes a given Unity.

## Not done

* Unity 2022.3 IL2CPP reads the default of a nullable enum parameter as part of an address (ADR-0015). `RawDefaultValue` goes
  through the same runtime call as `DefaultValue`, the constant's metadata is not reachable from managed code there, and an
  attribute (`[DefaultValue]`) would have to be added by every author and survive stripping. No workaround could be proven
  without that runtime, so the parameter stays null, as before.
* Integers and decimals in arithmetic stay doubles (§12; literals: ADR-0018).
