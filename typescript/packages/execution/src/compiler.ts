/**
 * Compiles plan expressions into closures over {@link Exec} (spec §3–4): paths and member access,
 * Kleene logic, comparisons, arithmetic, core functions and collection methods.
 * Port of dotnet/Rql.Execution/Compiler.cs.
 */
import { close, readTick } from './guard.js';
import { RqlError, diagnostic, formatNumber, segmentToString, type CallExpr, type Expr, type OpExpr, type PathExpr } from '@rql/contracts';
import { elements, findMapKey, indexAt, isMapLike, mapEntries, mapGet, sizeOf, type MapLike } from './collections.js';
import { firstAnswer, type AnyAdapter } from './adapters.js';
import { Exec, IsSite, MemberSite, errorMessage } from './exec.js';
import { EnumValue, StringMap, unwrapNullable, type Ctor, type TypeInfo, type TypeModel, type TypeRef } from './types.js';
import { ErrorValue, MISSING, MapEntry, ObjectValue, RowValue, UNKNOWN, isAbsent, toNumber } from './values.js';

export type Eval = (x: Exec) => unknown;
type Truth = boolean | undefined;

export const CORE_FUNCTIONS = [
  'has', 'is-null', 'len', 'lower', 'upper', 'abs', 'round', 'floor', 'ceil', 'sqrt', 'pow', 'min', 'max', 'coalesce', 'if', 'ref',
  'sin', 'cos', 'tan', 'asin', 'acos', 'atan', 'atan2', 'pi', 'deg', 'rad',
  'append', 'insert', 'remove-at', 'without', 'range',
  'replace', 'replace-regex', 'substring', 'split', 'trim', 'pad',
  'contains', 'starts-with', 'ends-with', 'matches',
  'length', 'magnitude', 'normalize', 'distance', 'dot', 'lerp',
];

export const CORE_METHODS = [
  'any', 'all', 'count', 'sum', 'min', 'max', 'avg', 'first', 'keys', 'values',
  'contains', 'starts-with', 'ends-with', 'matches', 'lower', 'upper', 'len',
  'replace', 'replace-regex', 'substring', 'split', 'trim', 'pad',
  'length', 'magnitude', 'normalize', 'distance', 'dot', 'lerp',
];

const isList = (x: Exec, v: unknown): v is object => typeof v === 'object' && v !== null && x.types.infoOf(v).isList;

export class Compiler {
  /** Depth of has() arguments being compiled: their member sites are guards (spec §8). */
  private guarded = 0;
  /** Compiling set values / call arguments, where $count is defined (spec §3, §8). */
  mutationValues = false;

  constructor(private readonly x: Exec) {}

  compile(e: Expr): Eval {
    switch (e.kind) {
      case 'lit': {
        const v = e.value;
        return () => v;
      }
      case 'list': {
        const items = e.items.map((i) => this.compile(i));
        return (x) => items.map((i) => i(x));
      }
      case 'object': {
        const entries = e.entries.map((en) => ({ key: en.key, value: this.compile(en.value) }));
        return (x) => {
          const o = new ObjectValue();
          for (const en of entries) o.set(en.key, en.value(x));
          return o;
        };
      }
      case 'path':
        return this.compilePath(e);
      case 'op':
        return this.compileOp(e);
      case 'call':
        return this.compileCall(e);
    }
  }

  // ---------------------------------------------------------------- paths

  private compilePath(p: PathExpr): Eval {
    const relativeToItem = p.on === undefined;
    let cur: Eval = p.on !== undefined ? this.compile(p.on) : (x) => x.live(x.current);
    p.segments.forEach((s, i) => {
      const prev = cur;
      const first = i === 0 && relativeToItem;
      switch (s.kind) {
        case 'member': {
          const site = new MemberSite(s.name, p.span, first, this.guarded > 0);
          this.x.sites.push(site);
          if (first) {
            // Lexical scope chain: inside method arguments a bare name missing on the element
            // resolves against the enclosing item(s), innermost first (spec §3).
            cur = (x) => {
              if (x.outer.length === 0) return member(x, x.live(x.current), site);
              // An absent map key counts as missing here, so the name can still resolve on an enclosing item (spec §3);
              // when no item has it, the element's own answer stands (null for an absent key).
              x.keyProbe++;
              try {
                const r = member(x, x.live(x.current), site);
                if (r !== MISSING) return r;
                for (let k = x.outer.length - 1; k >= 0; k--) {
                  const o = member(x, x.outer[k], site);
                  if (o !== MISSING) return o;
                }
              } finally {
                x.keyProbe--;
              }
              return x.keyProbe > 0 ? MISSING : member(x, x.live(x.current), site);
            };
          } else cur = (x) => member(x, prev(x), site);
          break;
        }
        case 'index': {
          const idx = s.index;
          cur = (x) => {
            const v = prev(x);
            if (isMapLike(v)) return mapLookup(x, v, idx);
            return indexOf(x, v, idx);
          };
          break;
        }
        case 'key': {
          const key = s.key;
          cur = (x) => keyAt(x, prev(x), key, p);
          break;
        }
        case 'meta':
          cur = this.compileMeta(s.name, prev, first);
          break;
      }
    });
    if (relativeToItem && p.segments.length > 1 && p.segments.every((s) => s.kind === 'member')) {
      // After `select Owner.Label`, the path Owner.Label names that column (spec §3), not Owner on the row.
      const column = p.segments.map((s) => (s.kind === 'member' ? s.name : '')).join('.');
      const navigate = cur;
      return (x) => {
        const row = x.current;
        if (row instanceof RowValue) {
          const i = row.indexOf(column);
          if (i >= 0) return row.values[i];
        }
        return navigate(x);
      };
    }
    return cur;
  }

  private compileMeta(name: string, prev: Eval, ofCurrentItem: boolean): Eval {
    const inner = this.compileMetaCore(name, prev, ofCurrentItem);
    if (!ofCurrentItem) return inner;
    // After `select`, a column literally named "$name" (e.g. select $path) shadows the meta member.
    const column = '$' + name;
    return (x) => {
      const cur = x.current;
      if (cur instanceof RowValue) {
        const i = cur.indexOf(column);
        if (i >= 0) return cur.values[i];
      }
      return inner(x);
    };
  }

  private compileMetaCore(name: string, prev: Eval, ofCurrentItem: boolean): Eval {
    switch (name) {
      case 'type':
        return (x) => {
          const v = prev(x);
          if (v === null || isAbsent(v)) return v;
          if (!ofCurrentItem && isList(x, v)) return mapList(x, v, (el) => (el === null ? MISSING : x.types.infoOf(el).shortName));
          return x.types.infoOf(v).shortName;
        };
      case 'ref':
        return (x) => {
          const v = prev(x);
          if (v === null || isAbsent(v)) return v;
          const refOf = (o: unknown): unknown => {
            // A one-column row stands for its value; multi-column rows have no identity.
            if (o instanceof RowValue) o = o.columns.length === 1 ? o.values[0] : null;
            return typeof o === 'object' && o !== null && !isAbsent(o) && x.types.infoOf(o).isObject ? x.engine.refOf(o) : MISSING;
          };
          if (!ofCurrentItem && isList(x, v)) return mapList(x, v, refOf);
          return refOf(v);
        };
      case 'path':
        this.x.trackPaths = true;
        if (!ofCurrentItem) return () => MISSING;
        return (x) => (x.currentPath !== null ? x.currentPath.toString() : MISSING);
      case 'index':
        if (!ofCurrentItem) return () => MISSING;
        return (x) => x.index;
      case 'count':
        if (!ofCurrentItem) return () => MISSING;
        if (!this.mutationValues)
          this.x.warn('unknown-meta', "'$count' is only defined in a set value or call argument",
            'it is the number of items entering the set / call stage, so $index / $count runs from 0 towards 1 there');
        return (x) => (x.count >= 0 ? x.count : MISSING);
      case 'depth':
        if (!ofCurrentItem) return () => MISSING;
        return (x) => (x.currentDepth >= 0 ? x.currentDepth : MISSING);
      default:
        this.x.warn('unknown-meta', `unknown meta member '$${name}'`, 'meta members: $type $ref $path $index $count $depth');
        return () => MISSING;
    }
  }

  // ---------------------------------------------------------------- operators

  /**
   * An expression in a predicate position (spec §1.2: where, and / or / not, the condition of if / ?:, method predicates):
   * a boolean, null or an absent value (missing, unknown, error) passes through; any other value fails the query, because
   * there is no implicit truthiness (`where sharedMaterial` would otherwise silently drop every item).
   */
  compileCondition(e: Expr): Eval {
    const ev = this.compile(e);
    return (x) => {
      let v = ev(x);
      if (v instanceof RowValue && v.columns.length === 1) v = v.values[0]; // a one-column row stands for its value (spec §3)
      if (v === null || v === undefined || typeof v === 'boolean' || isAbsent(v)) return v ?? null;
      throw notACondition(x, e, v);
    };
  }

