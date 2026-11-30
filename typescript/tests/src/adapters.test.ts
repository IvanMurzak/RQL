import assert from 'node:assert/strict';
import { test } from 'node:test';
import { RqlEngine, TypeModel, t } from '@rql/execution';

class Base {
  Id = 1;
  Name = 'b';
}
class Mid extends Base {}
class Leaf extends Mid {
  Extra = 2;
}

const model = (): TypeModel =>
  new TypeModel()
    .register(Base, { members: [{ name: 'Id', type: t.int }, { name: 'Name', type: t.string }] })
    .register(Leaf, { members: [{ name: 'Extra', type: t.int }] });

test('adapter ranking: specificity, then priority, then registration order', () => {
  const e = new RqlEngine({ types: model() });
  e.addAdapter({ name: 'base-low', target: Base })
    .addAdapter({ name: 'iface', interfaceName: 'HasExtra', matches: (c) => c === Leaf })
    .addAdapter({ name: 'leaf', target: Leaf })
    .addAdapter({ name: 'base-high', target: Base, priority: 5 })
    .addAdapter({ name: 'mid', target: Mid })
    .addAdapter({ name: 'base-low-2', target: Base })
    .addAdapter({ name: 'object', target: Object });
  const order = e.explain(Leaf).map((s) => s.split(' ')[0]);
  assert.deepEqual(order, ['leaf', 'mid', 'base-high', 'base-low', 'base-low-2', 'object', 'iface']);
  assert.ok(/rank 0, priority 0/.test(e.explain(Leaf)[0]!));
  assert.deepEqual(e.explain(Base).map((s) => s.split(' ')[0]), ['base-high', 'base-low', 'base-low-2', 'object']);
});

test('member configuration composes from base to subclass; unknown member → internal-error', () => {
  const e = new RqlEngine({ types: model() })
    .addSource('xs', () => [new Leaf()])
    .addAdapter({ target: Base, members: (m) => m.add('label', { type: t.string, get: (b) => `#${b.Id}` }) })
    .addAdapter({ target: Leaf, members: (m) => m.add('label', { type: t.string, get: (l) => `leaf ${l.Extra}` }).hide('Name') });
  assert.deepEqual(e.execute('xs | select label').rows, [['leaf 2']]);
  assert.equal(e.execute('xs | select Name').diagnostics[0]?.code, 'unknown-member');
  const bad = new RqlEngine({ types: model() }).addSource('xs', () => [new Leaf()]).addAdapter({ target: Leaf, members: (m) => m.readOnly('Nope') });
  const r = bad.execute('xs | select Extra');
  assert.equal(r.ok, false);
  assert.equal(r.diagnostics[0]?.code, 'internal-error');
});

test('adapter stableId drives $ref and ref(); isAlive turns destroyed objects into stale-ref', () => {
  class Actor {
    guid = 'a-1';
    name = 'hero';
    destroyed = false;
  }
  const actor = new Actor();
  const e = new RqlEngine()
    .addSource('actors', () => [actor])
    .addAdapter({ target: Actor, stableId: (a) => a.guid, isAlive: (a) => !a.destroyed });
  assert.deepEqual(e.execute('actors | select $ref').rows, [['Actor#a-1']]);
  assert.deepEqual(e.execute('ref("Actor#a-1") | select name').rows, [['hero']]);
  actor.destroyed = true;
  assert.equal(e.execute('ref("Actor#a-1") | count').diagnostics[0]?.code, 'stale-ref');
});

test('explicit-only members are never read implicitly (generic recurse, inline encoding)', () => {
  let reads = 0;
  class Holder {
    Id = 1;
    get expensive(): object[] {
      reads++;
      return [];
    }
    plain = [{ Id: 2, Name: 'child' }];
  }
  const h = new Holder();
  const types = new TypeModel().register(Holder, { members: [{ name: 'Id', type: t.int }, { name: 'expensive', type: t.list('any') }, { name: 'plain', type: t.list('any') }] });
  const e = new RqlEngine({ types }).addSource('h', () => h).addAdapter({ target: Holder, members: (m) => m.explicitOnly('expensive') });
  assert.equal(e.execute('h | recurse | count').value, 2);
  assert.equal(reads, 0);
  assert.equal(e.execute('h | select expensive.count()').rows?.[0]?.[0], 0);
  assert.equal(reads, 1);
  const d = e.execute('h | describe').types?.[0] as { members: { name: string; explicitOnly?: boolean }[] };
  assert.equal(d.members.find((m) => m.name === 'expensive')?.explicitOnly, true);
});

