/** ADR-0016: bounded reading of collections (spec §6, §10) and write-only members (spec §3, §8). */
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RqlEngine, TypeModel, t, type MutationRecord } from '@rql/execution';
import type { QueryResult } from '@rql/contracts';

class Endless {
  read = 0;
  *[Symbol.iterator](): Generator<number> {
    for (let i = 0; ; i++) {
      this.read++;
      yield i;
    }
  }
}
class Tree {
  *[Symbol.iterator](): Generator<Tree> {
    while (true) yield new Tree();
  }
}
class Failing {
  constructor(readonly after: number) {}
  *[Symbol.iterator](): Generator<number> {
    for (let i = 0; i < this.after; i++) yield i;
    throw new Error('boom');
  }
}
class Lazy {
  constructor(readonly n: number) {}
  *[Symbol.iterator](): Generator<number> {
    for (let i = 0; i < this.n; i++) yield i;
  }
}
class Holder {
  Id = 1;
  N = 5;
  Copy: unknown[] = [];
  constructor(readonly V: unknown) {}
}
class Box {
  constructor(readonly V: unknown) {}
}

const matches = (text: string, re: RegExp, what?: string): void => assert.ok(re.test(text), `${what ?? ''}: ${text}`);

const twenty = Array.from({ length: 20 }, (_, i) => i);

function engine(v: unknown): RqlEngine {
  const types = new TypeModel().register(Holder, { members: ['Id', 'V', 'N', { name: 'Copy', type: t.list('int') }] });
  const e = new RqlEngine({ types });
  e.mutations.enabled = true;
  e.defaults.maxVisited = 100_000;
  e.addSource('h', () => new Holder(v));
  e.addSource('s', () => v);
  e.addSource('b', () => new Box(v));
  return e;
}

const run = (e: RqlEngine, q: string): QueryResult => e.execute(q, undefined, { allowMutation: q.includes('| set') });

test('output shows a part of endless, long and failing iterables and says what it does not know', () => {
  const failed = { $error: 'getter-threw' };
  for (const [name, make, shown, size] of [
    ['endless', () => new Endless(), [...twenty, '…+?'], '?'],
    ['finite', () => new Lazy(50), [...twenty, '…+30'], '50'],
    ['short', () => new Lazy(2), [0, 1], '2'],
    ['array', () => Array.from({ length: 25 }, (_, i) => i), [...twenty, '…+5'], '25'],
    ['fails at once', () => new Failing(0), failed, '?'],
    ['fails later', () => new Failing(2), [0, 1, failed], '?'],
    ['fails past the shown ones', () => new Failing(30), [...twenty, failed], '?'],
  ] as [string, () => unknown, unknown, string][]) {
    assert.deepEqual(run(engine(make()), 'h | select V').rows, [[shown]], name);
    assert.deepEqual(run(engine([make(), make()]), 'b | select V').rows, [[[shown, shown]]], name);
    matches(JSON.stringify(run(engine(make()), 'b').items), new RegExp(`\\[${size.replace('?', '\\?')}\\]"`), name);
  }
  assert.ok(JSON.stringify(run(engine(new Tree()), 'h | select V').rows).length < 5_000_000);
});