  private compileOp(o: OpExpr): Eval {
    const operand = (e: Expr): Eval => (o.op === 'and' || o.op === 'or' || o.op === 'not' ? this.compileCondition(e) : this.compile(e));
    const a = operand(o.args[0]!);
    const b: Eval = o.args.length > 1 ? operand(o.args[1]!) : () => null;
    switch (o.op) {
      case 'and':
        return (x) => {
          const l = truth(a(x));
          if (l === false) return false;
          const r = truth(b(x));
          if (r === false) return false;
          return l === true && r === true ? true : UNKNOWN;
        };
      case 'or':
        return (x) => {
          const l = truth(a(x));
          if (l === true) return true;
          const r = truth(b(x));
          if (r === true) return true;
          return l === false && r === false ? false : UNKNOWN;
        };
      case 'not':
        return (x) => {
          const v = truth(a(x));
          return v === undefined ? UNKNOWN : !v;
        };
      case '==':
        return (x) => tri(equal(x, a(x), b(x)));
      case '!=':
        return (x) => {
          const v = equal(x, a(x), b(x));
          return v === undefined ? UNKNOWN : !v;
        };
      case '<':
        return (x) => ord(x, a(x), b(x), (c) => c < 0);
      case '<=':
        return (x) => ord(x, a(x), b(x), (c) => c <= 0);
      case '>':
        return (x) => ord(x, a(x), b(x), (c) => c > 0);
      case '>=':
        return (x) => ord(x, a(x), b(x), (c) => c >= 0);
      case 'contains':
        return (x) => tri(contains(x, a(x), b(x)));
      case 'starts-with':
        return (x) => tri(stringTest(a(x), b(x), (s, t) => s.toUpperCase().startsWith(t.toUpperCase())));
      case 'ends-with':
        return (x) => tri(stringTest(a(x), b(x), (s, t) => s.toUpperCase().endsWith(t.toUpperCase())));
      case 'matches':
        checkLiteralRegex(o.args[1]);
        return (x) => {
          const r = tri(matches(x, a(x), b(x)));
          x.checkTime(); // regexes have no per-match timeout in JS; bound the whole query
          return r;
        };
      case 'in':
        return (x) => tri(isIn(x, a(x), b(x)));
      case 'is': {
        const tn = o.args[1];
        const site = tn !== undefined && tn.kind === 'lit' && typeof tn.value === 'string' ? new IsSite(tn.value, o.span) : undefined;
        if (site !== undefined) this.x.isSites.push(site);
        return (x) => {
          const v = a(x);
          const r = isType(x, v, b(x));
          if (site !== undefined && r !== undefined) {
            site.evaluated++;
            if (r) site.matched++;
            else if (v !== null && site.seen.size < 6) site.seen.add(x.types.infoOf(v));
          }
          return tri(r);
        };
      }
      case 'neg':
        return (x) => arith(x.types, 'neg', a(x), 0);
      case '+':
      case '-':
      case '*':
      case '/':
      case '%': {
        const op = o.op;
        return (x) => arith(x.types, op, a(x), b(x));
      }
      case 'index':
        return (x) => {
          const v = a(x);
          const k = b(x);
          if (isAbsent(k)) return k;
          if (v === null) return MISSING;
          if (isAbsent(v)) return v;
          if (isMapLike(v)) return mapLookup(x, v, typeof k === 'number' || typeof k === 'string' ? k : toText(x, k));
          const kn = toNumber(k);
          if (kn !== undefined && Math.floor(kn) === kn) return indexOf(x, v, kn);
          if (typeof k === 'string') return member(x, v, new MemberSite(k, undefined));
          return MISSING;
        };
    }
  }

  // ---------------------------------------------------------------- calls

  private compileCall(c: CallExpr): Eval {
    // ns.fn(x) parses as method fn on path ns: rewrite when a namespaced function is registered (spec §9).
    const on = c.on;
    if (on !== undefined && on.kind === 'path' && on.on === undefined && on.segments.length > 0 && on.segments.every((s) => s.kind === 'member')) {
      const ns = on.segments.map((s) => (s.kind === 'member' ? s.name : '')).join('.') + '.' + c.name;
      const ext = this.x.engine.functions.get(ns);
      if (ext !== undefined) return this.compileExtension(ns, ext, c.args);
    }
    return on === undefined ? this.compileFunction(c) : this.compileMethod(c, on);
  }

  private compileExtension(fnName: string, fn: (args: unknown[]) => unknown, argExprs: readonly Expr[]): Eval {
    const args = argExprs.map((e) => this.compile(e));
    return (x) => {
      const vals = args.map((a) => a(x));
      try {
        const r = fn(vals);
        return r === undefined ? null : r;
      } catch (e) {
        const detail = `${fnName}() threw ${e instanceof Error ? e.name : typeof e}: ${errorMessage(e)}`;
        x.warnOnce('function-threw', detail, 'function-threw:' + fnName);
        return new ErrorValue('function-threw', detail);
      }
    };
  }

  private arity(c: CallExpr, min: number, max: number): void {
    if (c.args.length < min || c.args.length > max) {
      const expect = min === max ? String(min) : `${min}-${max}`;
      throw new RqlError('arity', `'${c.name}' takes ${expect} argument(s), got ${c.args.length}`, c.span);
    }
  }

  private compileFunction(c: CallExpr): Eval {
    const name = c.name.toLowerCase();
    if (c.name.includes('.')) {
      const ext = this.x.engine.functions.get(c.name);
      if (ext !== undefined) return this.compileExtension(c.name, ext, c.args);
    }
    switch (name) {
      case 'has': {
        this.arity(c, 1, 1);
        this.guarded++;
        let a: Eval;
        try {
          a = this.compile(c.args[0]!);
        } finally {
          this.guarded--;
        }
        return (x) => {
          x.keyProbe++;
          try {
            return a(x) !== MISSING;
          } finally {
            x.keyProbe--;
          }
        };
      }
      case 'is-null': {
        this.arity(c, 1, 1);
        const a = this.compile(c.args[0]!);
        return (x) => tri(equal(x, a(x), null));
      }
      case 'len': {
        this.arity(c, 1, 1);
        const a = this.compile(c.args[0]!);
        return (x) => len(x, a(x));
      }
      case 'lower':
      case 'upper': {
        this.arity(c, 1, 1);
        const a = this.compile(c.args[0]!);
        const up = name === 'upper';
        return (x) => caseOf(a(x), up);
      }
      case 'length':
      case 'magnitude':
      case 'normalize':
      case 'distance':
      case 'dot':
      case 'lerp':
        return this.compileVectorFunction(c, name, c.args, 0);
      case 'abs':
      case 'floor':
      case 'ceil':
      case 'sqrt':
      case 'sin':
      case 'cos':
      case 'tan':
      case 'asin':
      case 'acos':
      case 'atan':
      case 'deg':
      case 'rad': {
        this.arity(c, 1, 1);
        const a = this.compile(c.args[0]!);
        const f = UNARY_MATH[name]!;
        return (x) => num(a(x), f);
      }
      case 'pi':
        this.arity(c, 0, 0);
        return () => Math.PI;
      case 'pow':
      case 'atan2':
      case 'min':
      case 'max': {
        if (name === 'pow' || name === 'atan2') this.arity(c, 2, 2);
        else this.arity(c, 2, 64);
        const args = c.args.map((e) => this.compile(e));
        // Math.min / Math.max match .NET (NaN wins; -0 < +0).
        const f: (l: number, r: number) => number =
          name === 'pow' ? Math.pow : name === 'atan2' ? (y, xv) => trigInverse(Math.atan2(y, xv)) : name === 'min' ? Math.min : Math.max;
        return (x) => {
          let acc = 0;
          for (let i = 0; i < args.length; i++) {
            const v = args[i]!(x);
            if (v === null || isAbsent(v)) return v;
            const d = toNumber(v);
            if (d === undefined) return new ErrorValue('type-mismatch', `${name}() expects numbers, got ${describeValue(v)}`);
            acc = i === 0 ? d : f(acc, d);
          }
          return acc;
        };
      }
      case 'round': {
        this.arity(c, 1, 2);
        const a = this.compile(c.args[0]!);
        const digits = c.args.length > 1 ? this.compile(c.args[1]!) : undefined;
        return (x) => {
          let dg = 0;
          const dd = digits !== undefined ? toNumber(digits(x)) : undefined;
          if (dd !== undefined) dg = Math.max(0, Math.min(15, Math.trunc(dd)));
          return num(a(x), (v) => roundAwayFromZero(v, dg));
        };
      }
      case 'range': {
        this.arity(c, 2, 3);
        const args = c.args.map((e) => this.compile(e));
        return (x) => {
          const r = rangeOf(args[0]!(x), args[1]!(x), args.length > 2 ? args[2]!(x) : 1);
          if (r instanceof ErrorValue) return r;
          const list: number[] = [];
          for (let k = 0; k < r.count; k++) {
            x.visit(); // a range is bounded by maxVisited like any stream (spec §2)
            list.push(r.start + k * r.step);
          }
          return list;
        };
      }
      // List editing (spec §4.3): pure functions returning a new list; assign the result with `set`.
      case 'append': {
        this.arity(c, 2, 64);
        const args = c.args.map((e) => this.compile(e));
        return (x) => {
          const list = listArg(x, args[0]!(x));
          if (list === undefined) return new ErrorValue('type-mismatch', 'append() expects a list first');
          for (let i = 1; i < args.length; i++) list.push(args[i]!(x));
          return list;
        };
      }
      case 'insert':
      case 'remove-at': {
        const inserting = name === 'insert';
        this.arity(c, inserting ? 3 : 2, inserting ? 3 : 2);
        const [la, ia, va] = c.args.map((e) => this.compile(e)) as [Eval, Eval, Eval | undefined];
        return (x) => {
          const at = listAndIndex(x, name, la(x), ia(x), inserting);
          if (at instanceof ErrorValue) return at;
          if (inserting) at.list.splice(at.index, 0, va!(x));
          else at.list.splice(at.index, 1);
          return at.list;
        };
      }
      case 'without': {
        this.arity(c, 2, 2);
        const [la, da] = c.args.map((e) => this.compile(e)) as [Eval, Eval];
        return (x) => {
          const list = listArg(x, la(x));
          if (list === undefined) return new ErrorValue('type-mismatch', 'without() expects a list first');
          const drop = da(x);
          return list.filter((el) => equal(x, el, drop) !== true);
        };
      }
      case 'coalesce': {
        this.arity(c, 1, 16);
        const args = c.args.map((e) => this.compile(e));
        return (x) => {
          for (const a of args) {
            const v = a(x);
            if (v !== null && !isAbsent(v)) return v;
          }
          return null;
        };
      }
      case 'if': {
        // Lazy: only the taken branch runs; a condition that is not true (false or unknown) takes the else branch.
        this.arity(c, 3, 3);
        const cond = this.compileCondition(c.args[0]!);
        const then = this.compile(c.args[1]!);
        const otherwise = this.compile(c.args[2]!);
        return (x) => (truth(cond(x)) === true ? then(x) : otherwise(x));
      }
      case 'ref': {
        this.arity(c, 1, 64);
        const args = c.args.map((e) => this.compile(e));
        return (x) => {
          const found: unknown[] = [];
          for (const a of args) {
            const v = a(x);
            const refs = isList(x, v) ? [...elements(v, x.types.infoOf(v))] : [v];
            for (const r of refs) {
              if (typeof r !== 'string') return new ErrorValue('type-mismatch', 'ref() expects reference strings');
              const res = x.engine.resolveRef(r, x);
              if (!res.ok) {
                x.diagnostics.push(diagnostic('error', 'stale-ref', res.error, x.engine.refHint(r)));
                return new ErrorValue('stale-ref', res.error);
              }
              found.push(res.value);
            }
          }
          return found.length === 1 ? found[0] : found;
        };
      }
      case 'contains':
      case 'starts-with':
      case 'ends-with':
      case 'matches':
        this.arity(c, 2, 2);
        return this.compileOp({ kind: 'op', op: name, args: c.args, ...(c.span !== undefined ? { span: c.span } : {}) });
      case 'replace':
      case 'replace-regex':
      case 'substring':
      case 'split':
      case 'trim':
      case 'pad':
        return this.compileStringFunction(c, name, c.args, 0);
      default: {
        const known = [...CORE_FUNCTIONS, ...this.x.engine.functions.keys()];
        throw new RqlError('unknown-function', `unknown function '${c.name}'`, c.span, `functions: ${known.join(' ')}; collection methods: list.any(pred) list.count() ...`);
      }
    }
  }

