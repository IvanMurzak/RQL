/** Values given (spec §8, §13): numbers of enums, destroyed objects and handles a host's function hands over. */
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { EnumType, RqlEngine, TypeModel, t } from '@rql/execution';

class Node {
  gone = false;
}
class Handle {
  constructor(readonly value: number) {}
}
class Plain {
  x = 1;
}
class Owner {
  H = new Handle(0);
  P = new Plain();
  Flags = 1;
  Mode = 1;
  Text = 'a';
  got = '';
  Nodes = [Object.assign(new Node(), { gone: true }), new Node()];
}

const Flags = new EnumType('Flags', { A: 1, B: 2 }, { flags: true });
const Mode = new EnumType('Mode', { X: 1, Y: 2 });
const Text = new EnumType('Text', { First: 'a', Second: 'b' });

function engine(o = new Owner()): { e: RqlEngine; o: Owner } {
  const take = (name: string, type: Parameters<typeof t.nullable>[0], got: (v: unknown) => string) => ({
    name,
    params: [{ name: 'v', type }],
    invoke: (target: object, args: readonly unknown[]) => void ((target as Owner).got = got(args[0])),
  });
  const kind = (v: unknown): string => (v === null ? 'null' : 'value');
  const types = new TypeModel()
    .register(Node, { members: [{ name: 'gone', type: t.bool }] })
    .register(Handle, { kind: 'struct', members: [{ name: 'value', type: t.int }] })
    .register(Plain, { kind: 'struct', members: [{ name: 'x', type: t.int }] })
    .register(Owner, {
      members: [
        { name: 'H', type: t.of(Handle) },
        { name: 'P', type: t.of(Plain) },
        { name: 'Flags', type: Flags },
        { name: 'Mode', type: Mode },
        { name: 'Text', type: Text },
        { name: 'Nodes', type: t.list(t.of(Node)) },
      ],
      methods: [
        take('Take', t.nullable(t.of(Node)), kind),
        take('TakeMany', t.list(t.nullable(t.of(Node))), (v) => (v as unknown[]).map(kind).join(',')),
        take('TakeHandle', t.of(Handle), kind),
        take('TakeMaybe', t.nullable(t.of(Handle)), kind),
        take('Over', Mode, () => 'enum'),
        { name: 'Over', params: [{ name: 'n', type: t.number }, { name: 'more', type: t.int, default: 0 }], invoke: (target) => void ((target as Owner).got = 'number') },
      ],
    });
  const e = new RqlEngine({ types })
    .addSource('o', () => o)
    .addAdapter({ target: Node, isAlive: (n) => !n.gone })
    .addAdapter({ target: Handle, isAlive: (h) => h.value !== 0 });
  e.isAlive = (v) => {
    assert.ok(!(v instanceof Plain), 'the host is asked about objects only');
    return true;
  };
  e.addFunction('test.gone', () => Object.assign(new Node(), { gone: true }));
  e.addFunction('test.node', () => new Node());
  e.addFunction('test.dead', () => new Handle(0));
  e.addFunction('test.handle', () => new Handle(7));
  e.mutations.enabled = true;
  return { e, o };
}

const run = (e: RqlEngine, q: string) => e.execute(q, {}, { allowMutation: true });

test('numbers of enums: what results show is taken, names stay checked', () => {
  const cases: [string, unknown, unknown, unknown][] = [
    ['Flags = 0', 0, 1, 'a'], ['Flags = 8', 8, 1, 'a'], ['Flags = "0"', 0, 1, 'a'], ['Mode = 9', 1, 9, 'a'], ['Mode = "9"', 1, 9, 'a'], ['Mode = 2', 1, 2, 'a'],
    ['Mode = 1.5', 1, 1, 'a'], ['Mode = "1.5"', 1, 1, 'a'], ['Mode = "Z"', 1, 1, 'a'], ['Mode = 1e300', 1, 1, 'a'], ['Flags = "A, C"', 1, 1, 'a'], ['Text = 5', 1, 1, 'a'], ['Text = "c"', 1, 1, 'a'],
  ];
  for (const [set, flags, mode, text] of cases) {
    const { e, o } = engine();
    const r = run(e, 'o | set ' + set);
    assert.deepEqual([o.Flags, o.Mode, o.Text], [flags, mode, text], set);
    assert.equal(r.ok, !(flags === 1 && mode === 1), set);
  }
  // A number without an entry is the enum's only where nothing else takes it.
  for (const [call, got] of [['Over(1)', 'enum'], ['Over(9)', 'number'], ['Over("9")', 'enum']]) {
    const { e, o } = engine();
    assert.ok(run(e, 'o | call ' + call).ok, call);
    assert.equal(o.got, got, call);
  }
});

class Dto {
  Id = 0;
  N = 0;
}

