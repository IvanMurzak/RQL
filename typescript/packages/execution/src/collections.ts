/** Uniform access to list-like and map-like runtime values. */
import { formatNumber } from '@rql/contracts';
import { guard } from './guard.js';
import { EnumValue, RecordMap, StringMap, type TypeInfo, type TypeModel } from './types.js';
import { MapEntry, MISSING } from './values.js';

export type MapLike = Map<unknown, unknown> | StringMap;

export function isMapLike(v: unknown): v is MapLike {
  return v instanceof Map || v instanceof StringMap;
}

// The built-in iterators, which are finite and run no host code; a subclass may replace its iterator.
const BUILT_IN = new Set<unknown>([Array.prototype[Symbol.iterator], Set.prototype[Symbol.iterator], (Object.getPrototypeOf(Int8Array.prototype) as Iterable<unknown>)[Symbol.iterator]]);

/** Elements of a list-kind value: arrays, typed arrays and sets as they are, any other iterable bounded (spec §10). */
export function listItems(v: object): Iterable<unknown> {
  const items = v as Iterable<unknown>;
  return BUILT_IN.has(items[Symbol.iterator]) ? items : guard(v, () => items);
}

export function* mapEntries(m: MapLike): Generator<MapEntry> {
  // A Map has a size of its own; a map view's entries are the host's code.
  for (const [k, v] of m instanceof Map && m.entries === Map.prototype.entries ? m.entries() : guard(m, () => m.entries())) yield new MapEntry(k, v);
}

/** The size a collection states itself, without reading elements; undefined when it states none. */
export function knownSize(v: object): number | undefined {
  if (Array.isArray(v)) return v.length;
  if (v instanceof Map || v instanceof Set || v instanceof RecordMap) return v.size;
  return ArrayBuffer.isView(v) ? (v as unknown as ArrayLike<unknown>).length : undefined;
}

/** List elements or map entries of a collection value. */
export function elements(v: object, info: TypeInfo): Iterable<unknown> {
  return info.isMap ? mapEntries(v as MapLike) : listItems(v);
}

export function sizeOf(v: unknown, types: TypeModel): number | undefined {
  if (typeof v === 'string') return v.length;
  if (typeof v !== 'object' || v === null) return undefined;
  const known = knownSize(v);
  if (known !== undefined) return known;
  if (v instanceof StringMap) return v.size; // counts its keys, reads no value
  const info = types.infoOf(v);
  if (!info.isList && !info.isMap) return undefined;
  let n = 0;
  for (const _ of elements(v, info)) n++;
  return n;
}

/** Element at a (possibly negative) index; MISSING when out of range. */
export function indexAt(list: object, idx: number): unknown {
  if (!Array.isArray(list) && !ArrayBuffer.isView(list) && idx >= 0) {
    let at = 0;
    for (const v of listItems(list)) if (at++ === idx) return v === undefined ? null : v;
    return MISSING;
  }
  const arr: ArrayLike<unknown> = Array.isArray(list) || ArrayBuffer.isView(list) ? (list as unknown as ArrayLike<unknown>) : [...listItems(list)];
  const i = idx < 0 ? arr.length + idx : idx;
  if (i < 0 || i >= arr.length) return MISSING;
  const v = arr[i];
  return v === undefined ? null : v;
}

/**
 * Map lookup: exact key, then the same key as number/string, then a case-insensitive match of
 * string keys (and enum keys by name). Returns `found: false` when no key matches.
 */
/** A subclass may list keys of its own. */
function keysOf(m: MapLike): Iterable<unknown> {
  return m instanceof Map && m.keys === Map.prototype.keys ? m.keys() : guard(m, () => m.keys() as Iterable<unknown>);
}

export function findMapKey(m: MapLike, key: unknown): { found: true; key: unknown } | { found: false } {
  if (m instanceof StringMap) {
    const k = typeof key === 'number' ? formatNumber(key) : key instanceof EnumValue ? key.name : key;
    if (typeof k !== 'string') return { found: false };
    if (m.has(k)) return { found: true, key: k };
    const up = k.toUpperCase();
    for (const rk of guard(m, () => m.keys())) if (rk.toUpperCase() === up) return { found: true, key: rk };
    return { found: false };
  }
  if (m.has(key)) return { found: true, key };
  if (typeof key === 'number') {
    const s = formatNumber(key);
    if (m.has(s)) return { found: true, key: s };
  } else if (typeof key === 'string') {
    const n = Number(key);
    if (key.trim() !== '' && !Number.isNaN(n) && m.has(n)) return { found: true, key: n };
  }
  if (typeof key === 'string') {
    const up = key.toUpperCase();
    let resolved: EnumValue | undefined; // the key resolved against the map's enum key type, once (spec §8)
    for (const k of keysOf(m)) {
      if (typeof k === 'string' && k.toUpperCase() === up) return { found: true, key: k };
      if (k instanceof EnumValue) {
        resolved ??= k.type.parse(key);
        if (resolved !== undefined && resolved.type === k.type && resolved.value === k.value) return { found: true, key: k };
      }
    }
  } else if (typeof key === 'number') {
    for (const k of keysOf(m)) if (k instanceof EnumValue && k.ordinal === key) return { found: true, key: k };
  }
  return { found: false };
}

export function mapGet(m: MapLike, key: unknown): unknown {
  return m instanceof StringMap ? m.get(key as string) : m.get(key);
}
