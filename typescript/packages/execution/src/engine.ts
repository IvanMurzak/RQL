/**
 * Host-facing RQL runtime over live JS objects (port of dotnet/Rql.Execution/RqlEngine.cs):
 * sources, extension functions/stages, mutation policy, budgets, stable references.
 */
import { diagnostic, failResult, formatNumber, isTooDeep, MAX_EXPR_DEPTH, RqlError, type Budgets, type JsonObject, type QueryOptions, type QueryPlan, type QueryResult } from '@rql/contracts';
import { isIdentStart, splitStatements, tryParse } from '@rql/parser';
import { reachableTypes, typeDescriptor } from './describe.js';
import { firstAnswer, type ClassAdapter, type InterfaceAdapter, type LiteralKind, type TypeAdapter } from './adapters.js';
import { Exec, now } from './exec.js';
import { reading } from './guard.js';
import { Pipeline } from './pipeline.js';
import { runStatements } from './script.js';
import { EnumValue, TypeModel, type Ctor, type MemberAccessor, type MethodAccessor, type TypeInfo, type TypeRef } from './types.js';
import { MapEntry } from './values.js';
import { elements, isMapLike } from './collections.js';

export interface SourceRegistration {
  readonly name: string;
  readonly getter: () => unknown;
  readonly description: string | undefined;
  /**
   * The class the host declares for the source's value (for a source that yields a list: its elements' class), or undefined
   * (spec §8 known names). Known member names never evaluate a source; a source no query has read yet contributes only this.
   */
  readonly type?: Ctor | undefined;
}

/** Extension function `ns.fn(args)`: receives evaluated arguments (may include MISSING/ErrorValue). */
export type ExtensionFunction = (args: unknown[]) => unknown;

/** Per-item evaluator handed to extension stages: evaluates an argument expression with `$` = item. */
export type ArgEvaluator = (item: unknown) => unknown;

/** Extension stage `ns.stage args named=...`: maps the item stream to a new stream. */
export type StageHandler = (
  input: Iterable<unknown>,
  args: readonly ArgEvaluator[],
  named: ReadonlyMap<string, ArgEvaluator>,
) => Iterable<unknown>;

/** Host text coercion for a class target (`ctor`): the value, or undefined/null when not handled; a throw refuses. */
export type TextCoercion = (ctor: Ctor, text: string) => unknown;

