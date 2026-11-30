/** Nothing nested may overflow the stack (spec §11): every shape at every depth is an answer or an error of its own. */
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { deserializePlan, type Expr, type QueryPlan } from '@rql/contracts';
import { RqlEngine } from '@rql/execution';

const texts: Record<string, (n: number) => string> = {
  method: (n) => '"a"' + '.b()'.repeat(n), argument: (n) => 'a.b('.repeat(n) + '1' + ')'.repeat(n), call: (n) => 'len('.repeat(n) + '1' + ')'.repeat(n),
  member: (n) => 'a' + '.b'.repeat(n), meta: (n) => 'a' + '.$type'.repeat(n), index: (n) => 'a' + '[x]'.repeat(n), nestedIndex: (n) => 'a['.repeat(n) + '0' + ']'.repeat(n),
  parenthesis: (n) => '('.repeat(n) + '1' + ')'.repeat(n), list: (n) => '['.repeat(n) + '1' + ']'.repeat(n), map: (n) => '{a: '.repeat(n) + '1' + '}'.repeat(n), open: (n) => '['.repeat(n), openCall: (n) => 'a('.repeat(n),
  not: (n) => 'not '.repeat(n) + 'true', bang: (n) => '!'.repeat(n) + 'true', minus: (n) => '- '.repeat(n) + 'a', or: (n) => 'a' + ' or a'.repeat(n), plus: (n) => '1' + ' + 1'.repeat(n), times: (n) => '1' + ' * 1'.repeat(n),
  conditional: (n) => 'a ? 1 : '.repeat(n) + '2', every: (n) => 'a or b and c == d + e * ('.repeat(n) + '1' + ')'.repeat(n), mixed: (n) => '[{a: (not -len('.repeat(n) + '1' + '))}]'.repeat(n),
};

function engine(): RqlEngine {
  const e = new RqlEngine();
  e.mutations.enabled = true;
  e.addSource('s', () => ({ Any: null as unknown }));
  return e;
}

for (const [name, make] of Object.entries(texts)) {
  test(`depth of ${name}`, () => {
    for (const n of [1, 30, 63, 64, 127, 130, 1000, 3000, 100_000]) {
      const e = engine();
      for (const q of [make(n), 's | where ' + make(n), 's | set Any = ' + make(n)]) {
        const r = e.execute(q, {}, { allowMutation: true, dryRun: true });
        assert.ok(!r.diagnostics.some((d) => d.code === 'internal-error'), `${name} ${n}: ${r.diagnostics[0]?.message.slice(0, 100)}`);
        if (n === 100_000) assert.equal(r.ok, false);
      }
    }
  });
}

test('depth of plans', () => {
  const shapes: [string, string][] = [['{"op":"not","args":[', ']}'], ['{"call":"b","args":[],"on":', '}'], ['{"path":["a"],"on":', '}'], ['{"list":[', ']}'], ['{"object":[{"key":"a","value":', '}]}']];
  for (const [open, close] of shapes) {
    for (const n of [10, 127, 128, 1000]) {
      const json = '{"rql":"0.1","source":{"path":["s"]},"stages":[{"op":"where","pred":' + open.repeat(n) + '{"lit":1}' + close.repeat(n) + '}]}';
      if (n >= 128) assert.throws(() => deserializePlan(json), /deeper than 128/);
      else assert.ok(!engine().execute(deserializePlan(json)).diagnostics.some((d) => d.code === 'internal-error'));
    }
  }
  let expr: Expr = { kind: 'lit', value: 1 };
  for (let i = 0; i < 50_000; i++) expr = { kind: 'call', name: 'len', args: [expr] };
  const plan: QueryPlan = { version: '0.1', source: expr, stages: [] };
  assert.ok(/deeper than 128/.test(engine().execute(plan).diagnostics[0]!.message));
});

test('depth of values', () => {
  for (const n of [30, 100, 5000]) {
    let list: unknown = 1;
    let object: unknown = { end: true };
    for (let i = 0; i < n; i++) {
      list = [list];
      object = { next: object };
    }
    for (const v of [list, object]) {
      const e = engine();
      e.addSource('v', () => v);
      e.addFunction('f.v', () => v);
      for (const q of ['v', 'v | select $', 'v | recurse | count', 'v | distinct $', 'v | where $ == f.v() | count', 'v | describe', 'v | select X', 'v | select f.v().X', 's | set Any = f.v()'])
        assert.ok(!e.execute(q, {}, { allowMutation: true, dryRun: true }).diagnostics.some((d) => d.code === 'internal-error'), q);
    }
  }
});
