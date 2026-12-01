# Versioning

* The protocol version is the `rql` field of QueryPlan / QueryResult / CapabilityManifest (`"0.1"`).
  Runtimes reject unknown versions with `version-unsupported`.
* **Patch-level changes** (no version bump while `0.x`): adding diagnostic codes, functions, methods,
  stages, meta members or lexical conveniences; clarifying semantics that no golden vector depended on.
* **Breaking changes** (bump to `0.2`, …): changing the meaning or JSON shape of an existing plan node,
  operator, stage or result field; changing the canonical form of existing syntax.
* Every semantic change follows: spec text → .NET reference → `regen` → reviewed fixture diff →
  TypeScript and C++ pass → changelog entry below.
* Text syntax is not versioned separately: the parser always emits the current plan version.

## Changelog (0.1, pre-release)

* Initial grammar, semantics, schemas, golden vectors.
* `group-by` is a streaming stage producing `{key, count}` rows (was terminal) — evidence: tasks needing
  "largest group".
* Identity members are read-only.
* `$depth` meta; `$name` columns shadow metas on rows; map entries delegate members to their value;
  single-column rows stand for their value; scope chain in method arguments; verbatim unknown string
  escapes; `no-match` warning — all from Tier B failure analysis (see `RESULTS.md`).
* `recurse` includes its input items by default (`include-self=false` to drop them; canonical plans only
  carry `includeSelf: false`) — evidence: E6/E9 agents repeatedly lost the start items (`X.Dependencies | recurse Dependencies`).
* `$type`/`$ref` on lists map over elements; `==` on lists/maps is unknown; integral doubles accepted for
  integer plan/budget fields; ASCII-only digits in text; portability decisions (§12).
* Type adapters (§13): host extensions for members (virtual / hidden / only / non-public fields / read-only /
  reference / explicit-only), encoding, coercion, comparison, identity and liveness, with deterministic resolution
  order; golden vectors in `fixtures/adapters/cases.json`. No grammar or plan change. Capability manifest type
  descriptors gain `description` and member `explicitOnly` / `description`.
* Object literals `{ key: expr }` (§4.5) with construction on writes (`"$type"` polymorphism); list functions
  `append` / `insert` / `remove-at` / `without`; `ref()` resolves exact ids before trimming display forms.
  Adapters (§13): methods, virtual (and mixed-type) maps, copy-on-read and writes-through write-back, predicate hiding
  and type exclusion, destroyed objects read as null, identity/display choice, literal schemas, host write hooks with
  owners — closing the ReflectorNet / Unity-MCP converter parity gaps (docs/type-adapters.md).
* Live-battery fixes (Unreal / Unity / Godot; package 0.2.0, protocol stays `0.1`; additive or clarifying): functions
  `sqrt`, `pow`, `min(a, b, …)`, `max(a, b, …)` (§4.3); suggestions use optimal-string-alignment distance and a tighter
  containment rule, member listings are capped (§10); a dotted path naming a projected column resolves to it (§3); a
  mutation request without `set` / `call` is `invalid-plan` (§8); receipts report the read-back `new` value (§8);
  codes `call-threw`, `function-threw`, `hook-threw` (all formerly `getter-threw`), `invalid-value` (validator
  rejections, formerly `coercion-failed`) and `invalid-regex` (§4.1, §10, §13) — **behaviour change for clients that
  match on codes**: those cases no longer report `getter-threw` / `coercion-failed`; `call` validators checked for every target before the first call (§8);
  aggregates warn about ignored values (§4.3); `distinct` compares projected rows by value (§5); display numbers and
  non-finite encoding (§6); numeric tuple display, input and object-literal equality (§13).