test('addAdapter does not leak into other engines sharing the model', () => {
  const shared = model();
  const plain = new RqlEngine({ types: shared }).addSource('xs', () => [new Leaf()]);
  const adapted = new RqlEngine({ types: shared }).addSource('xs', () => [new Leaf()]).addAdapter({ target: Leaf, encode: () => 'LEAF' });
  assert.deepEqual(adapted.execute('xs').items, ['LEAF']);
  assert.deepEqual(plain.execute('xs').items, [{ $ref: 'Leaf#1', name: 'b' }]);
});

test('virtual setters on struct types are rejected at configuration', () => {
  class V {
    x = 0;
  }
  const types = new TypeModel().register(V, { kind: 'struct', members: [{ name: 'x', type: t.number }] });
  const e = new RqlEngine({ types })
    .addSource('vs', () => [new V()])
    .addAdapter({ target: V, members: (m) => m.add('double', { get: (v) => v.x * 2, set: () => {} }) });
  assert.equal(e.execute('vs | select x').diagnostics[0]?.code, 'internal-error');
});

test('member adapters on an undeclared class are a host bug (internal-error); other capabilities still apply', () => {
  class Loose {
    a = 1;
  }
  const withMembers = new RqlEngine().addSource('xs', () => [new Loose()]).addAdapter({ target: Loose, members: (m) => m.hide('a') });
  assert.equal(withMembers.execute('xs | select a').diagnostics[0]?.code, 'internal-error');
  const encodeOnly = new RqlEngine().addSource('xs', () => [new Loose()]).addAdapter({ target: Loose, encode: () => 'loose' });
  assert.deepEqual(encodeOnly.execute('xs').items, ['loose']);
});

test('capabilities are gated: an encode-only adapter adds no equality/ordering lookups', () => {
  const e = new RqlEngine({ types: model() }).addAdapter({ target: Leaf, encode: () => 'x' });
  assert.equal(e.types.hasCapability('encode'), true);
  assert.equal(e.types.hasCapability('equals'), false);
  assert.equal(e.types.hasCapability('compare'), false);
  assert.equal(e.types.hasCapability('coerce'), false);
});

test('distinct on structs never reads explicit-only members', () => {
  let reads = 0;
  class P {
    x = 1;
    get heavy(): number {
      reads++;
      return 0;
    }
  }
  class Box {
    Id = 1;
    P = new P();
  }
  const types = new TypeModel()
    .register(P, { kind: 'struct', members: [{ name: 'x', type: t.number }, { name: 'heavy', type: t.number }] })
    .register(Box, { members: [{ name: 'Id', type: t.int }, { name: 'P', type: t.of(P) }] });
  const e = new RqlEngine({ types }).addSource('boxes', () => [new Box(), new Box()]).addAdapter({ target: P, members: (m) => m.explicitOnly('heavy') });
  assert.equal(e.execute('boxes | distinct P | count').value, 1);
  assert.equal(reads, 0);
});

test('a never-registered subclass inherits the read-only id (and the adapted table)', () => {
  class Sub extends Base {}
  const sub = new Sub();
  const e = new RqlEngine({ types: model() })
    .addSource('xs', () => [sub])
    .addAdapter({ target: Base, members: (m) => m.add('tag', { type: t.string, get: () => 'base' }) });
  e.mutations.enabled = true;
  const r = e.execute('xs | set Id = 99', {}, { allowMutation: true });
  assert.equal(r.diagnostics[0]?.code, 'readonly-member');
  assert.equal(sub.Id, 1);
  assert.deepEqual(e.execute('xs | select $ref $type tag').rows, [['Sub#1', 'Sub', 'base']]);
});

