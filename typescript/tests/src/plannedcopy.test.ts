import assert from 'node:assert/strict';
import { test } from 'node:test';
import { RqlEngine, TypeModel, t } from '@rql/execution';

class Span {
  constructor(
    public Min: number,
    public Max: number,
  ) {}
}
class Host {
  Name = 'h';
  items: (string | null)[] = ['a', 'b'];
  spans = [new Span(0, 1), new Span(5, 9)];
  span = new Span(0, 1);
}

const badItems = (v: (string | null)[]): string | undefined => (v.includes(null) ? `[${v.indexOf(null)}] is empty` : undefined);
const badSpan = (s: Span): string | undefined => (s.Min > s.Max ? `${s.Min} > ${s.Max}` : undefined);
const badSpans = (v: Span[]): string | undefined => v.map(badSpan).find((r) => r !== undefined);
// The setters check too, like a host whose setter throws: they say what the real run does.
const check = (reason: string | undefined): void => {
  if (reason !== undefined) throw new Error(reason);
};

const run = (set: string, dryRun: boolean) => {
  const host = new Host();
  const types = new TypeModel()
    .register(Span, { kind: 'struct', members: [{ name: 'Min', type: t.int }, { name: 'Max', type: t.int }] })
    .register(Host, { members: [{ name: 'Name', type: t.string }] });
  const e = new RqlEngine({ types }).addSource('h', () => host).addAdapter({
    target: Host,
    members: (m) =>
      m
        .add<(string | null)[]>('Items', { type: t.list(t.nullable(t.string)), get: (h) => [...h.items], set: (h, v) => (check(badItems(v)), void (h.items = v)), validate: (_h, v) => badItems(v) })
        .add<Span[]>('Spans', { type: t.list(t.of(Span)), get: (h) => h.spans.map((s) => new Span(s.Min, s.Max)), set: (h, v) => (check(badSpans(v)), void (h.spans = v)), validate: (_h, v) => badSpans(v) })
        .add<Span>('Span', { type: t.of(Span), get: (h) => h.span, set: (h, v) => (check(badSpan(v)), void (h.span = v)), validate: (_h, v) => badSpan(v) })
        .copyOnRead('Items', 'Spans'),
  });
  e.mutations.enabled = true;
  return { host, r: e.execute(`h | set ${set}`, {}, { allowMutation: true, dryRun }) };
};

test('a member refuses its changed copy before any write, on a dry run too', () => {
  for (const [set, reason] of [
    ['Items[0] = null', '[0] is empty'],
    ['Items[0] = "x", Items[-1] = null', '[1] is empty'],
    ['Spans[0].Min = 2', '2 > 1'],
    ['Span.Min = 2', '2 > 1'],
    ['Span.Max = 3, Span.Min = 4', '4 > 3'],
  ] as const)
    for (const dryRun of [true, false]) {
      const { host, r } = run(`Name = "new", ${set}`, dryRun);
      assert.equal(r.diagnostics[0]?.code, 'invalid-value', set);
      assert.ok(r.diagnostics[0]!.message.endsWith(reason), r.diagnostics[0]!.message);
      assert.deepEqual(host, new Host());
    }
});

test('each write into a copy is checked with the ones before it; a dry run changes nothing', () => {
  for (const set of ['Items[0] = "x", Items[1] = "y"', 'Spans[0].Max = 9, Spans[0].Min = 5', 'Span.Max = 9, Span.Min = 5'])
    for (const dryRun of [true, false]) {
      const { host, r } = run(set, dryRun);
      assert.ok(r.ok, JSON.stringify(r.diagnostics));
      assert.equal(r.rows!.length, 2);
      if (dryRun) assert.deepEqual(host, new Host());
      else assert.ok(JSON.stringify(host) !== JSON.stringify(new Host()));
    }
});
