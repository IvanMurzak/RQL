/** Bounded reading of a host's collections (spec §10 "Reading collections"): they may be endless, slow or throw. */
import { RqlError } from '@rql/contracts';

/** The limits of the execution that reads: its `maxVisited` per collection and its time. */
export interface Reader {
  readonly maxVisited: number;
  readonly budgetsAdjustable: boolean;
  /** One element read: looks at the clock now and then, across all collections. */
  readTick(): void;
}

let running: Reader | undefined;

/** Runs `f` with `x` as the execution whose limits bound every collection read, also where no execution is at hand. */
export function reading<T>(x: Reader, f: () => T): T {
  const outer = running;
  running = x;
  try {
    return f();
  } finally {
    running = outer;
  }
}

/** Outside a query the default of `maxVisited` applies. */
const DEFAULT_MAX = 1_000_000;

const typeName = (o: object): string => (o as { constructor?: { name?: string } }).constructor?.name || 'Iterable';

/** The getter-threw error of a collection whose enumeration failed. */
export function readFailed(source: object, e: unknown): RqlError {
  const name = e instanceof Error ? e.name : typeof e;
  return new RqlError('getter-threw', `reading the elements of ${typeName(source)} failed: ${name}: ${e instanceof Error ? e.message : textOf(e)}`);
}

function textOf(e: unknown): string {
  try {
    return String(e);
  } catch {
    return typeof e; // Object.create(null)
  }
}

/** Ends an iterator early; an error on the way out must not hide what was read (or why reading stopped). */
export function close(it: Iterator<unknown>): void {
  try {
    it.return?.();
  } catch {
    // the host's cleanup failed: nothing to report about the elements
  }
}

/** A tick of the running execution where stored collections nest: small ones multiply without any of them being long. */
export function readTick(): void {
  running?.readTick();
}

/** The elements of a host iterable: bounded (`budget-exceeded`, `timeout`), a failing iterator is `getter-threw`. */
export function* guard<T>(source: object, items: () => Iterable<T>): Generator<T> {
  const x = running;
  const max = x?.maxVisited ?? DEFAULT_MAX;
  let it: Iterator<T>;
  try {
    it = items()[Symbol.iterator]();
  } catch (e) {
    throw e instanceof RqlError ? e : readFailed(source, e);
  }
  let done = false;
  let read = 0;
  try {
    while (true) {
      let value: T;
      try {
        const r = it.next();
        if (typeof r !== 'object' || r === null) throw new TypeError('the iterator returned no result');
        if (r.done === true) {
          done = true;
          return;
        }
        value = r.value;
      } catch (e) {
        done = true; // a failed iterator is not closed
        throw e instanceof RqlError ? e : readFailed(source, e);
      }
      // One more than maxVisited: a stream, which counts its items too, reports that budget itself.
      if (++read > max + 1) {
        throw new RqlError(
          'budget-exceeded',
          `read more than ${max} elements of one ${typeName(source)}; it may be endless`,
          undefined,
          'read a bounded part of it: stream it (… | get <path> | first 10) or index it ([0])' + (x?.budgetsAdjustable === false ? '' : ', or raise budgets.maxVisited'),
        );
      }
      x?.readTick();
      yield value;
    }
  } finally {
    if (!done) close(it);
  }
}