test('rollback restores the failing write when its setter changes state and then throws', () => {
  class Acc {
    Id = 1;
    Name = 'acc';
    balance = 10;
  }
  const accs = [new Acc(), Object.assign(new Acc(), { Id: 2 })];
  const types = new TypeModel().register(Acc, { members: [{ name: 'Id', type: t.int }, { name: 'Name', type: t.string }, { name: 'balance', type: t.int }] });
  const e = new RqlEngine({ types })
    .addSource('accs', () => accs)
    .addAdapter({
      target: Acc,
      members: (m) =>
        m.add<number>('cents', {
          type: t.int,
          get: (a) => a.balance * 100,
          set: (a, v) => {
            a.balance = v / 100; // state changes first ...
            if (a.Id === 2 && v !== 1000) throw new Error('ledger closed'); // ... then the setter throws (except when restoring)
          },
        }),
    });
  e.mutations.enabled = true;
  const r = e.execute('accs | set cents = 5000', {}, { allowMutation: true });
  assert.equal(r.diagnostics[0]?.code, 'coercion-failed');
  assert.deepEqual(accs.map((a) => a.balance), [10, 10]);
});

test('explicit-only members are never used as id or display', () => {
  let reads = 0;
  class Secret {
    get Id(): number {
      reads++;
      return 7;
    }
    get Name(): string {
      reads++;
      return 'hidden';
    }
    Label = 'x';
  }
  const types = new TypeModel().register(Secret, { members: [{ name: 'Id', type: t.int }, { name: 'Name', type: t.string }, 'Label'] });
  const e = new RqlEngine({ types }).addSource('s', () => [new Secret()]).addAdapter({ target: Secret, members: (m) => m.explicitOnly('Id', 'Name') });
  const r = e.execute('s | select $ref');
  assert.ok(/^Secret@\d+$/.test(String(r.rows?.[0]?.[0])), String(r.rows?.[0]?.[0]));
  assert.deepEqual(e.execute('s').items?.length, 1);
  assert.equal(e.execute('ref("Secret#7") | count').diagnostics[0]?.code, 'stale-ref');
  assert.equal(reads, 0);
  assert.deepEqual(e.execute('s | select Id').rows, [[7]]); // explicit access still works
});

test('hide / only with an unknown member name fail the query (internal-error)', () => {
  for (const cfg of [(m: { hide(...n: string[]): unknown }) => m.hide('Pasword'), (m: { only(...n: string[]): unknown }) => m.only('Name', 'Nmae')]) {
    const e = new RqlEngine({ types: model() }).addSource('xs', () => [new Leaf()]).addAdapter({ target: Leaf, members: (m) => void cfg(m as never) });
    const r = e.execute('xs | select Name');
    assert.equal(r.diagnostics[0]?.code, 'internal-error');
  }
});

test('a forked model sees types registered on the parent after addAdapter', () => {
  class Late {
    Id = 3;
    Name = 'late';
  }
  const shared = model();
  const e = new RqlEngine({ types: shared }).addSource('xs', () => [new Late()]).addAdapter({ target: Leaf, encode: () => 'leaf' });
  assert.deepEqual(e.execute('xs | select $type').rows, [['Late']]); // undeclared: dynamic fallback
  shared.register(Late, { name: 'LateType', members: [{ name: 'Id', type: t.int }, { name: 'Name', type: t.string }] });
  assert.equal(e.types.isRegistered(Late), true);
  assert.deepEqual(e.execute('xs | select $type $ref').rows, [['LateType', 'LateType#3']]);
  assert.deepEqual(e.execute('xs | first 1').items, [{ $ref: 'LateType#3', name: 'late' }]);
});

test('ordering adapters apply to min / max (enum-like class with a custom order)', () => {
  class Rarity {
    constructor(readonly name: string) {}
  }
  const ORDER = ['common', 'rare', 'epic'];
  const items = ['rare', 'common', 'epic', 'rare'].map((n) => ({ Id: n, r: new Rarity(n) }));
  const e = new RqlEngine()
    .addSource('items', () => items)
    .addAdapter({
      target: Rarity,
      encode: (v) => v.name,
      compare: (v, o) => (o instanceof Rarity ? ORDER.indexOf(v.name) - ORDER.indexOf(o.name) : undefined),
    });
  assert.equal(e.execute('items | max r').value, 'epic');
  assert.equal(e.execute('items | min r').value, 'common');
  assert.deepEqual(e.execute('items | sort r desc | first 1 | select r').rows, [['epic']]);
});

