import assert from 'node:assert/strict';
import { test } from 'node:test';
import { RqlEngine, TypeModel, t } from '@rql/execution';

class Point {
  constructor(public X: number) {}
}
class Item {
  Value = 1;
  Marks = [1];
}
class Info {
  Marks = [1];
}
class Host {
  Name = 'h';
  stored = 1;
  points = [new Point(1)];
  items = [new Item(), new Item()];
  spans = [[1, 2]];
  get Vertices(): Point[] {
    return this.points.map((p) => new Point(p.X));
  }
  get Bones(): Item[] {
    return [...this.items];
  }
  set Bones(v: Item[]) {
    this.items = v;
  }
  get NewMap(): Map<string, number> {
    return new Map([['a', 1]]);
  }
  get Copy(): Item {
    return new Item();
  }
  /** A handle: another object on each read, one state. */
  get View(): Item {
    const host = this;
    return Object.create(Item.prototype, { Value: { get: () => host.stored, set: (v: number) => void (host.stored = Math.min(v, 100)), enumerable: true } }) as Item;
  }
  get Info(): Info {
    return new Info();
  }
  get Record(): Record<string, number> {
    return { a: 1 };
  }
  record: Record<string, number> = { a: 1 };
  get Grid(): number[][] {
    return this.spans.map((s) => [...s]);
  }
  set Grid(v: number[][]) {
    this.spans = v;
  }
}

const run = (set: string, dryRun: boolean) => {
  const host = new Host();
  const types = new TypeModel()
    .register(Point, { kind: 'struct', members: [{ name: 'X', type: t.int }] })
    .register(Info, { kind: 'struct', members: [{ name: 'Marks', type: t.list(t.int) }] })
    .register(Item, { members: [{ name: 'Value', type: t.int }, { name: 'Marks', type: t.list(t.int) }] })
    .register(Host, {
      members: [
        { name: 'Name', type: t.string },
        { name: 'record', type: t.map(t.string, t.int) },
        { name: 'Bones', type: t.list(t.nullable(t.of(Item))) },
        { name: 'Grid', type: t.list(t.list(t.int)) },
      ],
    });
  const e = new RqlEngine({ types }).addSource('h', () => host).addAdapter({
    target: Host,
    members: (m) =>
      m
        .add<Point[]>('Vertices', { type: t.list(t.of(Point)), get: (h) => h.Vertices })
        .add<Map<string, number>>('NewMap', { type: t.map(t.string, t.int), get: (h) => h.NewMap })
        .add<Info>('Info', { type: t.of(Info), get: (h) => h.Info })
        .add<Record<string, number>>('Record', { type: t.map(t.string, t.int), get: (h) => h.Record })
        .add<Item>('Copy', { type: t.of(Item), get: (h) => h.Copy })
        .add<Item>('View', { type: t.of(Item), get: (h) => h.View })
        .copyOnRead('Grid'),
  });
  e.mutations.enabled = true;
  return { host, r: e.execute(`h | set ${set}`, {}, { allowMutation: true, dryRun }) };
};

test('a part of a new list or map is refused before any write, on a dry run too', () => {
  for (const [set, member, hint] of [
    ['Vertices[0].X = 5', 'Vertices', undefined],
    ['Bones[1] = null', 'Bones', 'set the whole value: set Bones = …'],
    ['NewMap["a"] = 5', 'NewMap', undefined],
    ['Copy.Marks[0] = 5', 'Copy', undefined],
    ['Info.Marks[0] = 5', 'Info', undefined],
    ['Record["a"] = 5', 'Record', undefined],
    ['Grid[0][1] = 5', 'Grid', 'set the whole value: set Grid = …'],
  ] as const)
    for (const dryRun of [true, false]) {
      const { host, r } = run(`Name = "new", ${set}`, dryRun);
      assert.equal(r.diagnostics[0]?.code, 'readonly-member', set);
      assert.ok(r.diagnostics[0]!.message.includes(`'${member}' returns a new object each time it is read`), r.diagnostics[0]!.message);
      assert.equal(r.diagnostics[0]!.hint, hint);
      assert.deepEqual(host, new Host());
    }
});

test('a change that a new object does not keep fails and is rolled back', () => {
  assert.ok(run('Copy.Value = 5', true).r.ok);
  const { host, r } = run('Name = "new", Copy.Value = 5', false);
  assert.equal(r.diagnostics[0]?.code, 'coercion-failed');
  assert.ok(r.diagnostics[0]!.message.includes(`'Copy' returns a new object each time it is read`), r.diagnostics[0]!.message);
  assert.deepEqual(host, new Host());
});

test('what keeps the change is written', () => {
  const { host, r } = run('View.Value = 5, Bones[0].Value = 6, Bones[1].Marks[0] = 7, Grid[0] = [8, 9]', false);
  assert.ok(r.ok, JSON.stringify(r.diagnostics));
  assert.deepEqual([host.stored, host.items[0]!.Value, host.items[1]!.Marks[0], host.spans], [5, 6, 7, [[8, 9]]]);
  assert.ok(run('record["a"] = 5', false).r.ok);
});

test('a value that a setter declines is no loss', () => {
  const { host, r } = run('View.Value = 100, View.Value = 500', false);
  assert.ok(r.ok, JSON.stringify(r.diagnostics));
  assert.equal(host.stored, 100);
});