* Wave-2 fixes (Unreal / Unity / Godot; package 0.3.0, protocol stays `0.1`; additive or clarifying, no new error code):
  `$index` / `$path` / `$depth` in `set` values and `call` arguments are the target's, `$index` its position in the
  stream entering the stage (§3, §8) — **behaviour change**: these read a stale value (`$index`) or `missing`
  (`$path`, and `$depth` in .NET / C++) before; string functions and methods `replace`, `replace-regex`, `substring`,
  `split`, `trim`, `pad` (§4.3); `group-by` with several or named keys and its plan form `{fields}` (§5); batch
  validation of a whole `set` / `call` stage, dry runs included (§8); budget hints only name `budgets.*` when the
  host's callers can pass budgets, the `mutation-limit` hint suggests batches and is replaceable by the host (§10);
  `set` through map entries streamed from a writable map (§8; formerly always `invalid-plan`); host text coercion for
  struct / object types (§8);
  hints for an out-of-range list index in a `set` target, a computed `sort` key, a parenthesised tuple and a `ref()`
  given a name (§7); unquoted `$`-name object keys (`{$type: "T"}`, §4.5);
  `$path` is the query path, `distinct e` keeps items (§3.1, §5).
* Wave-3 fixes (Unreal / Unity / Godot; package 0.3.0, protocol stays `0.1`; additive or clarifying, no new error code):
  **enum name resolution** (§8) wherever a string meets an enum (writes, map keys, comparisons): exact name or host
  alias first, then the part after a `Type::` / `Type.` qualifier, then ignoring case, then without the entry prefix
  (`"Fill"` → `HAlign_Fill`); several candidates are ambiguous (`coercion-failed` listing them, not equal in
  comparisons) — **behaviour change**: qualified and prefix-less names were `coercion-failed` (and never equal), a
  case-only collision picked one entry, integer text now equals an enum in TypeScript, and only flags enums take
  comma-separated lists in .NET / TypeScript; host alias names for enum entries (§8). **Target limit** (§8, §10): its
  safety intent and host default are specified (editor hosts with undo: e.g. 200), `mutation-limit` states how many
  items matched (counting up to the host ceiling), its hint advises raising the host's **limit argument** to the count
  first and is independent of whether callers can pass the other budgets (a budget error while counting is reported
  instead); capability manifest `mutations.hardMaxTargets`.
* Wave-3b fixes (Unity / Unreal / Godot; package 0.3.0, protocol stays `0.1`; additive or clarifying, no new error code,
  no new plan node shape — but a plan using `if` needs a runtime with this change): the core function **`if(cond, then, else)`** with the text form `cond ? then : else` (lowest
  precedence, right-associative, lazy; §4.3, §11, grammar `conditional`); a `set` / `call` that no item reaches because
  of a member read that missed on every tested item and that **no known type declares** fails with an `unknown-member`
  error instead of "0 changes" (§8) — **behaviour change** for such queries, which returned ok — with a host
  known-member hook that polymorphic hosts and hosts with function / `ref()` sources SHOULD supply; hints name only
  what the host has: the `unknown-source` example is a registered source, the projected-rows hint names no sample
  path, the schema tool is the host's (`SchemaHint`, default "the schema tool"; was `rql_schema / describe`), and an
  unknown `call` method names a source that has it (§2, §10).
* Wave-4 fixes (Unity / Unreal / Godot; package 0.3.0, protocol stays `0.1`; no new error code, no new plan node shape):
  **no implicit truthiness** (§1.2): a number, string, enum, object, struct, list or map in a predicate position
  (`where`, `and` / `or` / `not`, `if` / `?:`, method predicates) fails the query with `type-mismatch` and a hint showing a
  boolean test — **behaviour change**: such conditions were silently `unknown` (`where sharedMaterial` kept nothing);
  `null` stays `false`. **Lists compare by value** (§4.1, §5): `==` / `!=` / `in` / `contains`, `distinct` and `group-by`
  keys — **behaviour change**: list equality was `unknown` and `group-by` / `distinct` never merged equal lists. **Float
  widening** (§1.1): a float is the double of its shortest decimal as a number (`4.2f * 1` is `4.2`) — results of
  arithmetic and aggregates over float members change in their last digits. **Target limit range** (§8): a request
  limit outside 1 … the host ceiling is refused with `invalid-value` — **behaviour change**: it was clamped (or `0`
  accepted). Hints: the host's mutation tool in `permission-denied` (no `options.allowMutation`), mixed-stream
  `unknown-member` hints and member lists ranked by similarity (§10), type display names (§13), and the parser hints
  "comparisons do not chain" and "one query per call" (§11).