export interface MutationPolicy {
  /** Host-level switch. Requests must additionally set `options.allowMutation`. */
  enabled: boolean;
  /** Optional extra allow-check per (declaring type, member). */
  canWrite?: (type: TypeInfo, member: MemberAccessor) => boolean;
  /**
   * Default per-request target limit (spec §8 target limit): requests may raise it up to `hardMaxTargets`. It guards
   * the breadth of a change, not its correctness (all-or-nothing, rollback and dry runs hold at any size): hosts that
   * record a whole stage as one undo step (editors) should use a larger default, e.g. 200.
   */
  maxTargets: number;
  /** Host ceiling no request can exceed (bounds one stage's planning, receipts and undo memory). */
  hardMaxTargets: number;
  /**
   * The name under which this host's callers raise the target limit, e.g. a tool argument `max_targets` that the host
   * maps to `budgets.maxMutationTargets` (spec §10). The mutation-limit hint advises it whether or not
   * `defaults.budgetsAdjustable` is set. Unset: `budgets.maxMutationTargets` when budgets are adjustable, otherwise
   * callers cannot raise the limit and the hint only suggests narrowing or batches.
   */
  limitArgument?: string;
  /**
   * Batch validation (spec §8): sees every planned change of a set / call stage at once (targets, members or methods,
   * coerced values or arguments) after each target passed its own checks and before anything is written or called,
   * on dry runs too. Return a reason to refuse the whole stage (→ invalid-value, nothing changed), or undefined/null.
   * A throw counts as a refusal.
   */
  validateBatch?: (records: readonly MutationRecord[]) => string | null | undefined;
  /**
   * Replaces the mutation-limit hint (spec §10): receives the stage (`set` / `call`) and the target limit; returning
   * undefined/null keeps the built-in hint. Hosts whose tools take their own limit argument name it here.
   */
  limitHint?: (op: string, limit: number) => string | null | undefined;
  /**
   * Host text coercion (spec §8): converts a string written to a struct / object type that no type adapter coerces
   * (an engine's own text form). Return the value, or undefined/null when the type is not handled (the built-in rules
   * then report the failure); throw to refuse with the message as reason.
   */
  coerceText?: TextCoercion;
  /**
   * Whether an object literal may build a value of a class (spec §4.5): true or false decides, undefined/null keeps the
   * default. The default builds plain data (structs, settings objects) and never an engine object, i.e. a class with a
   * `stableId` or `isAlive` adapter (spec §13). Return false for classes only the engine may create or whose constructors
   * have side effects: a literal written to such a class is then coercion-failed and nothing is constructed, on dry runs
   * and during overload resolution alike. Hosts that mark liveness only through the engine-wide `isAlive` hook (no
   * adapter) get no default protection and set this hook.
   */
  canConstructFromLiteral?: (ctor: Ctor) => boolean | null | undefined;
  /**
   * The literal kind of a class (spec §4.5, §13 "Literal construction"), asked before the adapters: `engine` (never built
   * from an object literal), `value` (built fresh: plain data, value-like assets) or `instanced` (built as a subobject of
   * the object it is written into, its outer); undefined/null keeps the adapters' answer or the default (stableId / isAlive
   * adapter → engine, else value). `canConstructFromLiteral` still applies afterwards (false → engine, true → an engine
   * class becomes value).
   */
  literalKindOf?: (ctor: Ctor) => LiteralKind | null | undefined;
  /**
   * Builds an empty value of a class for an object literal of kind value or instanced, given its outer (the owner of the
   * written member, the call's target, or the object an enclosing literal builds; undefined outside any object). Return
   * undefined/null to defer to the adapters' factories, then `new ctor()`. Runs while the mutation is planned, dry runs
   * included: create objects nothing references until the write.
   */
  createForLiteral?: (ctor: Ctor, outer: object | undefined) => object | null | undefined;
  /**
   * The advice that ends the engine-object refusal for a class (spec §4.5), replacing `pass an existing one (e.g.
   * ref("…"))`, e.g. "use unity.find(…) or an asset path"; undefined/null/empty keeps the default.
   * The refusal of an excluded class ends with it as well.
   */
  literalRefusalHint?: (ctor: Ctor) => string | null | undefined;
  /**
   * Runs after planning and before anything is written (not on dry-run), e.g. to record undo state of the
   * owners. Throwing vetoes the whole mutation (→ permission-denied, nothing changed).
   */
  beforeWrite?: (records: readonly MutationRecord[]) => void;
  /**
   * Runs after every write succeeded (not on dry-run or rollback), e.g. to mark the owners dirty. A throw
   * becomes a hook-threw warning; the writes stay applied. Completed calls are reported even when a later call fails.
   */
  committed?: (records: readonly MutationRecord[]) => void;
}

/** One change made (or about to be made) by `set` or `call`, as seen by host hooks. */
export interface MutationRecord {
  /** The mutation target (a stream item). */
  readonly item: object;
  /** The object whose state changes: the last reference object on the written path (e.g. the material, not the mesh). */
  readonly owner: object;
  /** The written path (`set`) or the method signature (`call`). */
  readonly member: string;
  /** The value before the change; undefined when `oldKnown` is false. */
  readonly old: unknown;
  /**
   * False when the written member is write-only (spec §3): there is no old value, so this change cannot be undone by writing
   * it back.
   */
  readonly oldKnown: boolean;
  readonly new: unknown;
  /** The invoked method for `call`. */
  readonly method?: MethodAccessor;
  /** The coerced arguments of a `call` (defaults filled in); empty for `set`. */
  readonly args: readonly unknown[];
}

export interface EngineDefaults {
  maxVisited: number;
  maxRows: number;
  maxListItems: number;
  maxDepth: number;
  timeoutMs: number;
  maxOutputBytes: number;
  /** The size of one value, an item or a cell (spec §6 "Size of a value"); a request's `budgets.maxOutputBytes` replaces it. */
  maxValueBytes: number;
  defaultRecurseDepth: number;
  /** Hard caps applied after request budgets. */
  hardMaxVisited: number;
  hardMaxRows: number;
  hardTimeoutMs: number;
  /**
   * Whether the host's callers can pass request budgets (`budgets.*`). Hosts whose tools expose no budgets argument
   * set it to false, so error hints never advise raising a budget the caller cannot reach (spec §10). The target limit
   * has its own switch, `mutations.limitArgument`.
   */
  budgetsAdjustable: boolean;
}