const utf8 = (v: unknown): number => [...JSON.stringify(v)].reduce((n, c) => n + (c < '\u0080' ? 1 : c < '\u0800' ? 2 : c.length === 1 ? 3 : 4), 0);

test('wrap: other accessors, the same rules', () => {
  class V {
    x = 0;
    y = 1;
  }
  class Body {
    gone = false;
    mass = 1;
    kind = 3;
    loud = 5;
    at = new V();
    secret = '';
    fail = 0;
  }
  const types = new TypeModel()
    .register(V, { kind: 'struct', members: [{ name: 'x', type: t.number }, { name: 'y', type: t.number }] })
    .register(Body, {
      members: [
        { name: 'gone', type: t.bool },
        { name: 'mass', type: t.number, description: 'how heavy' },
        { name: 'kind', type: t.number },
        { name: 'loud', type: t.number },
        { name: 'at', type: t.of(V) },
        { name: 'fail', type: t.number, get: () => 0, set: () => { throw new Error('no'); } },
      ],
    });
  const body = new Body();
  let reads = 0;
  let writes = 0;
  const e = new RqlEngine({ types })
    .addSource('b', () => body)
    .addAdapter({
      target: Body,
      members: (m) => {
        m.readOnly('kind').explicitOnly('loud').reference('at').add<string>('secret', { set: (o, v) => void (o.secret = v) });
        m.wrap<number>('mass', { validate: (_o, v) => (v < 0 ? 'own' : undefined) });
        for (const own of m.members.filter((x) => x.name !== 'gone' && x.name !== 'at'))
          m.wrap(own.name, {
            get: (o) => {
              reads++;
              return o.gone ? null : own.get(o);
            },
            set: (o, v) => {
              writes++;
              own.set!(o, v);
            },
            validate: (o) => (o.gone ? 'gone' : undefined),
          });
      },
    })
    .addAdapter({ target: V, members: (m) => m.wrap<number>('x', { set: (o, v) => void (o.x = v * 2), validate: (_o, v) => (v > 9 ? 'too far' : undefined) }) });
  e.mutations.enabled = true;
  const run = (q: string): string | undefined => e.execute(q, undefined, { allowMutation: true, dryRun: false }).diagnostics.find((d) => d.severity === 'error')?.message;
  const info = e.types.infoOf(body);
  const member = (n: string) => info.members.find((m) => m.name === n)!;
  assert.deepEqual([member('kind').canWrite, member('loud').explicitOnly, member('at').owning, member('mass').description, member('secret').canRead], [false, true, false, 'how heavy', false]);
  assert.equal(run('b | set mass = 7, secret = "s", at.x = 3'), undefined);
  assert.deepEqual([body.mass, body.secret, body.at.x, body.at.y], [7, 's', 6, 1]);
  assert.ok(reads > 0 && writes === 2);
  assert.ok(/read-only/.test(run('b | set kind = 1')!));
  assert.ok(/own/.test(run('b | set mass = -1')!));
  assert.ok(/too far/.test(run('b | set at.x = 10')!));
  assert.ok(/rolled back/.test(run('b | set mass = 8, fail = 1')!));
  assert.equal(body.mass, 7);
  body.gone = true;
  assert.ok(/gone/.test(run('b | set mass = -1')!));
  assert.equal(e.execute('b | select mass').rows?.[0]?.[0], null);
  body.gone = false;
  const nulls = new RqlEngine({ types }).addSource('b', () => body).addAdapter({ target: Body, members: (m) => void m.wrap('mass', { get: () => null }) });
  nulls.mutations.enabled = true;
  assert.ok(/no value now/.test(nulls.execute('b | set mass = 8, fail = 1', undefined, { allowMutation: true, dryRun: false }).diagnostics[0]!.message));
  assert.equal(body.mass, 7);
  const loose = Object.assign(new Body(), { mass: undefined as unknown as number });
  const checked = new RqlEngine({ types }).addSource('b', () => loose).addAdapter({ target: Body, members: (m) => void m.wrap<number>('mass', { validate: () => undefined }) });
  checked.mutations.enabled = true;
  assert.ok(checked.execute('b | set mass = 8', undefined, { allowMutation: true, dryRun: false }).ok);
  const misspelt = new RqlEngine({ types }).addSource('b', () => body).addAdapter({ target: Body, members: (m) => void m.wrap('mas', {}) });
  assert.equal(misspelt.execute('b | select mass').diagnostics[0]?.code, 'internal-error');
});