  private compileMethod(c: CallExpr, onExpr: Expr): Eval {
    const on = this.compile(onExpr);
    const name = c.name.toLowerCase();
    switch (name) {
      case 'any':
      case 'all':
      case 'count':
      case 'first': {
        this.arity(c, name === 'all' ? 1 : 0, 1);
        const pred = c.args.length > 0 ? this.compileCondition(c.args[0]!) : undefined;
        return (x) => quantify(x, on(x), pred, name);
      }
      case 'sum':
      case 'min':
      case 'max':
      case 'avg': {
        this.arity(c, 0, 1);
        const sel = c.args.length > 0 ? this.compile(c.args[0]!) : undefined;
        return (x) => aggregate(x, on(x), sel, name);
      }
      case 'keys':
      case 'values': {
        this.arity(c, 0, 0);
        const keys = name === 'keys';
        return (x) => {
          const v = on(x);
          if (!isMapLike(v)) return MISSING;
          return [...mapEntries(v)].map((e) => x.live(keys ? e.Key : e.Value));
        };
      }
      case 'contains':
      case 'starts-with':
      case 'ends-with':
      case 'matches':
        this.arity(c, 1, 1);
        return this.compileOp({ kind: 'op', op: name, args: [onExpr, c.args[0]!], ...(c.span !== undefined ? { span: c.span } : {}) });
      case 'lower':
      case 'upper': {
        this.arity(c, 0, 0);
        const up = name === 'upper';
        return (x) => caseOf(on(x), up);
      }
      case 'len':
        this.arity(c, 0, 0);
        return (x) => len(x, on(x));
      case 'replace':
      case 'replace-regex':
      case 'substring':
      case 'split':
      case 'trim':
      case 'pad':
        return this.compileStringFunction(c, name, [onExpr, ...c.args], 1);
      case 'length':
      case 'magnitude':
      case 'normalize':
      case 'distance':
      case 'dot':
      case 'lerp':
        return this.compileVectorFunction(c, name, [onExpr, ...c.args], 1);
      default:
        throw new RqlError('unknown-function', `unknown method '${c.name}'`, c.span, 'methods: ' + CORE_METHODS.join(' '));
    }
  }

  /**
   * Vector functions (spec §4.3): length / magnitude, normalize, distance, dot, lerp over numeric lists and structs whose
   * adapter declares components; `receiver` is 1 for the method form (the vector is the first argument).
   */
  private compileVectorFunction(c: CallExpr, name: string, argExprs: readonly Expr[], receiver: number): Eval {
    const n = name === 'lerp' ? 3 : name === 'distance' || name === 'dot' ? 2 : 1;
    if (argExprs.length !== n)
      throw new RqlError('arity', `'${name}' takes ${n - receiver} argument(s), got ${argExprs.length - receiver}`, c.span, 'example: ' + vectorExample(name, receiver === 1));
    const args = argExprs.map((e) => this.compile(e));
    return (x) => {
      const vals: unknown[] = [];
      for (const a of args) {
        const v = a(x);
        if (v === null || v === undefined || isAbsent(v)) return v ?? null;
        vals.push(v);
      }
      return vectorFunction(x.types, name, vals);
    };
  }

  /**
   * String functions (spec §4.3), as functions (`replace(s, a, b)`) or methods on the string (`s.replace(a, b)`,
   * `receiver` = 1: the first argument is the receiver and the arity excludes it).
   */
  private compileStringFunction(c: CallExpr, name: string, argExprs: readonly Expr[], receiver: number): Eval {
    const [min, max] = STRING_ARITY[name]!;
    this.arity(c, min - receiver, max - receiver);
    if (name === 'replace-regex') checkLiteralRegex(argExprs[1]);
    const args = argExprs.map((e) => this.compile(e));
    return (x) => {
      const vals: unknown[] = [];
      for (const a of args) {
        const v = a(x);
        if (v === null || v === undefined || isAbsent(v)) return v ?? null; // null / missing / error propagate (first one)
        vals.push(v);
      }
      const r = stringFunction(x, name, vals);
      if (name === 'replace-regex') x.checkTime();
      return r;
    };
  }
}

// ------------------------------------------------------------------ member access

function mapList(x: Exec, list: object, f: (el: unknown) => unknown): unknown[] {
  const out: unknown[] = [];
  for (const el of liveElements(x, list)) {
    const r = f(el === undefined ? null : el);
    if (r !== MISSING) out.push(r);
  }
  return out;
}

/** Lists a member is read through, one in another. */
const MAX_MAP_DEPTH = 32;

export function member(x: Exec, v: unknown, site: MemberSite): unknown {
  if (v === null || v === undefined) return MISSING;
  if (isAbsent(v)) return v;
  const info = x.types.infoOf(v);
  let m = site.cachedInfo === info ? site.cachedMember : undefined;
  if (m === undefined) {
    if (info.isList) {
      const n = site.name.toUpperCase();
      if (n === 'COUNT' || n === 'LENGTH') {
        site.hits++;
        return sizeOf(v, x.types) ?? 0;
      }
      // Implicit map over elements, flattening one level (spec §3).
      if (x.mapDepth >= MAX_MAP_DEPTH) return MISSING; // a list that holds itself
      const out: unknown[] = [];
      x.mapDepth++;
      try {
        for (const el of liveElements(x, v as object, info)) {
          x.visit();
          const r = member(x, el === undefined ? null : el, site);
          if (r === MISSING) continue;
          if (typeof r === 'object' && r !== null && x.types.infoOf(r).isList) {
            for (const inner of liveElements(x, r)) out.push(inner);
          } else out.push(r);
        }
      } finally {
        x.mapDepth--;
      }
      return out;
    }
    if (info.isMap) {
      if (site.name.toUpperCase() === 'COUNT') {
        site.hits++;
        return sizeOf(v, x.types) ?? 0;
      }
      return mapLookup(x, v as MapLike, site.name, site);
    }
    if (v instanceof RowValue) {
      const ci = v.indexOf(site.name);
      if (ci >= 0) {
        site.hits++;
        return v.values[ci];
      }
      // A group row's items (spec §5): a column of that name takes precedence.
      if (v.items !== undefined && site.name.toUpperCase() === 'ITEMS') {
        site.hits++;
        return v.items;
      }
      // A single-column row stands for its value (`select A.B | get Item` style navigation).
      if (v.columns.length === 1) return member(x, v.values[0], site);
      site.misses++;
      site.rowColumns ??= v.columns;
      if (v.group) site.groupRows = true;
      return MISSING;
    }
    m = info.find(site.name, v);
    if (m === undefined && v instanceof MapEntry) {
      // Entries expose key/value; any other member is looked up on the value (spec §4.4).
      return member(x, v.Value, site);
    }
    if (m === undefined || typeof v !== 'object') {
      site.misses++;
      if (site.missTypes.size < 8) site.missTypes.add(info);
      return MISSING;
    }
    if (info.dynamic === undefined) {
      site.cachedInfo = info;
      site.cachedMember = m;
    }
  }
  if (!m.canRead) {
    const text = `member '${m.name}' of ${info.shortName} is write-only: it can be set, never read`;
    if (site.refused?.detail === text) return site.refused;
    if (!site.guarded) x.warnOnce('writeonly-member', text, undefined, site.span);
    return (site.refused = new ErrorValue('writeonly-member', text));
  }
  site.hits++;
  x.membersRead++;
  try {
    return x.live(m.get(v as object)); // a destroyed object read from a member is null
  } catch (e) {
    x.getterThrew(m.name, e);
    return new ErrorValue('getter-threw', errorMessage(e));
  }
}