export type RefResolution = { ok: true; value: object } | { ok: false; error: string };

export interface EngineOptions {
  /** Type descriptors (shareable between engines). Default: a new empty model. */
  types?: TypeModel;
}

/** Most member names learned per source from undeclared (dynamic) objects (spec §8 known names). */
const MAX_LEARNED_NAMES = 200;

export class RqlEngine {
  /** Reflection model (descriptors + adapters). Replaced by a private fork on the first `addAdapter` if shared. */
  get types(): TypeModel {
    return this.model;
  }
  readonly defaults: EngineDefaults = {
    maxVisited: 1_000_000,
    maxRows: 50,
    maxListItems: 20,
    maxDepth: 16,
    timeoutMs: 2_000,
    maxOutputBytes: 65_536,
    maxValueBytes: 32_768,
    defaultRecurseDepth: 8,
    hardMaxVisited: 5_000_000,
    hardMaxRows: 10_000,
    hardTimeoutMs: 30_000,
    budgetsAdjustable: true,
  };
  readonly mutations: MutationPolicy = { enabled: false, maxTargets: 20, hardMaxTargets: 1000 };
  runtimeName = 'typescript';
  /** Liveness check for explicitly destroyed objects. Undefined = always alive. */
  isAlive: ((o: object) => boolean) | undefined;
  /** Resolves "Type#id" (type short name, id text); undefined = fall back to searching the sources. */
  resolveStableRef: ((type: string, id: string) => unknown) | undefined;
  /** When false, `$path` tracking is computed only for plans that reference `$path`. */
  alwaysTrackPaths = false;
  /**
   * How callers find an object by name on this host, e.g. `unity.find("Floor")`; ref() hints name it (spec §7).
   * Undefined: the hints suggest a generic query.
   */
  findHint: string | undefined;
  /**
   * How callers list types and their members on this host, e.g. `rql-schema` (a tool name); hints name it (spec §10).
   * Undefined: the hints say "the schema tool".
   */
  schemaHint: string | undefined;
  /**
   * Whether some type the host knows has a member of this name (case-insensitive), beyond the types reachable from the
   * sources. A name known here is never reported as a certain typo: neither by the static unknown-member check nor as the
   * cause of an empty mutation (spec §8). Undefined: only the reachable types count.
   */
  isKnownMember: ((name: string) => boolean) | undefined;

  /**
   * How callers run a mutation on this host, e.g. `rql-mutate` (a tool name); the permission-denied hint of a `set` /
   * `call` sent as a plain query names it (spec §10). Undefined: "the mutation tool".
   */
  mutateHint: string | undefined;

  /** The mutation tool as hint text. */
  get mutateTool(): string {
    return this.mutateHint !== undefined && this.mutateHint !== '' ? this.mutateHint : 'the mutation tool';
  }

  /** The schema tool as hint text. */
  get schemaTool(): string {
    return this.schemaHint !== undefined && this.schemaHint !== '' ? this.schemaHint : 'the schema tool';
  }

  /** Whether the host hook knows the member name (a throwing hook counts as no). */
  hostKnowsMember(name: string): boolean {
    try {
      return this.isKnownMember?.(name) === true;
    } catch {
      return false;
    }
  }

  /** The first registered source, shown as an example in hints (never an invented name). */
  get exampleSource(): string | undefined {
    return this.sourceMap.keys().next().value;
  }

  /** Sources whose value is a single object with a callable method of this name, as hint text, or '' (spec §10). */
  sourcesWithCallable(method: string): string {
    const names = this.sourceNamesWithCallable(method);
    if (names.length === 0) return '';
    return names.length === 1
      ? `; the source '${names[0]}' has ${method}: ${names[0]} | call ${method}(…) calls it once, ${perItemForm(names[0]!, method)} once per item`
      : `; sources with ${method}: ${names.join(', ')} (e.g. ${names[0]} | call ${method}(…) once, ${perItemForm(names[0]!, method)} once per item)`;
  }

