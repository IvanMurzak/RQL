# RQL v0.1 — Semantics (normative)

This document is the single semantic contract for every RQL runtime (.NET, TypeScript, C++).
Where a runtime cannot implement a rule it MUST report a diagnostic instead of silently
behaving differently, and the gap MUST appear in [`docs/feature-matrix.md`](../docs/feature-matrix.md).

Keywords MUST / SHOULD / MAY are used in the RFC 2119 sense.

## 1. Model

A query is a **source** followed by a pipeline of **stages**. Every stage consumes a stream of
**items** and produces a stream of items (or a single terminal value). Items are *live values of
the owning runtime* — never a pre-serialized JSON copy of the graph. Serialization happens only
at the very end (output encoding), and only for what survived filtering/projection.

```
world.scenes[0].objects | where Health < 20 and Enabled | sort Health | first 5 | select $ref Name Health
```

### 1.1 Values

Every expression evaluates to one of:

| Kind | Meaning |
|---|---|
| `missing` | The path does not exist on this value (no such member or list index). An absent map key is not `missing`: it reads as `null` (§3). |
| `null` | The member exists and its value is null / empty optional / nullptr. |
| `error` | Evaluation failed (getter threw, division by zero, type mismatch in arithmetic). Carries a code. |
| `bool`, `number`, `string` | Scalars. Numbers are compared numerically regardless of the runtime's int/float types. A single-precision (float) value is the double of its shortest round-trip decimal wherever it is used as a number (`4.2f` is `4.2`, not `4.19999980926514`), so arithmetic, functions and aggregates over float members compute with the value the member shows; the widened value converts back to the same float, so comparisons in float precision (§4.1) are unchanged. In runtimes with integers wider than 53 bits, two integers beyond 2^53 compare, order, group, convert and encode by their own value, never by a shared double (§12). |
| `enum` | Runtime enum value; compares to strings by name (enum name resolution, §8) and to numbers by underlying value. |
| `object` | A reference-like runtime object with identity. |
| `struct` | A value type (e.g. `Vector3`); no identity. `==` compares two values of one type member by member, or through a type adapter (§4.1, §13); arithmetic is component-wise when a type adapter declares its components (§4.2); `distinct` / `group-by` key it by its members with numbers rounded for display (§5). |
| `list` | Ordered collection (array, list, set, generic enumerable that is not a string, a map or an enumerable object, below). A multi-dimensional array is the list of its rows (arrays of one dimension less, read as copies; `set` replaces the whole array, an element of it is `readonly-member`). An inline array (.NET `[InlineArray(n)]` struct) is the list of its n elements, written whole by a list of exactly n; a runtime that cannot read it shows its type and size (`"float[3]"`). |
| `map` | Key→value collection (dictionary/map). |

`missing`, `null` and `error` are distinct and MUST NOT be conflated.

**Enumerable objects.** In a runtime whose classes can be enumerable without being collections (.NET: a Unity `Transform`
enumerates its children), such a type is an **object** with members when it has at least one public member RQL can write
(a field or property of a type RQL has values of, declared or inherited, not hidden and not read-only) and shows no sign of
being a collection: it is no array, dictionary or collection interface's implementation (.NET `ICollection`,
`ICollection<T>`, `IReadOnlyCollection<T>`, the dictionary interfaces), no enumerator, and has no public `Add` method and
no public indexer by `int`. Every other enumerable type stays a list. The type's author MAY force either kind (.NET
`[RqlKind(RqlKind.Object)]` / `[RqlKind(RqlKind.List)]`), and so MAY the host, process-wide (`TypeModel.TreatAsObject` /
`TypeModel.TreatAsList`); both cover subclasses, the declaration nearest to the type wins, and on one type the host's wins.
The elements of an enumerable object are reached through its members only. The kind depends on the type alone, never on
adapters.

### 1.2 Truth (three-valued logic)

Predicates evaluate to `true`, `false` or `unknown`. A **predicate position** is the condition of `where`, the operands
of `and` / `or` / `not`, the condition of `if` / `?:` and the predicate argument of `any` / `all` / `count` / `first`.
There, a boolean is itself, `null` is `false`, and `missing`, `error` and `unknown` are `unknown` (a one-column row stands
for its value, §3). **Any other value** (a number, string, enum, object, struct, list or map) is not a condition: there is
no implicit truthiness, and evaluating it fails the query with a `type-mismatch` error naming the value and showing a
boolean test, e.g. "condition must be a boolean, e.g. `sharedMaterial != null`" (otherwise `where sharedMaterial` would
silently drop every item). A null value still reads as `false`, so `where Parent` keeps no item when every `Parent` is
null; a branch or operand that is never evaluated (short-circuit, the untaken branch of `if`) is never checked.
Comparisons involving `missing`, `error`, or incomparable kinds yield `unknown`. Logic is Kleene:
`not unknown = unknown`, `false and unknown = false`, `true or unknown = true`, otherwise unknown.
`where` keeps an item only when its predicate is `true`.

Consequence: `where not (Health > 5)` does **not** return items without a `Health` member. Use
`has(Health)` to test existence and `X is null` to test null.

## 2. Sources

The source is a `postfix` expression evaluated in **root scope**:

* A path whose leading dotted segments match a registered source name (longest match wins,
  e.g. `unity.gameObjects` before `unity`) resolves to that source's live value; remaining
  segments navigate from it. Unknown root → error `unknown-source` (with suggestions). Any other source text (a scalar
  literal, an unknown function, an operator) is `unknown-source` too; its message gives a registered source as the example
  (the first one the host registered, never an invented name) and its hint lists the sources and source functions.
* `ref("Type#id", ...)` resolves stable object references (§7). Unresolvable → `stale-ref`.
  `ref()` may also be used inside expressions (e.g. `set Target = ref("Player#1")`).