export function mapLookup(x: Exec, map: MapLike, key: unknown, site?: MemberSite): unknown {
  x.membersRead++;
  const k = findMapKey(map, key);
  // An absent key reads as null (spec §3); inside has() it is missing, so has(M["k"]) tests the key. A key that cannot be a
  // key of this map (an unknown enum name, text for numeric keys) stays missing.
  if (!k.found) return x.keyProbe > 0 || badKey(map, key) ? MISSING : null;
  if (site !== undefined) site.hits++;
  const v = mapGet(map, k.key);
  return v === undefined ? null : x.live(v);
}

/**
 * Whether `key` cannot convert to the map's key type (spec §3: such a lookup stays missing). JS maps carry no declared key
 * type, so it is judged by the keys present: an empty map cannot tell.
 */
function badKey(map: MapLike, key: unknown): boolean {
  if (map instanceof StringMap) return typeof key !== 'string' && typeof key !== 'number' && !(key instanceof EnumValue);
  for (const k of map.keys()) {
    if (k instanceof EnumValue) return typeof key === 'string' ? k.type.parse(key) === undefined : typeof key !== 'number' && !(key instanceof EnumValue);
    if (typeof k === 'number') return typeof key === 'string' ? key.trim() === '' || Number.isNaN(Number(key)) : typeof key !== 'number';
    return false;
  }
  return false;
}

function indexOf(x: Exec, v: unknown, idx: number): unknown {
  if (v === null || v === undefined) return MISSING;
  if (isAbsent(v)) return v;
  if (typeof v !== 'object') return MISSING;
  const info = x.types.infoOf(v);
  if (!info.isList) return MISSING;
  return x.live(indexAt(v, idx));
}

function keyAt(x: Exec, v: unknown, key: string | number, p: PathExpr): unknown {
  if (v === null || v === undefined) return MISSING;
  if (isAbsent(v)) return v;
  if (isMapLike(v)) return mapLookup(x, v, key);
  const info = x.types.infoOf(v);
  if (typeof key === 'string' && !info.isList) return member(x, v, new MemberSite(key, p.span));
  if (typeof key === 'number' && Math.floor(key) === key) return indexOf(x, v, key);
  return MISSING;
}

// ------------------------------------------------------------------ logic and comparison

/** The text of a plain relative path (`Renderer.sharedMaterial`, `Tags[0]`), or undefined for other expressions. */
export function pathText(e: Expr): string | undefined {
  if (e.kind !== 'path' || e.on !== undefined || e.segments.length === 0) return undefined;
  let s = '';
  for (const seg of e.segments) {
    if ((seg.kind === 'member' || seg.kind === 'meta') && s.length > 0) s += '.';
    s += segmentToString(seg);
  }
  return s;
}

/** type-mismatch for a non-boolean condition (spec §1.2), with a boolean test to write instead. */
function notACondition(x: Exec, e: Expr, v: unknown): RqlError {
  const text = pathText(e);
  let what: string;
  let example: string;
  const n = toNumber(v);
  const info = typeof v === 'object' && v !== null ? x.types.infoOf(v) : undefined;
  if (typeof v === 'string') {
    what = `the string "${v}"`;
    example = `${text ?? 'Name'} != ""`;
  } else if (n !== undefined) {
    what = 'the number ' + formatNumber(n);
    example = `${text ?? 'Count'} != 0`;
  } else if (v instanceof EnumValue) {
    what = `the ${v.type.name} value ${v.name}`;
    example = `${text ?? 'Kind'} == "${v.name}"`;
  } else if (info !== undefined && (info.isList || info.isMap)) {
    what = info.isList ? 'a list' : 'a map';
    example = `len(${text ?? 'Items'}) > 0`;
  } else {
    what = 'a ' + (info?.shortName ?? describeValue(v));
    example = `${text ?? 'Target'} != null`;
  }
  const exists = text !== undefined && typeof v !== 'string' && n === undefined && !(v instanceof EnumValue) ? `, or has(${text}) to test that the member exists` : '';
  return new RqlError('type-mismatch', `the condition ${text !== undefined ? `'${text}' ` : ''}is ${what}, not a boolean`, e.span, `a condition must be a boolean, e.g. ${example}${exists}`);
}

export function truth(v: unknown): Truth {
  if (typeof v === 'boolean') return v;
  if (v === null) return false;
  return undefined;
}

const tri = (b: Truth): unknown => (b === undefined ? UNKNOWN : b);

function valueLike(info: TypeInfo): boolean {
  return info.kind === 'struct' || info.kind === 'list' || info.kind === 'map';
}

/** Equality per spec §4.1; undefined = unknown. */
export function equal(x: Exec, a: unknown, b: unknown): Truth {
  if (isAbsent(a) || isAbsent(b)) return undefined;
  if (a === null || b === null) return a === null && b === null;
  if (x.types.hasCapability('equals')) {
    const r = adapterEqual(x.types, a, b);
    if (r !== undefined) return r;
  }
  const na = toNumber(a);
  if (na !== undefined) {
    const nb = toNumber(b);
    if (nb !== undefined) return na === nb;
    if (b instanceof EnumValue) return b.ordinal === na;
    return undefined;
  }
  if (a instanceof EnumValue) return enumEqual(a, b);
  if (b instanceof EnumValue) return enumEqual(b, a);
  if (typeof a === 'string') return typeof b === 'string' ? a === b : b instanceof Date ? dateOfText(a) === b.getTime() : undefined;
  if (typeof b === 'string' && a instanceof Date) return dateOfText(b) === a.getTime();
  if (typeof a === 'boolean') return typeof b === 'boolean' ? a === b : undefined;
  if (typeof a !== 'object' || typeof b !== 'object') return undefined;
  if (a instanceof Date || b instanceof Date) return a instanceof Date && b instanceof Date ? a.getTime() === b.getTime() : undefined;
  const ia = x.types.infoOf(a);
  const ib = x.types.infoOf(b);
  if (ia.isList && ib.isList) return listEqual(x, a, ia, b, ib);
  if (ia.kind === 'struct' && ia === ib) return structEqual(x, a, ia, b);
  // Maps and structs of different types are not comparable (spec §4.1); objects by identity.
  if (valueLike(ia) || valueLike(ib)) return undefined;
  return a === b;
}

/**
 * Lists compare by value (spec §4.1): the same length and pairwise equal elements; false as soon as a pair differs,
 * unknown when no pair differs but one is unknown.
 */
function listEqual(x: Exec, a: object, ia: TypeInfo, b: object, ib: TypeInfo): Truth {
  if (a === b) return true;
  if (compareDepth >= MAX_COMPARE_DEPTH) return undefined; // a list nested this deep (or containing itself) is not compared
  // Two arrays state their size: no element needs to be compared when they differ.
  if (Array.isArray(a) && Array.isArray(b) && a.length !== b.length) return false;
  const eb = elements(b, ib)[Symbol.iterator]();
  let unknown = false;
  let ended = false;
  compareDepth++;
  try {
    // Read only as far as needed: up to the first difference, a length included.
    for (const el of elements(a, ia)) {
      readTick();
      const other = eb.next();
      if (other.done === true) {
        ended = true;
        return false;
      }
      const r = equal(x, x.live(el ?? null), x.live(other.value ?? null));
      if (r === false) return false;
      if (r === undefined) unknown = true;
    }
    if (eb.next().done !== true) return false;
    ended = true;
  } finally {
    compareDepth--;
    if (!ended) close(eb);
  }
  return unknown ? undefined : true;
}

/**
 * Two structs of one type compare member by member, recursively (spec §4.1): the members their encoding shows, without
 * members of the struct's own class (derived values); false as soon as one differs, unknown when none differs but one is
 * unknown.
 */
function structEqual(x: Exec, a: object, info: TypeInfo, b: object): Truth {
  if (compareDepth >= MAX_COMPARE_DEPTH || structDepth >= MAX_STRUCT_COMPARE_DEPTH) return undefined;
  let unknown = false;
  let compared = 0;
  compareDepth++;
  structDepth++;
  try {
    for (const m of info.implicitMembersOf(a)) {
      if (isOwnType(m.type, a)) continue;
      compared++;
      let va: unknown;
      let vb: unknown;
      try {
        va = x.live(m.get(a) ?? null);
        vb = x.live(m.get(b) ?? null);
      } catch {
        return undefined;
      }
      const r = equal(x, va, vb);
      if (r === false) return false;
      if (r === undefined) unknown = true;
    }
  } finally {
    compareDepth--;
    structDepth--;
  }
  if (compared === 0) return undefined; // nothing visible to compare
  return unknown ? undefined : true;
}

/** Struct nesting `==` looks into (spec §4.1): derived members of other struct types cannot branch without end. */
const MAX_STRUCT_COMPARE_DEPTH = 8;
let structDepth = 0;

/** Nesting of lists and structs compared by value (spec §4.1): deeper (or self-containing) values compare as unknown. */
export const MAX_COMPARE_DEPTH = 32;
let compareDepth = 0;

/** A member declared with the struct's own class (a derived value such as `normalized`, spec §4.1 / §5). */
export function isOwnType(type: TypeRef, v: object): boolean {
  const r = unwrapNullable(type);
  return typeof r === 'object' && 'kind' in r && r.kind === 'class' && r.ctor === v.constructor;
}

function enumEqual(e: EnumValue, other: unknown): Truth {
  // The entry the string resolves to (spec §8 enum name resolution); unresolved or ambiguous is not equal.
  if (typeof other === 'string') return e.type.parse(other)?.value === e.value;
  const n = toNumber(other);
  if (n !== undefined) return e.ordinal === n;
  if (other instanceof EnumValue) return e.type === other.type && e.value === other.value;
  return undefined;
}

/** First adapter of the left operand that answers, then of the right one (spec §13). */
function adapterEqual(model: TypeModel, a: unknown, b: unknown): Truth {
  const l = typeof a === 'object' && a !== null ? firstAnswer(model.infoOf(a).adapterSet.equals, (ad) => ad.equals!(a, b)) : undefined;
  if (l !== undefined) return l;
  return typeof b === 'object' && b !== null ? firstAnswer(model.infoOf(b).adapterSet.equals, (ad) => ad.equals!(b, a)) : undefined;
}

