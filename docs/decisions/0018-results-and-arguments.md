# ADR-0018: Results show data, and what they show is taken

**Status:** accepted (2026-11-30, part of retiring ReflectorNet in the engine plugins, where RQL becomes the only value layer for
tool arguments and results). Implemented in the spec (§1.1, §3, §4.5, §6 "Results", §7, §8, §12, §13) and .NET; TypeScript and C++ where
they have a counterpart (feature matrix).

## Problems

A tool that returned `new Item { Id = 7, Name = "Sword", Price = 5 }` answered `Item#7(Sword)`: no source held the item, so the price
was gone. Results cut structs at depth 2 and nested lists at 20 elements however small they were. A map showed the key
`<1, 2, 3>` and refused `(1, 2, 3)`. Enum numbers without an entry, every `decimal` beyond 15 digits, inline arrays, the
identity of a plain object and boolean or character keys were shown and not taken. Destroyed objects reached methods; a dead handle
(a struct) was read as alive; `set` wrote `init` members.

## Decisions

1. **A reference is shown only where it replaces nothing.** The host's own objects are known by what the host said of them (identity
   or liveness adapters, an identity member an adapter chose); they keep what they showed. Any other object
   shows its members, unless it is nested and `ref()` gives back that very object (another one with its id does not count). That is
   asked only when such an object occurs, of the same walk `ref()` does, once per result, within a tenth of the time: "not found" shows
   more, never less, and the walk does not shorten what else the result reads.
   A top-level object that `ref()` gives back has both: its `$ref` and its members.
2. **Size bounds a result.** One budget (16 KB, about 4 000 tokens) replaces depth and list limits while a result is within it. Past
   it, everything has the old limits, not only what came last: the parts written beyond them are taken back, so a long list cannot
   hide what follows it, and no sequence is read twice. Inside the host's objects the old limits always apply: they can be queried.
3. **One text per map key**, in both directions: the adapter's, the scalar's, an object's `$ref`, else a struct's members as JSON. Struct
   keys showed `ToString()`, which nothing reads back, and the type name where it was not overridden (all keys alike).
   Classes with their own `ToString` keep it: it may be all that names them.
4. **Any number of an enum's type is its value.** C# says so, results show it, and a check of entries had to be wrong for flags
   already. Names stay checked. With a converter (ADR-0017) its numbers decide. Overloads choose as before.
5. **Digits** are kept beside a literal's double, by the identity of the boxed number, not in its type: a first version made such literals
   `decimal` and `BigInteger`, and host functions that test `is double` refused `0.30000000000000004`. Only decimals, wide integers and JSON,
   where the literal is written to, see them.
6. **`init` means init**, for classes too: a literal sets it, a path does not. The identity member is the same kind of member where it
   has a setter: a literal builds a new object, which has no reference yet (constructors could set it already, ADR-0015).
7. **Liveness of structs** is their adapters' alone. The host's hook is never asked about a struct: it was written for objects.
8. **Conversions choose in three tiers** (§8): scalars and constructors (ADR-0015, ADR-0016), then converters, JSON and what this ADR
   added. One tier for all had let a `JsonElement` overload take the text of a date.
9. **A destroyed value converts as null**, as it reads, instead of `stale-ref`: the same method gets the same null whether the query read
   the object or the host handed it over. Collections of the host's own are passed as they are, not copied.
   (Amended 2026-11-30: a tool's argument, `TryEvaluateValue`, that names what is gone is refused. No query reads anything there, and a
   method that takes null for "none" did something else than it was asked.)
10. **A literal has no item**: a bare `$name` is its text, as a bare word is. It was null without a word.
11. **The escapes of JSON are the binding's matter.** RQL keeps `\b`, `\f` and `\/` in strings as they are, because `matches "\bfoo"` needs
    them; whoever passes JSON as RQL text rewrites them (`\u0008`). The agent text writes `\u0008` and `\u000c` for the same reason.
12. **A generated test** (`RoundTripTests`) makes values of generated types and requires `argument(result(v))` to be `v` or refused.

## What is shown and not taken (all refused with a reason)

* An empty key `""` in a map: object literals have non-empty keys (§4.5).
* `"NaN"` and the infinities for a number (the text of §6 is no number; an expression makes one).
* An object inside itself, and what a budget cut (`"…"`, `"…+N"`): the reference or marker is no value of the type.
  (Since ADR-0021 a reference that resolves is the object.)
* Objects that only their host makes (engine objects by a literal, delegates, interfaces without `"$type"`), keys of classes with their own
  `ToString`, elements of sequences that failed.
* (Until ADR-0021: the agent text left out the quotes of texts that are not words.) It showed 15 digits of a fraction, so a longer one copied from it is another number by display (§6 "Display numbers").
* Keys that share one text (vectors that differ past their displayed digits): the later ones are counted in `"…": "+N"`.

## Not done

* Query cells, also the `result` column of a `call`, keep the compact form: `Item#7(Sword)`.
* Objects whose identity the host gives without an identity member (Unity's `GameObject`) go on showing members in results, to the
  third level, as they always did. (Since ADR-0021 they
  are references inside values, and on their own or inside another host object show their `$ref` with the members.)
* TypeScript and C++ have no results (`Present`), no text for keys that are structs or objects, no decimals and no `init`.