* Wave-4 features (package 0.3.0; protocol stays `0.1`, no new error code): **group items** — group-by rows have the member
  `items` (the group's items), so `group-by Kind | select key, avg = items.avg(Weight)` aggregates per group (§5);
  **no-op assignments** — a `set` receipt omits assignments whose value stayed the same and counts them in the new
  optional result field `unchanged` (§6, §8; **behaviour change**: such rows were listed); engines list their adapters
  (§13).
* Bulk create, ADR-0008 (package 0.3.0; protocol stays `0.1`, no new error code): the core source function
  **`range(start, end[, step])`** (lazy, bounded by `maxVisited`; also a list function in expressions) and **list literals
  as sources** (§2; **behaviour change**: both were `unknown-source`); the **source-qualified call** `call q.m(args)`,
  which runs the one object's method once per stream item with the item's `$` / `$index` / `$path` / `$depth` in the
  arguments, under every `call` guarantee, the target limit counting invocations (§8). Plan shape: the `call` stage gains
  the optional field `on` (the source expression); every codec is strict about unknown properties, so a runtime without
  this change refuses such a plan with `invalid-plan` ("unexpected property 'on'") instead of calling the method on the
  items. Receipts of a source-qualified call carry the returned object's `$ref` (§8). An unqualified `call` on items that
  are not objects hints the qualified form, and the unknown-callable hint shows both forms (§10). Encoding: a list or map
  nested in itself encodes the repetition as `"…"` (§6; .NET recursed without end). Known names include the members of
  type adapters' target types (§8, §13). The host-independent language rules ship as text with every runtime
  (`fixtures/guide/language-rules.txt`). The group-row hint names the rows' own key columns (§5; it showed `select key` and `items.avg(key)` after a named key).
* Wave-5, ADR-0009 (package 0.3.0; protocol stays `0.1`, no new error code, no plan change): **component-wise struct
  arithmetic** for types whose adapter declares components (the new adapter capability *Arithmetic*, §4.2, §13:
  `Scale * 1.5`, `Position + [0, 1, 0]`, `-v`); other struct operands stay `type-mismatch`, now with a reason. **Behaviour
  change**: an absent map key reads as `null`, not `missing` (§3), so `== null` / `is null` are `true` and `!= v` keeps
  the item; `has(m["k"])` still tests the key, and unknown members stay `missing`. `distinct` / `group-by` key structs by
  their members with numbers rounded as numeric tuples print (§5), so `(1, 1, 1)` and `(0.99999994, 1, 1)` merge.
  `unknown-member` hints also offer struct members one and two levels down (`BodyInstance.CollisionProfileName`, §10).
  Two more shared language rules (vectors, missing map entries). **Behaviour change**: `==` compares two structs of one type member by member, recursively
  (§4.1; it was `unknown` without an equality adapter), so a `set` that writes a struct's current value, nested structs
  included, is counted as unchanged.
* Trigonometry and `$count` (package 0.3.0; protocol stays `0.1`, no new error code, no plan change): functions `sin`, `cos`,
  `tan` (rounded to 12 decimal places), `asin`, `acos`, `atan`, `atan2(y, x)` (rounded to 14), `pi()`, `deg(x)` (rounded to
  12) and `rad(x)` (§4.3), so runtimes agree on the digits; the meta member `$count`, the number of items entering a `set` /
  `call` stage, in set values and call arguments (missing, with an `unknown-meta` warning, elsewhere; §3, §8); a shared
  language rule with the circle layout `[5 * cos(2 * pi() * $index / $count), 0, 5 * sin(…)]`.
* Overloads and named arguments, ADR-0010 (package 0.3.0; protocol stays `0.1`, no new error code, no plan change):
  overloads are checked without side effects, only the chosen overload's arguments are coerced (§8); engine objects
  (identity or liveness adapter) are never built from object literals, with a host literal-construction hook (§4.5,
  §13) — **behaviour change**: such a literal is `coercion-failed` (it constructed the object before); a failed call
  reports the best-matching overload, equally close ones listed; one object literal that no overload takes binds
  parameters by name, defaults fill the rest (§8) — **behaviour change**: it failed before; compact receipts in the
  agent format.
* Literal kinds and key warnings, ADR-0011 (package 0.3.0; protocol stays `0.1`, no new error code, no plan change):
  every type has a literal kind (`value` built fresh, `instanced` built as a subobject of its outer, `engine` never
  built; adapter capability and host hooks, §4.5, §13) — **behaviour change**: value / instanced types are built from
  literals; the engine-object refusal comes before the abstract-type hint, with host advice; known member names never
  evaluate a source the query does not name (declared source types, §8; a never-read source without a declared type
  adds no known names); warnings for a sort key that evaluates to an error and for a `group-by` / `distinct` key member
  missing on most items (§5).
* Vectors, ADR-0012 (package 0.3.0; protocol stays `0.1`): arithmetic on numeric lists (`L * n`, `n * L`, `L / n`,
  `L ± M` of one length, `-L`; other mixes `type-mismatch` with a reason, §4.2); vector functions and methods `length` /
  `magnitude`, `normalize`, `distance`, `dot`, `lerp` on numeric lists and component structs (§4.3); a host function
  call or `ref(…)` followed by navigation is a source and a qualified `call` target (§2, §8).
* Hints and host texts, ADR-0013 (package 0.3.0; protocol stays `0.1`): a by-name key close to a parameter name counts
  as that parameter, misspelt, when ranking overloads (§8); the shared language rules take the host's own examples;
  a receipt cut by the output byte budget says every change was made instead of suggesting `skip` / `first` paging
  (§8, §10).
* `$type` suggestions and list coercion (package 0.3.0; protocol stays `0.1`): a misspelt object-literal `$type` ends
  with "(did you mean 'BoxMesh'?)" (§4.5, §10; C++ suggests registered descriptors, not answers of its new
  `resolve_subtype` host lookup, §13); excluded types are never built from `$type` (TypeScript and C++ built them
  before); any list value (host array or collection, another member's list) converts element by element to a typed
  list / array member or parameter (§8).
* Several statements in one request, ADR-0014 (protocol stays `0.1`; additive, no plan change, no new error code):
  statements separated by `;` outside strings, quoted identifiers and brackets run in order, each its own request with
  its own budgets; reads run every statement, a mutation runs only when every statement is valid, each statement is
  its own all-or-nothing change and the first failure stops the rest (§14); the result gains `statements` (text plus
  `result` or `skipped`). The "one query per call" hint now points at `;` (§11) — **behaviour change** for text that
  used `;` (a `syntax-error` before).
* Read stages after read-only calls (protocol stays `0.1`; additive, no new error code, no plan-node change; every plan
  valid before decodes and runs the same): a `call` may be followed by `where`, `sort`, `first`, `skip` and `select` over
  its rows (`$ref`, `method`, live `result`) when every planned call is of a method the host marked read-only (§5, §8
  "Reading call results"); a call of any other method followed by stages keeps the terminal-stage `invalid-plan`, now
  raised at run time before anything is called (a plan with other stages after a `call`, or any stage after another
  terminal stage, is still refused when decoded). A mutation request may end in those read stages. Hosts mark methods
  read-only (per-runtime API: §8, `docs/feature-matrix.md`).
* Constructors in object literals, ADR-0015 (.NET; protocol stays `0.1`; additive, no new error code, no plan change): a
  literal builds a type without a parameterless constructor, or one with members only a constructor sets (records, readonly
  structs, get-only members), by binding keys to the parameters of a public constructor (§4.5); parameters not named take their
  default, else the zero value. Such a literal was `coercion-failed` before; calls that resolved without constructors resolve the
  same way (§8). Type descriptors gain `constructors`.
* Every value bounded, ADR-0016 (protocol stays `0.1`; one new error code, `writeonly-member`; no plan change): every
  collection that is read is bounded, with `"…+?"` / `"+?"` / `[?]` where the number of elements is not known and no `total` for
  a presented sequence without a reached end (§6, §10) — **behaviour change**: an endless sequence hung, and an enumerator that
  threw was `internal-error`. Set-only properties are write-only members (§3, §8; they were unknown members); `describe` gains
  `writeOnly`. Enumerable types with writable members and no sign of a collection are objects (§1.1; .NET) — **behaviour
  change**: they were lists; `[RqlKind]` / `TypeModel.TreatAsList` restore that. Members: the most derived declaration of a
  hidden name, an override of one accessor keeps the other, by-reference members are gone, base-library getters with effects
  and reflection objects are explicit-only (§3, §6). Multi-dimensional arrays are lists of rows, dates / time spans / ids / URIs
  are written as the text they are shown as, integers beyond 2^53 are exact (§1.1, §8, §12; .NET) — **behaviour change**: the
  last were rounded to a double without a word. Text scalars gain `DateOnly`, `TimeOnly` and `Version` — **behaviour change**: these had
  members, which are gone, and read as objects — and one text everywhere (map keys and concatenation used the culture's
  date form); scalar types describe as kind `scalar` (was `object`), with their literal in .NET.
* Serializer attributes, ADR-0017 (.NET; protocol stays `0.1`; no new error code, no plan change): types and members with
  `[JsonConverter]` are read and written by their converter (§13 "Serializer attributes") — **behaviour change**: they were
  built and shown member by member, and their members are now explicit-only. `[JsonIgnore]` / `[IgnoreDataMember]` members are explicit-only and no
  keys of literals, `[NonSerialized]` fields are no members — **behaviour change**: they were shown and could be set. Keys may be
  JSON names; `[JsonInclude]` setters are open to literals; discriminators of `[JsonDerivedType]` are accepted as `"$type"`.
  JSON values, `StringBuilder` and memory encode as their content (§6; they showed their members) and are written from
  literals (§8). Text scalars compare with their text (§4.1; also TypeScript dates) — **behaviour change**: that was unknown,
  so `!=` and `not` kept no item. `RqlEngine.SerializerAttributes = false` restores the attribute part.
* Results show data and what they show is taken, ADR-0018 (protocol stays `0.1`; no new error code, no plan change): a presented result
  is bounded by its size (§6 "Results"; .NET `Present`) — **behaviour change**: results up to `MaxFullResultBytes` show every element and
  level, and plain objects with an identity member show their members (they were references). A map's key has one text (§8 "Map
  keys") — **behaviour change**: keys of structs and of objects showed their `ToString`. Numbers without an entry are values of an enum
  (§8) — **behaviour change**: they were `coercion-failed` (flags: numbers, not text). Literals keep every digit (§12; .NET).
  Structs may have liveness (§13), destroyed values convert as null (§8) — **behaviour change**: they were passed on. `init` members are
  read-only to `set` (§8; .NET) — **behaviour change** — and the identity member may be set by a literal (§7) — **behaviour change**: it was
  `coercion-failed`. Inline arrays are lists (§1.1; .NET). A fraction is no key of an integer (§8) — **behaviour change**: it was rounded.
* A value has a size, ADR-0019 (protocol stays `0.1`; no new error code, no plan change): an item, cell or scalar longer than
  `maxValueBytes` (32 768, a host setting) is shortened with markers and an `output-truncated` warning (§6 "Size of a value") —
  **behaviour change**: such values were returned whole. Display numbers are exact (§6) — **behaviour change**: text showed 15 digits.
  Exact numbers compare with every digit of a literal however it is written (§12) and objects in map keys are references (§8; .NET). Adapters may wrap members (§13).
* For engine bindings (protocol stays `0.1`; no new error code, no plan change): adapters show the members of inline objects (§6; only their
  values elsewhere) — **behaviour change**: such members showed their own members; an adapter may make a struct of null (§8); configuring a member that another
  adapter removed changes nothing (§13; it was `internal-error`); `"$type"` names constructed generic types (§4.5; .NET); RQL keeps no
  collectible assembly context alive (ADR-0020; .NET).
* What results show is taken, ADR-0021 (protocol stays `0.1`; no new error code, no plan change): the agent text quotes a text inside a value exactly when it
  would not read back (§6 "Agent text") — **behaviour change**: ids, dates and paths had no quotes there, and other alphabets. Values take references as they are
  shown, object literals with a `$ref` are that object (§7 "References as text") — **behaviour change**: they were `coercion-failed`, or maps where any value is taken; a text that names no live
  object is no longer handed to adapters as a name. Results show `"$type"` where the place declares another type, and any value takes it (§4.5, §6; .NET) — **behaviour change**.
  Objects whose identity only an adapter gives are references inside values and show their `$ref` (§6; .NET) — **behaviour change**: they showed their members. Delegates are one text
  (§6; .NET) — **behaviour change**: they showed `Method` and `Target`, which are now explicit-only. `set` takes what only a member's own converter reads (§13; .NET; it was `coercion-failed`). A string on the left orders with an enum (§4.1). `TryEvaluateValue` refuses a destroyed
  value — **behaviour change**: it was passed on — and reads a bare `$name` as its text — **behaviour change**: it was null.
* From the review of the whole batch (protocol stays `0.1`; no new error code, no plan change): a `set` of a part of what it assigned before is `invalid-plan` (§8) —
  **behaviour change**: it was written into the new object without the new object's policy. One member or map key named twice in a literal is refused (§4.5; .NET) — **behaviour
  change**: the last won. A decimal fraction is no integer (.NET), nor a fraction or a number out of range a key of an integer or enum in C++ and TypeScript (§8) — **behaviour change**: they were
  rounded or cut. Excluded types are built by no literal (§4.5; .NET) — **behaviour change**; `"$type"` names no generic type over the runtime's own objects. Members of text buffers are not set
  (§13; .NET) — **behaviour change**. Integer texts past 2 000 digits are no integers (.NET). An adapter that fails to encode a value shows `error(getter-threw)` (it failed the query),
  destroyed keys show as `null`, records used as keys show their `$ref` or members, not the compiler's text (it listed ignored members) — **behaviour change** (.NET). `TryEvaluateValue` / `TryConvertValue`
  give what a host's code throws as the error (it escaped; a denial by `CanWrite` still does). Enums order by their exact numbers (.NET). Expressions nest at most 30 levels (it was 100) and are at most 100 levels deep (a chain of 1 000 `or`s, or of calls on one another without any limit, overflowed
  small stacks) — **behaviour change**: deeper ones are `syntax-error` / `invalid-plan` (§11).
* Denied members (protocol stays `0.1`; no new error code, no plan change): what the lists, maps and structs of a member hold that the host denies is
  denied with it (§8) — **behaviour change**: `set L[0]` and `set M["k"]` wrote through `[RqlReadOnly]`, `readOnly` and the per-member policy. The per-member policy is asked about members without a setter, too, when what they hold is written. An attribute whose assembly is missing costs only itself (.NET; the type was unusable).
* JSON values are compared by content on every System.Text.Json (.NET; §4.1): before version 9 numbers inside lists and objects were compared as text
  (`1` and `1.0` were two groups) and `{"a":null}` equalled `{"b":null}`. The refusal of an excluded type ends with the host's advice (§4.5; .NET).
* Excluded types are made from no value but by the host's own code (§4.5) — **behaviour change**: maps, lists, enums, text scalars, JSON values and types with a converter
  were built (.NET), and so was any excluded target that `"$type"` did not name (TypeScript, C++). An enum with an attribute whose assembly is missing works (.NET; every query of it failed).