/** Like {@link adapterEqual}; a right-operand answer is mirrored. */
function adapterCompare(model: TypeModel, a: unknown, b: unknown): number | undefined {
  const valid = (r: number | undefined): number | undefined => (r === undefined || Number.isNaN(r) ? undefined : Math.sign(r));
  const l = typeof a === 'object' && a !== null ? firstAnswer(model.infoOf(a).adapterSet.compare, (ad) => valid(ad.compare!(a, b))) : undefined;
  if (l !== undefined) return l;
  const r = typeof b === 'object' && b !== null ? firstAnswer(model.infoOf(b).adapterSet.compare, (ad) => valid(ad.compare!(b, a))) : undefined;
  return r === undefined ? undefined : -r || 0;
}

export function compareNumbers(a: number, b: number): number {
  if (a < b) return -1;
  if (a > b) return 1;
  if (a === b) return 0;
  // .NET double.CompareTo: NaN sorts first and equals NaN.
  return Number.isNaN(a) ? (Number.isNaN(b) ? 0 : -1) : 1;
}

/** Ordering comparison; undefined = incomparable. */
export function compare(model: TypeModel, a: unknown, b: unknown): number | undefined {
  if (a === null || b === null || isAbsent(a) || isAbsent(b)) return undefined;
  if (model.hasCapability('compare')) {
    const r = adapterCompare(model, a, b);
    if (r !== undefined) return r;
  }
  const na = toNumber(a);
  if (na !== undefined) {
    const nb = toNumber(b);
    if (nb !== undefined) return compareNumbers(na, nb);
    if (b instanceof EnumValue) return compareNumbers(na, b.ordinal);
    return undefined;
  }
  if (a instanceof EnumValue) {
    if (b instanceof EnumValue && b.type === a.type) return compareNumbers(a.ordinal, b.ordinal);
    const nb = toNumber(b);
    if (nb !== undefined) return compareNumbers(a.ordinal, nb);
    if (typeof b === 'string') {
      const ev = a.type.parse(b);
      if (ev !== undefined) return compareNumbers(a.ordinal, ev.ordinal);
    }
    return undefined;
  }
  if (b instanceof EnumValue) {
    const ev = typeof a === 'string' ? b.type.parse(a) : undefined;
    return ev !== undefined ? compareNumbers(ev.ordinal, b.ordinal) : undefined;
  }
  if (typeof a === 'string' && typeof b === 'string') return a < b ? -1 : a > b ? 1 : 0;
  if (typeof a === 'boolean' && typeof b === 'boolean') return Number(a) - Number(b);
  // A date with a date or with the text of one (spec §4.1).
  const da = a instanceof Date ? a.getTime() : b instanceof Date && typeof a === 'string' ? dateOfText(a) : undefined;
  const db = b instanceof Date ? b.getTime() : a instanceof Date && typeof b === 'string' ? dateOfText(b) : undefined;
  return da !== undefined && db !== undefined ? compareNumbers(da, db) : undefined;
}

/** The instant an ISO 8601 text stands for (UTC where it has no offset, as a Date is shown); undefined: none. */
function dateOfText(text: string): number | undefined {
  const m = /^(?!0000)(\d{4}-\d{2}-\d{2})(T(?:[01]\d|2[0-3]):[0-5]\d(?::[0-5]\d)?)?(\.\d{1,7})?(Z|[+-](?:0\d|1[0-3]):[0-5]\d|[+-]14:00)?$/.exec(text);
  if (m === null || (m[2] === undefined && m[4] !== undefined) || (m[3] !== undefined && m[2]?.length !== 9)) return undefined;
  // Finer than a Date's milliseconds: between two of them, so that it equals no Date.
  const time = Date.parse(m[1] + (m[2] === undefined ? '' : m[2] + (m[4] ?? 'Z'))) + Number((m[3] ?? '').slice(1, 4).padEnd(3, '0')) + (Number((m[3] ?? '').slice(4)) > 0 ? 0.5 : 0);
  // Date.parse rolls 2020-02-30 over on some engines: the day must be the one written.
  const day = Date.parse(text.slice(0, 10));
  return Number.isNaN(time) || Number.isNaN(day) || new Date(day).toISOString().slice(0, 10) !== text.slice(0, 10) ? undefined : time;
}

function ord(x: Exec, a: unknown, b: unknown, test: (c: number) => boolean): unknown {
  const c = compare(x.types, a, b);
  return c === undefined ? UNKNOWN : test(c);
}

function contains(x: Exec, a: unknown, b: unknown): Truth {
  if (isAbsent(a) || isAbsent(b) || a === null) return undefined;
  if (typeof a === 'string') return typeof b === 'string' ? a.toUpperCase().includes(b.toUpperCase()) : undefined;
  if (typeof a !== 'object') return undefined;
  const info = x.types.infoOf(a);
  if (info.isList) {
    for (const el of liveElements(x, a, info)) if (equal(x, el, b) === true) return true;
    return false;
  }
  if (info.isMap) {
    for (const e of mapEntries(a as MapLike)) if (equal(x, x.live(e.Key), b) === true) return true;
    return false;
  }
  return undefined;
}

function stringTest(a: unknown, b: unknown, test: (s: string, t: string) => boolean): Truth {
  if (typeof a !== 'string' || typeof b !== 'string') return undefined;
  return test(a, b);
}

/** A compiled pattern, or the compile error message of an invalid one. */
type CompiledRegex = { re: RegExp; error?: undefined } | { re?: undefined; error: string };

const regexCache = new Map<string, CompiledRegex>();

function getRegex(pattern: string): CompiledRegex {
  let hit = regexCache.get(pattern);
  if (hit === undefined) {
    try {
      hit = { re: new RegExp(pattern, 'i') };
    } catch (e) {
      hit = { error: errorMessage(e) };
    }
    if (regexCache.size < 256) regexCache.set(pattern, hit);
  }
  return hit;
}

/** A literal pattern that does not compile fails the query before it runs (spec §4.1). */
function checkLiteralRegex(pattern: Expr | undefined): void {
  if (pattern?.kind !== 'lit' || typeof pattern.value !== 'string') return;
  const { error } = getRegex(pattern.value);
  if (error !== undefined) throw new RqlError('invalid-regex', `invalid regex "${pattern.value}": ${error}`, pattern.span);
}

function matches(x: Exec, a: unknown, b: unknown): Truth {
  if (typeof a !== 'string' || typeof b !== 'string') return undefined;
  const { re, error } = getRegex(b);
  if (re === undefined) {
    x.warnOnce('invalid-regex', `invalid regex "${b}": ${error}; such values count as unknown`, 'invalid-regex');
    return undefined;
  }
  return re.test(a);
}

function isIn(x: Exec, a: unknown, b: unknown): Truth {
  if (isAbsent(a) || isAbsent(b) || b === null) return undefined;
  if (!isList(x, b)) return equal(x, a, b);
  for (const el of liveElements(x, b)) if (equal(x, a, el) === true) return true;
  return false;
}

function isType(x: Exec, a: unknown, b: unknown): Truth {
  if (isAbsent(a)) return undefined;
  if (a === null) return false;
  if (typeof b !== 'string') return undefined;
  return x.types.infoOf(a).isA(b);
}

// ------------------------------------------------------------------ arithmetic and text

export function arith(model: TypeModel, op: string, a: unknown, b: unknown): unknown {
  if (a === MISSING || b === MISSING) return MISSING;
  if (a instanceof ErrorValue) return a;
  if (b instanceof ErrorValue) return b;
  if (op === '+' && (typeof a === 'string' || typeof b === 'string')) return toText(undefined, a) + toText(undefined, b);
  const l = toNumber(a);
  const r = toNumber(b);
  if (l === undefined || r === undefined) {
    if (model.hasCapability('components')) {
      const v = structArith(model, op, a, b);
      if (v !== undefined) return v;
    }
    if (!isStruct(model, a) && !isStruct(model, b)) {
      const v = listArith(model, op, a, b);
      if (v !== undefined) return v;
    }
    return arithMismatch(model, op, a, b);
  }
  switch (op) {
    case 'neg':
      return -l;
    case '+':
      return l + r;
    case '-':
      return l - r;
    case '*':
      return l * r;
    case '/':
      return r === 0 ? new ErrorValue('div-by-zero') : l / r;
    case '%':
      return r === 0 ? new ErrorValue('div-by-zero') : l % r;
    default:
      return new ErrorValue('type-mismatch');
  }
}

function arithMismatch(model: TypeModel, op: string, a: unknown, b: unknown, why?: string): ErrorValue {
  const message = `cannot apply '${op}' to ${describeValue(a)} and ${describeValue(b)}`;
  if (why === undefined) {
    // A struct without declared components: say why (spec §4.2), so `Scale * 1.5` is not a mystery.
    if (isStruct(model, a) && componentsOf(model, a) === undefined) why = `${describeValue(a)} has no component-wise arithmetic`;
    else if (op !== 'neg' && isStruct(model, b) && componentsOf(model, b) === undefined) why = `${describeValue(b)} has no component-wise arithmetic`;
  }
  return new ErrorValue('type-mismatch', why === undefined ? message : `${message} (${why})`);
}

function isStruct(model: TypeModel, v: unknown): boolean {
  return typeof v === 'object' && v !== null && !isAbsent(v) && model.infoOf(v).kind === 'struct';
}

