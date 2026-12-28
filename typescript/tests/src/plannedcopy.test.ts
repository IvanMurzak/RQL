import assert from 'node:assert/strict';
import { test } from 'node:test';
import { RqlEngine, TypeModel, t } from '@rql/execution';

class Span {
  constructor(
    public Min: number,
    public Max: number,
  ) {}
}
class Outer {
  constructor(
    public Inner: Span,
    public K = 0,
  ) {}
}
class Box {
  V = 1;
}
/** A struct whose property changes the object it refers to. */
class Handle {
  constructor(private readonly box: Box) {}
  get V(): number {
    return this.box.V;
  }
  set V(v: number) {
    this.box.V = v;
  }
}
/** A copy made from outside the class has no `#one`. */
class Private {
  #one = 1;
  V = 1;
  sum(): number {
    return this.#one + this.V;
  }
}
class Host {
  Name = 'h';
  items: (string | null)[] = ['a', 'b'];
  spans = [new Span(0, 1), new Span(5, 9)];
  span = new Span(0, 1);
  box = new Box();
  Handle = new Handle(this.box);
  Private = new Private();
  Outer = new Outer(new Span(0, 1));
  Outers = [new Outer(new Span(0, 1))];
  SameOuters = this.Outers;
  Live = ['a'];
  Throws = new Span(0, 1);
  Keyed = new Map([
    [new Box(), new Outer(new Span(0, 1))],
    [new Box(), new Outer(new Span(0, 9))],
  ]);
}

const badItems = (v: (string | null)[]): string | undefined => (v.includes(null) ? `[${v.indexOf(null)}] is empty` : undefined);
const badSpan = (s: Span): string | undefined => (s.Min > s.Max ? `${s.Min} > ${s.Max}` : undefined);
const badSpans = (v: Span[]): string | undefined => v.map(badSpan).find((r) => r !== undefined);
// The setters check too, like a host whose setter throws: they say what the real run does.
const check = (reason: string | undefined): void => {
  if (reason !== undefined) throw new Error(reason);
};

const run = (set: string, dryRun: boolean, source = 'h') => {
  const host = new Host();
  const types = new TypeModel()
    .register(Span, { kind: 'struct', members: [{ name: 'Min', type: t.int }, { name: 'Max', type: t.int }] })
    .register(Outer, { kind: 'struct', members: [{ name: 'Inner', type: t.of(Span) }, { name: 'K', type: t.int }] })
    .register(Handle, { kind: 'struct', members: [{ name: 'V', type: t.int }] })
    .register(Private, { kind: 'struct', members: [{ name: 'V', type: t.int }] })
    .register(Host, {
      members: [
        { name: 'Name', type: t.string },
        { name: 'Handle', type: t.of(Handle) },
        { name: 'Private', type: t.of(Private) },
        { name: 'Outer', type: t.of(Outer) },
        { name: 'Outers', type: t.list(t.of(Outer)) },
        { name: 'SameOuters', type: t.list(t.of(Outer)) },
        { name: 'Live', type: t.list(t.string) },
        { name: 'Throws', type: t.of(Span) },
        { name: 'Keyed', type: t.map(t.of(Box), t.of(Outer)) },
      ],
    });
  const e = new RqlEngine({ types }).addSource('h', () => host).addAdapter({ target: Outer, members: (m) => m.wrap<Span>('Inner', { validate: (_o, v) => badSpan(v) }) }).addAdapter({
    target: Host,
    members: (m) =>
      m
        .add<(string | null)[]>('Items', { type: t.list(t.nullable(t.string)), get: (h) => [...h.items], set: (h, v) => (check(badItems(v)), void (h.items = v)), validate: (_h, v) => badItems(v) })
        .add<Span[]>('Spans', { type: t.list(t.of(Span)), get: (h) => h.spans.map((s) => new Span(s.Min, s.Max)), set: (h, v) => (check(badSpans(v)), void (h.spans = v)), validate: (_h, v) => badSpans(v) })
        .add<Span>('Span', { type: t.of(Span), get: (h) => h.span, set: (h, v) => (check(badSpan(v)), void (h.span = v)), validate: (_h, v) => badSpan(v) })
        .wrap<Handle>('Handle', { validate: (_h, v) => (v.V > 100 ? 'too big' : undefined) })
        .wrap<Private>('Private', { validate: (_h, v) => (v.sum() > 100 ? 'too big' : undefined) })
        .wrap<string[]>('Live', { validate: (_h, v) => (v.includes('') ? 'empty' : undefined) })
        .wrap<Span>('Throws', { validate: () => { throw new Error('boom'); } })
        .copyOnRead('Items', 'Spans', 'Live'),
  });
  e.mutations.enabled = true;
  return { host, r: e.execute(`${source} | set ${set}`, {}, { allowMutation: true, dryRun }) };
};