  /** The sources whose value is a single object with a callable method of this name. */
  private sourceNamesWithCallable(method: string): string[] {
    const wanted = method.toUpperCase();
    const names: string[] = [];
    for (const s of this.sourceMap.values()) {
      let v: unknown;
      try {
        v = s.getter();
      } catch {
        continue;
      }
      if (typeof v !== 'object' || v === null || !this.alive(v)) continue;
      const info = this.types.infoOf(v);
      if (info.isList || info.isMap) continue;
      if (info.callable.some((m) => m.name.toUpperCase() === wanted)) names.push(s.name);
    }
    return names;
  }

  /**
   * The hint of an unqualified `call` on items that are not objects (numbers from range(), strings, structs): qualify the
   * method with the source that has it, so it runs once per item (spec §8, §10).
   */
  perItemCallHint(method: string): string {
    const names = this.sourceNamesWithCallable(method);
    if (names.length > 0) return `to run a source's method once per item, qualify it with the source: ${perItemForm(names[0]!, method)} ($ is the item)`;
    return (
      `call runs a method of each item, and these items have none; to run a source's method once per item qualify it: ` +
      `… | call <source>.${method}(… $ …) ($ is the item; sources: ${[...this.sourceMap.keys()].join(' ')})`
    );
  }

  /** The hint of a ref() that did not resolve: malformed text is usually a name, not a $ref. */
  refHint(reference: string): string {
    const t = reference.trim();
    const i = t.search(/[#@]/);
    const find = this.findHint !== undefined ? `look it up with ${this.findHint}` : 'look it up by name: … | where Name == "…"';
    return i <= 0 || i === t.length - 1
      ? `ref() takes a $ref from a query result (Type#id), not a name; ${find}`
      : `the object may be gone or its $ref stale; re-query it (${find}) to get a fresh $ref`;
  }

  private readonly sourceMap = new Map<string, SourceRegistration>();
  private readonly functionMap = new Map<string, ExtensionFunction>();
  private readonly stageMap = new Map<string, StageHandler>();
  private readonly handles = new WeakMap<object, number>();
  private readonly handleTargets = new Map<number, WeakRef<object>>();
  private nextHandle = 0;
  private knownMembers: { version: number; names: ReadonlyMap<string, string>; types: readonly TypeInfo[] } | undefined;

  private model: TypeModel;
  /** False while `model` may be shared with other engines (passed in via options). */
  private ownsModel: boolean;

  constructor(options: EngineOptions = {}) {
    this.model = options.types ?? new TypeModel();
    this.ownsModel = options.types === undefined;
  }

  /**
   * Registers a type adapter (spec §13): virtual/hidden/explicit-only members, encoding, coercion,
   * comparison, identity and liveness. Register adapters before running queries. A model shared with
   * other engines is forked first, so their behaviour does not change.
   */
  addAdapter<T extends object>(adapter: ClassAdapter<T>): this;
  addAdapter(adapter: InterfaceAdapter): this;
  addAdapter<T extends object>(adapter: TypeAdapter<T>): this;
  addAdapter(adapter: TypeAdapter): this {
    this.ownModel().addAdapter(adapter);
    this.knownMembers = undefined;
    return this;
  }

  /**
   * Never expose members whose declared type (or element / key / value type) matches, e.g. delegates or
   * native handles (spec §13). Configure before queries run; a shared model is forked first.
   */
  excludeTypes(excluded: (type: TypeRef) => boolean): this {
    this.ownModel().excludeTypes(excluded);
    this.knownMembers = undefined;
    return this;
  }

  private ownModel(): TypeModel {
    if (!this.ownsModel) {
      this.model = this.model.fork();
      this.ownsModel = true;
    }
    return this.model;
  }

  /**
   * Every type adapter registered on this engine, in registration order, e.g. for a host known-member hook that also
   * accepts adapter-defined members.
   */
  get adapters(): readonly TypeAdapter[] {
    return this.model.adapters;
  }

  /** The ordered adapters applying to a class, most specific first (rank, priority). */
  explain(ctor: Ctor): string[] {
    return this.model.explain(ctor);
  }

  get sources(): ReadonlyMap<string, SourceRegistration> {
    return this.sourceMap;
  }
  get functions(): ReadonlyMap<string, ExtensionFunction> {
    return this.functionMap;
  }
  get stages(): ReadonlyMap<string, StageHandler> {
    return this.stageMap;
  }

  /**
   * Register a source. `type` declares the class of its value (of its elements for a source that yields a list): its members
   * are known names before any query has read the source (spec §8), since known names never evaluate a source.
   */
  addSource(name: string, getter: () => unknown, description?: string, type?: Ctor): this {
    validateName(name, false);
    this.sourceMap.set(name, { name, getter, description, type });
    this.sourceTypes.delete(name);
    this.sourceNames.delete(name);
    this.knownMembers = undefined;
    return this;
  }

  addFunction(name: string, fn: ExtensionFunction): this {
    validateName(name, true);
    this.functionMap.set(name, fn);
    return this;
  }

  addStage(name: string, handler: StageHandler): this {
    validateName(name, true);
    this.stageMap.set(name, handler);
    return this;
  }

  // ---------------------------------------------------------------- execution

  /**
   * Executes RQL text or a QueryPlan. Text may hold several statements separated by ';' (spec §14): they run in order,
   * each with its own budgets and, in a mutation request, as its own all-or-nothing change; their results come back in
   * `statements`. Never throws for query errors (they become diagnostics).
   */
  execute(query: string | QueryPlan, budgets: Budgets = {}, options: QueryOptions = {}): QueryResult {
    if (typeof query === 'string') {
      const statements = splitStatements(query);
      if (statements.length > 1) return runStatements(statements, options, (plan) => this.execute(plan, budgets, options));
      // ";query;": drop what follows the statement and blank the separators before it, so positions stay the request's.
      const { start, end } = statements[0]!.span;
      if (start > 0 || end < query.length) query = query.slice(0, start).replaceAll(';', ' ') + query.slice(start, end);
    }
    const started = now();
    let plan: QueryPlan;
    if (typeof query === 'string') {
      const parsed = tryParse(query);
      if (!parsed.ok) {
        const fail = failResult([parsed.error]);
        fail.stats.elapsedMs = now() - started;
        return fail;
      }
      plan = parsed.plan;
    } else {
      plan = query;
      if (isTooDeep(plan)) return failResult([diagnostic('error', 'invalid-plan', `expression deeper than ${MAX_EXPR_DEPTH} levels`)]);
    }
    const x = new Exec(this, budgets, options, plan);
    let result: QueryResult;
    try {
      result = reading(x, () => new Pipeline(x).run());
    } catch (e) {
      // Last line of defence: untrusted queries must never crash the host with a raw exception.
      const name = e instanceof Error ? e.name : typeof e;
      const message = e instanceof Error ? e.message : String(e);
      result = failResult([diagnostic('error', 'internal-error', `${name}: ${message}`, 'this is an RQL runtime bug (or a host type adapter threw); please report the query')]);
    }
    result.stats = { visited: x.visited, membersRead: x.membersRead, elapsedMs: now() - started };
    return result;
  }

  // ---------------------------------------------------------------- references

  /** Stable reference string for an object: "Type#id" or session handle "Type@n". */
  refOf(o: object): string {
    const info = this.types.infoOf(o);
    const id = stableIdOf(o, info);
    return id !== undefined ? info.shortName + '#' + id : info.shortName + '@' + String(this.handleOf(o));
  }

  /**
   * Liveness (the one definition, spec §13): the first adapter verdict, else the host `isAlive` hook
   * (asked about host objects only, not about structs or engine values such as rows or map entries), else alive.
   */
  alive(o: object): boolean {
    const verdict = this.types.adapterAlive(o);
    if (verdict !== undefined) return verdict;
    if (this.isAlive === undefined) return true;
    const info = this.types.infoOf(o);
    return info.ctor === undefined || info.kind !== 'object' || this.isAlive(o);
  }

  private handleOf(o: object): number {
    const h = this.handles.get(o);
    if (h !== undefined) return h;
    const id = ++this.nextHandle;
    this.handles.set(o, id);
    this.handleTargets.set(id, new WeakRef(o));
    if ((id & 4095) === 0) {
      // Drop entries whose objects were collected so the table does not grow forever.
      for (const [k, w] of this.handleTargets) if (w.deref() === undefined) this.handleTargets.delete(k);
    }
    return id;
  }

  /**
   * Records the type of a source's value (queries call it as they read a source). Known names come from the types the
   * sources have produced, not only their current values: a source that is null right now keeps the types it had (spec §8).
   * Undeclared (dynamic) objects and a few elements of a collection are learned here, while the query reads the source,
   * because known names never evaluate a source.
   */
  noteSourceType(source: string, value: unknown): void {
    if (typeof value !== 'object' || value === null) return;
    let seen = this.sourceTypes.get(source);
    if (seen === undefined) this.sourceTypes.set(source, (seen = new Set()));
    const info = this.types.infoOf(value);
    this.learnSourceType(source, seen, value, info);
    // A few elements are sampled on every read (a source that starts empty learns its elements later); only re-iterable
    // collections, since a one-shot iterator (a generator) belongs to the query reading it.
    if ((info.isList || info.isMap) && (Array.isArray(value) || value instanceof Set || isMapLike(value))) {
      let n = 0;
      for (const e of elements(value, info)) {
        const ev = e instanceof MapEntry ? e.Value : e;
        if (typeof ev === 'object' && ev !== null) this.learnSourceType(source, seen, ev, this.types.infoOf(ev));
        if (++n >= 8) break;
      }
    }
  }

  /** Records one value's type for a source (and the members of an undeclared object, at most MAX_LEARNED_NAMES per source). */
  private learnSourceType(source: string, seen: Set<TypeInfo>, v: object, info: TypeInfo): void {
    if (!seen.has(info)) {
      seen.add(info);
      this.knownMembers = undefined;
    }
    if (info.dynamic === undefined) return;
    let names = this.sourceNames.get(source);
    if (names === undefined) this.sourceNames.set(source, (names = new Set()));
    for (const m of info.membersOf(v)) {
      if (names.size >= MAX_LEARNED_NAMES) return; // keyed-by-id objects must not grow the names without bound
      if (names.has(m.name)) continue;
      names.add(m.name);
      this.knownMembers = undefined;
    }
  }

  private readonly sourceTypes = new Map<string, Set<TypeInfo>>();
  /** Member names of undeclared (dynamic) objects learned per source while queries read it. */
  private readonly sourceNames = new Map<string, Set<string>>();

  /**
   * Reads a source the current query names once for its type when it has neither produced a value yet nor declares a type
   * (a lazy stream such as `first 0` never pulled it); known names never evaluate any other source (spec §8).
   */
  ensureSourceType(name: string): void {
    const s = this.sourceMap.get(name);
    if (s === undefined || this.sourceTypes.has(name) || (s.type !== undefined && this.types.infoForCtor(s.type) !== undefined)) return;
    try {
      this.noteSourceType(name, s.getter());
    } catch {
      // no type yet
    }
  }

  /** The types each registered source has produced so far or declares, without evaluating any (spec §8). */
  sourceTypeInfos(): { source: string; info: TypeInfo }[] {
    const out: { source: string; info: TypeInfo }[] = [];
    for (const s of this.sourceMap.values()) {
      const declared = s.type !== undefined ? this.types.infoForCtor(s.type) : undefined;
      if (declared !== undefined) out.push({ source: s.name, info: declared });
      for (const info of this.sourceTypes.get(s.name) ?? []) if (info !== declared) out.push({ source: s.name, info });
    }
    return out;
  }

  /**
   * Member names declared by any type statically reachable from the types the sources have produced or declare (plus the
   * universal key/value/count/Length), keyed by upper-cased name. Never evaluates a source (spec §8).
   */
  knownMemberNames(): ReadonlyMap<string, string> {
    const cached = this.knownMembers;
    if (cached !== undefined && cached.version === this.types.version) return cached.names;
    const names = new Map<string, string>(['key', 'value', 'count', 'Count', 'Length'].map((n) => [n.toUpperCase(), n]));
    const add = (n: string): void => {
      if (!names.has(n.toUpperCase())) names.set(n.toUpperCase(), n);
    };
    const roots = [...new Set(this.sourceTypeInfos().map((r) => r.info))];
    for (const [name, learned] of this.sourceNames) if (this.sourceMap.has(name)) for (const n of learned) add(n);
    const types = reachableTypes(this.types, roots, 1000);
    for (const t of types) for (const m of t.members) add(m.name);
    // Adapters' target classes count as known too (their virtual members included), reachable or not (spec §8): hosts add
    // only names of their own through isKnownMember.
    for (const a of this.types.adapters) {
      if (a.target === undefined) continue;
      try {
        const info = this.types.infoForCtor(a.target);
        if (info !== undefined) for (const m of info.members) add(m.name);
      } catch {
        // a class the model cannot describe adds no names
      }
    }
    this.knownMembers = { version: this.types.version, names, types };
    return names;
  }

  /**
   * Names of the known object types (statically reachable from the sources) that have a member of this name, at most
   * `max`, base types before their subclasses — for hints that suggest filtering a mixed stream (spec §10). Types in
   * `except` are skipped.
   */
  typesDeclaring(member: string, except: Iterable<TypeInfo> = [], max = 3): string[] {
    this.knownMemberNames();
    const skip = new Set(except);
    const hits = (this.knownMembers?.types ?? []).filter((t) => (t.kind === 'object' || t.kind === 'struct') && !skip.has(t) && t.find(member) !== undefined);
    // A base type that has the member covers its subclasses: name the least derived types.
    const derives = (t: TypeInfo, base: TypeInfo): boolean => {
      for (let b = t.base; b !== undefined; b = b.base) if (b === base) return true;
      return false;
    };
    return [...new Set(hits.filter((t) => !hits.some((o) => o !== t && derives(t, o))).map((t) => t.shortName))].slice(0, max);
  }

  /** Type descriptors of everything reachable from the registered sources (schema tool). */
  describeTypes(): JsonObject[] {
    const roots: TypeInfo[] = [];
    for (const s of this.sourceMap.values()) {
      let v: unknown;
      try {
        v = s.getter();
      } catch {
        continue;
      }
      if (v !== null && v !== undefined) roots.push(this.types.infoOf(v));
    }
    return reachableTypes(this.types, roots).map((t) => typeDescriptor(this.types, t, this.mutations.enabled));
  }

  /** Resolves a reference; tolerates copied display forms such as "Enemy#12(Goblin_0012)" unless only its whole id counts. */
  resolveRef(reference: string, x?: Exec, tolerant = true): RefResolution {
    // Ids may contain spaces / parentheses (asset paths): the exact text wins; copied display forms such as
    // "Enemy#12(Goblin_0012)" or "Enemy#12 Goblin" resolve through their trimmed prefix.
    const exact = reference.trim();
    const cut = exact.search(/[ (\t]/);
    const forms = cut > 0 && tolerant ? [exact, exact.slice(0, cut)] : [exact];
    const parsed = forms.map(parseRef);
    const first = parsed[0];
    if (first === undefined) {
      const short = parsed[1];
      return short !== undefined ? this.finishRef(short, this.lookup(short, x)) : { ok: false, error: `malformed reference '${exact}' (expected Type#id or Type@handle)` };
    }
    const short = parsed[1];
    // One source walk for both forms when they are stable refs of one type; handles / host resolvers are cheap lookups.
    if (short !== undefined && first.sep === '#' && short.sep === '#' && first.type === short.type && this.resolveStableRef === undefined) {
      const hits = this.searchSources(first.type, [first.id, short.id], x);
      return this.matches(first, hits[0]) ? this.finishRef(first, hits[0]) : this.finishRef(short, hits[1]);
    }
    // An exact-id match is final (a destroyed exact match is stale-ref, not a fallback to the display form).
    const found = this.lookup(first, x);
    return this.matches(first, found) || short === undefined ? this.finishRef(first, found) : this.finishRef(short, this.lookup(short, x));
  }

  private matches(ref: ParsedRef, found: unknown): found is object {
    return typeof found === 'object' && found !== null && this.types.infoOf(found).isA(ref.type);
  }

  private lookup(ref: ParsedRef, x: Exec | undefined): unknown {
    if (ref.sep === '@') return /^\s*[+-]?\d+\s*$/.test(ref.id) ? this.handleTargets.get(Number(ref.id))?.deref() : undefined;
    return this.resolveStableRef !== undefined ? this.resolveStableRef(ref.type, ref.id) : this.searchSources(ref.type, [ref.id], x)[0];
  }

  private finishRef(ref: ParsedRef, found: unknown): RefResolution {
    if (!this.matches(ref, found)) {
      return { ok: false, error: `reference '${ref.text}' does not resolve to a live object` };
    }
    if (!this.alive(found)) return { ok: false, error: `reference '${ref.text}' points to a destroyed object` };
    return { ok: true, value: found };
  }

  /**
   * Fallback resolution: one walk finding the objects with each of `ids` (in order of preference); nodes
   * count toward the calling query's budgets and results are cached per query.
   */
  private searchSources(type: string, ids: readonly string[], x: Exec | undefined): readonly (object | undefined)[] {
    const key = type + '#' + ids.join('\u0000');
    const cached = x?.refCache.get(key);
    if (cached !== undefined) return cached;
    const found = this.searchSourcesCore(type, ids, x);
    x?.refCache.set(key, found);
    return found;
  }

  /** Bounded walk over owning members of all sources. */
  private searchSourcesCore(type: string, ids: readonly string[], x: Exec | undefined): (object | undefined)[] {
    const hits: (object | undefined)[] = ids.map(() => undefined);
    const visited = new Set<object>();
    const stack: { o: object; depth: number }[] = [];
    for (const s of this.sourceMap.values()) {
      const v = s.getter();
      if (typeof v === 'object' && v !== null) stack.push({ o: v, depth: 0 });
    }
    let budget = this.defaults.maxVisited;
    while (stack.length > 0 && budget-- > 0) {
      x?.visit();
      const { o, depth } = stack.pop()!;
      if (visited.has(o)) continue;
      visited.add(o);
      const info = this.types.infoOf(o);
      if (info.isList || info.isMap) {
        const mark = stack.length;
        try {
          for (const e of elements(o, info)) {
            const ev = e instanceof MapEntry ? e.Value : e;
            if (typeof ev === 'object' && ev !== null && !(ev instanceof EnumValue)) stack.push({ o: ev, depth });
          }
        } catch (e) {
          // Nobody named this collection: one that throws gives the elements before, an endless one none (they would use up
          // the search), and the search goes on.
          if (!(e instanceof RqlError) || (e.code !== 'getter-threw' && e.code !== 'budget-exceeded')) throw e;
          if (e.code === 'budget-exceeded') stack.length = mark;
        }
        continue;
      }
      if (!info.isObject) continue;
      if (info.isA(type)) {
        const k = ids.indexOf(stableIdOf(o, info) ?? '\u0000');
        if (k === 0) return [o, ...hits.slice(1)]; // the most preferred form: done
        if (k > 0 && hits[k] === undefined) hits[k] = o;
      }
      if (depth >= 32) continue;
      for (const m of info.implicitMembersOf(o)) {
        if (!m.owning || m.declaredScalar) continue;
        let v: unknown;
        try {
          v = m.get(o);
        } catch {
          continue;
        }
        if (typeof v === 'object' && v !== null && this.types.infoOf(v).kind !== 'struct') stack.push({ o: v, depth: depth + 1 });
      }
    }
    return hits;
  }
}

interface ParsedRef {
  readonly text: string;
  readonly type: string;
  readonly sep: '#' | '@';
  readonly id: string;
}

function parseRef(text: string): ParsedRef | undefined {
  const i = text.search(/[#@]/);
  if (i <= 0 || i === text.length - 1) return undefined;
  return { text, type: text.slice(0, i), sep: text[i] as '#' | '@', id: text.slice(i + 1) };
}

/** The "#id" part of a stable reference: adapter identity first, then the id member; undefined = none. */
function stableIdOf(o: object, info: TypeInfo): string | undefined {
  const sid = firstAnswer(info.adapterSet.stableId, (a) => a.stableId!(o));
  if (sid !== undefined) return sid;
  const idm = info.idMemberOf(o);
  if (idm === undefined) return undefined;
  let id: unknown;
  try {
    id = idm.get(o);
  } catch {
    id = null;
  }
  return id === null || id === undefined ? undefined : idText(id);
}

function idText(id: unknown): string {
  if (typeof id === 'number') return formatNumber(id);
  if (id instanceof EnumValue) return id.name;
  return String(id);
}

function validateName(name: string, namespaced: boolean): void {
  if (name.length === 0) throw new Error('name required');
  for (const part of name.split('.')) {
    if (part.length === 0 || !isIdentStart(part.charCodeAt(0))) throw new Error(`invalid name '${name}'`);
  }
  if (namespaced && !name.includes('.')) throw new Error(`extension names must be namespaced (ns.name): '${name}'`);
}

/** The source-qualified call text of a hint: … | call src.M(… $ …). */
function perItemForm(source: string, method: string): string {
  return `… | call ${source}.${method}(… $ …)`;
}