test('evaluation fails with the budget that stopped it, or reads only the part it needs', () => {
  for (const [q, expected] of [
    ['s | first 3 | select $', [0, 1, 2]], ['h | select V[2]', [2]], ['h | select r = V.any($ > 10)', [true]], ['h | select r = (V contains 7)', [true]], ['h | select r = (V == [1, 2])', [false]],
    ['s | count', 'budget-exceeded'], ['s | sort $ | first 1', 'budget-exceeded'], ['h | select V.Count', 'budget-exceeded'], ['h | select len(V)', 'budget-exceeded'], ['h | select V[-1]', 'budget-exceeded'],
    ['h | select r = (V contains -1)', 'budget-exceeded'], ['h | select append(V, 1)', 'budget-exceeded'], ['h | select r = (V * 2)', 'budget-exceeded'], ['h | distinct V', 'budget-exceeded'], ['h | set Copy = V', 'budget-exceeded'],
  ] as [string, unknown][]) {
    const r = run(engine(new Endless()), q);
    if (typeof expected === 'string') assert.deepEqual([r.ok, r.diagnostics[0]?.code], [false, expected], q);
    else assert.deepEqual(r.rows?.map((row) => row[0]), expected, q);
  }
  const endless = new Endless();
  run(engine(endless), 's | first 3');
  assert.ok(endless.read <= 4);
  for (const q of ['s', 'h | get V', 'h | select V.count()', 'h | set Copy = V']) {
    const r = run(engine(new Failing(2)), q);
    assert.deepEqual([r.ok, r.diagnostics[0]?.code], [false, 'getter-threw'], q);
    matches(r.diagnostics[0]!.message, /reading the elements of Failing failed: Error: boom/, q);
  }
  const walked = run(engine(new Failing(2)), 'h | recurse');
  assert.equal(walked.ok, true);
  matches(walked.diagnostics.find((d) => d.code === 'getter-threw')!.message, /boom/);
  for (const bad of [new Endless(), new Failing(1), new Tree()]) assert.deepEqual(run(engine(bad), 'ref("Holder#1") | select N').rows, [[5]]);
});

class Branching {
  *[Symbol.iterator](): Generator<Branching> {
    for (let i = 0; i < 3; i++) yield new Branching();
  }
}

test('nested small collections, subclasses and failing cleanup', () => {
  const shared = (): unknown => {
    let v: unknown = [1];
    for (let i = 0; i < 30; i++) v = [v, v];
    return v;
  };
  for (const make of [() => new Branching(), shared]) {
    for (const q of ['b | distinct V', 'p | select r = (a == b)']) {
      const e = engine(make());
      e.defaults.timeoutMs = 300;
      e.addSource('p', () => ({ a: make(), b: make() }));
      assert.equal(run(e, q).diagnostics[0]?.code, 'timeout', q);
    }
  }
  class EndlessSet extends Set<number> {
    override [Symbol.iterator](): SetIterator<number> {
      return new Endless()[Symbol.iterator]() as unknown as SetIterator<number>;
    }
  }
  assert.equal(run(engine(new EndlessSet()), 'h | select r = (V contains -1)').diagnostics[0]?.code, 'budget-exceeded');
  class BadCleanup {
    *[Symbol.iterator](): Generator<number> {
      try {
        yield 1;
        yield 2;
      } finally {
        throw new Error('cleanup');
      }
    }
  }
  assert.deepEqual(run(engine(new BadCleanup()), 'h | select V[0]').rows, [[1]]);
});

class Door {
  Id = 7;
  Level = 1;
  opened = 0;
  seen: string | undefined;
  set Code(v: string) {
    this.seen = v;
    if (v === '1234') this.opened++;
    if (v === 'broken') throw new Error('lock is broken');
  }
  set Hidden(_v: string) {}
  set Failing(_v: number) {
    throw new Error('failing');
  }
  get Failing(): number {
    return 0;
  }
}
class PlainDoor {
  Id = 1;
  Code = 'plain';
}

function doors(...objects: object[]): RqlEngine {
  const types = new TypeModel()
    .register(Door, {
      members: [
        { name: 'Id', type: 'int' }, { name: 'Level', type: 'int' }, { name: 'Code', type: 'string' }, { name: 'Hidden', type: 'string' }, { name: 'Failing', type: 'int' },
        { name: 'At', type: t.map('string', 'int'), set() {}, writeOnly: true, get: () => { throw new Error('never read'); } },
      ],
    })
    .register(PlainDoor, { members: [{ name: 'Id', type: 'int' }, { name: 'Code', type: 'string' }] });
  const e = new RqlEngine({ types });
  e.mutations.enabled = true;
  e.addSource('d', () => objects);
  return e;
}