test('a member refuses its changed copy before any write, on a dry run too', () => {
  for (const [set, reason] of [
    ['Items[0] = null', '[0] is empty'],
    ['Items[0] = "x", Items[-1] = null', '[1] is empty'],
    ['Spans[0].Min = 2', '2 > 1'],
    ['Span.Min = 2', '2 > 1'],
    ['Span.Max = 3, Span.Min = 4', '4 > 3'],
    ['Outer.Inner.Min = 2', '2 > 1'],
    ['Outer = {Inner: {Min: 0, Max: 3}, K: 1}, Outer.Inner.Min = 4', '4 > 3'],
    ['Outers[0].Inner.Max = 3, SameOuters[0].Inner.Min = 4', '4 > 3'],
  ] as const)
    for (const dryRun of [true, false]) {
      const { host, r } = run(`Name = "new", ${set}`, dryRun);
      assert.equal(r.diagnostics[0]?.code, 'invalid-value', set);
      assert.ok(r.diagnostics[0]!.message.endsWith(reason), r.diagnostics[0]!.message);
      assert.deepEqual(host, new Host());
    }
});

test('each write into a copy is checked with the ones before it; a dry run changes nothing', () => {
  for (const set of ['Items[0] = "x", Items[1] = "y"', 'Spans[0].Max = 9, Spans[0].Min = 5', 'Span.Max = 9, Span.Min = 5', 'Outer = {Inner: {Min: 0, Max: 9}, K: 1}, Outer.Inner.Min = 5', 'Outers[0] = {Inner: {Min: 0, Max: 9}, K: 1}, Outers[0].Inner.Min = 5', 'Outers[0].Inner.Max = 9, SameOuters[0].Inner.Min = 5', 'Handle.V = 7, Private.V = 7'])
    for (const dryRun of [true, false]) {
      const { host, r } = run(set, dryRun);
      assert.ok(r.ok, JSON.stringify(r.diagnostics));
      assert.equal(r.rows!.length, 2);
      if (dryRun) assert.deepEqual(host, new Host());
      else assert.ok(JSON.stringify(host) !== JSON.stringify(new Host()));
    }
});

test('a write that runs a setter of the host is not tried: it is checked when it is made, and put back', () => {
  assert.ok(run('Handle.V = 101', true).r.ok);
  const { host, r } = run('Name = "new", Handle.V = 101', false);
  assert.equal(r.diagnostics[0]?.code, 'coercion-failed');
  assert.ok(r.diagnostics[0]!.message.includes('failed (too big)'), r.diagnostics[0]!.message);
  assert.deepEqual(host, new Host());
});

test('a list that is no copy, whatever its member says, is not changed by a dry run', () => {
  const { host, r } = run('Live[0] = ""', true);
  assert.ok(r.ok, JSON.stringify(r.diagnostics));
  assert.deepEqual(host, new Host());
});

test('a check that throws fails the plan, as for a whole value', () => {
  for (const set of ['Throws.Min = 0', 'Throws = {Min: 0, Max: 1}'])
    for (const dryRun of [true, false]) assert.equal(run(set, dryRun).r.diagnostics[0]?.code, 'internal-error', set);
});

test('entries with objects as keys are told apart', () => {
  for (const dryRun of [true, false]) {
    const { host, r } = run('Value.Inner.Min = Value.Inner.Max', dryRun, 'h.Keyed');
    assert.ok(r.ok, JSON.stringify(r.diagnostics));
    assert.deepEqual([...host.Keyed.values()].map((o) => o.Inner.Min), dryRun ? [0, 0] : [1, 9]);
  }
});
