# ADR-0015: Object literals build types through their constructors

**Status:** accepted (2026-11-29, owner approved the feature and "a missing value is a zero, not an error"). Implemented
in the spec (§4.5 "Constructors") and .NET. TypeScript and C++ do not reflect over constructors and keep their factories
(see the feature matrix).

## Problem

A literal could only build a type with a parameterless constructor and only set members with a setter: `class C(Vector3 p)`,
positional records and readonly structs were refused. MCP tools of Unity and Godot users took such parameters while
System.Text.Json built them, so making RQL the only value layer was a regression.

## Decisions

1. **Nothing that could be built changes.** Adapters, factories and the parameterless constructor win. A constructor with
   parameters is the fallback for types without one, plus one case that was always an error: a key naming a
   member that cannot be assigned but that a constructor takes.
2. **Deterministic choice by keys** (most keys bound, then fewest parameters without a value, then fewest parameters).
   Values only break ties, and only by their own kind: looking into nested literals would double the work per nesting
   level. A remaining tie is an error, never "the first". `[JsonConstructor]` is honoured by attribute name, so types
   written for a serializer mean the same here without a dependency.
3. **Missing values are zeros**, as in System.Text.Json (owner decision); `required` is a compile-time rule and is not enforced.
   Unknown keys stay errors.
4. **A host's "no" survives.** Parameters corresponding to members that are `[RqlReadOnly]`, read-only by an adapter,
   hidden (whatever their visibility), or of an excluded type cannot be named. Adapter-defined members are assigned through their setter, so their
   validators run as before; only they can have validators, so no validator is skipped. The write policy is asked for
   every bound key, including parameters without a member (with a stand-in), so a deny-by-default policy stays one. The identity member may be
   given: building a new object chooses its identity, it does not change one.
5. **No resources.** Constructors run while planning (dry runs too). Types that implement `IDisposable` /
   `IAsyncDisposable` and base-library classes (except tuples) are never built this way, so
   `{"$type": "StreamWriter", path: …}` cannot create a file. They stay buildable through a parameterless constructor as
   before. Neither are delegates (their constructor takes a raw function pointer; a forged one crashes the process) or
   writes-through handles (their setters would write the live object the constructor was given, unplanned). A class that
   forwards its setters to an object it was constructed with cannot be recognised: hosts make such types engine objects.
6. **No outer for bound values.** The object that would own them does not exist yet; an instanced literal there is refused.
7. **Plain reflection** (`ConstructorInfo.Invoke`), cached per type and model: no Emit, no expression trees (IL2CPP).
8. **`RqlEngine.LiteralShapes(type)`** lists the sets of keys a literal may name together, so tool descriptions built from the
   type model (Unity / Godot "RQL: <type>" texts list writable members) can show them; a flat list would mix keys of
   different constructors. `describe` and schemas show `constructors`.
9. **Calls that resolved before resolve the same way.** Overload resolution first runs without binding constructors; a second
   pass with them runs only when no overload fits and a literal needed one. Otherwise `Tag({label: "x"})`, bound by name
   so far, could be taken as the first parameter's value without a word.

## Consequences

A `set` or a call that failed for lack of a constructor now succeeds; since missing parameters are zeros, `{}` builds such a
type too. In the second pass a host factory may run for a type it then cannot assign (whether it answers is known only when
it runs); such a call failed before and still fails.