/** The arithmetic components of a struct whose type adapter declares them (spec §4.2, §13), with that adapter. */
function componentsOf(model: TypeModel, v: unknown): { parts: readonly number[]; adapter: AnyAdapter } | undefined {
  if (!isStruct(model, v)) return undefined;
  for (const adapter of model.infoOf(v as object).adapterSet.components) {
    const parts = adapter.components!(v as object);
    if (parts !== undefined) return { parts, adapter };
  }
  return undefined;
}

/** The list info of `v`, or undefined when it is not a list. */
function listInfo(model: TypeModel, v: unknown): TypeInfo | undefined {
  if (typeof v !== 'object' || v === null || isAbsent(v)) return undefined;
  const info = model.infoOf(v);
  return info.isList ? info : undefined;
}

/** A list of exactly `width` numbers read as components (spec §4.2), else undefined. */
function listParts(v: object, info: TypeInfo, width: number): number[] | undefined {
  const parts = numericList(v, info);
  return parts !== undefined && parts.length === width ? parts : undefined;
}

/** A value of `like`'s class built from components through its adapter, or undefined (spec §4.2, §13). */
function buildFromComponents(adapter: AnyAdapter, like: object, parts: number[]): unknown {
  try {
    return adapter.fromComponents?.(parts, like.constructor as Ctor);
  } catch {
    return undefined;
  }
}

/**
 * Component-wise arithmetic on structs whose adapter declares components (spec §4.2): v * n, n * v, v / n, v ± w, v * w,
 * v / w (w of the same type, or a list of as many numbers), -v. Undefined when neither operand has components.
 */
function structArith(model: TypeModel, op: string, a: unknown, b: unknown): unknown {
  const ca = componentsOf(model, a);
  const cb = op === 'neg' ? undefined : componentsOf(model, b);
  if (ca === undefined && cb === undefined) return undefined;
  if (op === '%') return arithMismatch(model, op, a, b, "'%' is not component-wise");
  const vectorLeft = ca !== undefined;
  const own = vectorLeft ? ca : cb!;
  const vector = (vectorLeft ? a : b) as object;
  let parts = own.parts;
  let other: readonly number[];
  if (op === 'neg') {
    other = parts;
    parts = parts.map(() => 0); // -v = 0 - v
    op = '-';
  } else if (ca !== undefined && cb !== undefined) {
    if ((a as object).constructor !== (b as object).constructor || ca.parts.length !== cb.parts.length) return arithMismatch(model, op, a, b, 'different types');
    other = cb.parts;
  } else {
    const operand = vectorLeft ? b : a;
    const n = toNumber(operand);
    if (n !== undefined) {
      // v * n, n * v and v / n scale; a number added to a vector, or divided by one, is not defined.
      if (!(op === '*' || (op === '/' && vectorLeft)))
        return arithMismatch(
          model,
          op,
          a,
          b,
          op === '/' ? 'a number cannot be divided by a vector' : `add a value of the same type or a list of ${parts.length} numbers; multiply or divide by a number`,
        );
      other = parts.map(() => n);
    } else {
      const info = listInfo(model, operand);
      if (info === undefined) return arithMismatch(model, op, a, b);
      const lp = listParts(operand as object, info, parts.length);
      if (lp === undefined) return arithMismatch(model, op, a, b, `the list must hold exactly ${parts.length} numbers, one per component`);
      other = lp;
    }
    if (!vectorLeft) [parts, other] = [other, parts];
  }
  const result: number[] = [];
  for (let i = 0; i < parts.length; i++) {
    const l = parts[i]!;
    const r = other[i]!;
    if (op === '+') result.push(l + r);
    else if (op === '-') result.push(l - r);
    else if (op === '*') result.push(l * r);
    else {
      if (r === 0) return new ErrorValue('div-by-zero');
      result.push(l / r);
    }
  }
  return buildFromComponents(own.adapter, vector, result) ?? arithMismatch(model, op, a, b, `cannot build ${describeValue(vector)} from components`);
}

/** The numbers of a list whose elements are all numbers (spec §4.2 numeric lists), else undefined. */
function numericList(v: object, info: TypeInfo): number[] | undefined {
  const parts: number[] = [];
  for (const e of elements(v, info)) {
    const n = toNumber(e);
    if (n === undefined) return undefined;
    parts.push(n);
  }
  return parts;
}

/**
 * Arithmetic on numeric lists without a struct operand (spec §4.2): L * n, n * L, L / n, L ± M (same length), -L; a new list
 * of numbers. Undefined when neither operand is a list; a type-mismatch with the reason for any other list operation.
 */
function listArith(model: TypeModel, op: string, a: unknown, b: unknown): unknown {
  const ia = listInfo(model, a);
  const ib = op !== 'neg' ? listInfo(model, b) : undefined;
  const la = ia !== undefined;
  const lb = ib !== undefined;
  if (!la && !lb) return undefined;
  const mismatch = (why: string): ErrorValue =>
    new ErrorValue('type-mismatch', `cannot apply '${op === 'neg' ? '-' : op}' to ${describeValue(a)}${op === 'neg' ? '' : ' and ' + describeValue(b)} (${why})`);
  const pa = la ? numericList(a as object, ia) : undefined;
  const pb = lb ? numericList(b as object, ib) : undefined;
  if ((la && pa === undefined) || (lb && pb === undefined)) return mismatch('every list element must be a number');
  if (op === '%') return mismatch("'%' is not a vector operation");
  const result: number[] = [];
  if (op === 'neg') {
    for (const p of pa!) result.push(-p);
  } else if (pa !== undefined && pb !== undefined) {
    if (op === '*' || op === '/') return mismatch('an element-wise product is not a vector operation; use dot(a, b)');
    if (pa.length !== pb.length) return mismatch(`the lists have ${pa.length} and ${pb.length} numbers`);
    for (let i = 0; i < pa.length; i++) result.push(op === '+' ? pa[i]! + pb[i]! : pa[i]! - pb[i]!);
  } else {
    const list = pa ?? pb!;
    const operand = pa !== undefined ? b : a;
    const n = toNumber(operand);
    if (n === undefined) return mismatch(operand === null || operand === undefined ? 'null is not a number' : `a list combines with a number or a list of ${list.length} numbers`);
    if (!(op === '*' || (op === '/' && pa !== undefined)))
      return mismatch(op === '/' ? 'a number cannot be divided by a list' : `add a list of ${list.length} numbers; multiply or divide by a number`);
    if (op === '/' && n === 0) return new ErrorValue('div-by-zero');
    for (const p of list) result.push(op === '*' ? p * n : p / n);
  }
  return result;
}

type Vec = { parts: readonly number[]; value: object; adapter?: AnyAdapter };

function vectorExample(name: string, method: boolean): string {
  const rest = name === 'lerp' ? 'w, 0.5' : name === 'distance' || name === 'dot' ? 'w' : '';
  return method ? `v.${name}(${rest})` : `${name}(v${rest.length > 0 ? ', ' + rest : ''})`;
}

function vectorOf(model: TypeModel, v: unknown): Vec | undefined {
  const c = componentsOf(model, v);
  if (c !== undefined) return { parts: c.parts, value: v as object, adapter: c.adapter };
  const info = listInfo(model, v);
  const list = info !== undefined ? numericList(v as object, info) : undefined;
  return list !== undefined ? { parts: list, value: v as object } : undefined;
}

function notVector(model: TypeModel, name: string, v: unknown): ErrorValue {
  const sized = typeof v === 'string' || isMapLike(v) || listInfo(model, v) !== undefined;
  return new ErrorValue(
    'type-mismatch',
    `${name}() takes a vector: a list of numbers or a struct with component-wise arithmetic, got ${describeValue(v)}` + (sized ? '; for the size of a string, list or map use len(…)' : ''),
  );
}

/** Σ pᵢ·qᵢ in order, each product rounded before the sum. */
function dot(p: readonly number[], q: readonly number[]): number {
  let sum = 0;
  for (let i = 0; i < p.length; i++) {
    const prod = p[i]! * q[i]!;
    sum += prod;
  }
  return sum;
}

/** a + (b - a) × t, each operation rounded separately. */
function lerp1(a: number, b: number, t: number): number {
  const span = b - a;
  const step = span * t;
  return a + step;
}

function badT(t: unknown): ErrorValue {
  return new ErrorValue('type-mismatch', `lerp() expects a number t, got ${describeValue(t)}`);
}

/** A value of the first vector's kind: its struct type through the adapter, else a list of numbers. */
function buildVector(name: string, like: Vec, parts: number[]): unknown {
  if (like.adapter === undefined) return parts;
  return buildFromComponents(like.adapter, like.value, parts) ?? new ErrorValue('type-mismatch', `${name}(): cannot build ${describeValue(like.value)} from components`);
}

/** Vector functions over numeric lists and component structs (spec §4.3); components combine in order, each operation rounded. */
function vectorFunction(model: TypeModel, name: string, vals: unknown[]): unknown {
  const t = name === 'lerp' ? toNumber(vals[2]) : undefined;
  if (name === 'lerp') {
    const na = toNumber(vals[0]);
    const nb = toNumber(vals[1]);
    if (na !== undefined && nb !== undefined) return t === undefined ? badT(vals[2]) : lerp1(na, nb, t);
  }
  const a = vectorOf(model, vals[0]);
  if (a === undefined) return notVector(model, name, vals[0]);
  let b: Vec | undefined;
  if (vals.length > 1) {
    b = vectorOf(model, vals[1]);
    if (b === undefined) return notVector(model, name, vals[1]);
    if (a.adapter !== undefined && b.adapter !== undefined && a.value.constructor !== b.value.constructor)
      return new ErrorValue('type-mismatch', `${name}() needs vectors of one type, got ${describeValue(a.value)} and ${describeValue(b.value)}`);
    if (a.parts.length !== b.parts.length)
      return new ErrorValue('type-mismatch', `${name}() needs vectors of the same width, got ${a.parts.length} and ${b.parts.length} components`);
  }
  switch (name) {
    case 'length':
    case 'magnitude':
      return Math.sqrt(dot(a.parts, a.parts));
    case 'dot':
      return dot(a.parts, b!.parts);
    case 'distance': {
      let sum = 0;
      for (let i = 0; i < a.parts.length; i++) {
        const d = a.parts[i]! - b!.parts[i]!;
        const sq = d * d;
        sum += sq;
      }
      return Math.sqrt(sum);
    }
    case 'normalize': {
      const len = Math.sqrt(dot(a.parts, a.parts));
      if (len === 0) return buildVector(name, a, [...a.parts]); // a zero vector stays zero (a new value)
      return buildVector(name, a, a.parts.map((p) => p / len));
    }
    default: {
      if (t === undefined) return badT(vals[2]);
      const r: number[] = [];
      for (let i = 0; i < a.parts.length; i++) r.push(lerp1(a.parts[i]!, b!.parts[i]!, t));
      return buildVector(name, a, r);
    }
  }
}

