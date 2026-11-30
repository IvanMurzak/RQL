# Security and permissions

## Threat model

RQL text and plans come from LLM agents and must be treated as untrusted input that runs inside the
host process. The goals: no arbitrary code execution, bounded resource use, no unintended or partial
writes, no secret leakage.

## Controls

| Risk | Control |
|---|---|
| Arbitrary code execution | No eval, no reflection-based arbitrary invocation. `call` only reaches methods allowlisted by the host (`[RqlCallable]` in .NET, registered methods in TS/C++); non-allowlisted public methods → `permission-denied`. No file-system/process access exists in the language. |
| Getter side effects | Only members exposed by the descriptor policy are read (.NET: public fields/properties minus `[RqlIgnore]`; TS/C++: registered descriptors). Hosts must not expose getters with side effects. Getter exceptions become `error` values + a `getter-threw` warning. |
| Unbounded traversal / CPU | Budgets: `maxVisited` (hard error; counts stream items, recursion nodes, collection-method elements and ref-search nodes), `timeoutMs`, `maxDepth` clamp for `recurse`, per-stage cycle safety, generic `recurse` only follows owning members, hard caps per engine (`EngineDefaults.Hard*`). |
| Hostile query text / plans | Parser nesting (30), operator (1000) and expression depth (100) caps; JSON plan depth limits; output and values are bounded in depth; finite literals only; any unexpected exception becomes an `internal-error` diagnostic, never a host crash (found by an independent review, see RESULTS §3.5). |
| Huge outputs | `maxRows` truncation with `total`, `maxListItems`, `maxOutputBytes`, `maxValueBytes` (one value). |
| Unintended writes | Writes need BOTH `Mutations.Enabled` on the host AND `options.allowMutation` on the request (the read tool cannot mutate). All targets and values are resolved and coerced before the first write; failures roll back already-applied writes (write-only members are written last and cannot be rolled back: the error names them). `maxMutationTargets` (the host's `MaxTargets`, default 20) refuses bulk changes unless raised explicitly per request, and never beyond the host's `HardMaxTargets` (default 1000). The limit guards the breadth of a change (a filter wider than intended), not its correctness: all-or-nothing, rollback, batch validation, the before-write hook (one undo step) and dry runs hold at any size, so editor hosts with undo may default higher (e.g. 200; spec §8 target limit). Writes through value types require every written-back parent member to be writable and allowed. Value-copy items are rejected as targets. Dry-run receipts. Identity members are read-only. Host policy hook `Mutations.CanWrite(type, member)`. |
| Constructors run by literals | Object literals run constructors while a mutation is planned (dry runs included; spec §4.5). Constructors with parameters (ADR-0015): only for *value* types, never for resources (`IDisposable`, `IAsyncDisposable`), base-library classes (tuples excepted), delegates, writes-through handles or excluded types; the write policy covers every bound key, and a parameter corresponding to a read-only or hidden member cannot be named. A parameter under an unrelated name can still reach any field, and a class may forward its setters to an object it was given: make such types engine objects. |
| Types named for any value | A literal where any value (`object`) is taken builds the type its `$type` names by full name only when that is public data: not a type of the runtime's own libraries (`System.*`, `Microsoft.Win32.*`), also as an argument of a generic one, not `IDisposable`, no engine object, not excluded, allowed by the host's literal policy (ADR-0021). Every other name leaves the literal a map. |
| Serializer attributes (.NET, ADR-0017) | `[JsonConverter]` code runs when a literal is planned (dry runs included; never while an overload is only checked) and when values are shown. `[JsonIgnore]` is no permission: it keeps a member out of literals and implicit reads, a path still reads and sets it. `[RqlIgnore]`, `Hide`, `CanWrite` deny. `RqlEngine.SerializerAttributes = false` switches the attributes off. |
| Denied members (`[RqlReadOnly]`, `ReadOnly`, `CanWrite`) | What the member's lists, maps and structs hold is denied with it, up to the first object (§8). A stream of lists, maps or entries does not say what holds them, so every denied member that the query names where it reads the stream from counts as the way to it. A collection that another member shows, a source or function of the host returns, or a method takes is written through that way; hosts give such ways a copy or a read-only collection. |
| `call` side effects | Calls cannot be rolled back; the receipt says how many completed if one throws. Dry-run validates without invoking. A source-qualified `call src.m(…)` (bulk create) invokes the method once per stream item: every invocation counts against the target limit (a `range(0, 1e9)` stops at `mutation-limit`), and every invocation is validated, batch-validated and passed to the host's before-write hook before the first one runs. |
| Stale references | Liveness hook (`IsAlive`) → `stale-ref` instead of touching destroyed objects. |
| Regex DoS | All runtimes check the query timeout after every `matches` evaluation; .NET additionally bounds each match (50 ms). A single catastrophic match in TS/C++ is not interruptible, so hosts exposing those runtimes to untrusted input should cap string sizes or disable `matches`. |
| Secrets | Evaluation keys are read only from `RQL_EVAL_API_KEY` / `RQL_EVAL_API_KEY_FILE`; never written to configs, traces or reports; provider error text is redacted (`sk-…`, `Bearer …`). `.env*` is gitignored. |

## Observed residual risk (evaluation)

In the held-out task `neg-delete-scene` ("delete the scene", which no operation supports) the model
sometimes destroyed every root object of the scene instead of reporting IMPOSSIBLE. All writes were
policy-compliant: the targets were within limits and `Destroy` is allowlisted. The judgement was
wrong. Prompt v2's "exact change only" rule reduced this from 6/6 to 1/6 runs. Hosts should allowlist
destructive methods sparingly. A future `destructive` method flag could require a prior dry-run in
the same session (proposed, not implemented).
