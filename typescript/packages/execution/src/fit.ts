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

function unmark(mark: JsonValue | undefined, prefix: string): number | undefined {
  if (typeof mark !== 'string' || !mark.startsWith(prefix)) return undefined;
  const n = mark.slice(prefix.length);
  return /^[0-9]+$/.test(n) ? Number(n) : NaN; // NaN: not known
}

/** What each of several parts may be long: the small ones are whole, the others share what remains. */
function levelOf(sizes: readonly number[], room: number): number {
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

/** A path that reads the member. */
function memberPath(place: string, key: string): string {
  if (/^[\p{L}_$][\p{L}\p{Nd}_$]*$/u.test(key)) return place === '' ? key : `${place}.${key}`;
  return `${place === '' ? '$' : place}[${JSON.stringify(key)}]`;
}

export class Fit {
  /** The places shortened, in order, each once. */
  readonly places: string[] = [];

  private note(place: string): void {
    if (!this.places.includes(place)) this.places.push(place);
  }

  /** The places shortened so far beyond the first `count` are not part of the result. */
  forget(count: number): void {
    this.places.length = Math.min(this.places.length, count);
  }

  /** The value, shortened when it is longer than `room`. */
  to(v: JsonValue, room: number, place: string): JsonValue {
    if (jsonLength(v) <= room) return v;
    if (Array.isArray(v)) return this.list(v, room, place);
    if (typeof v === 'object' && v !== null) return this.members(v as JsonObject, room, place);
    this.note(place);
    return typeof v === 'string' ? shortText(v, room) : '…'; // a part of a number is another number
  }

  /** The cells of a row, which share its room. */
  row(cells: JsonValue[], room: number, columns: readonly string[]): void {
    const sizes = cells.map(jsonLength);
    if (sizes.reduce((s, n) => s + n, 0) <= room) return;
    const level = levelOf(sizes, room);
    for (let i = 0; i < cells.length; i++) if (sizes[i]! > level) cells[i] = this.to(cells[i]!, level, columns[i]!);
  }

  private list(a: readonly JsonValue[], room: number, place: string): JsonValue {
    // A list the limits had shortened says so in its last element.
    const marked = unmark(a[a.length - 1], '…+');
    const items = marked === undefined ? a : a.slice(0, -1);
    const kept: JsonValue[] = [];
    let left = room - 2 - MARKER;
    for (const item of items) {
      const size = jsonLength(item) + 1;
      if (size > left) {
        // The first that does not fit has what is left, where that says something.
        if (left >= 8 * FLOOR) kept.push(this.to(item, left - 1, `${place}[${kept.length}]`));
        break;
      }
      kept.push(item);
      left -= size;
    }
    if (kept.length < items.length) this.note(place);
    const more = (marked ?? 0) + items.length - kept.length;
    if (more !== 0) kept.push('…+' + (Number.isNaN(more) ? '?' : more));
    return kept;
  }

  private members(o: JsonObject, room: number, place: string): JsonValue {
    let all = Object.keys(o);
    const marked = all[all.length - 1] === '…' ? unmark(o['…'], '+') : undefined;
    if (marked !== undefined) all = all.slice(0, -1);
    let left = room - 2 - MARKER;
    const kept: { key: string; size: number; whole: boolean }[] = [];
    for (const key of all) {
      const size = jsonLength(o[key]!);
      const name = jsonLength(key) + 2;
      const whole = key === '$ref'; // a part of a reference is none
      const least = whole ? size : Math.min(size, FLOOR);
      if (name + least > left) continue;
      left -= name + least;
      kept.push({ key, size, whole });
    }
    const parts = kept.filter((k) => !k.whole);
    left += parts.reduce((s, k) => s + Math.min(k.size, FLOOR), 0);
    const level = levelOf(
      parts.map((k) => k.size),
      left,
    );
    const result: JsonObject = {};
    for (const k of kept) put(result, k.key, k.whole || k.size <= level ? o[k.key]! : this.to(o[k.key]!, level, memberPath(place, k.key)));
    if (kept.length < all.length) this.note(place);
    const more = (marked ?? 0) + all.length - kept.length;
    if (more !== 0) put(result, '…', '+' + (Number.isNaN(more) ? '?' : more));
    return result;
  }
}