test('write-only members are set and never read', () => {
  const door = new Door();
  const records: MutationRecord[] = [];
  const e = doors(door);
  e.mutations.committed = (rs) => void records.push(...rs);
  for (let i = 1; i <= 2; i++) {
    const r = run(e, 'd | set Code = "1234"');
    assert.deepEqual([r.rows, r.unchanged, r.diagnostics, door.opened], [[['Door#7', 'Code', '(write-only)', '1234']], undefined, [], i]);
  }
  assert.deepEqual([records[0]!.old, records[0]!.oldKnown, records[0]!.new], [undefined, false, '1234']);
  const both = run(doors(new Door(), new PlainDoor()), 'd | select Id Code has(Code)');
  assert.deepEqual(both.rows, [[7, { $error: 'writeonly-member' }, true], [1, 'plain', true]]);
  assert.deepEqual(both.diagnostics.map((d) => [d.severity, d.code, d.message]), [['warning', 'writeonly-member', "member 'Code' of Door is write-only: it can be set, never read"]]);
  assert.deepEqual(run(doors(new Door()), 'd | where has(Code) | select Id').diagnostics, []);
  const empty = run(doors(new Door()), 'd | where Code == "x" | set Level = 2');
  assert.deepEqual([empty.ok, empty.diagnostics[0]?.code], [false, 'writeonly-member']);
  assert.equal(run(doors(new Door()), 'd | set At.x = 1').diagnostics[0]?.hint, 'set the whole value: set At = …');
  matches(JSON.stringify(run(e, 'd | describe').types), /"name":"Code","type":"string","writable":true,"writeOnly":true/);
});

test('write-only members are written last and reported when they cannot be restored', () => {
  const door = new Door();
  let r = run(doors(door), 'd | set Code = "1234", Level = 9, Failing = 1');
  assert.deepEqual([r.ok, door.Level, door.opened], [false, 1, 0]);
  r = run(doors(door), 'd | set Hidden = "x", Code = "broken", Level = 9');
  assert.deepEqual([r.ok, door.Level, door.seen], [false, 1, 'broken']);
  assert.equal(
    r.diagnostics[0]!.message,
    "write 'Code' failed (lock is broken); 1 earlier write(s) were rolled back; 1 earlier write(s) to write-only members (Hidden) could NOT be restored: they have no readable old value; " +
      "'Code' is write-only, so what it changed before it failed could not be restored",
  );
});

class Base {
  Id = 1;
  p = 1;
  get P(): number {
    return this.p;
  }
  set P(v: number) {
    this.p = v;
  }
}
class OnlySets extends Base {
  override set P(v: number) {
    this.p = v;
  }
}

test('declared write-only members: inherited, contradictory, reached through what is assigned', () => {
  const types = new TypeModel().register(Base, { members: ['Id', { name: 'P', type: 'int' }] }).register(OnlySets, { members: [] });
  const e = new RqlEngine({ types });
  e.mutations.enabled = true;
  e.addSource('d', () => new OnlySets());
  assert.deepEqual(run(e, 'd | select P').rows, [[{ $error: 'writeonly-member' }]]);
  assert.deepEqual(run(e, 'd | set P = 3').rows, [['OnlySets#1', 'P', '(write-only)', 3]]);
  class Contradictory {
    get tok(): string {
      return 'secret';
    }
    set q(_v: number) {}
  }
  for (const member of [{ name: 'tok', writeOnly: true }, { name: 'q', readonly: true }]) {
    const bad = new RqlEngine({ types: new TypeModel().register(Contradictory, { members: [member] }) });
    bad.addSource('c', () => new Contradictory());
    assert.equal(run(bad, 'c').diagnostics[0]?.code, 'internal-error', member.name);
  }
  const house = { front: new Door(), spare: new Door() };
  const he = doors();
  he.addSource('h', () => house);
  assert.equal(run(he, 'h | set front.Code = "1234", front = spare').diagnostics[0]?.code, 'invalid-plan');
  assert.equal(house.front.opened, 0);
});

test('a map view is counted by its keys, its values are not read', () => {
  const types = new TypeModel().register(Base, { members: ['Id'] });
  const e = new RqlEngine({ types });
  e.addAdapter({
    target: Base,
    members: (m) => m.map<number>('M', { keys: () => ['a', 'b'], get: () => { throw new Error('read'); } }, t.int),
  });
  e.addSource('b', () => new Base());
  assert.deepEqual(run(e, 'b | select M.Count len(M)').rows, [[2, 2]]);
});