test('a value has a size: what is left out is counted and reported (spec §6)', () => {
  class Doc {
    Text = 'é'.repeat(40_000) + '😀';
    End = 'end';
  }
  const types = new TypeModel().register(Doc, { members: [{ name: 'Text', type: t.string }, { name: 'End', type: t.string }] });
  const e = new RqlEngine({ types }).addSource('d', () => new Doc());
  const r = e.execute('d');
  const shown = r.items![0] as { Text: string; End: string };
  const kept = shown.Text.indexOf('…');
  assert.equal(shown.Text, 'é'.repeat(kept) + '…+' + String(40_002 - kept));
  assert.equal(shown.End, 'end');
  assert.ok(utf8(shown) <= 32_768);
  assert.equal(r.diagnostics[0]?.message, 'a value is limited to 32768 bytes; what is left out is counted (…+N) at Text');
  assert.ok(/get Text \| skip N \| first M.*budgets\.maxOutputBytes/.test(r.diagnostics[0]!.hint!));
  assert.equal(e.execute('d', { maxOutputBytes: 200_000 }).diagnostics.length, 0);
  assert.equal((e.execute('d | select Text').rows![0]![0] as string).startsWith('éé'), true);
  e.defaults.maxValueBytes = 5000;
  assert.ok(utf8(e.execute('d | max Text').value) <= 5000);
});

test('adapters: members of objects, a null of their own, removed members, wrappers on every read', () => {
  class Path {
    Text = '/root';
    Value = 1;
  }
  class Variant {
    text = '';
  }
  class Script {
    Path = new Path();
    One = new Variant();
    Many: Variant[] = [];
    Speed = 4;
  }
  class Wrapper {
    *[Symbol.iterator](): Generator<Wrapper> {
      yield new Wrapper();
      yield new Wrapper();
    }
  }
  const types = new TypeModel()
    .register(Path, { members: [{ name: 'Text', type: t.string }, { name: 'Value', type: t.int }] })
    .register(Variant, { kind: 'struct', members: [{ name: 'text', type: t.string }] })
    .register(Script, { members: [{ name: 'Path', type: t.of(Path) }, { name: 'One', type: t.of(Variant) }, { name: 'Many', type: t.list(t.of(Variant)) }, { name: 'Speed', type: t.int }] });
  const script = new Script();
  const e = new RqlEngine({ types })
    .addSource('s', () => script)
    .addSource('w', () => ({ a: new Wrapper() }))
    .addAdapter({ target: Path, encode: (p) => p.Text })
    .addAdapter({ target: Wrapper, encode: (w, ctx) => [...w].map((x) => ctx.encodeValue(x)) })
    .addAdapter({ target: Variant, coerce: (v) => ({ ok: true, value: Object.assign(new Variant(), { text: v === null ? 'nil' : String(v) }) }) })
    .addAdapter({ target: Script, priority: -1, members: (m) => m.hide('Speed') })
    .addAdapter({ target: Script, members: (m) => m.hide('Speed').readOnly('Speed').explicitOnly('Speed') });
  e.mutations.enabled = true;
  assert.equal((e.execute('s | select $').rows![0]![0] as { Path: unknown }).Path, '/root');
  const r = e.execute('s | set One = null, Many = [null, 5]', undefined, { allowMutation: true, dryRun: false });
  assert.equal(r.ok, true, r.diagnostics[0]?.message);
  assert.deepEqual([script.One.text, script.Many.map((v) => v.text)], ['nil', ['nil', '5']]);
  const w = e.execute('w | select a');
  assert.ok(w.ok, w.diagnostics[0]?.message);
  assert.ok(utf8(w.rows![0]![0]) <= 32_768);
  assert.equal(e.execute('s | select Speed').diagnostics[0]?.code, 'unknown-member');
});
