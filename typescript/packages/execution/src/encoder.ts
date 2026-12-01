/** Live value → JSON per spec §6. Only what survived filtering/projection is encoded. */
import { diagnostic, formatNumber, isJsonInteger, RqlError, type JsonObject, type JsonValue, type QueryResult } from '@rql/contracts';
import { elements, knownSize, mapEntries, type MapLike } from './collections.js';
import { MAX_COMPARE_DEPTH, toText } from './compiler.js';
import { firstAnswer, type EncodeContext } from './adapters.js';
import type { Exec } from './exec.js';
import { Fit, jsonLength, LEAST_VALUE_BYTES, levelOf, put } from './fit.js';
import { EnumValue, friendlyName, StringMap, type MemberAccessor, type TypeInfo } from './types.js';
import { ErrorValue, MISSING, MapEntry, RowValue, UNKNOWN } from './values.js';

export function emptyStats(): QueryResult['stats'] {
  return { visited: 0, membersRead: 0, elapsedMs: 0 };
}

/** Values one item may write out: nested lists of fresh lists multiply per level (the byte budget only drops whole items). */
const MAX_VALUES = 100_000;

export class Encoder {
  constructor(private readonly x: Exec) {}

  /**
   * The lists and maps being encoded: one nested in itself, or nested deeper than MAX_COMPARE_DEPTH, encodes as "…" instead
   * of recursing forever (spec §6).
   */
  private readonly open = new Set<object>();

  private enter(collection: object): boolean {
    if (this.open.size >= MAX_COMPARE_DEPTH || this.open.has(collection)) return false;
    this.open.add(collection);
    return true;
  }

  /**
   * @param receipt a set / call receipt (spec §8): when the byte budget shortens it, the hint says that every change was made
   * (or, on a dry run, checked) instead of suggesting paging, which would repeat the mutation.
   */
  rows(columns: readonly string[], rows: readonly (readonly unknown[])[], receipt?: 'changes' | 'calls'): QueryResult {
    const r: QueryResult = { ok: true, kind: 'rows', columns: [...columns], rows: [], diagnostics: [], stats: emptyStats() };
    const out = r.rows!;
    let bytes = 0;
    for (const row of rows) {
      const places = this.fit.count;
      const enc = row.map((v) => this.encode(v));
      const sizes = enc.map(jsonLength);
      let limit = this.x.maxValueBytes;
      const size = sizes.reduce((s, n) => s + Math.min(n, limit), columns.length);
      if (size > this.x.maxOutputBytes && out.length === 0 && enc.length > 1) {
        // The first row, which is always shown: its cells share the output.
        const level = levelOf(
          sizes.map((s) => Math.min(s, limit)),
          Math.max(LEAST_VALUE_BYTES, this.x.maxOutputBytes),
        );
        limit = Math.min(limit, level);
        this.shared = true;
      }
      enc.forEach((n, i) => {
        const [cell, length] = this.bounded(n, sizes[i]!, limit, columns[i]!);
        enc[i] = cell;
        bytes += length;
      });
      bytes += columns.length;
      if (bytes > this.x.maxOutputBytes && out.length > 0) {
        this.fit.forget(places);
        r.truncated = true;
        r.diagnostics.push(
          diagnostic(
            'warning',
            'output-truncated',
            `output limited to ${this.x.maxOutputBytes} bytes; ${out.length} of ${rows.length} rows returned`,
            receipt !== undefined
              ? `the receipt is shortened, not the change: all ${rows.length} ${this.x.options.dryRun ? `planned ${receipt} were checked (dry run)` : `${receipt} were made`}; do not repeat it`
              : 'select fewer/smaller columns or page with skip/first',
          ),
        );
        break;
      }
      out.push(enc);
    }
    r.total = rows.length;
    return this.shortened(r, receipt);
  }

  /** What shortened the result's values. */
  private readonly fit = new Fit();

  /** The cells of the first row had less than a value may have. */
  private shared = false;

  /** The value within its size (spec §6 "Size of a value"), and its size. */
  private bounded(n: JsonValue, size: number, limit: number, place: string): [JsonValue, number] {
    if (size <= limit) return [n, size];
    const short = this.fit.shorten(n, limit, place);
    return [short, jsonLength(short)];
  }

  /** Says where values of the result were shortened. */
  private shortened(r: QueryResult, receipt?: string): QueryResult {
    const all = this.fit.places;
    if (all.length === 0) return r;
    const longest = 80; // of a place: names may be long
    const cut = (p: string): string => p.slice(0, longest - (p.charCodeAt(longest - 1) >= 0xd800 && p.charCodeAt(longest - 1) <= 0xdbff ? 1 : 0)) + '…';
    const at = all.slice(0, 3).map((p) => (p === '' ? 'the value itself' : p.length > longest ? cut(p) : p));
    const first = all[0]!.length > longest ? '' : all[0]!;
    r.diagnostics.push(
      diagnostic(
        'warning',
        'output-truncated',
        `a value is limited to ${this.x.maxValueBytes} bytes${this.shared ? ` and the cells of a row to ${this.x.maxOutputBytes} together` : ''}; what is left out is counted (…+N) at ${at.join(', ')}${all.length > 3 ? ` and ${all.length - 3} more` : ''}`,
        receipt !== undefined
          ? 'the receipt is shortened, not the change: do not repeat it; query the value to read it whole'
          : `read the rest in parts: …${first === '' ? '' : ` | get ${first}`} | skip N | first M, a text by substring(text, start, length)${this.x.engine.defaults.budgetsAdjustable ? '; or raise budgets.maxOutputBytes' : ''}`,
      ),
    );
    return r;
  }