test('a literal sets the identity of a new object, unless the host gives it; a path never does', () => {
  const holder = { D: new Dto() };
  const types = new TypeModel().register(Dto, { members: [{ name: 'Id', type: t.int }, { name: 'N', type: t.int }] });
  class Holder {
    D = holder.D;
  }
  types.register(Holder, { members: [{ name: 'D', type: t.of(Dto) }] });
  const h = new Holder();
  const e = new RqlEngine({ types }).addSource('h', () => h);
  e.mutations.enabled = true;
  assert.ok(run(e, 'h | set D = {Id: 7, N: 1}').ok);
  assert.deepEqual([h.D.Id, h.D.N], [7, 1]);
  assert.equal(run(e, 'h | set D.Id = 8').diagnostics[0]?.code, 'readonly-member');
  e.addAdapter({ target: Dto, members: (m) => void m.identity('Id') });
  assert.ok(run(e, 'h | set D = {Id: 8}').diagnostics[0]!.message.includes("member 'Id' of Dto is read-only"));
});

test('a dead handle reads as null; other structs are never asked about', () => {
  const { e, o } = engine();
  assert.deepEqual(e.execute('o | select H a = (H == null) P').rows, [[null, true, { x: 1 }]]);
  o.H = new Handle(5);
  assert.deepEqual(e.execute('o | select H a = (H == null)').rows, [[{ value: 5 }, false]]);
});

test('a destroyed object handed over by the host is null, or refused where null is no value', () => {
  const cases: [string, string][] = [
    ['Take(test.gone())', 'null'], ['Take(test.node())', 'value'], ['TakeMany([test.gone(), test.node()])', 'null,value'],
    ['TakeHandle(test.handle())', 'value'], ['TakeHandle(test.dead())', ''], ['TakeMaybe(test.dead())', 'null'],
  ];
  for (const [call, got] of cases) {
    const { e, o } = engine();
    const r = run(e, 'o | call ' + call);
    assert.deepEqual([r.ok, o.got], [got !== '', got], call);
    if (got === "") assert.ok(r.diagnostics[0]!.message.includes("null is not allowed for Handle"), r.diagnostics[0]!.message);
  }
});

// What results show of an object is that object where one, or a type an adapter makes of one, is expected (spec §7 "References as text").
test('references as they are shown', () => {
  class Thing {
    constructor(
      readonly Id: string,
      public Name: string,
    ) {}
  }
  class ThingRef {
    constructor(readonly of: string) {}
  }
  class Slot {
    T: Thing | null = null;
    R: ThingRef | null = null;
    A: unknown = null;
  }
  const things = [new Thing('12', 'A'), new Thing('Assets/My Mats/Red (1).mat', 'B')];
  const slot = new Slot();
  const types = new TypeModel()
    .register(Thing, { members: [{ name: 'Id', type: t.string }, { name: 'Name', type: t.string }] })
    .register(ThingRef, { members: [{ name: 'of', type: t.string }] })
    .register(Slot, { members: [{ name: 'T', type: t.nullable(t.of(Thing)) }, { name: 'R', type: t.nullable(t.of(ThingRef)) }, { name: 'A', type: t.any }] });
  const e = new RqlEngine({ types })
    .addSource('s', () => slot)
    .addSource('things', () => things)
    .addAdapter({ target: Thing, isAlive: () => true })
    .addAdapter({
      target: ThingRef,
      coerce: (v) => (v instanceof Thing ? { ok: true, value: new ThingRef('thing ' + v.Id) } : typeof v === 'string' ? { ok: true, value: new ThingRef('path ' + v) } : undefined),
    });
  e.mutations.enabled = true;
  const set = (member: string, value: string): string => {
    slot.T = slot.R = slot.A = null;
    const r = e.execute(`s | set ${member} = ${value}`, undefined, { allowMutation: true });
    if (!r.ok) return '!' + r.diagnostics[0]!.message;
    const v = (slot as unknown as Record<string, unknown>)[member];
    return v instanceof ThingRef ? v.of : v instanceof Thing ? v.Name : typeof v;
  };
  for (const form of ['"Thing#12"', '"Thing#12(A)"', '{$ref: "Thing#12"}', '{"$ref": "Thing#12(A)", name: "A"}']) {
    assert.equal(set('T', form), 'A');
    assert.equal(set('R', form), 'thing 12');
    assert.equal(set('A', form), form[0] === '"' ? 'string' : 'A');
  }
  assert.equal(set('T', '{$ref: "Thing#Assets/My Mats/Red (1).mat"}'), 'B');
  for (const form of ['"Thing#99"', '"Thing#99(A)"', '"Gone#1(A)"', '{$ref: "Gone#1"}']) assert.ok(set('R', form).includes('does not resolve'), form);
  for (const name of ['Enemy#2', 'Enemy#2(a), b (c)', 'Slot#1', 'Wall #3']) assert.equal(set('R', JSON.stringify(name)), 'path ' + name);
  for (const name of ['Thing#12 and more', 'Thing#12(1)/x', 'Thing#Assets/My Mats/Red']) assert.ok(set('R', JSON.stringify(name)).includes('does not resolve'), name);
  assert.equal(set('T', '"Thing#12(a (b))"'), 'A');
  assert.equal(set('T', '"Thing#Assets/My Mats/Red (1).mat(B)"'), 'B');
  assert.ok(set('T', '{$ref: "Thing#12", Name: "B"}').includes('changes nothing of it'));
  for (const data of ['#/x', 'common.json#/x', 'Gone#1']) assert.equal(set('A', `{"$ref": "${data}"}`), 'object');
  assert.ok(set('A', '{"$ref": "Thing#99"}').includes('does not resolve'));
});