test('undeclared objects: a setter without a getter is write-only', () => {
  class Sink {
    n = 1;
    set target(_v: unknown) {}
  }
  const e = new RqlEngine();
  e.mutations.enabled = true;
  e.addSource('s', () => new Sink());
  assert.deepEqual(run(e, 's').items, [{ n: 1 }]);
  assert.deepEqual(run(e, 's | select target').rows, [[{ $error: 'writeonly-member' }]]);
  assert.equal(run(e, 's | set target = 3').ok, true);
});

test('scalars are described as scalars', () => {
  const e = new RqlEngine();
  e.addSource('v', () => [1, 'x', new Date(0)]);
  assert.deepEqual(run(e, 'v | describe').types?.map((d) => (d as { kind: string }).kind), ['scalar', 'scalar', 'scalar']);
});

test('a date compares with its text (§4.1)', () => {
  const e = new RqlEngine();
  e.addSource('t', () => ({ at: new Date(Date.UTC(2020, 0, 2)), text: '2020-01-02' }));
  for (const [condition, expected] of [
    ['at == "2020-01-02"', true], ['"2020-01-02T00:00:00" == at', true], ['at == "2020-01-02T02:00:00+02:00"', true], ['at != "2020-01-02"', false],
    ['at == "2020-01-03"', false], ['at == "2020-02-30"', false], ['at == "02/01/2020"', false], ['at < "2020-01-03"', true], ['"2020-01-03" < at', false],
    ['at == "2020-01-01T24:00:00"', false], ['at == "2020-01-02T00:00:00.0000001Z"', false], ['at < "2020-01-02T00:00:00.0000001Z"', true], ['at == "2020-01-02T23:00:00+23:00"', false], ['at == "2020-01-02Z"', false], ['at == "2020-01-02T00:00:00.000"', true],
    ['at < "soon"', undefined], ['at in ["x", "2020-01-02"]', true], ['at == text', true], ['text == at', true],
  ] as const) {
    const keeps = (c: string): boolean => e.execute(`t | where ${c}`).items?.length === 1;
    assert.deepEqual([condition, keeps(condition), keeps(`not (${condition})`)], [condition, expected === true, expected === false]);
  }
});

test('an iterator that answers nonsense is a failing one (§10)', () => {
  const thrower = { get done(): boolean { throw new Error('done'); } };
  for (const step of [(): unknown => undefined, (): unknown => thrower, (): unknown => { throw Object.create(null); }]) {
    const e = new RqlEngine();
    e.addSource('s', () => ({ V: { [Symbol.iterator]: () => ({ next: step }) } }));
    for (const q of ['s | select V', 's | recurse | count', 'ref("Nope#1")'])
      assert.ok(!run(e, q).diagnostics.some((d) => d.code === 'internal-error'), q);
  }
});

test('lists that hold themselves and maps that list endless keys end', () => {
  class Keys extends Map<string, number> {
    override *keys(): MapIterator<string> {
      for (let i = 0; ; i++) yield 'k' + i;
    }
  }
  const loop: unknown[] = [];
  loop.push(loop);
  const e = new RqlEngine();
  e.defaults.timeoutMs = 300;
  e.addSource('s', () => ({ loop, map: new Keys() }));
  assert.equal(run(e, 's | select loop.X').ok, true);
  run(e, 's | select map.x');
});

test('a part of what was assigned before is checked as a part of the new object (§8)', () => {
  class Part {
    x = 1;
  }
  class Owner {
    cur = new Part();
    get same(): Part {
      return this.cur;
    }
  }
  const o = new Owner();
  const other = new Part();
  const first = o.cur;
  const e = new RqlEngine();
  e.mutations.enabled = true;
  e.addSource('o', () => o);
  e.addFunction('t.other', () => other);
  assert.equal(run(e, 'o | set cur = t.other(), cur.x = 5').diagnostics[0]?.code, 'invalid-plan');
  assert.deepEqual([first.x, other.x, o.cur === first], [1, 1, true]);
  // Through another name only the write shows it: a failed one puts both back.
  Object.defineProperty(o, 'boom', { enumerable: true, get: () => 0, set: () => { throw new Error('boom'); } });
  assert.equal(run(e, 'o | set cur = t.other(), same.x = 5, boom = 1').ok, false);
  assert.deepEqual([first.x, other.x, o.cur === first], [1, 1, true]);
});
