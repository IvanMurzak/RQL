# Agent tool contract (sample host / evaluation)

The tool layer is host-specific; this is the contract used by `SampleHost` and the evaluation runner,
recommended for MCP integrations.

| Tool | Arguments | Behaviour |
|---|---|---|
| `rql_query` | `query: string` | Read-only execution. A plan containing `set`/`call` fails with `permission-denied`. Several statements separated by `;` all run (spec §14). |
| `rql_mutate` | `query: string`, `dry_run?: bool` | Only offered when the task/host allows changes. Last stage must be `set` or `call` (or `where` / `sort` / `first` / `skip` / `select` after a `call` of read-only methods, spec §8 "Reading call results"). All-or-nothing; returns a receipt. Several statements separated by `;`: each must end with `set` / `call` (or read stages after a `call`) and is its own all-or-nothing change; nothing runs unless all parse and end with `set` / `call`, the first failure stops the rest (spec §14). |
| `rql_schema` | `type?: string` | Sources plus every reachable type with members (`name type`, `ro` when read-only under mutation, `wo` when write-only (set, never read), `ro (literals set it)` for `init` members, `literal: JSON that its converter X reads` where a converter decides, descriptions; `scalar Guid: text, e.g. "…"` for scalar types), methods, enum values. Derived types list only their added members. |

## Result rendering

* **table** (default for agents): optional diagnostic lines (`error|warning <code>: <message> — hint: <hint>`),
  a header line (`N results`, `N of M (truncated; …)` or, for a sequence too long or endless to count, `N of an unknown total (truncated)`, `DRY RUN — nothing changed;` for dry runs),
  then `col|col|…` and one row per line. Objects render as `Type#id(Name)`, structs/maps as
  `{k:v,…}`, lists as `[a,b]`. A string on its own is unquoted unless it would break the row; inside `{…}` / `[…]` it is quoted unless it reads back as that word, so a
  copied value is that value, and what was left out (`…+N`, `"abc d"…+N`) is no value (spec §6 "Agent text") (quoted strings escape only `"`, `\` and control
  characters; other Unicode, emoji included, stays raw). Fractional numbers show 15 significant digits where those are
  the number, else all it has (display numbers, spec §6), so a copied number is that number.
  A value longer than 32 768 bytes is shortened (`…+N`), with a warning that says where and how to read the rest.
  **Receipts** (`set` / `call` rows, spec §8) are compacted: when a `call` receipt has two or more rows that all share
  one method, a `method: <signature>` line follows the header and the `method` column is left out; when every row's
  `$ref` equals the reference of its result (a source-qualified call that created objects), the `$ref` column is left
  out too (the result still shows `Type#id(Name)`); and only the first 50 rows are listed, followed by
  `… N more row(s) not shown (the json format lists every row)`. So `range(0, 300) | call editor.CreateNode(…)`
  prints the signature once and 50 short result cells instead of 300 rows of `$ref|signature|result`. Hosts that need
  every row pass a larger limit (`AgentFormat.Render(result, format, maxReceiptRows)`, 0 = all) or use json. Hosts
  whose tools offer no json format replace the note after the count (`AgentFormat.Render(result, format,
  maxReceiptRows, moreRowsNote)`; `""` leaves it out). A receipt the byte budget shortens says "N of M receipt rows" and its
  hint says every change was made; it never suggests paging.
  **Shared language rules**: hosts append `RqlLanguageGuide.Rules` (TS `LANGUAGE_RULES`, C++ `rql::language_rules()`)
  to their guide; `RqlLanguageGuide.RulesFor("editor.CreateGameObject")` (TS `languageRules(createCall)`, C++
  `rql::language_rules_for(create_call)`) puts the host's own creation call into the examples instead of the
  placeholder `editor.CreateObject`. Hosts whose creation call does not take `(name, {properties})` (Unreal's
  `editor.SpawnActor(ClassName, Label, Location, …)`) supply the examples themselves: `RqlLanguageGuide.RulesWith(new
  RqlRuleExamples { CreateCall, Grid, PerEntry, Named })` (TS `languageRules({createCall, grid, perEntry, named})`, C++
  `rql::language_rules_with(rql::RuleExamples{…})`); each example left out keeps the default with the host's call.
  `Grid`, like `PerEntry`, is the whole example, range included (`range(0, 150) | call …`), so a host whose target limit
  is below the default's 300 shows a range that runs.
* **Several statements** (spec §14): request diagnostics, then one block per statement, headed `[i/n] <statement>` (one
  line, cut after 120 characters) and followed by that statement's own rendering as above, or `not run: <reason>`;
  a blank line between blocks. The tool call is an error when any statement failed or did not run; the blocks of the
  others are still in the text.
* **json**: the conformance `QueryResult` without stats (several statements: `statements`, each `text` plus `result`
  or `skipped`).

Experiment E5 compared both (see `RESULTS.md`).

## Budgets applied by the sample host

`maxRows` 50 per call (configurable per run), engine defaults otherwise (spec §10); mutation
target limit 20 unless the request raises `maxMutationTargets` (up to the host ceiling, 1000; spec §8 target limit:
editor hosts with undo should default higher, e.g. 200, and name their raise argument in `LimitArgument`; a request
outside 1 … the ceiling is refused with `invalid-value`, never clamped).