/** Text form used for concatenation, map keys in output and sort fallbacks. */
export function toText(x: Exec | undefined, v: unknown): string {
  if (v === null || v === undefined) return '';
  if (typeof v === 'string') return v;
  if (typeof v === 'boolean') return v ? 'true' : 'false';
  if (typeof v === 'number') return formatNumber(v);
  if (typeof v === 'bigint') return v.toString();
  if (v instanceof EnumValue) return v.name;
  if (v instanceof Date) return v.toISOString();
  if (typeof v === 'object') {
    const ts = (v as { toString?: unknown }).toString;
    if (typeof ts === 'function' && ts !== Object.prototype.toString && !Array.isArray(v)) return String(v);
    return x !== undefined ? x.types.infoOf(v).shortName : (v.constructor?.name ?? 'Object');
  }
  return String(v);
}

/**
 * The numbers of range(start, end[, step]) (spec §2, §4.3): start + k * step for k = 0 … count - 1, while below end (step
 * above 0) or above it (step below 0). An error argument is returned; a non-number, a non-finite number or a zero step is a
 * type-mismatch error value.
 */
export function rangeOf(a: unknown, b: unknown, c: unknown): { start: number; step: number; count: number } | ErrorValue {
  const nums: number[] = [];
  for (const v of [a, b, c]) {
    if (v instanceof ErrorValue) return v;
    const d = toNumber(v);
    if (d === undefined) return new ErrorValue('type-mismatch', `range() expects numbers, got ${describeValue(v)}`);
    if (!Number.isFinite(d)) return new ErrorValue('type-mismatch', `range() expects finite numbers, got ${formatNumber(d)}`);
    nums.push(d);
  }
  const [start, end, step] = nums as [number, number, number];
  if (step === 0) return new ErrorValue('type-mismatch', 'range() step must not be 0');
  let count = Math.max(0, Math.ceil((end - start) / step));
  // end is excluded: rounding in (end - start) / step can count one number too many (range(0, 2.1, 0.3)).
  while (count > 0 && Number.isFinite(count) && (step > 0 ? start + (count - 1) * step >= end : start + (count - 1) * step <= end)) count--;
  return { start, step, count };
}

/** The longest error detail a message shows, in UTF-16 code units (spec §10); a longer one is cut and ends with "…". */
const ERROR_DETAIL_MAX_UNITS = 300;
const DETAIL_ESCAPES: Record<string, string> = { '\\': '\\\\', '"': '\\"', '\n': '\\n', '\r': '\\r', '\t': '\\t' };

/** An error value for messages (spec §10): its code and, when it has one, its detail, cut and escaped. */
function describeError(e: ErrorValue): string {
  if (!e.detail) return e.toString();
  let detail = e.detail;
  if (detail.length > ERROR_DETAIL_MAX_UNITS) {
    let cut = ERROR_DETAIL_MAX_UNITS;
    const last = detail.charCodeAt(cut - 1);
    if (last >= 0xd800 && last <= 0xdbff) cut--; // never cut inside a surrogate pair
    detail = detail.slice(0, cut) + '\u2026';
  }
  return `error(${e.code}: ${detail.replace(/[\\"\u0000-\u001f]/g, (c) => DETAIL_ESCAPES[c] ?? '\\u' + c.charCodeAt(0).toString(16).toUpperCase().padStart(4, '0'))})`;
}

export function describeValue(v: unknown): string {
  if (v === null || v === undefined) return 'null';
  if (v === MISSING) return 'missing';
  if (v === UNKNOWN) return 'unknown';
  if (v instanceof ErrorValue) return describeError(v);
  if (typeof v === 'string') return '"' + v + '"';
  if (typeof v === 'number') return 'Number';
  if (typeof v === 'boolean') return 'Boolean';
  if (v instanceof EnumValue) return v.type.name;
  return (v as object).constructor?.name ?? 'Object';
}

function len(x: Exec, v: unknown): unknown {
  if (v === null) return MISSING;
  if (isAbsent(v)) return v;
  if (typeof v === 'string') return v.length;
  if (typeof v !== 'object') return MISSING;
  const info = x.types.infoOf(v);
  return info.isList || info.isMap ? (sizeOf(v, x.types) ?? MISSING) : MISSING;
}

function caseOf(v: unknown, upper: boolean): unknown {
  if (v === null || isAbsent(v)) return v;
  if (typeof v !== 'string') return new ErrorValue('type-mismatch');
  return upper ? v.toUpperCase() : v.toLowerCase();
}

// ------------------------------------------------------------------ string functions (spec §4.3)

const STRING_ARITY: Record<string, [number, number]> = {
  replace: [3, 3],
  'replace-regex': [3, 3],
  substring: [2, 3],
  pad: [2, 3],
  split: [2, 2],
  trim: [1, 1],
};

/** The widest result `pad` builds. */
export const MAX_PAD_WIDTH = 1024;

const TRIM_CHARS = ' \t\n\r\v\f';

/** An integral number a double holds exactly (up to 2^53), or undefined. */
function integral(v: unknown): number | undefined {
  const d = toNumber(v);
  return d !== undefined && Number.isInteger(d) && Math.abs(d) <= 9007199254740992 ? d : undefined; // beyond the text: clamped
}

const escapeRegex = (s: string): string => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

const literalRegexes = new Map<string, RegExp>();
const globalRegexes = new Map<string, RegExp>();

/** A compiled regex from a bounded cache (like `getRegex`). Global regexes are safe to share: replace / split / matchAll reset or copy `lastIndex`. */
function cachedRegex(cache: Map<string, RegExp>, key: string, make: () => RegExp): RegExp {
  let re = cache.get(key);
  if (re === undefined) {
    re = make();
    if (cache.size < 256) cache.set(key, re);
  }
  return re;
}

/** Every occurrence of `needle` (ordinal case-insensitive, like `contains`), left to right, non-overlapping. */
function literalPattern(needle: string): RegExp {
  return cachedRegex(literalRegexes, needle, () => new RegExp(escapeRegex(needle), 'gi'));
}

function stringFunction(x: Exec, name: string, vals: unknown[]): unknown {
  if (name === 'pad') {
    // A number pads its text form: pad(3, 2) → "03".
    const v = vals[0];
    const text = typeof v === 'string' ? v : toNumber(v) !== undefined ? formatNumber(toNumber(v)!) : undefined;
    if (text === undefined) return new ErrorValue('type-mismatch', `pad() needs a string or a number, got ${describeValue(v)}`);
    const width = integral(vals[1]);
    if (width === undefined || width < 0 || width > MAX_PAD_WIDTH) return new ErrorValue('type-mismatch', `pad() width must be an integer from 0 to ${MAX_PAD_WIDTH}`);
    const fill = vals.length > 2 ? vals[2] : '0';
    if (typeof fill !== 'string' || fill.length !== 1) return new ErrorValue('type-mismatch', 'pad() fill must be a one-character string');
    return text.padStart(width, fill);
  }
  const s = vals[0];
  if (typeof s !== 'string') return new ErrorValue('type-mismatch', `${name}() needs a string, got ${describeValue(s)}`);
  switch (name) {
    case 'trim': {
      let a = 0;
      let b = s.length;
      while (a < b && TRIM_CHARS.includes(s[a]!)) a++;
      while (b > a && TRIM_CHARS.includes(s[b - 1]!)) b--;
      return s.slice(a, b);
    }
    case 'replace':
    case 'split': {
      const from = vals[1];
      const to = vals[2];
      if (typeof from !== 'string' || (name === 'replace' && typeof to !== 'string')) return new ErrorValue('type-mismatch', `${name}() needs string arguments`);
      if (name === 'split') return from.length === 0 ? new ErrorValue('type-mismatch', 'split() needs a non-empty separator') : s.split(literalPattern(from));
      return from.length === 0 ? s : s.replace(literalPattern(from), () => to as string);
    }
    case 'substring': {
      let start = integral(vals[1]);
      const want = vals.length > 2 ? integral(vals[2]) : undefined;
      if (start === undefined || (vals.length > 2 && want === undefined)) return new ErrorValue('type-mismatch', 'substring() needs integral start and length');
      if (want !== undefined && want < 0) return new ErrorValue('type-mismatch', 'substring() length must not be negative');
      const n = s.length;
      if (start < 0) start += n;
      start = Math.max(0, Math.min(n, start));
      const count = want === undefined ? n - start : Math.min(n - start, want);
      return s.substring(start, start + count);
    }
    default: {
      // replace-regex
      const pattern = vals[1];
      const repl = vals[2];
      if (typeof pattern !== 'string' || typeof repl !== 'string') return new ErrorValue('type-mismatch', 'replace-regex() needs string arguments');
      const { re, error } = getRegex(pattern);
      if (re === undefined) {
        const detail = `invalid regex "${pattern}": ${error}`;
        x.warnOnce('invalid-regex', detail, 'invalid-regex');
        return new ErrorValue('invalid-regex', detail);
      }
      const global = cachedRegex(globalRegexes, pattern, () => new RegExp(re.source, re.flags + 'g'));
      let out = '';
      let last = 0;
      for (const m of s.matchAll(global)) {
        out += s.slice(last, m.index) + expandReplacement(m, repl);
        last = m.index + m[0].length;
      }
      return out + s.slice(last);
    }
  }
}

