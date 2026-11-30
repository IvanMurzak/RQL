/**
 * Shortens an encoded value to a size (spec §6 "Size of a value"). Lists keep their first elements, objects and maps share the
 * room among their members so a large one hides no other, text keeps its beginning; what is left out is counted. The same as
 * .NET (Fit.cs) and C++ (encoder.cpp): the fit-* cases of fixtures/execution.
 */
import type { JsonObject, JsonValue } from '@rql/contracts';

/** A value may always be this long, whatever a request asks for. */
export const LEAST_VALUE_BYTES = 1024;

/** Room for the marker that counts what is left out. */
const MARKER = 20;
/** The least room a member, or the cell of a row, is shortened to. */
const FLOOR = 32;

/** Sets a key on a JSON object without the `__proto__` setter pitfall. */
export function put(o: JsonObject, key: string, v: JsonValue): void {
  if (key === '__proto__') Object.defineProperty(o, key, { value: v, writable: true, enumerable: true, configurable: true });
  else o[key] = v;
}

/** Size budget unit (spec §12): UTF-8 bytes of the compact JSON encoding. */
export function jsonLength(v: JsonValue): number {
  const s = JSON.stringify(v);
  let bytes = s.length;
  for (let i = 0; i < s.length; i++) {
    const c = s.charCodeAt(i);
    if (c >= 0x80) {
      if (c >= 0xd800 && c <= 0xdbff) i++; // surrogate pair: 4 bytes in total
      bytes += c < 0x800 ? 1 : 2;
    }
  }
  return bytes;
}

/** What a marker of earlier limits counts (`"…+5"`: 5, `"…+?"`: -1); undefined: the value is none. */
function marked(v: JsonValue | undefined, prefix: string): number | undefined {
  if (typeof v !== 'string' || !v.startsWith(prefix)) return undefined;
  const n = v.slice(prefix.length);
  return n === '?' ? -1 : /^[0-9]{1,18}$/.test(n) ? Number(n) : undefined;
}

const mark = (prefix: string, more: number, leftOut: number): string => prefix + (more < 0 ? '?' : String(more + leftOut));

/** What ends a collection whose enumeration failed (§6). */
const isError = (v: JsonValue | undefined): boolean => typeof v === 'object' && v !== null && !Array.isArray(v) && Object.keys(v).length === 1 && v.$error === 'getter-threw';

/** What each of several parts may be long: the small ones are whole, the others share what remains. */
export function levelOf(sizes: readonly number[], room: number): number {
  const sorted = [...sizes].sort((a, b) => a - b);
  for (let i = 0; i < sorted.length; i++) {
    const share = Math.trunc(room / (sorted.length - i));
    if (sorted[i]! > share) return Math.max(share, FLOOR);
    room -= sorted[i]!;
  }
  return Infinity;
}

function shortText(s: string, room: number): string {
  let used = 2 + MARKER;
  let end = 0;
  for (const ch of s) {
    used += jsonLength(ch) - 2;
    if (used > room) break;
    end += ch.length;
  }
  return end === 0 ? '…' : `${s.slice(0, end)}…+${s.length - end}`;
}

const KEYWORDS = new Set(['and', 'or', 'not', 'in', 'is', 'null', 'true', 'false']);

/** A path that reads the member, also one named like a keyword. */
function memberPath(place: string, key: string): string {
  const name = /^[A-Za-z_][A-Za-z0-9_]*$/.test(key) && !KEYWORDS.has(key.toLowerCase()) ? key : key !== '' && !/[`\n\r]/.test(key) ? '`' + key + '`' : undefined;
  if (name === undefined) return `${place === '' ? '$' : place}[${JSON.stringify(key)}]`;
  return place === '' ? name : `${place}.${name}`;
}

export class Fit {
  private readonly seen = new Set<string>();

  /** The places shortened, in order, each once. */
  get places(): string[] {
    return [...this.seen];
  }

  get count(): number {
    return this.seen.size;
  }

  /** The places shortened so far beyond the first `count` are not part of the result. */
  forget(count: number): void {
    if (this.seen.size > count) for (const p of this.places.slice(count)) this.seen.delete(p);
  }

  /** What is left of a value that is longer than `room`. */
  shorten(v: JsonValue, room: number, place: string): JsonValue {
    if (Array.isArray(v)) return this.list(v, room, place);
    if (typeof v === 'object' && v !== null) return this.members(v as JsonObject, room, place);
    this.seen.add(place);
    return typeof v === 'string' ? shortText(v, room) : '…'; // a part of a number is another number
  }

  private list(a: readonly JsonValue[], room: number, place: string): JsonValue {
    let count = a.length;
    let left = room - 2 - MARKER;
    // A list the limits had shortened says so in its last element; one that failed ends with its error and has no known length.
    const last = a[count - 1];
    const failed = isError(last);
    let more = failed ? -1 : marked(last, '…+');
    if (more !== undefined) count--;
    if (failed) left -= jsonLength(last!) + 1;
    more ??= 0;
    const kept: JsonValue[] = [];
    for (let i = 0; i < count; i++) {
      const size = jsonLength(a[i]!) + 1;
      if (size > left) {
        // The first that does not fit has what is left, where that says something.
        if (left >= 8 * FLOOR) kept.push(this.shorten(a[i]!, left - 1, `${place}[${i}]`));
        break;
      }
      kept.push(a[i]!);
      left -= size;
    }
    const leftOut = count - kept.length;
    if (leftOut > 0) this.seen.add(place);
    if (leftOut > 0 || (more !== 0 && !failed)) kept.push(mark('…+', more, leftOut));
    if (failed) kept.push(last!);
    return kept;
  }

  private members(o: JsonObject, room: number, place: string): JsonValue {
    const keys = Object.keys(o);
    let count = keys.length;
    let left = room - 2 - MARKER;
    const last = keys[count - 1] === '…' ? o['…'] : undefined;
    const failed = isError(last);
    let more = marked(last, '+');
    if (failed || more !== undefined) count--;
    if (failed) left -= jsonLength(last!) + 6;
    more ??= 0;
    const kept: { key: string; size: number; whole: boolean }[] = [];
    let given = 0;
    for (const key of keys.slice(0, count)) {
      const size = jsonLength(o[key]!);
      const name = jsonLength(key) + 2;
      const whole = key === '$ref'; // a part of a reference is none
      const least = whole ? size : Math.min(size, FLOOR);
      if (name + least > left || key === '…') continue; // the marker's own key
      left -= name + least;
      if (!whole) given += least;
      kept.push({ key, size, whole });
    }
    const level = levelOf(
      kept.filter((k) => !k.whole).map((k) => k.size),
      left + given,
    );
    const result: JsonObject = {};
    for (const k of kept) put(result, k.key, k.whole || k.size <= level ? o[k.key]! : this.shorten(o[k.key]!, level, memberPath(place, k.key)));
    const leftOut = count - kept.length;
    if (leftOut > 0) this.seen.add(place);
    if (failed) result['…'] = last!;
    else if (leftOut > 0 || more !== 0) result['…'] = mark('+', more, leftOut);
    return result;
  }
}