  scalar(v: unknown): QueryResult {
    const n = this.encode(v);
    const [value] = this.bounded(n, jsonLength(n), this.x.maxValueBytes, '');
    return this.shortened({ ok: true, kind: 'scalar', value, diagnostics: [], stats: emptyStats() });
  }

  items(items: readonly unknown[]): QueryResult {
    const r: QueryResult = { ok: true, kind: 'items', items: [], diagnostics: [], stats: emptyStats() };
    const out = r.items!;
    let bytes = 0;
    for (const it of items) {
      const places = this.fit.count;
      const encoded = this.encode(it);
      const [n, size] = this.bounded(encoded, jsonLength(encoded), this.x.maxValueBytes, '');
      bytes += size;
      if (bytes > this.x.maxOutputBytes && out.length > 0) {
        this.fit.forget(places);
        r.truncated = true;
        r.diagnostics.push(
          diagnostic('warning', 'output-truncated', `output limited to ${this.x.maxOutputBytes} bytes; ${out.length} of ${items.length} items returned`, 'use select to project fewer members'),
        );
        break;
      }
      out.push(n);
    }
    return this.shortened(r);
  }

  /**
   * Elements of iterables without a size that this result may still read only to count them: one endless iterable uses it
   * up, so many of them do not add up.
   */
  private counting = 0;

  private countable(): boolean {
    return ++this.counting <= this.x.maxVisited && ((this.counting & 15) !== 0 || !this.x.readTimeUp);
  }

  /** Collections, structs and objects written out for the current item; past MAX_VALUES the rest of it is "…" (spec §6). */
  private values = 0;

  /**
   * Reads a nested collection for the output: `add` takes each element while there is room and says whether it took it.
   * `rest`: the number of elements it did not take, '?' when it is not known (spec §6); `failed`: its enumeration failed.
   */
  private read(v: object, items: Iterable<unknown>, add: (el: unknown) => boolean): { rest?: string; failed?: RqlError } {
    const known = knownSize(v);
    const it = items[Symbol.iterator]();
    let total = 0;
    let taken = 0;
    let done = false;
    try {
      while (true) {
        let r: IteratorResult<unknown>;
        try {
          r = it.next();
        } catch (e) {
          done = true;
          if (!(e instanceof RqlError)) throw e;
          return e.code === 'getter-threw' ? { failed: e } : { rest: '?' };
        }
        if (r.done === true) {
          done = true;
          break;
        }
        total++;
        if (taken < this.x.maxListItems) {
          if (add(r.value)) taken++;
          else if (!this.countable()) return { rest: '?' };
        } else if (known !== undefined && known >= total) {
          total = known;
          break;
        } else if (!this.countable()) return { rest: '?' };
      }
    } finally {
      if (!done) it.return?.();
    }
    return total > taken ? { rest: String(total - taken) } : {};
  }

  /** The size of a collection that is not written out: its own, else counted as far as this result may. */
  private sizeText(v: object, info: TypeInfo): string {
    const known = knownSize(v);
    if (known !== undefined) return String(known);
    const { rest, failed } = this.read(v, v instanceof StringMap ? v.keys() : elements(v, info), () => false);
    return rest ?? (failed !== undefined ? '?' : '0');
  }

  /** What the type's adapters show; undefined: they all defer. */
  private adapted(v: object, info: TypeInfo, depth: number): JsonValue | undefined {
    const adapters = info.adapterSet.encode;
    if (adapters.length === 0) return undefined;
    const ctx: EncodeContext = {
      depth,
      // An adapter may write out a collection itself, whose elements may be new wrappers of it on every read.
      encodeValue: (o) => (depth >= MAX_COMPARE_DEPTH || ++this.values > MAX_VALUES ? '…' : this.encode(o, depth + 1)),
      summary: (o) => this.summary(o, this.x.types.infoOf(o)),
    };
    return firstAnswer(adapters, (a) => a.encode!(v, ctx));
  }