/** Portable replacement text (spec §4.3): `$0`–`$9` insert a group (empty when absent), `$$` a dollar. */
function expandReplacement(m: RegExpMatchArray, repl: string): string {
  if (!repl.includes('$')) return repl;
  let out = '';
  for (let i = 0; i < repl.length; i++) {
    const ch = repl[i]!;
    const next = repl[i + 1];
    if (ch === '$' && next !== undefined) {
      if (next === '$') {
        out += '$';
        i++;
        continue;
      }
      if (next >= '0' && next <= '9') {
        out += m[next.charCodeAt(0) - 48] ?? '';
        i++;
        continue;
      }
    }
    out += ch;
  }
  return out;
}

/** Trigonometric results are rounded to 12 decimal places (spec §4.3), so runtimes whose math libraries differ in the last
 * bit return the same digits (and sin(pi()) is 0, never -0). */
function trig(d: number): number {
  return roundAwayFromZero(d, 12) + 0; // -0 + 0 is +0; NaN stays NaN
}

/** Inverse trigonometric results (radians) are rounded to 14 places, so deg() of them, rounded to 12, comes out clean:
 * deg(atan2(1, 1)) is 45 (spec §4.3). */
function trigInverse(d: number): number {
  return roundAwayFromZero(d, 14) + 0;
}

/** The one-argument numeric functions (spec §4.3). deg / rad multiply, then divide, so every runtime returns the same
 * digits; degrees are rounded like trig results (60, not 59.99999999999999), radians are not (rad(180) is pi()). */
const UNARY_MATH: Record<string, (d: number) => number> = {
  abs: Math.abs,
  floor: Math.floor,
  ceil: Math.ceil,
  sqrt: Math.sqrt,
  sin: (v) => trig(Math.sin(v)),
  cos: (v) => trig(Math.cos(v)),
  tan: (v) => trig(Math.tan(v)),
  asin: (v) => trigInverse(Math.asin(v)),
  acos: (v) => trigInverse(Math.acos(v)),
  atan: (v) => trigInverse(Math.atan(v)),
  deg: (v) => trig((v * 180) / Math.PI),
  rad: (v) => (v * Math.PI) / 180,
};

function num(v: unknown, f: (d: number) => number): unknown {
  if (v === null || isAbsent(v)) return v;
  const d = toNumber(v);
  return d !== undefined ? f(d) : new ErrorValue('type-mismatch');
}

/** .NET Math.Round(v, digits, MidpointRounding.AwayFromZero). */
export function roundAwayFromZero(v: number, digits: number): number {
  if (!Number.isFinite(v) || Math.abs(v) >= 1e16) return v;
  const p = 10 ** digits;
  const s = v * p;
  const r = Math.trunc(s + Math.sign(s) * 0.49999999999999994);
  return r / p;
}

// ------------------------------------------------------------------ collection methods

/** List elements / map entries as they enter expressions: holes and destroyed objects read as null. */
function* liveElements(x: Exec, v: object, info: TypeInfo = x.types.infoOf(v)): Generator<unknown> {
  for (const el of elements(v, info)) yield el === undefined ? null : x.live(el);
}

/**
 * The list argument (a fresh copy) and a resolved index for insert / remove-at: negative indexes count from
 * the end (for insert, -1 appends); a non-list, non-integral or out-of-range index is a type-mismatch.
 */
function listAndIndex(x: Exec, fn: string, listValue: unknown, indexValue: unknown, inserting: boolean): { list: unknown[]; index: number } | ErrorValue {
  const list = listArg(x, listValue);
  if (list === undefined) return new ErrorValue('type-mismatch', `${fn}() expects a list first`);
  if (typeof indexValue !== 'number' || Math.floor(indexValue) !== indexValue) return new ErrorValue('type-mismatch', `${fn}() index must be an integer`);
  const size = inserting ? list.length + 1 : list.length;
  const index = indexValue < 0 ? size + indexValue : indexValue;
  if (index < 0 || index >= size) return new ErrorValue('type-mismatch', `${fn}() index ${formatNumber(indexValue)} out of range (count ${list.length})`);
  return { list, index };
}

/** A fresh copy of a list value (never the live collection), or undefined when the value is not a list. */
function listArg(x: Exec, v: unknown): unknown[] | undefined {
  if (!isList(x, v)) return undefined;
  return [...liveElements(x, v)];
}

function elementsOf(x: Exec, v: unknown): Iterable<unknown> | undefined {
  if (v === null || isAbsent(v) || typeof v !== 'object') return undefined;
  const info: TypeInfo = x.types.infoOf(v);
  return info.isList || info.isMap ? liveElements(x, v, info) : undefined;
}

function quantify(x: Exec, v: unknown, pred: Eval | undefined, kind: string): unknown {
  if (v === MISSING || v instanceof ErrorValue) return kind === 'count' || kind === 'first' ? MISSING : UNKNOWN;
  let els = elementsOf(x, v);
  if (els === undefined) {
    if (v === null) return kind === 'count' ? 0 : kind === 'first' ? MISSING : kind === 'all';
    // A single value behaves as a one-element collection.
    els = [v];
  }
  const saved = x.current;
  const savedPath = x.currentPath;
  const savedIndex = x.index;
  const savedCount = x.count;
  x.count = -1; // $count is not defined in collection-method arguments (spec §3)
  x.outer.push(saved);
  try {
    let count = 0;
    let sawUnknown = false;
    let i = 0;
    for (const raw of els) {
      x.visit(); // collection-method elements count toward maxVisited/timeout (spec §10)
      const el = raw === undefined ? null : raw;
      let tv: Truth = true;
      if (pred !== undefined) {
        x.current = el;
        x.currentPath = null;
        x.index = i;
        tv = truth(pred(x));
      }
      i++;
      switch (kind) {
        case 'any':
          if (tv === true) return true;
          if (tv === undefined) sawUnknown = true;
          break;
        case 'all':
          if (tv === false) return false;
          if (tv === undefined) sawUnknown = true;
          break;
        case 'first':
          if (tv === true) return el;
          break;
        default:
          if (tv === true) count++;
          break;
      }
    }
    switch (kind) {
      case 'any':
        return sawUnknown ? UNKNOWN : false;
      case 'all':
        return sawUnknown ? UNKNOWN : true;
      case 'first':
        return MISSING;
      default:
        return count;
    }
  } finally {
    x.outer.pop();
    x.current = saved;
    x.currentPath = savedPath;
    x.index = savedIndex;
    x.count = savedCount;
  }
}

function aggregate(x: Exec, v: unknown, sel: Eval | undefined, kind: string): unknown {
  if (v === MISSING || v instanceof ErrorValue) return v;
  const els = elementsOf(x, v);
  if (els === undefined) return v === null ? null : MISSING;
  const saved = x.current;
  const savedPath = x.currentPath;
  const savedCount = x.count;
  x.count = -1; // $count is not defined in collection-method arguments (spec §3)
  x.outer.push(saved);
  try {
    const values: unknown[] = [];
    for (const raw of els) {
      x.visit();
      const el = raw === undefined ? null : raw;
      if (sel !== undefined) {
        x.current = el;
        x.currentPath = null;
        values.push(sel(x));
      } else values.push(el);
    }
    return reduce(x, values, kind);
  } finally {
    x.outer.pop();
    x.current = saved;
    x.currentPath = savedPath;
    x.count = savedCount;
  }
}

/** Objects whose type has an ordering adapter (spec §13: ordering applies to min / max too). */
function hasOrdering(model: TypeModel, v: unknown): boolean {
  return typeof v === 'object' && v !== null && model.hasCapability('compare') && model.infoOf(v).adapterSet.compare.length > 0;
}

/**
 * sum / avg over numbers; min / max over numbers, strings, enums and adapter-ordered values (spec §4.3, §13).
 * null / missing are skipped silently; any other value that cannot take part is skipped too and reported once per
 * aggregate kind as a type-mismatch warning.
 */
export function reduce(x: Exec, values: Iterable<unknown>, kind: string): unknown {
  const model = x.types;
  let sum = 0;
  let n = 0;
  let ignored = 0;
  let firstIgnored = '';
  let best: unknown = null;
  const minmax = kind === 'min' || kind === 'max';
  for (const val of values) {
    if (val === null || val === undefined || val === MISSING) continue; // error / unknown values are counted as ignored below
    let used: boolean;
    if (minmax) {
      used = !isAbsent(val) && (toNumber(val) !== undefined || typeof val === 'string' || val instanceof EnumValue || hasOrdering(model, val));
      if (used && best === null) best = val;
      else if (used) {
        const c = compare(model, val, best);
        if (c === undefined) used = false;
        else if ((kind === 'min' && c < 0) || (kind === 'max' && c > 0)) best = val;
      }
    } else {
      const d = toNumber(val);
      used = d !== undefined;
      if (d !== undefined) {
        sum += d;
        n++;
      }
    }
    if (!used && ignored++ === 0) firstIgnored = describeValue(val);
  }
  if (ignored > 0) {
    const what = minmax ? 'value(s) not comparable with the others' : 'non-numeric value(s)';
    x.warnOnce('type-mismatch', `${kind} ignored ${ignored} ${what} (first: ${firstIgnored})`, 'aggregate:' + kind);
  }
  if (kind === 'sum') return sum;
  if (kind === 'avg') return n === 0 ? null : sum / n;
  return best;
}