* A call to a registered host extension function (§9), e.g. `unity.assets("t:Material")`, evaluated with no current
  item; its value is the source value. Like a registered source, a function call or `ref(…)` may be followed by
  navigation (`unreal.asset("/Game/BP").EventGraph`, `ref("Node#1").Children[0]`), which is applied to its value. An error value fails the query with its code
  (an error of the navigation after `ref(…)` too; only `ref()`'s own `stale-ref`, already reported, leaves the stream empty).
  (Host function sources: .NET and C++; TypeScript pending. Navigation after `ref(…)`: all runtimes.)
* The core function **`range(start, end[, step])`** streams numbers: `start + k × step` for k = 0, 1, … while the
  number is below `end` (`step` > 0) or above it (`step` < 0); `step` defaults to 1 and `end` is excluded, so
  `range(0, 300)` gives 0 … 299 (`$index` is the same as the number) and `range(10, 0, -2)` gives 10, 8, 6, 4, 2. The
  arguments are evaluated with no current item; a non-number or non-finite argument, or a `step` of 0, fails the query
  with `type-mismatch`, and a wrong argument count with `arity`. The numbers are produced one at a time and each counts
  against `maxVisited` like any streamed item, so `range(0, 1e9) | first 3` is cheap and an unbounded range ends in
  `budget-exceeded`; when the range feeds a `set` / `call`, the target limit stops it first (§8). `$path` of an item is
  `range(…)[k]`. A host function registered as `range` takes precedence. In an expression `range(…)` is the list of
  those numbers (§4.3).
* A **list literal** `[a, b, …]` streams its elements, evaluated with no current item (bare paths in it read nothing and
  their elements are dropped like null: use `ref(…)` for objects; an error element fails the query with its code); `$path` of an element is `[…][i]`. `[["Crate", 1], ["Barrel", 2]] | call editor.Create($[0], $[1])`
  creates one object per entry (§8).

If the source value is a `list` its elements become the item stream; a `map` yields its entries
(§4.4); anything else yields a single item.

## 3. Paths and member access

`a.b.c`, `a[0]`, `a[-1]` (from end), `a["key"]`, `$type`, `$`.

* **Member lookup** — exact (ordinal, case-sensitive) name first; if absent, a *unique*
  case-insensitive match; otherwise `missing`. Visible members are public instance fields and
  properties with a public getter or setter (a setter alone: write-only, below; excluding indexers) that the runtime's descriptor policy exposes.
  Getter side effects: runtimes MUST only read through getters the policy allows; the sample
  runtimes expose plain auto-properties only. When a type hides a base member of the same name (.NET `new`), the most
  derived one is the member, whatever its kind; an override of one accessor keeps the other. A member of a type that has no
  values here (by-reference, pointer, stack-only, delegate, a fixed buffer) does not exist. Getters of the runtime's base
  library that run code, wait or allocate (.NET: `Lazy<T>.Value`, `Task<T>.Result`, `ThreadLocal<T>.Value`,
  `CancellationToken.WaitHandle`) are explicit-only (§13).
* **Write-only members** — a property with a public setter and no public getter is a member that can be written (`set`,
  object literals, constructor and call binding, adapters) and is **never read**: it is in no result, inline encoding,
  recursion, comparison, key or reference search, and is no identity or display member. Naming it in an expression gives
  `error(writeonly-member)` and one `writeonly-member` warning per member ("member 'W' of T is write-only: it can be set,
  never read"); `has(W)` is true, without the warning. A mutation that no item reaches and whose reads of such a member were
  all refused fails with `writeonly-member` like an emptying typo (§8). `describe` lists it with `"writeOnly": true`.
  Adapters can add a write-only virtual member (§13). A property that can be neither read nor written (set-only and made
  read-only) is no member.
* **Maps** — `m.key` and `m["key"]` look up the key (string keys compare ordinally; for non-string
  key types the key literal is coerced, §8 "Map keys"). A real member of the map type with that name (e.g.
  `Count`) takes precedence for `.name` syntax; `["name"]` is always a key lookup. **An absent key reads as `null`**,
  not `missing`: a map's keys are data, not members, so `Props["mp"] == null`, `Props["mp"] is null` and
  `coalesce(Props["mp"], 0)` treat an object without the entry like one whose entry is null, and `where Props["mp"] != 5`
  keeps it; `set Nick = Props["nick"]` assigns null to an object without the entry (guard with `where has(…)` or
  `coalesce`). For the scope chain (below) an absent key on the element counts as missing, so `Entries.any(v >
  Threshold)` still finds the item's `Threshold` when the entry maps have no such key. `has(Props["mp"])` still tests whether the key is present (§4.3). A key that cannot be converted to the map's
  key type (an enum name the key type does not have) stays `missing`, and so do a list index out of range and an
  unknown member (a typo such as `Prosp["mp"]`, which keeps its `unknown-member` warning).
* **Lists** — `[i]` indexes (`missing` when out of range). `.name` on a list: if the list type
  itself has that member (`Count`, `Length`) it is used; otherwise the access **maps** over the
  elements, skipping `missing` results and flattening one level of nested lists. So
  `Components.$type` is the list of component type names. `.count()` is the portable way to
  get a size; `.Count` / `.Length` (any case) on a list or map always return its size.
* **Projected rows** (after `select`/`group-by`) have exactly their columns as members. A row with a
  **single** column stands for that column's value: member access, `get $`, `recurse` and `$ref`
  delegate to it, so `world | select LocalPlayer.Inventory | get Slots` navigates as expected.
  A bare path of two or more member names whose dotted text equals a column name (matched like a single-name column:
  ordinal first, else case-insensitive) resolves to that column before any member navigation, so
  `select Owner.Label Intensity | sort Owner.Label` sorts by the projected `Owner.Label` column (the same in `where`,
  `select`, `distinct`, `group-by` and every other expression after the projection).
* `$` is the current item. Inside a method argument (`Components.any(...)`) `$` and bare names
  refer to the current *element*. **Scope chain:** when the first segment of a bare path is
  `missing` on the element, it is resolved against the enclosing item(s), innermost first — so
  `world | select Quests.count(RequiredLevel > LocalPlayer.Level)` compares with the world's player.
* **Meta members** (portable): `$type` — runtime short type name (no namespace / generic arity);
  `$ref` — stable reference string (§7); `$path` — the navigation path by which the item was
  reached (§3.1); `$index` — zero-based position of the item in the stream entering the current
  stage (in a `set` value or `call` argument: the target's position in the stream entering the `set` / `call` stage,
  §8); `$count` — in a `set` value or `call` argument only, the number of items in the stream entering the `set` /
  `call` stage (skipped null and destroyed items included, so `$index` runs from 0 to `$count - 1`); it is `missing`
  inside the arguments of a collection method there (`any`, `all`, `count`, `first`, `sum`, `min`, `max`, `avg`), and
  anywhere else, where it also gets a warning `unknown-meta` ("only defined in a set value or call argument");
  `$depth` — inside/after a `recurse` stage, the item's depth relative to the item the
  recursion started from (0 = start item), otherwise `missing`. Unknown meta → `missing` +
  warning `unknown-meta`. On projected rows a column literally named `$name` (from
  `select $path`) shadows the meta member, so `select $path Name | where $path contains "x"` works.

### 3.1 `$path`

Canonical form: source text, then `.Member`, `[i]` for list positions, `["key"]` for map keys,
e.g. `world.scenes[0].objects[3].Children[1]`. Stages that create new items (`get`, `recurse`)
extend the path. Projection/aggregation results have no `$path`.

`$path` is the **query path**: how this query reached the item, starting from its source (`objects[5]`,
`unity.find("Crate").Children[0]`). It is not a host location such as a scene-hierarchy path, a node path or an asset
path; the same object reached by another query has another `$path`. Hosts expose their own locations as members.

## 4. Operators and functions

### 4.1 Comparison

* `==`/`=` and `!=`: numbers numerically; strings ordinal **case-sensitive**; bools; enums vs
  string (the entry the string resolves to by enum name resolution, §8; a string that resolves to no entry or to
  several is not equal) or number; objects by identity; `null == null` is `true`;
  `null` vs non-null is `false` for `==` and `true` for `!=`. **Lists by value**: two lists are equal when they have the
  same length and their elements are pairwise equal by these rules (`Tags == ["root", "red"]`; order matters); `false` as
  soon as one pair is not equal, `unknown` when no pair differs but one is `unknown` (lists nested more than 32 deep, or
  containing themselves, compare as `unknown`; `distinct` / `group-by` then key them by identity). **Structs of one type
  by their members**: the members their encoding shows (§6; members of the struct's own type, derived values such as
  `normalized`, left out), each compared by these rules — recursively, so a struct of structs (`Anchors` holding two
  `Vector2D`) compares its nested values, through their adapters when they have one — `false` as soon as one member
  differs, `unknown` when none differs but one is `unknown` (or a getter throws, or structs nest more than 8 levels); a
  struct type with no member left to compare uses the runtime's own equality where it has one (.NET), otherwise
  `unknown`. A
  type adapter's comparison answers first (§13). A list against a non-list, structs of different types and maps:
  `unknown` — including a struct against an object literal (§4.5), unless a type adapter's comparison answers. So
  `set` receipts (§8) count a struct written with the value it already has as unchanged. `in` / `contains` use the same equality, so `Tags in [["root"], []]` works.
  A **text scalar** (.NET dates, times, ids, URIs, versions, §8) against a string compares with the value the string stands
  for in the form it is written in (`Born == "2020-01-02"`, `Id == "0F8F…"` in any case, `Span == "1.02:30:00"`); a string that stands for none is
  not equal (like an enum's). A date without a time is its midnight. A text without an offset is
  compared by its clock time with a `DateTime` of any kind; one with an offset (or `Z`) is an instant, compared as one with a UTC or
  local `DateTime` and by the clock time written with one of no kind; a `DateTimeOffset` needs the offset in the text.
  JSON (.NET `JsonElement`, `JsonDocument`, `JsonValue`) compares, orders, groups and is told apart as what it shows: a JSON text, number or bool as that,
  objects and lists as JSON. An object written by a converter (§13) equals another by the type's own equality.
* `<`, `<=`, `>`, `>=`: numbers, strings (ordinal), enums (underlying value; against a number or, on either side, the
  string of an entry), text scalars of one type or against their text (a string that stands for none is incomparable). Otherwise `unknown`.
* `contains`, `starts-with`, `ends-with`: on strings — ordinal **case-insensitive** substring test.
  `contains` on a list — membership using `==`. Otherwise `unknown`.
* `matches`: .NET-compatible regex subset (literal chars, `. * + ? ^ $ [] () |` and `\d \w \s`),
  case-insensitive (like `contains` / `starts-with` / `ends-with`). Runtimes without a regex engine report `unsupported`.
  A pattern that does not compile is an `invalid-regex` error naming the pattern: when the pattern is a literal, the
  query fails before it runs; a computed pattern yields `unknown` for that item plus one `invalid-regex` warning.
  A match that exceeds the runtime's per-match regex time limit yields `unknown` plus one `timeout` warning.
* `x in [a, b]` / `x not in [...]`: `==` against each list element.
* `x is null`, `x is not null`: `true`/`false` for every value, an absent map key included (it reads as `null`, §3);
  `missing` (an unknown member, an index out of range) and `error` → `unknown`, so a misspelt member never makes a filter
  keep every item (`where Parnet is null | set …` reports the typo instead of changing every object, §8).
* `x is TypeName`: `true` if the runtime type of `x` or any base type/implemented interface has
  short name `TypeName` (ordinal, case-insensitive); `false` for other objects; `unknown` for
  missing/error; `false` for null.

### 4.2 Arithmetic

`+ - * / %` and unary `-` on numbers; `+` concatenates when either side is a string. Division or
modulo by zero → `error(div-by-zero)`. Other operand kinds → `error(type-mismatch)`.
`missing` operands propagate `missing`.

**Component-wise arithmetic on structs.** A struct whose type adapter declares its numeric **components** (the
*Arithmetic* capability, §13: vectors, rotators, colors — never quaternions or matrices, whose products are not
component-wise) takes part in arithmetic component by component, and the result is a new value of the same type:

| Expression | Result |
|---|---|
| `v * n`, `n * v`, `v / n` | every component multiplied / divided by the number `n` (`Scale * 1.5`). |
| `v + w`, `v - w`, `v * w`, `v / w` | `w` of the same type: component with component (`Position + Offset`). |
| `v + [a, b, c]` (any of `+ - * /`, either side) | a list of exactly as many numbers as `v` has components is read as a value of `v`'s type (`Position + [0, 1, 0]`). |
| `-v` | every component negated. |

Components are computed as numbers (single-precision components widened as in §1.1) and the adapter builds the
result. Everything else is `error(type-mismatch)` naming both operands: two different struct types (`Vector3 + Vector2`),
`v + n` / `n - v` / `n / v`, `v % …`, a list whose length differs from the component count or that holds a non-number,
and a struct whose type declares no components (the message then says so). Division by a zero number or a zero
component is `error(div-by-zero)`. `+` with a string still concatenates. Writes need no coercion: `set Scale = Scale *
1.5` assigns a value of the member's own type.

**Numeric lists.** Without a struct operand, a list whose elements are all numbers is a vector too, and the result is a
new list of numbers:

| Expression | Result |
|---|---|
| `L * n`, `n * L`, `L / n` | every element multiplied / divided by the number `n` (`[x, 0, z] * k`). |
| `L + M`, `L - M` | element with element; `M` a numeric list of the same length (`[1, 2] + [3, 4]` → `[4, 6]`). |
| `-L` | every element negated. |

Everything else is `error(type-mismatch)` naming both operands and the reason: `L + n` / `n - L` / `n / L` (add a list of
as many numbers instead), lists of different lengths, an element that is not a number (a `missing` or error element is
not passed through: the operation is a type-mismatch, "every list element must be a number"), `L * M` / `L / M` (an element-wise
product is not a vector operation: use `dot(a, b)`), and `L % …`. Division by a zero number is `error(div-by-zero)`. A
numeric list written to a vector member is coerced like any list literal (`set Position = Position + [0, 1, 0] * 2`
through the struct rules, `set Position = [x, 0, z] * k` through the member type's coercion).

### 4.3 Functions (portable core)

| Function | Result |
|---|---|
| `has(path)` | `true` if `path` is not `missing` and every map lookup in it finds its key (an absent key reads as `null` elsewhere, §3, but `has(Props["mp"])` is `false` without the entry); the argument is not evaluated beyond the path. |
| `is-null(x)` | same as `x is null`. |
| `len(x)` | string length, list/map size; otherwise `missing`. |
| `lower(s)`, `upper(s)` | invariant case conversion. |
| `abs(n)`, `round(n[, digits])`, `floor(n)`, `ceil(n)` | numeric. |
| `sqrt(n)`, `pow(base, exponent)` | numeric (IEEE: `sqrt` of a negative number is NaN). |
| `sin(x)`, `cos(x)`, `tan(x)`, `asin(x)`, `acos(x)`, `atan(x)`, `atan2(y, x)` | trigonometry in **radians**. `sin`, `cos` and `tan` are rounded to 12 decimal places, the inverse functions (radians out) to 14, half away from zero (`round(r, 12)` / `round(r, 14)`), and a zero result is `0`, never `-0`. So runtimes whose math libraries differ in the last bit return the same digits (except in the rare case where that bit decides a half-way rounding, and for results above about 9000 in size, such as `tan` next to π/2, which rounding cannot reach), `sin(pi())` is `0`, a `sin` / `cos` / `tan` result below 5e-13 in size is `0`, and `deg` of an inverse result is clean: `deg(atan2(1, 1))` is `45` (but `asin(1)` is 1.5707963267949, not `pi() / 2`). `atan2(y, x)` is the angle of the point `(x, y)`, from -π to π. NaN stays NaN (IEEE: `asin(2)` is NaN). |
| `pi()` | π as a double (3.141592653589793), not rounded. |
| `deg(x)`, `rad(x)` | radians to degrees (`x × 180 / π`, rounded to 12 decimal places like `sin`: `deg(pi() / 3)` is `60`) and degrees to radians (`x × π / 180`, multiplied first, not rounded: `rad(180)` is `pi()`). |
| `min(a, b, ...)`, `max(a, b, ...)` | the smallest / largest of two or more numbers (the `min` / `max` *stages* and *methods* aggregate a stream or a collection instead; with one argument the call is an `arity` error). |
| `if(cond, then, else)` | `then` when `cond` is `true` as a predicate (§1.2), otherwise (`false`, `null`, unknown, an error value) `else`; any other `cond` value fails the query (§1.2). **Lazy**: only the taken branch is evaluated, so it can guard an error (`if(Count > 0, Total / Count, 0)`). The text form `cond ? then : else` (lowest precedence, right-associative, §11) is the same function. |
| `ref(s, ...)` | root scope only: resolve object references. |
| `append(list, v, ...)` | a new list: the elements of `list` followed by the values. |
| `insert(list, i, v)` | a new list with `v` inserted before index `i` (negative `i` counts from the end, `-1` appends). |
| `remove-at(list, i)` | a new list without the element at `i` (negative from the end). |
| `without(list, v)` | a new list without the elements equal to `v` (§4.1). |
| `range(start, end[, step])` | the list of the numbers `range` streams as a source (§2); each number counts against `maxVisited`. Errors (a non-number, a zero step) are `type-mismatch` error values. |
| `replace(s, from, to)` | `s` with every occurrence of `from` replaced by `to`, left to right, non-overlapping. `from` matches **ordinal case-insensitive** (like `contains`); an empty `from` returns `s`. |
| `replace-regex(s, pattern, repl)` | `s` with every match of `pattern` (the `matches` dialect and case-insensitivity, §4.1) replaced by `repl`, in which `$0`–`$9` insert the match / group text (empty when the group did not take part or does not exist), `$$` inserts `$`, and any other `$` is literal. |
| `substring(s, start[, length])` | the part of `s` from `start` (negative counts from the end), at most `length` characters (default: to the end). `start` and the end are clamped to the string, so out-of-range positions give a shorter or empty string; a negative `length` is a `type-mismatch` error value. |
| `split(s, sep)` | the list of the parts of `s` between occurrences of `sep` (ordinal case-insensitive; empty parts kept: `split("a,,b", ",")` → `["a", "", "b"]`). An empty `sep` is a `type-mismatch` error value. |
| `trim(s)` | `s` without leading and trailing whitespace (space, tab, LF, CR, vertical tab, form feed). |
| `pad(v, width[, fill])` | the text of `v` (a string, or a number written as `+` concatenation writes it) left-padded with `fill` (a one-character string, default `"0"`) to at least `width` characters (an integer from 0 to 1024): `pad(3, 2)` → `"03"`, `pad("ab", 4, " ")` → `"  ab"`. Text already that long is returned unchanged; a sign is text like any other (`pad(-3, 4)` → `"00-3"`). |

**Vector functions** take **vectors**: a list of numbers, or a struct whose type adapter declares components (§4.2,
§13 "Arithmetic"). They are also methods on the vector (`Position.length()`, `a.distance(b)`):

| Function | Result |
|---|---|
| `length(v)`, `magnitude(v)` | the Euclidean length √(Σ cᵢ²), a number (`len` stays the size of a string, list or map). |
| `normalize(v)` | `v` divided by its length, a value of `v`'s kind (struct type or list); a zero vector stays zero. |
| `distance(a, b)` | `length(a - b)`. |
| `dot(a, b)` | Σ aᵢ·bᵢ, a number. |
| `lerp(a, b, t)` | `a + (b - a) × t` for two vectors or two numbers, a value of `a`'s kind (`t` is not clamped). |

Two vector arguments must have the same width (a struct and a list of as many numbers mix, as in §4.2; two structs must
have the same type). Components are computed as numbers in a fixed order (single precision widened as in §1.1), each
product and sum rounded separately (no fused multiply-add), so every runtime returns the same digits. A null / missing /
error argument is returned unchanged (the first one); any other non-vector argument, or vectors of different widths or
types, is a `type-mismatch` error value naming the function (`length() takes a vector: a list of numbers or a struct
with component-wise arithmetic, got string`).

Numeric functions return `null` / `missing` / an error value unchanged when an argument is one (the first such argument),
and a `type-mismatch` error value for any other non-number argument.

List functions never modify their argument; assign the result (`set Tags = append(Tags, "x")`). A first argument that is
not a list, a non-integral index or an index out of range yields a `type-mismatch` error value.

**String functions** (`replace`, `replace-regex`, `substring`, `split`, `trim`, `pad`) also return the first `null` /
`missing` / error argument unchanged; any other argument of the wrong kind (a non-string text argument, a non-integral
position) yields a `type-mismatch` error value. Positions and lengths count UTF-16 code units, like `len` (a cut
inside a surrogate pair is not portable). They are also methods on the string: `Name.replace("Pillar_", "Column_")`,
`Name.substring(0, 4)`, `Label.trim()`, `Index.pad(3)`. `replace-regex` with a literal pattern that does not compile
fails the query (`invalid-regex`) before it runs; a computed one yields an `invalid-regex` error value plus one warning,
and a match over the regex time limit a `timeout` error value plus one warning. Renaming by pattern:
`… | set Name = replace-regex(Name, " \((\d+)\)$", "") + "_" + pad(replace-regex(Name, "^.*\((\d+)\)$", "$1"), 2)` turns
`Tree (3)` into `Tree_03`.

Collection **methods** (`list.method(args)`), args evaluated per element with `$` = element:

| Method | Result |
|---|---|
| `any([pred])` | `true` if some element's pred is `true` (no pred: non-empty). |
| `all(pred)` | `true` if every element's pred is `true` (empty → `true`). |
| `count([pred])` | number of elements (whose pred is `true`). |
| `sum(e)`, `min(e)`, `max(e)`, `avg(e)` | aggregate of `e` over elements (non-numbers ignored; `min`/`max` also order strings). Empty: `sum` → `0`, others → `null`. |
| `first([pred])` | first element (matching), or `missing`. |
| `keys()`, `values()` | for maps. |

Aggregates (methods and stages) skip `null` and `missing` silently. Any other value they skip — a non-number for
`sum` / `avg`, a value that is not orderable against the others for `min` / `max` (e.g. a bool, an object, or a
number among strings), an error value such as `Mass / 0` — is counted, and the query gets one `type-mismatch`
**warning** per aggregate kind naming how many values were ignored (for a method evaluated per item: in the first item
that ignored any), so `sum Name` reports why its answer is `0`. Values whose member read threw are reported by
`getter-threw` instead.

Methods/functions not in this table are **extensions** (§9).

### 4.4 Map entries

Iterating a map (as a source, in `get`, or in methods) yields entry values with members `key`
and `value` (member lookup is case-insensitive, so `Key` works too), in the map's own iteration
order (runtimes with unordered maps MUST use insertion order or sort entries by key for
determinism). Any other member accessed on an entry is looked up on its value, so
`world.Assets | where Type == "Material"` filters assets directly. Entries encode as `{"key": ..., "value": ...}`. `m[1]` on a map is a key lookup.

### 4.5 Object literals

`{ key: expr, … }` builds a value: an ordered map from string keys to values. Keys are names, strings or `$`-names (`{$type: "PlaneMesh"}` is `{"$type": "PlaneMesh"}`), non-empty and
unique (`syntax-error` / `invalid-plan` otherwise); `{}` is empty. It behaves as a map everywhere (`{a: 1}.a`,
`len({…})`, encoding as a JSON object, equality is unknown). Its purpose is writes: when coerced to a member type
(§8),

* references (§7 "References as text"), then type adapters' coercion (§13) come first;
* a **map** type is built entry by entry (keys coerced to the key type, values to the value type);
* where **any value** is taken (`object`), it stays a map, unless (.NET) `"$type"` is the full name of a public concrete class or struct that is
  data: no host object, no resource (.NET `IDisposable`), not excluded, not of the runtime's own libraries. That type is built as below, also inside the lists and maps of such a value, where references are objects as well and nothing may have failed (.NET), so a shown value (§6 "Results") can be given back;
* an **object or struct** type is constructed and its members assigned: the concrete type is the target type, or the
  type named by the key `"$type"` (short or full name; in .NET also a constructed generic type as schemas write it, `"Pair<int, Vector3>"`)
  among concrete types assignable to the target, which includes
  types the host resolves on demand (§13 "Subtype lookup") (no match or an ambiguous name → `coercion-failed`; a name
  that matches nothing ends with the closest names the lookup accepts by the §10 suggestion rules, e.g. "no concrete
  type named 'BoxMsh' derives from Mesh (did you mean 'BoxMesh'?)"); the type must be constructible (a default/parameterless constructor, a factory
  (below), a constructor whose parameters the keys name ("Constructors", below) or an adapter that coerces object
  literals); every other key must name a writable member of that type or a parameter of that constructor (unknown or
  read-only → `coercion-failed`; a literal also sets what only construction may set, .NET `init` members and the identity member of
  a plain object (§7), which `set` refuses), the host's per-member write policy applies to it exactly as to `set` (`permission-denied`), and
  its value is coerced recursively to the member type and validated like a `set`. Excluded types (§13) are never
  constructed: no value a query gives is made one, whatever kind of type it is (a map, a list, an enum, what a converter makes, also inside a value, where the runtime builds it; a list or map type of an excluded one is excluded as well),
  except by the host's own code, its adapters' coercion (§13) and text coercion (§8). One that is of the type already is passed as it is. `"$type"` finds none but the target by its own name; the refusal of an excluded type ends with the host's advice for it, if any (§13). Every other object or struct type has a **literal kind** (§13 "Literal construction"), which separates
  *having an identity* from *being a live scene object*:
  * **value** — built from the literal. The default for plain data (structs, records, settings objects); a host marks
    value-like engine types the same way, e.g. asset resources that are built fresh and embedded where they are written
    (Godot `Resource`s such as `BoxMesh` or a material: `set Mesh = {$type: "BoxMesh", Size: [1, 2, 1]}`).
  * **instanced** — built as a subobject owned by the object it is written into, its **outer**, e.g. Unreal's instanced
    (`EditInlineNew`) objects such as an input action's triggers and modifiers:
    `set Triggers = [{$type: "InputTriggerHold", HoldTimeThreshold: 0.5}]`. The outer is the object that will own the
    value: for a `set`, the owner of the written member (the nearest enclosing object on the target path, §13; none when the
    path has no object, e.g. a map entry streamed from a map source); for a
    `call` argument, the call's target (the receiver of a source-qualified call); for a value nested in a literal, the
    object that literal builds (a struct or map literal passes its own outer on). The type's factory (§13) receives the
    outer; a literal of an instanced type where there is no outer is `coercion-failed`.
  * **engine** — never built: a scene object (node, game object, actor, component). By default a type with an identity
    or a liveness adapter (§13) is an engine object. A literal written to an engine object is `coercion-failed` ("… is
    an engine object and cannot be built from an object literal; pass an existing one (e.g. ref(…))", the advice after
    the semicolon replaceable by the host per type, e.g. "use unity.find(…) or an asset path") and nothing is
    constructed — the engine creates those objects (a scene object built by its constructor would join the scene even
    on a dry run), so a method that creates one takes plain data (names, positions, a settings struct) instead. This
    check comes before the abstract-type check: a literal for an abstract engine-object type is refused as an engine
    object, not told to add `"$type"`.

  Construction (default constructors and factories) happens while the mutation is planned, so it runs even for a
  dry-run or a vetoed mutation; a value that is not written is discarded (factories therefore create objects nothing
  references until the write, e.g. a transient subobject); overload resolution never constructs anything for
  an overload it does not choose (§8 "Overloads"). Members not
  named keep the type's defaults (numbers `0`, strings `""`, booleans `false`, empty lists/maps, null references) —
  an object literal builds a new value, it does not patch the old one (use member paths for that);
* any other target type → `coercion-failed`.

**Constructors.** In a runtime that can reflect over constructor parameters (others document the gap and use factories),
a literal also builds a *value* type that has no parameterless constructor, or that has members only a constructor can
set: keys are bound to the parameters of a public constructor by name, the value is built, and the remaining keys are
assigned like any member.

* *When.* A type that the rules above build is built exactly as they say: the adapters' coercion, then the factory, then
  the parameterless constructor (every struct has one) win. A constructor with parameters is used only when no factory
  answers and either the type has no public parameterless constructor, or a key names a member that cannot be assigned
  (a get-only property, a readonly field, an identity the host gives) and that some candidate constructor takes. Engine objects
  and abstract types stay refused; *instanced* types are built only by factories and parameterless constructors.
* *Candidates* are the public constructors with at least one parameter, except the copy constructor (one parameter of
  the type itself that corresponds to no member) and constructors with by-reference (`ref`, `out`), pointer or stack-only
  parameters. When exactly one is marked as the JSON constructor (.NET: an attribute named `JsonConstructorAttribute`,
  matched by name; only among these candidates), it is the only candidate. Types that hold resources (.NET: `IDisposable`,
  `IAsyncDisposable`) and classes of the runtime's base library (tuples excepted) have no candidates, because
  constructors run while a mutation is only planned and one such as `FileStream(path, mode)` acts on the outside world;
  nor do delegates (function pointers), writes-through handles (§13) and excluded types (§13).
* *Binding.* A parameter **corresponds** to the member of its name (§3: exact, else the single case-insensitive match).
  A key names the parameter that corresponds to the member it names; a key that names no member names the parameter of
  that name (exact, else the single case-insensitive match). A parameter **cannot be named** when its type is a delegate, a
  native pointer or excluded, when it corresponds to a member the host made read-only (by attribute or adapter) or that
  an adapter defines (that member keeps its own setter and validator and is assigned), when a member of its name (any
  case, of any visibility when it is marked) is hidden from RQL, when several members match its name, or when several
  parameters correspond to the same member and its name is not the exact one.
* *Choice.* A candidate fits when every key names one of its parameters (none twice) or a writable member. Among those that
  fit: the one with the most keys bound to parameters, then the fewest unnamed parameters without a declared default, then
  the fewest parameters. Of candidates that are still equal, the only one whose parameters can take the values (scalars
  and objects by the coercion rules; a list, map or literal by the kind of the parameter's type only) is chosen, otherwise the literal is `coercion-failed` naming the
  equal constructors. When none fits, the message names the first failing key of the candidate that takes the most
  keys ("no parameter or member 'k' on T (did you mean …?)", "member 'm' of T is read-only") and lists the constructors
  and the assignable members.
* *Values.* A parameter not named takes its declared default, else the zero value of its type (0, false, null, an
  all-zero struct); so do `required` members that are not named. A bound value is coerced to the parameter's type. The
  object does not exist yet, so for an object type the value has **no outer** (a struct passes its own outer on).
* *Policy.* The per-member write policy is asked for every bound key before its value is coerced: for the corresponding
  member, or, for a parameter that corresponds to none, for a writable stand-in member with the parameter's name and type.
  A denial is `permission-denied`. What a constructor does with a parameter under another name is the type's
  own code; hosts that must prevent it make the type an engine object.
* A constructor that throws is `coercion-failed` naming the constructor and the exception's message. Overload resolution
  chooses the constructor and checks its arguments like members, running nothing (§8): first with no constructor that binds
  arguments, and only when no overload fits and a literal needed one, again with them, so a call that resolves without them
  always resolves the same way. `describe` and schemas list the candidates of a type built this way as `constructors`, in
  declaration order, unless an adapter's factory builds the type.

## 5. Stages

| Stage | Semantics |
|---|---|
| `where e` | keep items whose `e` is `true`. |
| `select [n=]e ...` | project each item to a row with the listed columns. Column name = alias, or the item's source text. |
| `sort k [asc\|desc], ...` | stable sort. `null`/`missing` last regardless of direction; mixed kinds ordered number < string < bool < other. A key that evaluates to an **error** (a getter that throws, a division by zero, a type mismatch) sorts last like `null`, and the query gets one warning per failing key, with the first error's code, naming the key (its path, or its position for a computed key) and how many items failed (`sort key 1 failed for 3 of 40 item(s) (first: error(div-by-zero)); they sort last` for `sort (Mass / Volume)`), so a key that fails on every item is not mistaken for a sort that kept the order. |
| `first [n]` | first n items (default 1). MUST stop pulling upstream items afterwards (lazy). |
| `skip n` | drop first n. |
| `count` | terminal: number of items. |
| `get e` | replace each item by `e`; `list` results are flattened into separate items; `missing`/`null` dropped. |
| `recurse [via...] [max-depth=N] [include-self=false]` | depth-first pre-order expansion of each item into **itself (depth 0) and** its descendants; `include-self=false` emits descendants only. With `via` members (e.g. `recurse Children`) only those members are followed; without, every **owning** object-valued member and list/map element of objects is followed (runtime member order). Members the descriptor marks as non-owning references (parent links, targets, shared assets) are not followed by generic recursion. Cycle-safe: each object identity is emitted at most once per stage. `max-depth` default 8, hard cap per budget. |
| `distinct [e]` | keep the first item for each distinct value of `e` (default `$`; objects by identity; projected rows by their column values, so `select Tag \| distinct` keeps one row per tag; lists by their elements, like `==` (§4.1), so `distinct Tags` keeps one item per tag list; structs by their type and member values with numbers rounded for display, below; other values by value). It keeps **items**, not the values of `e`: `distinct Tag` returns one whole item per tag; to list the values project first (`select Tag \| distinct`) or count them (`group-by Tag`). |
| `sum/min/max/avg e` | terminal aggregate, same rules as the collection methods (`sum` of nothing → `0`). |
| `group-by e` | replaces the stream by rows `{key, count}` (members `key`, `count`) in order of first appearance of the key; `null`/`missing` keys form one `null` group. Can be followed by `sort count desc`, `where count > 1`, etc. **Group items**: every group row also has the member `items`, the list of the group's items in stream order, so per-group aggregates are collection methods (§4.3): `group-by Category \| select key, count, avg = items.avg(Weight)`, `items.sum(Mass)`, `items.count(Enabled)`, `items.first().Name`. `items` is not a column (not encoded with the row); a key column named `items` takes precedence. Runtimes MAY keep the items only when the plan reads a member named `items`. A member missing on group rows gets a hint that shows `items.avg(…)` with the rows' own key columns (`group-by mat=(…) | select key` → `select mat, count, avg = items.avg(…)`; a missing key column is never offered as the member to aggregate). |
| `group-by [n=]e, [n=]e ...` | several keys, or a named key: one row per distinct **combination** of key values, in order of first appearance, with one column per key — named like `select` columns (alias, or the key's source text: `group-by Folder, $type` → columns `Folder`, `$type`, `count`) — then `count`. Key values compare like `distinct` (lists by their elements: `group-by Tags` merges equal tag lists); `null`/`missing` values group as `null` per column. Keys are separated by commas or whitespace like `select` fields; computed keys need parentheses (`group-by Kind, big=(Mass > 10)`). Column names must be distinct (case-insensitive) and none may be `count` (`syntax-error` / `invalid-plan`). A single key without a name keeps the `{key, count}` form above. |
| `describe` | terminal: schema of the distinct runtime types of the items (members, kinds, writability). A scalar type has kind `scalar`, no members and, in .NET, as `literal` the JSON Schema of the literals it takes, text scalars (§8) with an example. |
| `set p = e, ...` | mutation (§8). |
| `call m(args)` | mutation: invoke an allowlisted method on each item (§8); a call of read-only methods may be followed by read stages over its rows (§8 "Reading call results"). |
| `call q.m(args)` | mutation: invoke the method `m` of the one object the source expression `q` yields, once per item (source-qualified call, §8). |

**Sparse key members** (`group-by`, `distinct`). When a key is a member path (no meta member) that is `missing` on more
of the items than it is present on, but present on at least one, the query gets an `unknown-member` **warning** naming
the counts: "member 'type' exists on 1 of 200 item(s); the other 199 group as null" (`distinct`: "are kept as one"). Its
hint asks "did you mean $type (the meta member)?" when the name is a meta member's name without the `$` (`type`, `ref`, `path`, `index`,
`depth`, any case), and otherwise suggests filtering to the items that have it (`where has(type)`). A polymorphic stream
grouped by a member that only a few item types have thus says so instead of silently putting nearly everything in the
`null` group. The counts cover the items the stage read, and the warning is given once its input is exhausted (a later
`first n` that stops `distinct` early leaves it out). A key missing on every item keeps the ordinary `unknown-member` warning (§10), whose hint also offers the
meta member for such a name.

**Struct keys** (`distinct`, `group-by`). A struct is keyed by its type and the values of its members (the members its
default encoding shows, §6: explicit-only members excluded, and members of the struct's own type — derived values such
as `normalized` or `inverse` — left out; nested structs likewise, two levels deep like encoding; a struct type without
members keys by the runtime's own equality), where every number
is rounded the way numeric tuples are displayed (§13): a single-precision number to 6 significant digits, any other
number to 12, a magnitude below `1e-6` (single) / `1e-9` (other) to `0`, and `-0` to `0`; `NaN` keys like `NaN`. So
values that print alike group together: `select Scale | distinct` keeps one `(1, 1, 1)` although one Scale is
`0.99999994`. Two structs share a key exactly when their members print alike by that rule (a type adapter's display may
differ: members it does not show still count, so adapters hide derived members such as `magnitude` if they vary in the
last digits); this is a key, not a tolerance (rounding
is transitive, a tolerance is not), so near a rounding boundary two values that `==` calls equal (`1.0000049` and
`1.0000051`, printed `1` and `1.00001`) still form two groups. `==` is not rounded: structs compare through their type adapter (numeric tuples within a tolerance, §13), otherwise
member by member with exact numbers (single precision compared as floats, §4.1). Scalars keep exact numeric equality.

Terminal stages (`count`, aggregates, `describe`, `set`, `call`) MUST be last;
otherwise `invalid-plan` ("stage '…' is terminal and must be the last stage"). One exception: a `call` MAY be followed by
**read stages** — `where`, `sort`, `first`, `skip` and `select`, any number in any order, nothing else — over its result
rows. Such a plan is structurally valid (codecs and parsers accept it); whether it runs is decided by the planned calls:
every one must be of a **read-only** method, otherwise the stage fails with that same `invalid-plan` before anything is
called (§8 "Reading call results").

## 6. Output encoding

The result of a query is a `QueryResult` ([schema](query-result.schema.json)):

* `kind: "rows"` — when the stream carries projected rows (`select` / `group-by` not followed by `get`/`recurse`) or a mutation receipt: `columns` +
  `rows` (array of arrays, column order).
* `kind: "items"` — no projection: each item is encoded as a **value** (below), `columns` absent.
* `kind: "scalar"` — `count` and aggregates: `value`.
* `kind: "schema"` — `describe`.

Value encoding (JSON): scalars as JSON; enums as their name string; `null` → JSON `null`;
`missing` → JSON `null` as well (the JSON form is lossy here by design; use `has()` to
distinguish); `error` → `{"$error": "<code>"}`. Objects → **summary** `{"$ref": "...",
"name": "..."}` (`name` only when the type has a display member, default: a string `Name`
member). Objects with **neither** an identity member nor a display member are value-like
(settings blocks, inventory slots) and are encoded **inline** at depth ≤ 1 as an object of their
members, where nested identified objects become summaries and collections become the string
`"<Type>[<count>]"`; structs → object of their public members (nested structs up to depth 2, deeper →
`"…"`); lists → JSON array of encoded values (max `budgets.maxListItems`, default 20, then a
trailing string `"…+N"`); maps → JSON object of encoded values (a key's text is the one it is written by, §8 "Map keys") with the same limit (then `"…": "+N"`). A list or map nested
inside itself (or nested more than 32 levels deep) encodes the repeated (or too deep) occurrence as the string `"…"`.
`N` is the collection's own count when it states one, else the elements are counted within the budgets ("Reading
collections", §10); where that does not reach the end (an endless or too long sequence) the number is unknown and the
marker says so: `"…+?"`, `"…": "+?"`, `"<Type>[?]"`. A collection whose enumeration fails encodes the elements read before
and then `{"$error": "getter-threw"}` (in a map under the key `"…"`), or that error alone when there is none. One encoded
item or cell writes out at most 100 000 collections, structs and objects (nested lists of fresh lists multiply per level; what an adapter asks
to be encoded counts too, at most 32 levels deep); the rest of it is `"…"`. Values that hold text or JSON encode as that content, bounded like any collection (.NET: `JsonElement`,
`JsonDocument`, `JsonNode` as their JSON; `StringBuilder` and memory of characters as text;
`Memory<T>` / `ReadOnlyMemory<T>` as the list of their elements), and their members are explicit-only (§13). A value of the runtime's reflection (a type, method, assembly) encodes as its name and its members are
explicit-only (§13): through it everything loaded is reachable. So is a delegate: its text is what it calls, `"Door.Open"` (`"Door.Open +2"`: and
two more; a lambda is `"Door.Start.lambda"`), never its target. Integers encode exactly (§12).
Numbers: integral values without fraction; floats in shortest round-trip form of the *runtime's
own precision* (a C# `float` 0.1f encodes as `0.1`, not `0.10000000149`; `(float)Math.PI / 2` as `1.5707964`, the
shortest of the 9-digit forms, not `1.57079637`). Non-finite numbers encode as the strings `"NaN"`, `"Infinity"` and
`"-Infinity"`. This JSON form is exact: it is what plans, receipts and hosts may parse back.

**Results.** A host that shows a value as a whole, such as what a tool returned (.NET `RqlEngine.Present`), presents a *result*.
It is encoded as above with these differences, because the agent may have no other way to read the data:

* *Objects.* The **host's own objects** — an identity or liveness adapter covers their type, or an adapter chose its identity
  member (§13) — are summaries wherever they stand when they have an identity member, and deeper than 3 levels. One whose identity
  only an adapter gives, and that `ref()` gives back, is a summary where it is part of another value, so that the value can be given back; on
  its own, as an element of a top-level list and inside another object of the host's it shows its `$ref` before its members. The others
  show their members, within the limits of a query (what they hold can be queried). Every other object shows its members, the
  top-level one (and each element of a top-level list) always. A *nested* object with an identity member (`Id`, `[RqlId]`) is a summary only when `ref()` of its
  `$ref` gives back that very object; otherwise the summary would be all that is left of it. A top-level one that `ref()` gives
  back shows its `$ref` before its members. The search (the host's lookup, or one walk of the sources per result) has a tenth of `timeoutMs`, which is not taken from
  reading the result; what was not found by then shows its members.
* *Types.* A value whose type is not the one its place declares (a member, what the host says a method returns, an element or entry of the list or map
  *it* declares: an interface, a base class, any value) shows `"$type"` before its members: the name a literal (§4.5) names it by there, the short one where
  it is unique among the subtypes of the place's type, else the full one; the full one where the place takes any value. Not the
  host's objects, types that are not public, resources, excluded types and those of the runtime's own libraries, which such a literal does not build.
* *Size.* A result is bounded by its size, not by its shape: up to a budget (.NET `EngineDefaults.MaxFullResultBytes`, 16 384) lists
  and maps show all their elements and structs, objects and collections nest up to 32 levels. A result that passes it has the
  limits of a query's values throughout (`maxListItems`, structs to depth 2) and objects and their collections to depth 3 (deeper:
  a summary, `"<Type>[<count>]"`, with `?` for a count the collection does not state); `maxOutputBytes` drops whole items as for
  a query, no item is longer than a value may be (below; at least the budget above), and what would be written past four times
  `maxOutputBytes` for one item is `"…"`.
* *Repetition.* An object inside itself, and every object after the first 2 000 of one item, is a summary, so objects that refer to
  each other do not multiply.

**Size of a value.** One value — an item, a cell, a scalar, a presented item — is at most `maxValueBytes` long (UTF-8 bytes of its
compact JSON; a host setting, default 32 768 and never more than the host's `maxOutputBytes`; a request's `budgets.maxOutputBytes`
replaces it; at least 1 024). The cells of a first row, which is always returned, share `maxOutputBytes` (at least 32 each). A longer value is shortened:

* an object, a struct or a map keeps its members: those that are small are whole, the others share the room that is left, so a large one
  hides no other. Members that have no room for their name and 32 bytes (a `$ref`: for all of it) are left out: `"…": "+N"`;
* a list keeps its first elements, the first that does not fit has the room that is left (from 256 bytes on): `"…+N"`;
* a text keeps its beginning: `"abc…+N"`, N in the units of `substring`;
* a number that does not fit is `"…"`: a part of a number is another number. Keys and references are never shortened.

N counts what is missing altogether, whatever limit left it out (`?`: not known; a collection whose enumeration failed keeps its
error). A text of the host's that is exactly such a marker reads as one; a map's own key `"…"` gives way to it and is counted. The result gets one `output-truncated` warning that names
the first places as paths and how to read the rest; `truncated` and `total` are about rows and items and stay as they are.

**Display numbers.** Text meant for agents and people (the compact `table` encoding of the tool layer,
`docs/agent-tool-contract.md`) prints the number: with 15 significant digits where those are the number (`1.50` prints `1.5`), else with all
it has, so a literal copied from the text is that number (a computed `0.1 + 0.2` is `0.30000000000000004`); integral values
print without fraction and non-finite values as `NaN` / `Infinity` / `-Infinity`. Numeric tuple text written by type adapters follows §13.

`unchanged` (`set` receipts only): the number of no-op assignments left out of the rows (§8).

`total` is the number of items/rows the pipeline produced; when it exceeds `budgets.maxRows`
(default 50) only that many are returned and `truncated: true`. A host value presented as items (.NET `RqlEngine.Present`)
whose end was not reached has no `total`: it is `truncated` with a warning (`output-truncated`, or `getter-threw` when its
enumeration failed) saying how many items were read; the tool layer's header says "N of an unknown total".

**Agent text.** What the compact text shows of a value with parts (`{…}`, `[…]`) is a value (§11 "Values"): given back it means the same, or it
is refused with a reason; never another value. A text inside it is quoted exactly when it would not read back as that text without quotes: it
reads back when it is a name that is no keyword (in any letter case), or a `$name` (texts that read as a number, `NaN` and `Infinity` too, are
quoted as well). A key is quoted unless it is a name. An object is its reference (§7 "References as text"). What was left out stays without
quotes and is refused: `…`, `…+3`, `error(getter-threw)`; a shortened text is its beginning and the marker, `"red dust"…+12`. A text on its own (a
cell, an item, a scalar) is written as it is: it has no bounds to be read by, and who gives it gives that text.

Runtimes MAY offer additional encodings at the tool layer (e.g. the compact text `table`
format used for agents, see `docs/agent-tool-contract.md`); the JSON form above is the
conformance form.

## 7. References and identity

* `ref()` resolves the exact text first, so ids may contain spaces and parentheses (asset paths such as
  `"Material#Assets/My Mats/Red (1).mat"`). An exact match is final (a destroyed exact match is `stale-ref`). Only when
  nothing matches exactly does it tolerate copied display forms: anything from the first whitespace or `(` on is then
  ignored (`"Enemy#12(Goblin_0012)"` resolves `Enemy#12`).
* `$ref` = `"<Type>#<id>"` where `<id>` is a stable id from the runtime's identity provider
  (e.g. a declared `Id` member). Objects without a stable id get a session handle id
  `"<Type>@<n>"`, valid for the lifetime of the runtime session.
* `ref("...")` resolves a reference. If the object no longer exists (destroyed/collected/removed
  from every registered source) → `error(stale-ref)` and diagnostic `stale-ref`. Runtimes with
  explicit destruction (Unity/Unreal) MUST check liveness, not just a cached pointer.
* A `ref()` text that is not a reference (no `Type#id` / `Type@n` form, typically an object name) is `stale-ref` too;
  its hint says that `ref()` takes a `$ref`, not a name, and how to find the object by name — the host's finder when
  the host names one (e.g. `unity.find("Floor")`), otherwise a `where Name == "…"` query.
* **References as text.** An object is shown as `Enemy#12(Goblin)` (its `$ref` and its name), `Enemy#12` or, as JSON,
  `{"$ref": "Enemy#12", "name": "Goblin"}`, and is taken in the same forms:
  * inside a value (§11 "Values") `Enemy#12(Goblin)` without quotes is `ref("Enemy#12")`. The id ends at whitespace, quotes, `( ) { } [ ] , ; |`; the name
    ends at the parenthesis that closes the first one and is followed by `,` `}` `]` `)` or the end, or is a string. Writers show such a
    name as a string, and a reference that this does not read (an id with spaces) as its literal `{$ref:"…",name:…}`;
  * where an object with identity, or a type with a coercing adapter (a reference type of the host), is expected (§8), a text that is a `$ref`, with or without the name, is that
    object, before any adapter reads the text. The whole text is the reference, else what is before the name in parentheses it ends with; unlike for `ref()`, nothing else is left out. One that does not resolve is `coercion-failed`, never another reading of the text, when it has the name or some type of the
    host's objects (or of the target) is called so; else it is a text as any other (`"Enemy#2"` may be a name). .NET also refuses a text that is a reference written as an expression once more (`"ref(\"Enemy#12\")"`) and, where an
    object of the host's or an adapter's type is expected, a `$ref` that is no reference (`{$ref: "Lamp"}`);
  * an object literal with a `$ref` of that form is that object for any target but a map, JSON, a struct, a type or member that a converter reads (§13) and a type with a member `$ref`: it resolves or is
    `coercion-failed` (where any value is taken, only when some type of the host's objects is called so: else it is a map). Its other keys are what the result showed beside: `name` alone only says which object it is, as in the text; else they are the object's members with their current
    values; one that says something else is `coercion-failed` (such a literal changes nothing; `set` does).
* Object identity (for cycles, `distinct`, `==`) is reference identity in the owning runtime.
* The identity member that backs `$ref` is always read-only to `set` (`readonly-member`). A literal builds a new object, which has
  no reference yet: it may set the member where it could be written, except when an adapter chose it or the type has an
  identity or liveness adapter.

## 8. Mutations

Mutations are disabled unless the caller's policy enables them (`permission-denied` otherwise).
A request that asks for mutation (`options.allowMutation`) must end in a `set` or `call` stage (or in read stages after a
`call`, below); otherwise it is refused with `invalid-plan` before anything runs (the mutation tool never doubles as a query tool, and a forgotten
`set` is reported instead of silently returning rows).

* **Empty through a typo**: when no item reaches the `set` / `call` stage, every `unknown-member` warning of a member
  read that was **tested on items and missed on all of them** becomes an `unknown-member` **error** (its message adds
  that nothing was changed), provided **no known type declares** the name — no type statically reachable from the
  sources (the types the sources have produced so far while queries read them, plus the type a host declares for a
  source when it registers it: a source that is null right now, such as an empty selection, keeps the types it had, so
  runtimes MAY cache the names by those types; computing known names, and every other warning or hint that needs them,
  **never evaluates a source the query does not name** — a source getter may walk a whole scene — so a source that no
  query has read yet contributes only its declared type; the query's own source, when its stream never pulled it
  (`… | first 0`), is read once for its type), no target type of a registered type adapter (§13;
  its adapter-defined members included), no `select` / `group-by` column and nothing the host's known-member hook
  accepts:
  `objects | where name == "X" | get transfrom | set position = …` fails instead of reporting "0 changes". These stay
  warnings with an empty receipt: a name some known type declares, so a polymorphic stream whose items happen not to
  have the member (`components | where intensity > 1 | set …` with no light among them) is a legitimate empty change;
  a read inside `has(…)` (the guard's answer); misses on objects whose type the runtime does not declare (dynamic
  objects whose members it learns per instance); and names never evaluated (§10), because a filter that matched
  nothing leaves the later stages unevaluated. Hosts whose type knowledge is wider than static reachability (every
  component type of an engine, items from function sources or `ref()`) SHOULD supply a **known-member hook**
  (name → bool); it also silences the static "not evaluated" warning (§10) for those names.
* Targets must be objects with identity; value-type or scalar items (e.g. from `get Transform.Position`)
  are rejected with `invalid-plan` because a change to a copy would be lost.
* Writing through value types requires every value-type parent member on the path to be writable and
  allowed by policy, since the modified copy is written back into it.
* **Changes that would be lost.** A getter may make what it returns anew on each read (`Sprite.vertices`, a property that
  builds a list). A change in it is lost unless it is assigned back: a struct and a copy-on-read member are (§13). For any other
  one the runtime reads the way to the changed object or collection again while the `set` is planned. The same one: it is
  written. Another one:
  * a new array, list or map (.NET `List<T>`, `Dictionary<K,V>`; TypeScript also a plain object; C++ a list or map that is no view of the host's) keeps its items
    itself, so the write is refused before anything is written, on dry runs too: `readonly-member`, naming the member, with the
    hint to set the whole value when that member is writable;
  * another object may be a copy or a handle to live state (a view, a wrapper). The write is made, and the member is read on the
    object that was written and once more from the target. When the first has a value that the second does not see, and the
    second still has the old one (or another one on each read), the `set` fails with `coercion-failed` and is rolled back. A value
    that the setter declined or changed is no loss (both see it), nor is one that another item of a list has now (the write
    changed the order). A dry run accepts such a write.

  A host's virtual map is never taken for a copy; a write-only member of a new object is written unchecked, and a getter that
  fails when it is read again says nothing. The items of the stream are not checked: a `set` on objects that a getter made for
  the stream changes those objects.
* A request's `maxMutationTargets` (in any request that passes it, read-only ones included) must be an integer from 1 to
  the host's hard ceiling (target limit, below). A value outside that range (`0`, `1001` with the default ceiling) is refused with `invalid-value` before anything runs, naming
  the limit argument (§10) and the range — never clamped, so a caller never believes it raised the limit when it did not.
* `set p = e`: for each item, evaluate `e` against the item, coerce to the member type of `p`
  (number→integral only if integral and in range, number→floating-point only if the result is finite or the number was not; string→enum by enum name resolution, below; an integer→enum, its underlying value, with or without an entry (a converter of the enum decides instead, §13); null only for nullable /
  reference types and structs whose adapter makes one of it; a list → list/array type, element by element with the element coercion and validation of a list
  literal: list literals, computed lists and any other list value (a host array or collection, another member's list;
  never a string, a map or an enumerable object, §1.1; a value that is no list is never filled from one); text → a **text scalar** in the form
  it is encoded (.NET: `DateTime` / `DateTimeOffset` in ISO 8601 only, the latter with its offset, `DateOnly` as `yyyy-MM-dd`,
  `TimeOnly` as `HH:mm[:ss[.fffffff]]`, `TimeSpan` as `[d.]hh:mm:ss[.fffffff]`, `Guid`, `Uri`, `Version`; also as map keys
  and in text), and an integer's digits → an integer type wider than 64 bits; any literal → a JSON type (.NET `JsonElement`,
  `JsonNode`, `JsonDocument`; null is JSON null for `JsonElement`), text → `StringBuilder` / memory of characters, a list → memory of its elements; object literal → map / constructed object, §4.5), then write. A destroyed object or handle (§13) that a host's function,
  variable or literal hands over converts as null, and so is refused where null is no value (a collection of the host's own is
  passed as it is, destroyed elements included); in a value that a host evaluates on its own (a tool's argument, .NET
  `TryEvaluateValue`) it is refused, for `null` is another value. Writing through value types
  (`Transform.Position.x = 1`) MUST write back the modified copy to every enclosing value-type
  member up to the first reference object. Target member must be writable and allowed by
  policy (`readonly-member`, `permission-denied`); a member that only construction may set (.NET `init`, of structs and classes)
  is `readonly-member`, also where a changed copy would have to be written back through it, and `describe` marks it
  `"initOnly": true`. A member the host **denies** (marked read-only by an attribute, a registration or an adapter, or refused by the per-member
  write policy) is not changed in part either: a path through it to what its value holds — an element, an entry, a member of a struct, and what lists,
  maps and structs in it hold, up to the first object — is refused like the member itself (`readonly-member`, `permission-denied`; `set L[0]`,
  `set M["k"]`, an entry that `get M` streams). A member that only cannot be assigned (a get-only collection) is changed in part as before,
  and an object that a denied member names is another object. An item that is itself a list, a map,
  an entry without a path or a part of one (`o.M`, `get Maps`, `get S | get M`, a computed `get`, `recurse`) does not say what holds it: the `set` is refused when a
  member that is denied on any type met so far, and may hold parts, is named where the stream is read from (the source's path, `get`, `select`, `group-by`, `recurse`, host stages' arguments;
  `recurse` without members and a computed index name every one). Another member that shows the same collection is not looked for. An indexed target (`set Tags[1] = "x"`) replaces an existing
  element; an index out of range is `invalid-plan`, with a hint to assign the whole list instead
  (`set Tags = append(Tags, "x")`, `insert(…)` or a list literal).
* `call m(args)`: only methods allowlisted by the runtime policy; arguments coerced as above. A method MAY declare a
  **validator** (target, coerced arguments → rejection reason or none; .NET: the `validate` of an adapter method, or a
  public companion `string Validate<Name>(same parameters)` next to an `[RqlCallable]` method). Every target's call is
  resolved, coerced and validated before the first call — on dry runs too, so a dry run reports a call that would be
  refused — and a rejection fails the stage with `invalid-value` (naming the method, the target and the reason) with
  nothing called. Methods without a validator behave as before. A method that throws stops the stage with error
  `call-threw` (naming the method and the exception); calls completed before it are not rolled back (calls cannot be
  undone generically: hosts make them safe through validators and batch validation, below).
* **Overloads**: a method may have several overloads (same name). For each target the arguments are bound to the
  overloads in order of parameter count (fewest first), then declaration order:
  1. **Positionally**: an overload fits by arity when it has at least as many parameters as there are arguments and
     every parameter past them has a default. Each arity-fitting overload in turn is first **checked without side
     effects**: every argument is tested for convertibility to its parameter type by the coercion rules (object
     literals are checked against the type's constructibility, members, writability and policy, recursively) with
     **nothing constructed, assigned or validated** — so an overload that is not chosen never runs a constructor, a
     setter or a member validator, even on a dry run. If the check passes, the overload's arguments are coerced for
     real (constructing plain-data literals, running member validators) and, when that succeeds, it is chosen;
     otherwise the next overload is tried. Type adapters' coercion and the host's text coercion are conversions and
     answer during the check too (an adapter's nested coercions run as in a real coercion), so they must be free of
     side effects. A host write-policy denial met while checking an overload does not stop the search: it is the
     stage's error (`permission-denied`, naming the argument) only when no overload is chosen.
  2. **By name**: when there is exactly **one** argument, it is an object literal, and no overload took it in step 1,
     the literal's keys name parameters: each key binds the parameter of that name (exact, else the only ASCII
     case-insensitive match), parameters not named take their defaults. An overload is a candidate when every key
     names one of its parameters and every parameter without a default is named; candidates are checked and coerced
     as in step 1. So `call editor.CreateObject({name: "X", primitive: "Cube", position: [1, 2, 3]})` calls
     `CreateObject(string name, string primitive = "Empty", Vector3 position = default, …)` without positional
     placeholders, and `range(0, 300) | call editor.CreateObject({name: "Tile" + $, position: […]})` creates in bulk
     with no extra overload. An overload that takes the literal itself (one object, struct or map parameter) wins over
     binding by name; a literal next to other arguments is never bound by name.

  Conversions that were added later choose later, so a call that resolved without them always resolves the same way: both steps
  first run without constructors that bind arguments (§4.5 "Constructors"), conversions of text to text scalars (map keys too) and
  to numbers wider than 64 bits; when no overload fits and a value needed one of them, they run again with them; and then, when a
  value needed one, with converters (§13 "Serializer attributes"), JSON, text buffers and memory, numbers of enums without an entry
  and the keys of other types (booleans, characters, half floats, nullables, structs, objects; "Map keys" below). The same order
  decides between equal constructors (§4.5).

  Validators, batch validation, the before-write hook, receipts (`method` is the chosen overload's signature) and
  dry runs are the same whichever way the arguments were bound. When no overload fits, the stage fails with
  `coercion-failed` naming the **best-matching** overload's reason: among overloads whose arity fits (or that
  were bound by name), the one with the most arguments that convert (for binding by name: the keys that name a
  parameter, a key whose name is close to a parameter's counted as naming it: close by the §10 suggestion rules, or
  close to one word of a camelCase / snake_case parameter name, `klass` → `className`), then the one whose
  failure is deepest inside a value (a misspelt member inside an object literal is closer than a literal the parameter
  type cannot take at all), so `call godot.CreateNode({klass: "Mesh"})` reports "no parameter 'klass' (did you mean
  'className'?)" rather than an options overload's "no member 'klass'";
  an overload that passed the check and failed only in
  the real coercion is the closest. When several overloads come equally close, each one's reason is listed after its
  signature (`no overload fits: Sig1: …; Sig2: …`). Binding by name reports `no parameter 'k'` (with the closest name
  and the parameter list) or `missing parameter 'p'`. When no overload's arity fits, the message names the argument
  counts each overload accepts (`expects 2 or 1 to 3 argument(s), got 4`). The hint lists every signature, as before.
* **Scope of values and arguments**: a `set` value and a `call` argument are evaluated per target with `$` = the
  target, and `$index`, `$path` and `$depth` are the target's as it entered the stage: `$index` is its position in the
  stream entering `set` / `call` (null and destroyed items, which are skipped, keep their positions), so
  `nodes | where class == "RigidBody3D" | set Position.X = $index * 2` spreads the matches 0, 2, 4, …. `$count` is the
  number of items in that stream, so `selection | set position = [r * cos(2 * pi() * $index / $count), y, r *
  sin(2 * pi() * $index / $count)]` lays the selection out on a circle (§3).
* **Source-qualified call** `call q.m(args)`: `q` is a source expression (§2: a registered source, `ref(…)` or a host
  function, each with optional navigation, such as `editor`, `world.Scenes[0]` or
  `unreal.asset("/Game/BP").EventGraph`), evaluated **once**, after the mutation
  policy check (a read request is `permission-denied` without evaluating it) and before any item is read; it must yield exactly one object with identity, the **receiver**. Its method `m` runs **once per stream item**,
  and the item is only the scope of the arguments: `$`, `$index`, `$path` and `$depth` in them are the item's, and an
  item may be any value — a number from `range`, a list entry, a string, a projected row, a map entry or an object
  (null and destroyed items are skipped as above). So `range(0, 300) | call editor.CreateObject("Cube", {position:
  [($ % 15) * 2, 0, floor($ / 15) * 2]})` creates 300 objects in one call. Everything else is the unqualified `call`'s:
  the allowlist, coercion and overloads, per-invocation validators and batch validation (records name the receiver as
  target; every invocation is resolved, coerced and validated before the first, on dry runs too), the host's
  before-write hook receiving all invocations at once (one undo step), `call-threw` stopping the stage with the earlier
  invocations completed, and the target limit, which counts **invocations** (items reaching the stage; on
  `mutation-limit` the message counts items, not objects). The receiver's method is resolved before the stream is read,
  so a misspelt method fails (`unknown-function`) even when no item arrives. A receiver that is not one object fails
  before anything runs: a list or map → `invalid-plan` (its hint shows `q | call m(…)` for calling every element), null
  or destroyed → `invalid-plan`, a struct or scalar → `invalid-plan`, an error value (e.g. `stale-ref`) → that code, and
  a name that is not a source → `unknown-source` whose hint shows `… | get Member | call m(…)` for a method of each
  item's member. Messages about one invocation name the receiver and the item's position (`for item 3`).
* **Reading call results**: a `call` followed by read stages (`where`, `sort`, `first`, `skip`, `select`, §5) runs only when
  every planned call — each target's chosen overload — is of a method the host marked **read-only**: its promise that the
  method changes nothing (a measurement or a lookup, such as the ground height at a point). .NET:
  `[RqlCallable(ReadOnly = true)]`, `CallableMethod.ReadOnly`, adapters' `ReadOnlyMethods(names)`; TypeScript: a method
  spec's `readOnly`, adapters' `readOnlyMethods(…names)`; C++: `MethodDescriptor::read_only`, `ClassBuilder::read_only_method()`,
  adapters' `read_only_methods(names)`. The check comes after every call is resolved, coerced and validated and before
  the batch validation, the host hooks and the first call, on dry runs too: one planned call that is not read-only fails
  the stage with the terminal-stage `invalid-plan` (its hint names that method and target), nothing called. A stream
  that reaches the stage with no item plans no call and passes. Everything else is the `call`'s own: the mutation policy
  (the request must still be a mutation request; a host MAY grant one to a query whose planned calls are all read-only),
  the target limit, validators, batch validation and hooks. The read stages then see one item per invocation: a
  **row** with the receipt's columns `$ref`, `method` and `result` (below), where `result` is the method's **live**
  return value, so `sort result.Height desc` and `select h = result.Height` navigate it like any member (§3). The result
  is `kind: "rows"` with the columns of the last `select` (else `$ref`, `method`, `result`, also when no row is left),
  `total` counts the rows after the read stages, and it is not a receipt (no receipt shortening, §8, §10); `dryRun` is
  set on a dry run, where `result` is `"(dry-run)"`. So `range(0, 961) | call landscape.Surface(unreal.find("Island"),
  [($ % 31) * 100, floor($ / 31) * 100, 0]) | sort result.Height desc | first 1` finds the highest of 961 sampled points
  in one request. The empty-mutation rule (unknown members made errors, above) applies only to a plan that ends with
  the `set` / `call`.
* **Calls on items that are not objects**: an unqualified `call` whose items are numbers, strings or other value copies
  is `invalid-plan` (targets must be objects); its hint shows the source-qualified form, naming the sources whose
  object has the method (`… | call editor.CreateObject(… $ …)`).
* **Map entries as targets**: a `set` target that is a map entry streamed from a map (`… | get Rows | where
  Value.IsElite | set Value.Health = Value.Health * 1.1`) writes through that map: `Value.p` (and a bare `p`, which reads
  through to the value like member access, §4.4) is the path `[key].p` on the map, and `Value` alone replaces the
  entry's value. When `get` read the map by a plain path (members, `[i]`, `["k"]`), the write is the ordinary `set` of
  `path[key].p` on the item `get` read it from (`Rows["Orc"].Health`); entries of a map read from an entry continue
  that entry's path (`… | get Index | get Value.Props | set Value = 1` writes `Index["a"].Props["hp"]`). Everything
  else follows from that path — coercion to the map's value type, struct values and copy-on-read members written back,
  validation of virtual-map entries, read-only maps refused (`readonly-member`), owners for host hooks, rollback, dry
  runs, budgets. Otherwise (a map source, a computed `get` expression, `recurse`) the write starts at the map itself and
  the item `get` read it from, when there is one, is the owner unless an object inside the value is; a map that is a
  copy (built by a getter) then does not keep the change. `Key` cannot be set (`readonly-member`). Receipts carry one
  row per entry: `$ref` is the owner of the change (the nearest enclosing object, §13) and `member` the written path.
  `call` on entries is `invalid-plan` (call the values: `… | get Value | call …`).
* **Enum name resolution**: a string meets an enum type (a write coercion, a map key, a comparison) and is resolved
  to one entry. Leading and trailing spaces are ignored; integer text is the underlying value, in the range of the underlying type (a value without an entry too: results show it as that
  number); a runtime whose enums support flags MAY accept a comma-separated
  list of names, each resolved by these rules. Otherwise the first step that finds a candidate decides:
  1. an entry name equal to the text (ordinal, case-sensitive), or a host alias equal to it;
  2. when the text is qualified — `Type::Name`, or `Type.Name` when it has no `::` — the steps 1, 3 and 4 run on the
     part after the last separator (`"EWidgetSpace::World"` → `World`, `"NodeKind.gamma"` → `Gamma`). The qualifier is
     not checked against the type's name: hosts name types differently from the source code agents copy from
     (`EWidgetSpace` / `WidgetSpace`), and the entry must exist in the target type anyway;
  3. entry names and host aliases equal to the text ignoring case;
  4. entry names without their **entry prefix** (the text up to and including the first `_`, when both that part and
     the rest are non-empty) equal to the text ignoring case: `"Fill"` → `HAlign_Fill`.

  Candidates are counted as distinct entries (an alias and its entry are one). One candidate is the result; several
  stop the resolution as **ambiguous**: a write fails with `coercion-failed` listing the candidates
  (`"Fill" is ambiguous for EAlign: HAlign_Fill, VAlign_Fill`), a comparison is not equal. No candidate is
  `coercion-failed` listing the entry names (comparison: not equal). Exact matches thus always win over the lenient
  steps, and a lenient step never picks between two entries. **Host aliases**: a host MAY declare alias names for
  enum entries (an engine's display names, `"Fill"` for `HAlign_Fill`); they take part in steps 1 to 3 like entry
  names (not in step 4), encoding still uses the entry name.
* **Map keys** have one text (except for classes with a `ToString` of their own, below): the one results show (§6, and `$path`) is
  the one a literal and a path name the key by. A path finds it among the map's keys and builds nothing.
  Scalars have their own text (`"true"`, `"1.5"`, enum names, the text scalars' forms; an integer key takes no fraction). A value whose type adapter encodes it
  as text or a number has that (`"(1, 2, 3)"`), read back by the adapters' coercion; a key of another struct its members as
  JSON (`"{\"X\":1,\"Y\":2}"`), read back as an object literal (objects in it are their `$ref`,
  and one longer than a whole result, §6, is shortened like a query's value, which names no new key); an object its `$ref`, which resolves to that object. In .NET a class
  with its own `ToString` and neither identity nor adapter is shown by that text, which names no key. A host's text coercion (below)
  reads keys too. A text that is none of these is `coercion-failed` (`invalid key '…'`).
* **Host text coercion**: a host MAY register a text coercion that converts a string written to a struct or object
  type that no type adapter coerces (an engine's own text form, `"(Minimum=(X=0.5,Y=0),Maximum=(X=0.5,Y=0))"`). It
  runs after the adapters and before the built-in rules, on every write coercion (`set`, `call` arguments, object
  literal members); declining leaves the built-in rules, a refusal is `coercion-failed` with its reason.
* **Batch validation**: a host MAY register a batch validator that receives every planned change of the stage at
  once (`set`: target, owner, member, old and coerced new value; `call`: target, method and coerced arguments) after
  every target passed its own checks and before the first write or call — **on dry runs too**. A reason it returns
  (or an exception it throws) refuses the whole stage with `invalid-value` (naming the reason), nothing written or
  called. It serves rules that span targets: two calls saving to the same file, a component whose dependency is
  removed by the same `call`. Per-target validators (§13) still run first.
* **All-or-nothing**: every target and assignment is resolved and coerced before any write. If
  more than `budgets.maxMutationTargets` items reach the stage → `mutation-limit`,
  nothing written. If a write fails midway the runtime MUST restore already-written values. **Write-only members** (§3) have
  no old value to restore: their assignments are written after all others of the stage (in their own order), so whatever
  fails among the others leaves them alone, and when one of them fails the others are restored and the error names the
  write-only members that could not be. A `set` that also assigns what a write-only member is reached through (`set A.W = 1,
  A = B`) is `invalid-plan`: the order the query means would be lost. So is one that assigns a part of what it assigned before (`set A = B, A.X = 1`,
  however the place is written): the part was checked on the old value, and what is put back would reach the new one; the parts of a struct
  (`set Pos = (1, 2, 3), Pos.x = 5`) are no such parts. A write that reaches another object than the planned one, because an earlier write changed what a
  getter returns, is checked again on that object before it is made. Once every write is made the change is reported as made: what cannot
  be shown or compared in time is an error in its cell or a listed change, never a failed query (.NET). Write-only members are not partially writable (`set W.x = …` is `writeonly-member`: assign the
  whole value).
* **Target limit**: the limit guards the *breadth* of a change — a filter that is wider than intended (a forgotten
  `where`, a name that matches more than expected) — not its correctness: resolution, coercion, validation, batch
  validation, the host's before-write hook (e.g. one undo step for the whole stage), rollback on failure and dry runs
  apply to a change of any size. Its default is the host's (`MaxTargets`, 20 unless the host sets it): hosts that
  record the whole change as one undoable step (editors) SHOULD use a larger default (e.g. 200); hosts without undo
  keep a small one. A request MAY raise it through `budgets.maxMutationTargets` up to the host's ceiling (`HardMaxTargets`,
  default 1000), which bounds the cost of one stage (planning, receipts, undo memory); raising it is always an explicit
  per-request decision, and whether a host's callers can raise it is independent of whether they can pass the other
  budgets (§10). On `mutation-limit` the runtime keeps counting the items that reach the stage, up to the ceiling (the
  earlier stages run for them as usual; null and destroyed items are skipped as targets are; the stage itself checks
  and evaluates nothing for the extra items), so the message states how many items matched (`160 objects matched
  'set', more than the limit of 20`) or that more than the ceiling did. A budget error (`budget-exceeded`, `timeout`)
  while counting is reported instead of `mutation-limit`: it is what the caller must fix first. A limit argument or
  hint override the host sets to an empty text counts as unset.
* **Dry-run** (`options.dryRun`) computes and returns the receipt without writing.
* Receipt: `kind: "rows"`, columns `["$ref", "member", "old", "new"]` (`call`: `["$ref", "method", "result"]`, one row per
  invocation; `$ref` is the target's, and for a source-qualified call the `$ref` of the returned object when the method
  returned an object with identity — the created object — otherwise the receiver's; on a dry run the result is
  `"(dry-run)"` and `$ref` the target's / receiver's). A `set`
  receipt lists only the assignments that changed the value: one whose planned (coerced) value **and** read-back `new`
  (below; the planned value on a dry run) both equal its `old` by `==` (§4.1) is a **no-op** — a write the host refused or
  clamped back to the old value is not, it stays listed so the caller sees that it did not take; a no-op is still
  written (setters and host hooks see it) and omitted from `rows`, and the result's `unchanged` field counts the omitted assignments (absent when none), so
  `set y = (y < 0 ? 0.5 : y)` over 40 items reports the 4 that changed plus `unchanged: 36`. A receipt with no rows but
  `unchanged > 0` is not an empty mutation (the typo rule above does not apply). The row of a write-only member has the
  text `"(write-only)"` as `old` and the planned value as `new` (nothing is read back), and is never a no-op; in the host's
  records the old value is null and marked unknown (.NET `MutationRecord.OldKnown`), since writing it back cannot undo the change.
  After the writes, `new` is the value **read back** from each written member, i.e. what the host actually stored (a
  setter or the host may clamp, normalise or ignore a value: `set mass = -1` can report `1E-07`, an unknown tag can
  keep the old one). On a dry run nothing is written and `new` is the planned (coerced) value. If the read-back fails,
  `new` is the planned value and the query gets a `getter-threw` warning. Host committed hooks (§13) receive the
  read-back values too. The JSON receipt lists every row unless the output byte budget (§10) cuts it; a receipt is
  then shortened, never the change, and its `output-truncated` hint says that every change was made (on a dry run:
  checked) instead of suggesting `skip` / `first` paging, which would repeat the mutation. The tool layer's compact text
  MAY shorten a long receipt (a method every row shares printed once, a `$ref` that repeats the result's reference left out, only the
  first rows listed with a count of the rest, `docs/agent-tool-contract.md`).

## 9. Extensions

Hosts register **sources**, **functions** (`ns.fn(args)`), **methods**, **stages** (`ns.stage args`)
and **type descriptors**. Names of non-core extensions MUST be namespaced (`unity.`, `unreal.`,
`myapp.`). The parser accepts unknown names structurally; binding fails with `unknown-stage`/
`unknown-function` if no extension is registered. In expressions `ns.fn(x)` parses as method `fn`
on path `ns`; when the path is a bare dotted identifier chain that matches a registered function
namespace, the binder treats it as the function `ns.fn`. An extension function that throws evaluates to
`error(function-threw)` for that call, and the query gets one `function-threw` warning naming the function and the
exception (a getter that throws is `getter-threw`, a `call`ed method `call-threw`).

## 10. Budgets and errors

Budgets (request-level, all optional, runtime may clamp to its own hard caps):

| Budget | Default | On exceed |
|---|---|---|
| `maxVisited` (items, recursion nodes and collection-method elements touched) | 1 000 000 | `budget-exceeded` (error, partial results discarded) |
| `maxRows` (returned rows/items) | 50 | truncation (`truncated: true`), not an error |
| `maxListItems` (per encoded list) | 20 | truncation marker |
| `maxDepth` (recurse cap) | 16 | clamp + warning |
| `timeoutMs` | 2 000 | `timeout` |
| `maxOutputBytes` | 65 536 | truncation of rows + warning `output-truncated`; also the size of one value when a request gives it (§6 "Size of a value", host default 32 768) |
| `maxMutationTargets` | the host's (20 unless set, §8) | `mutation-limit` |

**Reading collections.** Every collection a query reads — a source, a nested list or map, a collection method's argument,
a comparison, a key, an index, a list being written, the fallback search of `ref()`, the output — is bounded; a lazy
sequence may be endless.

* *Evaluation* fails with `budget-exceeded` after `maxVisited` elements of one collection (a stream reports its own
  `maxVisited`), and with `timeout` when reading takes longer than the query may: an answer from a part of a collection
  would be wrong. Collections of the runtime's own library that are stored and read without running host code (arrays,
  .NET `List<T>` / `HashSet<T>` / `Dictionary<K, V>`, JavaScript `Set` / `Map`) are finite: they are not counted, only timed
  where they nest. What needs a part only reads that part (`first`, `[0]`, `any`, `contains`, `==` up to the first
  difference).
* *Output* never fails for it: it shows what fits and says what it does not know (§6). What it reads only to count is
  bounded by `maxVisited` for the whole result, and reading for the output has a time allowance of its own (`timeoutMs`).
* *Failing enumeration*: a collection the query named fails the query with `getter-threw` naming the collection's type and
  the exception; one that generic `recurse` found by itself gives the elements before and the `getter-threw` warning, like
  a getter that throws; the `ref()` search skips the rest of it.
* *`ref()` search*: a collection that is not stored and longer than `maxVisited` is left out of the search, which goes on.

A single element that never comes (a blocking enumerator or getter) is out of scope: the runtime does not interrupt host
code.

Budget hints: the hints of `budget-exceeded` and `timeout` advise raising a budget (`budgets.*`) only when the host
declares that its callers can pass request budgets (default: they can); hosts whose tools take no budgets argument turn
that off, so no hint names a setting the caller cannot reach. The target limit (§8) has its own **limit argument**: the
name under which the host's callers raise it (e.g. a tool argument `max_targets`). When the host names none, it is
`budgets.maxMutationTargets` if callers can pass budgets, and otherwise callers cannot raise the limit. The
`mutation-limit` hint:

* when callers can raise the limit and the ceiling is above it, and the matched count is within the ceiling: first
  advise raising the limit argument to the count, which changes every item in one all-or-nothing call
  (`pass max_targets = 160 (host ceiling 1000) to change all 160 in one all-or-nothing call (a dry run previews it);
  or narrow the query (where / ref(...))`);
* when more items matched than the ceiling: advise raising the limit argument to the ceiling and splitting the change
  into batches of the ceiling (as below, with the ceiling as batch size), or narrowing the query;
* when callers cannot raise the limit: narrow the query or split the change into batches of the limit
  (`… | first 20 | set …`, then `… | skip 20 | first 20 | set …`, or `first 20` again when the change removes the items
  from the filter).

A host MAY replace the whole hint.

Diagnostics: `{severity: "error"|"warning", code, message, at?: {start, end}, hint?}`. Error codes
are a closed set per release (package 0.2.0 added `call-threw`, `function-threw`, `hook-threw`, `invalid-value` and
`invalid-regex`, see `versioning.md`; clients should treat an unknown code as a generic error): `syntax-error`, `invalid-plan`, `version-unsupported`, `unknown-source`,
`unknown-stage`, `unknown-function`, `unknown-member` (warning: no evaluated item had it; an error when it empties a
`set` / `call`, §8),
`unknown-meta`, `type-mismatch`, `arity`, `div-by-zero`, `getter-threw` (a member read threw), `call-threw` (a `call`ed
method threw, §8), `function-threw` (an extension function threw, §9), `hook-threw` (warning: a host committed hook
threw, §13), `invalid-regex` (§4.1), `stale-ref`,
`permission-denied`, `readonly-member`, `writeonly-member` (a write-only member was read or written in part, §3), `coercion-failed` (a value cannot be converted to the member type),
`invalid-value` (the value converts, but the host's validation of the member rejects it, §13), `mutation-limit`, `budget-exceeded`,
`timeout`, `output-truncated`, `unsupported`, `internal-error` (a runtime bug surfaced as a diagnostic instead of
a crash), `no-match` (warning: an `x is T` test was false
for every tested item; the hint names where `T` objects are reachable).

**Error values in messages.** A message that names an error value (`argument 'parent': value is …`, `cannot assign …`,
`sum ignored … (first: …)`, `sort key … (first: …)`) shows its code and, when the error carries a detail (the reason the
runtime, a getter, a host function or a core function gave), the detail too: `error(stale-ref: no actor 'Islnd' in the
open level)`; without a detail it stays `error(code)`. In the detail `\` and `"` are escaped with a backslash, line
breaks and tabs are written `\n`, `\r`, `\t` and other control characters below U+0020 `\u00XX`; a detail longer than
300 UTF-16 code units is cut to its first 300 (one fewer when the cut would split a surrogate pair) followed by `…`.
The value's own text form (`$error` in the output and its compact rendering, map-key text) stays the code alone.

`unknown-member` SHOULD carry a `hint` with the closest member names of the observed types —
this is the main self-correction channel for agents.

Hints never present a source or tool as available unless the host has it (syntax examples in parser hints use
placeholder names), and never name request options (`options.allowMutation`) the caller does not see. A host MAY name its
**schema tool** (e.g. `rql-schema`); hints that point to the list of types say "list the types with rql-schema",
otherwise "with the schema tool". A host MAY name its **mutation tool** (e.g. `rql-mutate`): a `set` / `call` sent without
a mutation request is `permission-denied` "… requires a mutation request: run it with rql-mutate", otherwise "with the
mutation tool". A `call` of a method the targets do not have (`unknown-function`) lists the targets' callable methods and also
names every source whose value is a single object that has a callable method of that name, with both forms
(`objects | call CreateGameObject(…)` → "the source 'editor' has CreateGameObject: editor | call CreateGameObject(…) calls
it once, … | call editor.CreateGameObject(… $ …) once per item").

**Suggestions** ("did you mean …?" for members, sources, stages, functions and type names) rank candidates the same
way in every runtime. Comparison is ASCII case-insensitive. A candidate qualifies when its *optimal string alignment*
distance to the name (Damerau–Levenshtein without repeated edits of a substring: insertion, deletion, substitution and
the transposition of two adjacent characters each cost 1, so `Lable` → `Label` is 1) is at most `max(1, ⌊len/3⌋)` of
the name's length, or when it contains the name (at least 3 characters), or when the name contains it and it is at
least half as long as the name (`LabelText` → `Label`, but not `NoSuchType` → `Type`). Order: containment first, then
distance, then ordinal name; at most 3 suggestions. When nothing qualifies, a hint MAY list the type's members, at most
12 of them followed by `… (N more)`, **ordered by distance to the name** (then ordinal), never in declaration order.
**Nested members**: the candidates of an `unknown-member` hint (a read or a `set` target) also include the members of the
type's **struct-typed** members, one and two levels down, as dotted paths (`BodyInstance.CollisionProfileName`), from
static type information only (no getter runs; at most 200 nested paths per type). A nested path qualifies and ranks by
its last segment, with the rules above (containment, then distance), and among equal ranks a direct member comes before
a nested one, a shallower path before a deeper one, then ordinal; so `set CollisionProfileName = …` on a component whose
real member is `BodyInstance.CollisionProfileName` gets "did you mean BodyInstance.CollisionProfileName?". The member
list shown when nothing qualifies stays the type's own members.
**Mixed streams**: an `unknown-member` hint names the known types that do have the member (statically reachable types,
least derived first, at most 3) and suggests filtering to them: "'light_energy' is a member of OmniLight3D: filter to
those first, e.g. where $ is OmniLight3D (or where has(light_energy))". A `set` whose first target segment some targets
lack while other targets have it fails with `unknown-member` naming how many targets lack it and the targets' types that
have it ("only OmniLight3D has 'light_energy': filter first, e.g. … | where $ is OmniLight3D | set …"), and an unknown
`call` method names the targets' types that have it likewise.
Runtimes SHOULD also report `unknown-member` for a bare name that was never evaluated (short-circuit,
empty stream, the untaken branch of `if`) when no type statically reachable from the sources or adapted by a type
adapter declares it, no `select`
alias produces it, no other read of the name found it and the host's known-member hook (§8) does not accept it.

## 11. Lexical conveniences (normative)

Parsers MUST bound expression nesting (reference: 30 levels), operator count and path length (reference: 1000) and the depth of the expression itself, which
chains of operators and calls add to (100 levels), and report `syntax-error` beyond them; codecs and executors take plans of at most 100 levels, too (`invalid-plan`). No recursion over a text, a plan or a value may overflow the stack of a
256 KB thread; a runtime refuses what the stack of the thread it runs on has no room for with the same errors, below these limits; numeric literals must be finite; select aliases may not start with `$`.

Numbers in RQL text use ASCII digits only. In QueryPlan JSON an integer field accepts any JSON number with an integral value (`2` and `2.0`), never `2.5`.


To reduce agent errors the parser accepts, and canonicalizes away:

* Keywords `and or not in is null true false` and core stage names in any letter case.
* `=` as equality in expressions (`where Name = "x"`), `&&`, `||`, `!` for `and`, `or`, `not`.
* `limit N` as an alias of `first N`; `expr as name` as an alias form in `select`.
* `cond ? then : else` for `if(cond, then, else)` (§4.3). Like every complex expression it needs parentheses where the
  grammar takes a `postfix` (`select kind = ($ is Light ? "light" : "other")`); a `?` whose then-branch is not followed by `:` is a
  `syntax-error` whose hint shows the form.
* `x is null` / `x is not null` canonicalize to `==`/`!=` with a null literal; `x not in L` and
  `x is not T` to `not(...)`; a negated numeric literal folds into the literal.

Comparisons do not chain: a comparison (`==`, `<`, …, `contains`, `starts-with`, `ends-with`, `matches`, `in`, `is`)
followed by another comparison operator (`path contains "addons" == false`) is a `syntax-error` that says so and shows
the fix (`not (path contains "addons")`). A second query without a separator: when a syntax error falls on or after a
line that starts a new query (a name, optionally a call, then `|`) after a non-blank line that does not end in `|`, the
hint names the line and says to end the query before it with `;` (§14) or to run it in its own call.

These never appear in canonical plans; plans only contain the core operators.

**Values.** Hosts take values outside of a query, such as tool arguments (.NET `TryEvaluateValue`): one expression, in which a bare word
and a `$name` are their text and references may be written as they are shown (§7 "References as text").

## 12. Portability decisions (resolving runtime questions)

Recorded from the TypeScript and C++ ports (`typescript/SPEC-QUESTIONS.md`, `cpp/SPEC-QUESTIONS.md`).

| Topic | Decision |
|---|---|
| Null assignment | `null` may be assigned only to members the runtime descriptor marks nullable. In runtimes with implicit reference nullability (.NET reference types) every reference-typed member counts as nullable. Portable plans should only null members declared optional. |
| Case-insensitive matching | Normative minimum is ASCII case folding; runtimes SHOULD apply simple Unicode case folding. Golden vectors use ASCII only. |
| Ordinal string order | UTF-16 code-unit order (as in .NET and JS). A UTF-8 byte-order runtime differs only between supplementary characters and U+E000–U+FFFF; such deviation must be listed in its feature matrix. |
| Number → text (`+` concatenation, map-key text) | Shortest round-trip digits. Exponent formatting is runtime-specific (.NET/C++ `1E+15`, JS `1000000000000000`); portable plans must not depend on it. |
| `$type` of scalars/collections | Portable only for objects, structs and enums (the short declared type name). For scalars and collections it is runtime-specific. |
| Session handles without a liveness hook | Hosts SHOULD provide liveness. Without it a runtime MAY re-validate `Type@n` by reachability over owning members (an object only reachable through references then reports `stale-ref`). |
| Integers in JSON | Any JSON number with an integral value (`2`, `2.0`) — in plans and budgets. |
| Digits beyond a double | Numbers are doubles. A runtime with wider integers (.NET) keeps an integer literal that no double holds exactly (in text and in plans), compares and converts two integers by their own values and encodes integers exactly. A literal of more than 15 digits keeps them besides the number (.NET; nested in other literals and in plans too), so a decimal (28 digits), an integer of any width, a map key or JSON it is written to gets every digit, and a whole number beyond 2^53 is compared with them where they are a whole number too (however it is written: `1e20`, `5.0`); everything else, host functions and adapters included, sees the double. Arithmetic and aggregates are in doubles. TypeScript and C++ read such literals as the nearest double (feature matrix): portable plans pass such ids as text through a host function. |
| List assignment | Uses the runtime's natural semantics (alias in .NET/JS, copy in C++). Portable callers must not rely on aliasing. |
| Extension stages | SHOULD be lazy (pull-based) so `first` bounds work; a runtime whose extension contract materializes input must say so. |
| `maxOutputBytes` | Advisory size budget in UTF-8 bytes of the compact JSON encoding; runtimes may approximate within ±10%. |
| `pow` edge cases | The host math library's IEEE `pow`: `pow(1, NaN)` and `pow(-1, ±Infinity)` are `1` in .NET and C++, NaN in JS. Portable plans must not depend on them. |
| Regex dialect | Only the §4.1 subset is portable; a pattern outside it may be valid in one runtime and `invalid-regex` in another (e.g. .NET inline options `(?i)`). Outside the subset, `matches` answers and `replace-regex` results can also differ: .NET `$` matches before a final newline and `\d` / `\w` match Unicode digits and letters; C++ `std::regex` works on UTF-8 bytes (ASCII-safe; a match that would split a character is skipped). |

## 13. Type adapters (host extension, normative behaviour)

Hosts customise how a runtime type is **read, shown, written and compared** with *type adapters*. Adapters change the
reflection model and value semantics; they never change the language or the plan format, so plans stay portable.

**Applicability and order.** An adapter targets an exact type, a base class (applies to subclasses), an interface, or
an open generic type (e.g. `List<>`). For a runtime type, every applicable adapter participates, ordered by specificity:
walking the base chain from the type itself, at each level the closed type before its open generic definition (so
`List<int>`, then `List<>`, then `object`); then interfaces; then open generic interfaces. Ties are broken by the
adapter's priority (higher first), then registration order — never by an unspecified order. Runtimes SHOULD expose an
"explain" call listing the ordered adapters for a type. Runtimes without nominal generics (TypeScript, C++ without
templates in the reflection layer) only implement the exact / base / interface tiers they can express.

**Capabilities** (each optional; an adapter that does not implement one defers to the next adapter, then to the default):

| Capability | Contract |
|---|---|
| Members | Applied from the least to the most specific adapter, so a subclass adapter refines a base adapter. Can **add** virtual members (name, declared type, getter, optional setter with validation, description), **hide** members, keep **only** a whitelist, include **non-public fields** by predicate (e.g. Unity `[SerializeField]`), mark members read-only (what they hold too, §8), non-owning reference, write-only (a virtual member with a setter and no getter, §3), or **explicit-only** (never read implicitly: not by generic `recurse`, inline encoding, ref search or snapshots — only when a path names it; `describe` lists it with `"explicitOnly": true`). An existing member can be **wrapped**: other accessors or an additional validation (before the member's own, which still runs), and everything else as it was, "read-only" included; a plain struct's members too (the setter writes the copy that is written back). A literal built by a constructor is validated once it is built (what the object then holds, where the parameter has another type). A wrapper may read null; where the member has no null it cannot be set then (`invalid-value`: a failed change could not restore it). Hidden members are unreadable AND unwritable (reads → `unknown-member` warning, writes → `unknown-member` error). Virtual members are non-owning by default (computed values are not structural children). Identity and display members are chosen among non-explicit-only members (they are read for every `$ref` and summary). Configuring a member that does not exist — including `hide` / `only` with an unknown name — is a host bug and fails the query with `internal-error`; one that an adapter configured before removed is configured already (nothing changes), except as identity or display. |
| Methods | Add callable methods (name, typed parameters with optional defaults, result type, description, optional validator, §8) invoked by the `call` stage exactly like host-allowlisted methods: arguments are coerced to the parameter types (adapter coercion applies), overloads are chosen by arity then coercibility, results go to the receipt, `dryRun` invokes nothing, and calls are not rolled back. Runtimes with method reflection MAY also expose existing host methods by name (for engine types that cannot be annotated) and hide methods. `describe` lists every callable method as `name(type param, …)` plus the description. |
| Virtual maps | A member whose value is a string-keyed map defined by the adapter: the owner's keys, per-key get, optional per-key set and validation. An optional per-key existence test avoids scanning the keys on lookups. Reads and writes use the ordinary map paths (`M["k"]`, `set M["k"] = v`): values are coerced to the declared value type, validation runs before any write (`invalid-value` with the reason), writes take part in rollback, a map without setter is `readonly-member`, writes go to existing entries only (an absent key is `invalid-value` "no entry", because a new entry could not be
removed again on rollback), and entries are never removed. Schemas show the type as `Dictionary<string, T>`. |
| Encode | Replace the output encoding of values of the type (first adapter that encodes wins). |
| Coerce | Convert a value supplied by a query (literal, list, other type) to the type on writes (`set`, `call` arguments). Values already of the target type bypass it. A failure carries a reason → `coercion-failed`, reason in the message. |
| Compare | Equality and/or ordering of a value of the type with any other value (first adapter of the left operand that answers wins, then of the right operand with the result mirrored). Ordering applies everywhere values are ordered: comparison operators, `sort`, `min` / `max` (which also accept values whose type has an ordering adapter). An adapter typically coerces the other operand, so `Pos == "(1, -1)"` works. |
| Identity / liveness | Stable id for `$ref`, resolution of `Type#id`, and an `IsAlive` verdict. A destroyed object (the liveness verdict — first answering adapter, then the host's liveness hook; only objects, and structs that a liveness adapter covers (handles; adapters alone are asked about those), never collections, maps, other structs or scalars, have one — is "not alive", e.g. Unity's fake-null) **reads as null everywhere**: the conversion happens where values enter expressions (member reads, list / map elements, sources), so `== null` / `is null` / `coalesce` / sort / `distinct` / encoding all see `null`, members of it read as members of null (no getter runs), stream expansion skips it like a null element (collection methods still see the `null`, e.g. `targets.any($ == null)`), it is therefore never a mutation target, and `ref()` to it is `stale-ref`. Adapters may choose the **identity** and **display** members by name (e.g. Unity's lowercase `name`). A type with an identity or liveness adapter is an **engine object** by default: object literals never construct it (§4.5) unless its literal kind says otherwise (below). |
| Literal construction | The **literal kind** of a type (§4.5): *engine* (never built from a literal), *value* (built from it) or *instanced* (built as a subobject of its outer), and optionally a **factory** that builds an empty value of a concrete type given its outer (null where there is none: a value-kind literal outside any object). The kind of a type is the first answer of: the host's **literal-kind hook** (type → kind or no answer); the adapters (most specific first); otherwise *engine* for a type with an identity or liveness adapter and *value* for every other type. The host's older **literal-construction hook** (type → yes / no / no answer) then overrides: *no* makes the type *engine*, *yes* makes an *engine* type *value*. The factory is the host's (type, outer → value or no answer), then the adapters' (most specific first), then the type's default constructor. A host MAY also supply the **refusal advice** for engine objects per type (§4.5; for excluded types as well). Hosts mark value-like engine types (asset resources built fresh: Godot `Resource`, Unity assets that are values) *value* and owned inline subobjects (Unreal `EditInlineNew` / instanced objects) *instanced*; scene objects stay *engine*. |
| Write-back | A member can be marked **copy-on-read** (its getter returns a copy, e.g. Unity's `Renderer.sharedMaterials`, `Gradient.colorKeys`): writes into its value are assigned back through the member's setter exactly like value types (§8), with the same writability rules and rollback. An engine object (a type with an identity or liveness adapter) that the copy refers to is no part of the copy: a write into it (`sharedMaterials[0].color`) changes and is owned by that object, and the member is not assigned. The validation of a member that is assigned a changed copy sees that copy while the mutation is planned (below). A value type can be marked **writes-through** (a handle to shared state, e.g. Unity's `ParticleSystem.MainModule`): writes to its copies are live, so no write-back to the owner happens, get-only owners are fine, virtual setters on it are allowed, and its values may be mutation targets. |
| Exclusion | Hide members by predicate (e.g. every `[Obsolete]` member), and engine-wide exclude member **types** (a member is dropped when its type, element type or a generic argument matches), e.g. delegates, native pointers or assemblies that must never be touched. |
| Literals | Coercion receives object literals (§4.5) and may build values itself; an adapter may publish a JSON Schema of the literals it accepts, shown by `describe` as `literal`. |
| Describe | A one-line description of the type for schemas and `describe`, e.g. how to write literals. |
| Arithmetic | Opt-in component-wise arithmetic (§4.2) for a struct type: the adapter reads a value's numeric **components** (always the same count for the type, in a fixed order) and **builds** a value of the type from such a list. The first applicable adapter that returns components decides; a build that fails is `type-mismatch`. Hosts opt in only types whose arithmetic is component-wise (vectors, rotators, colors), never quaternions or matrices. |

**Numeric tuples** (vectors, rotations, quaternions, colors: adapters that encode a struct as text `"(x, y, z)"`, such
as the .NET `NumericTupleAdapter`; hosts with their own tuple adapters SHOULD follow the same rules so agents see one
format across engines):

* *Display*: each component is printed with at most 6 significant digits when the component is single precision and
  12 when it is double precision, a component whose magnitude is below `1e-6` (single) / `1e-9` (double) prints as
  `0`, `-0` prints as `0`, and non-finite components print as `NaN`, `Infinity`, `-Infinity`. So float noise such as
  `(9.999998, 45, 29.9999981)` or `(-8.742278E-08, 0, -2)` reads `(10, 45, 30)` and `(0, 0, -2)`. The text is a
  display form: it parses back to within the equality tolerance, not bit-exactly.
* *Input*: text components accept `nan`, `inf`, `infinity` with an optional sign, case-insensitively, besides
  numbers, so every printed form parses back.
* *Arithmetic*: a tuple adapter MAY opt in to component-wise arithmetic (§4.2) with its components as the arithmetic
  components (.NET `NumericTupleAdapter.Arithmetic`); vector and color adapters SHOULD, quaternion adapters MUST NOT.
* *Equality*: component-wise within a tolerance of `max(1e-5, 1e-5 × |larger component|)` (an absolute tolerance near
  zero, relative for large values, so a printed value compares equal to its source); a NaN component equals nothing.
  The other operand may be the tuple text, a list of numbers, or an **object literal**: its keys name members
  (case-insensitively), members it leaves out keep the compared value's own components, so
  `Position == {x: 0, y: 3}` tests x and y only; a key that is not a member makes the comparison `unknown`. `!=` is
  the negation of that result.

Writes through adapter members keep the all-or-nothing guarantee: old values are read through the member getter before
any write and restored through its setter on failure — including the write whose setter threw, since a setter may change
state before throwing; write-only members are the exception (§8). Adapters SHOULD make virtual setters round-trip their getter;
a lossy member (`set(get())` changes state, e.g. the fixture's case-folding `title`) restores only what its getter
exposes. Validation runs while the mutation is planned, before any write (dry runs too), and rejects with a reason
(→ `invalid-value`, naming the value as the query wrote it, e.g. `invalid value 99 for 'layer'`; a member validated while an
object literal is constructed fails that construction with `coercion-failed`); a setter that throws at write time triggers the rollback. Virtual setters on value types are
rejected at configuration (they would write to a copy); a wrapped member's setter gets the copy that is written back.
A write into a copy (`Items[0] = null` in a copy-on-read list, `Range.Min = 5` in a struct) also has to pass the validation of
every member that the changed copy is assigned to: the change is made on a copy while it is planned, together with the earlier
writes of the same `set` into it. As for every validation, the rest is as it was before the `set`: what an earlier write changes
elsewhere (a limit the check reads, the object a getter returns, the same data under another member) is not seen, and such a pair of
writes takes two statements. The planning never changes an object or a collection of the host and never calls a setter. A
write into an object or a collection inside the copy (`Prototypes[0].Bend = 2`), or through a member of a struct that has a
setter, is therefore checked when it is made: the members are asked again before each assignment, a refusal fails the write
(`coercion-failed`), and the `set` is rolled back. A dry run accepts such a write.

**Host write hooks.** Hosts may observe mutations: a *before-write* hook receives every planned change (item, owner,
member, old, new; for `call` the method) after planning and before any write, and may veto by failing
(`permission-denied`, nothing changed); a *committed* hook receives the changes after every write succeeded (not on
dry-run or after a rollback; completed calls are reported even when a later call fails). The **owner** is the object
whose state changes: the nearest enclosing object on the written path — never a list, map (including virtual-map
views) or struct (including writes-through handles); the item when there is none. For `set Renderer.sharedMaterial.color`
it is the Material, for `set Uniforms["_Color"]` the material owning the virtual map, for `set main.duration` the particle
system, for `set sharedMaterials[0].color` the material and for `set sharedMaterials[0] = …` the renderer. That is what hosts mark dirty or record for undo. A failing committed hook is a
`hook-threw` warning; the writes stay applied.

**Kernel (adapter composition).** Adapters never call each other. An adapter that needs a nested operation — coerce a
component of a composite literal, compare elements, encode a member — asks the engine's *kernel* for that operation on a
type (`kernel.TryCoerce(value, Color)`, `kernel.Equal(a, b)`, `kernel.Compare(a, b)`, encode via the encode context),
without knowing which adapter, if any, handles the type. The kernel runs exactly the pipeline a query would (adapters by
priority, built-in behaviour, object-literal construction) and owns the cross-cutting rules, so adapters do not repeat
them: (1) **recursion protection** — an adapter already performing an operation for a type is skipped when the kernel is
asked for the same operation and type again, so asking for one's own type yields the next adapter or the built-in
behaviour; a nesting limit (32) bounds the rest; (2) the host's **write policy** applies to every member assigned while
building nested values; (3) **error paths** — a nested failure's reason is prefixed with its location (`[1].color: …`).

**Modules (non-normative, host convenience).** Adapters, type exclusions, sources and functions are contributed by
*modules* (order + configure). Runtimes with module/assembly reflection discover modules by scan (or take them from a
host's type index), configure them in
order (then by name), isolate failures (a failing module is reported, the others still configure) and report the result,
including what each module registered (sources, functions, stages, guides, adapters; .NET `RqlModuleReport`), so a host
can tell which module owns a source or a function.
Modules may also contribute agent-facing *guides* (topic + markdown) that hosts render into their help or skill files.
A module that lives in an optional package exists exactly when that package is installed, so enabling or disabling an
engine feature (e.g. Unity's Particle System) enables or disables its adapters.

**Type display names.** A host MAY give runtime types display names — the names its own API and documentation use
(Godot's ClassDB `GPUParticles3D` for the C# class `GpuParticles3D`). The display name is the type's name everywhere a
type is shown: `$type`, `$ref` (`GPUParticles3D#…`), `describe` and schemas (names, bases, member types), hints and
suggestions. `x is T`, `ref("T#id")` and an object literal's `"$type"` accept both the display name and the runtime's own
short name. .NET: `RqlEngine.TypeDisplayName` (type → name or null, cached per type); TypeScript and C++ name types at
registration (`TypeSpec.name` plus the extra `is` names in `interfaces` / the `TypeRegistry` name plus
`ClassBuilder::also_is`), which already gives both.

**Subtype lookup.** The candidates for an object literal's `"$type"` (§4.5) are the types the runtime knows: .NET every
public concrete type of the loaded assemblies (re-indexed when assemblies load), TypeScript the registered classes, C++ the
registered descriptors. A host whose types are created at runtime and are too many to register up front (Unreal's
`UClass`es) supplies a **subtype lookup**: (target type, name) → a type of the target's kind that is or derives from the
target, or no answer. It is asked only when no known type matches the name, also while overload resolution probes a
literal, and its answers are not cached by the engine; it must not construct objects. An answer that does not derive
from the target is `coercion-failed`, and so is a lookup that fails (its message as the reason). C++:
`MutationPolicy::resolve_subtype`, plus `TypeRegistry::register_descriptor` to register a runtime-built descriptor
eagerly (it then counts like a builder-registered type: `"$type"`, known names, schemas). .NET and TypeScript need no
hook: .NET already sees every loaded type, and TypeScript registration (`TypeModel.register`, which `"$type"` and
construction need) is public and callable at any time; it clears the subtype cache.

**Serializer attributes** (.NET only; on unless the host switches them off: `RqlEngine.SerializerAttributes`). A type
written for System.Text.Json means here what its author said. The rules concern **whole values**: literals, arguments and
values shown in full. A path names the member itself: `select X`, `where X …` and `set X = …` read and write the member
(not through its converter, whether it is ignored or not); only a value that the member's type refuses is given to its converter, so `set` takes what a result shows of it, too.

* *Converters.* A class, struct, enum or interface with `[JsonConverter]` (also a derived attribute), and a member with
  it, is read and written by that converter, wherever the value occurs: alone, nullable, in collections, as a map's key,
  as a member or constructor parameter of another type. It is the **last adapter**: adapters that coerce (or the host's
  text coercion), then adapters that encode, answer first, each for its own direction; types that literals never build (engine objects) and types with a
  factory adapter are not read by it, and a type with an identity or liveness adapter is not written by it.
  It gets a copy of the host's serializer options (`RqlEngine.JsonOptions`). It is used even where those have a converter for the type
  (one for every enum, say), which System.Text.Json would prefer to a type's own; values nested in what it reads and writes are the serializer's.
  * *Reading.* The value as JSON: numbers, text, booleans, lists, maps, object literals, enums (their names), text scalars, text
    buffers, JSON values, values with a converter (what it writes). Any other object or struct is refused, never taken by its members. `null` is the converter's only for a struct; else it is null. A value that already is of the type bypasses it, except, for a member with a converter of its own,
    text, booleans, doubles, lists and object literals (a live text cannot be told from a literal).
    A converter that throws, makes a value of another type, cannot be created or cannot run on this runtime is `coercion-failed`
    naming it; nothing is ever built member by member instead. `"$type"` naming a subtype with a converter passes the other keys to it.
    Enums keep their entry names (§8): the converter is asked first, then the texts and numbers it writes its entries as (which keys and comparisons ask first), then the names.
  * *Writing.* The converter of the runtime type, else of its nearest base class, else of its only interface that has one.
    Lists in what it writes are bounded like any other. One that throws is `error(getter-threw)` (an enum's entry is then its name), and fails `Present` when it is the presented value itself.
  * *Members.* All members of such a type are explicit-only, and only a member marked as identity or display (by attribute or
    adapter) is one; `==` uses the type's own equality. Literals have no keys for it (`LiteralShapes` is empty), and `describe` shows as `literal` that
    its converter decides. An enum's `values` are the texts its converter writes.
  * *When it runs.* As often as a constructor would: once per value written, dry runs included, never while an overload is
    only checked (§8: there any value that has a JSON form passes), and only after no overload took the value without it.
* *Ignored members.* `[JsonIgnore]` (condition `Always`; the other conditions change nothing), Newtonsoft's `[JsonIgnore]` and
  `[IgnoreDataMember]` make a member explicit-only, no key of a literal and no constructor parameter that can be named
  (`coercion-failed`, "marked [JsonIgnore]"); it stays readable and settable by path. An `[RqlId]` / `[RqlDisplay]` mark on it
  still holds. A `[NonSerialized]` field is no member.
* *Names.* A literal's key may also be the `[JsonPropertyName]` (or Newtonsoft `[JsonProperty]` name) of a member, any case,
  where no member (and no parameter of the constructor) has that name and only one has it as its JSON name. Results and `describe` show the member's own name.
* *`[JsonInclude]`* on a public property whose setter is not public: a literal may set it, a path may not. On non-public
  members: nothing. *`[JsonRequired]`*: nothing (a key left out is a zero, §4.5). *`[JsonExtensionData]`*: an ordinary map
  member; unknown keys stay errors. *`[JsonConstructor]`*: §4.5.
* *`[JsonDerivedType]`*: a discriminator (text or integer) of the target type is accepted as `"$type"`, and under the name
  `[JsonPolymorphic]` gives it where that is no member's. Results do not show it.
* Newtonsoft's `[JsonConverter]` on a type is **not run**; the host is told once per type (`RqlEngine.TypeWarning`) that it
  needs an adapter. On an enum `StringEnumConverter` needs none.

**Listing.** Engines list their registered adapters in registration order (.NET `RqlEngine.Adapters`, TypeScript
`engine.adapters`, C++ `Engine::adapters()`). The members of adapters' target types, adapter-defined members included,
are known names (§8, §10) without a host hook.

**Scope.** Adapters belong to an engine (a host may run engines with different adapter sets over one type registry);
engines without adapters behave exactly as without this section. An explicit-only member is also not searched by
`ref("Type#id")` fallback resolution, so objects reachable only through one need a host stable-ref resolver.
`distinct`, `group-by` keys and `in`/`contains` over maps hash by built-in value identity (structs by their rounded
members, §5) and do not consult adapter equality in 0.1.

**Conformance.** `fixtures/adapters/cases.json` specifies a test adapter set over the conformance graph that every runtime
implements in its test harness (see the file's `adapters` section); its cases must pass in every runtime.

## 14. Several statements in one request

A request text may hold several **statements**, each a query, separated by `;`. A `;` separates only outside string
literals (either quote, backslash escapes honoured), quoted identifiers and brackets (`()`, `[]`, `{}`); anywhere else it
is part of a statement (and inside brackets a `syntax-error`). Statements are trimmed; blank ones (a trailing `;`, `;;`)
are dropped. RQL has no comments, so nothing else hides a separator. The split is shared by every runtime with a text
parser (`fixtures/statements/cases.json`). QueryPlan is unchanged: a plan is one statement, and C++ (no text parser,
ADR-0003) executes the plans a host splits and parses.

* **One statement** (no separator, or one statement left after dropping blanks) is the single-query request of §1–§13,
  unchanged: its result has no `statements`, and diagnostic positions are in the request text.
* **At most 10 statements** per request; more fail as a whole with `syntax-error` (hint: split them over several
  calls) and nothing runs.
* **Order and isolation.** Statements run in order. Each is a request of its own: own budgets (§10; `maxRows`,
  `timeoutMs`, `maxOutputBytes` and the target limit apply per statement), own diagnostics, positions relative to the
  statement's text. A statement sees the effects of the statements before it.
* **Read request.** Every statement runs; one that fails (a parse error, `permission-denied` for a `set` / `call`, any
  runtime error) does not stop the others.
* **Mutation request.** Every statement must parse and end with `set` or `call` (§8; or with read stages after a
  `call`, §8 "Reading call results") before any runs; otherwise nothing
  runs and the statements that were valid report that they did not run. Names are resolved when a statement runs, so a
  misspelt member in a later statement is found only then. Each statement is its **own all-or-nothing
  change** (§8: validated, then written, host hooks — before-write, committed — called once per statement). The first
  statement that fails stops the request: the changes of the statements before it stay (they are not rolled back), the
  statements after it do not run. In a dry run no statement changes anything, so a statement does not see the changes
  the earlier ones would make.
* **Result.** One `QueryResult` whose `statements` lists, per statement in order, its `text` and either its `result` (a
  complete QueryResult) or `skipped` (why it did not run). The outer result carries no rows, items or value; `ok` is
  true only when every statement ran and succeeded; `dryRun` is true when any statement was a dry run; its own
  `diagnostics` are the host's (e.g. save warnings), none from RQL.
* **Agent table format.** Request diagnostics first, then one block per statement headed `[i/n] <statement>` (the
  statement on one line, cut after 120 characters with `…`), followed by the statement's own rendering or
  `not run: <reason>`; blocks are separated by a blank line.
