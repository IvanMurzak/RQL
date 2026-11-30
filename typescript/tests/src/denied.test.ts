/** A member the host denies is not changed in part either; one that only cannot be assigned still is (spec §8). */
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { RqlEngine, TypeModel } from '@rql/execution';

class Leaf {
  x = 1;
}
class Pair {
  n = 1;
  items = [1];
}
class Owner {
  open = [1, 2];
  list = [1, 2];
  map = new Map([['k', 1]]);
  deep = new Map([['k', [1]]]);
  leaves = [new Leaf()];
  pair = new Pair();
  pairs = new Map([['k', new Pair()]]);
  lists = [[1]];
  maps = [new Map([['k', 1]])];
  openLists = [[1]];
  get got(): number[] {
    return this.open;
  }
  get props(): Map<string, number> {
    return this.map;
  }
}
const denied = ['lists', 'maps', 'list', 'map', 'deep', 'leaves', 'pair', 'pairs'];

function engine(o: Owner, marked = true): RqlEngine {
  const types = new TypeModel()
    .register(Pair, { kind: 'struct', members: ['n', 'items'] })
    .register(Owner, { members: ['open', 'openLists', 'got', 'props', ...denied.map((name) => ({ name, readonly: marked }))] });
  const e = new RqlEngine({ types });
  e.mutations.enabled = true;
  e.addSource('o', () => o);
  return e;
}
const code = (e: RqlEngine, set: string): string | undefined => e.execute('o | ' + set, undefined, { allowMutation: true }).diagnostics[0]?.code;

for (const set of [
  'set list[0] = 5', 'set list[-1] = 5', 'set map["k"] = 5', 'set map["new"] = 5', 'set map.k = 5', 'set deep["k"] = [5]', 'set deep["k"][0] = 5', 'set leaves[0] = null',
  'set pair.n = 5', 'set pair.items[0] = 5', 'set pairs["k"].n = 5', 'set pairs["k"].items[0] = 5', 'get map | set Value = 5', 'get deep | set Value[0] = 5', 'set open[0] = 5, map["k"] = 5',
]) {
  test(`a part of a denied member: ${set}`, () => {
    const o = new Owner();
    assert.equal(code(engine(o), set), 'readonly-member');
    assert.deepEqual(o, new Owner());
  });
}

for (const query of [
  'o.map | set Value = 5', 'o.lists | set $[0] = 5', 'o | get lists | set $[0] = 5', 'o | get lists | where true | first 1 | set $[0] = 5', 'o | get maps | set k = 5', 'o | get maps | set $["k"] = 5',
  'o | get maps | get $ | set Value = 5', 'o | get coalesce(map, map) | set Value = 5', 'o | get $[("m" + "ap")] | set Value = 5',
]) {
  test(`a stream does not say what holds its items: ${query}`, () => {
    const o = new Owner();
    assert.equal(engine(o).execute(query, undefined, { allowMutation: true }).diagnostics[0]?.code, 'readonly-member');
    assert.deepEqual(o, new Owner());
  });
}

test('a stream of what is not denied', () => {
  const e = engine(new Owner());
  const table = new Map([['k', 1]]);
  e.addSource('map', () => table);
  for (const q of ['o | get openLists | set $[0] = 5', 'o.props | set Value = 5', 'map | set Value = 5']) assert.equal(e.execute(q, undefined, { allowMutation: true }).ok, true, q);
  assert.equal(table.get('k'), 5);
});

for (const set of ['set open[0] = 5', 'set got[0] = 5', 'set props["k"] = 5', 'set props["new"] = 5', 'get props | set Value = 5', 'set leaves[0].x = 5'])
  test(`what only cannot be assigned, or is an object: ${set}`, () => assert.equal(code(engine(new Owner()), set), undefined));

test('a part of a member that the policy or an adapter denies', () => {
  for (const [member, set] of [['got', 'set got[0] = 5'], ['props', 'set props["k"] = 5'], ['pairs', 'set pairs["k"].items[0] = 5']] as const) {
    let e = engine(new Owner(), false);
    assert.equal(code(e, set), undefined);
    e.mutations.canWrite = (_, m) => m.name !== member;
    assert.equal(code(e, set), 'permission-denied');
    e = engine(new Owner(), false);
    e.addAdapter({ name: 'denies', target: Owner, members: (table) => table.readOnly(member) });
    assert.equal(code(e, set), 'readonly-member');
  }
});