  encode(v: unknown, depth = 0): JsonValue {
    if (depth === 0) {
      this.x.beginOutput();
      this.values = 0;
    }
    if (v === null || v === undefined || v === MISSING || v === UNKNOWN) return null;
    if (this.x.dead(v)) return null; // final guard: destroyed objects encode as null (spec §13)
    if (typeof v === 'object' && this.x.types.hasCapability('encode')) {
      const n = this.adapted(v, this.x.types.infoOf(v), depth);
      if (n !== undefined) return n;
    }
    switch (typeof v) {
      case 'boolean':
      case 'string':
        return v;
      case 'number':
        return encodeNumber(v);
      case 'bigint':
        return Number.isSafeInteger(Number(v)) ? Number(v) : v.toString();
      case 'object':
        break;
      default:
        return String(v);
    }
    if (v instanceof ErrorValue) return { $error: v.code };
    if (v instanceof EnumValue) return v.name;
    if (v instanceof Date) return Number.isNaN(v.getTime()) ? null : v.toISOString();
    if (v instanceof RowValue) {
      const o: JsonObject = {};
      v.columns.forEach((c, i) => put(o, c, this.encode(v.values[i], depth + 1)));
      return o;
    }
    if (v instanceof MapEntry) return { key: this.encode(v.Key, depth + 1), value: this.encode(v.Value, depth + 1) };
    const info = this.x.types.infoOf(v);
    if (info.kind !== 'scalar' && info.kind !== 'enum' && ++this.values > MAX_VALUES) return '…';
    switch (info.kind) {
      case 'list': {
        if (!this.enter(v)) return '…';
        try {
          const arr: JsonValue[] = [];
          const { rest, failed } = this.read(v, elements(v, info), (el) => arr.push(this.encode(el, depth + 1)) > 0);
          if (failed !== undefined) {
            const error = this.encode(new ErrorValue(failed.code, failed.message), depth + 1);
            if (arr.length === 0) return error;
            arr.push(error);
          } else if (rest !== undefined) arr.push('…+' + rest);
          return arr;
        } finally {
          this.open.delete(v);
        }
      }
      case 'map': {
        if (!this.enter(v)) return '…';
        try {
          const obj: JsonObject = {};
          const { rest, failed } = this.read(v, mapEntries(v as MapLike), (el) => {
            const e = el as MapEntry;
            const key = toText(this.x, e.Key);
            if (Object.prototype.hasOwnProperty.call(obj, key)) return false;
            put(obj, key, this.encode(e.Value, depth + 1));
            return true;
          });
          if (failed !== undefined) {
            const error = this.encode(new ErrorValue(failed.code, failed.message), depth + 1);
            if (Object.keys(obj).length === 0) return error;
            put(obj, '…', error);
          } else if (rest !== undefined) put(obj, '…', '+' + rest);
          return obj;
        } finally {
          this.open.delete(v);
        }
      }
      case 'struct': {
        if (depth > 2) return '…';
        const obj: JsonObject = {};
        for (const m of info.implicitMembersOf(v)) put(obj, m.name, this.encode(read(m, v), depth + 1));
        return obj;
      }
      case 'object':
        if (!hasIdentity(info, v) && depth <= 1) return this.inline(v, info, depth);
        return this.summary(v, info);
      default:
        return toText(this.x, v);
    }
  }

  /**
   * Identity-less, nameless objects (settings blocks, inventory slots) are value-like: encode their
   * members inline; nested objects become summaries and collections only report their size.
   */
  private inline(o: object, info: TypeInfo, depth: number): JsonObject {
    const obj: JsonObject = {};
    for (const m of info.implicitMembersOf(o)) {
      const mv = read(m, o);
      if (typeof mv === 'object' && mv !== null && !(mv instanceof ErrorValue)) {
        const mi = this.x.types.infoOf(mv);
        // As everywhere, the adapters of the value's type come first.
        if ((mi.isList || mi.isMap || mi.isObject) && this.x.types.hasCapability('encode') && mi.adapterSet.encode.length > 0) {
          const adapted = this.adapted(mv, mi, depth + 1);
          if (adapted !== undefined) {
            put(obj, m.name, adapted);
            continue;
          }
        }
        if (mi.isList || mi.isMap) {
          const tn = m.type !== 'any' ? friendlyName(m.type, this.x.types) : mi.shortName;
          put(obj, m.name, `${tn}[${this.sizeText(mv, mi)}]`);
          continue;
        }
        if (mi.isObject && !(mv instanceof MapEntry) && !(mv instanceof RowValue)) {
          put(obj, m.name, !hasIdentity(mi, mv) && depth < 1 ? this.inline(mv, mi, depth + 1) : this.summary(mv, mi));
          continue;
        }
      }
      put(obj, m.name, this.encode(mv, depth + 1));
    }
    return obj;
  }

  summary(o: object, info: TypeInfo): JsonObject {
    const obj: JsonObject = { $ref: this.x.engine.refOf(o) };
    const dm = info.displayMemberOf(o);
    if (dm !== undefined) {
      try {
        const name = dm.get(o);
        if (typeof name === 'string') obj.name = name;
      } catch {
        // summaries never fail
      }
    }
    return obj;
  }
}

function read(m: MemberAccessor, o: object): unknown {
  try {
    return m.get(o);
  } catch (e) {
    return new ErrorValue('getter-threw', e instanceof Error ? e.message : String(e));
  }
}

export function hasIdentity(info: TypeInfo, o: object): boolean {
  return info.idMemberOf(o) !== undefined || info.displayMemberOf(o) !== undefined;
}

export function encodeNumber(d: number): JsonValue {
  if (isJsonInteger(d)) return d === 0 ? 0 : d;
  if (!Number.isFinite(d)) return formatNumber(d);
  return d;
}
