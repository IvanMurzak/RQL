/** The test adapter set specified in fixtures/adapters/cases.json ("adapters" section). */
import { formatNumber } from '@rql/contracts';
import { ObjectValue, t, type MutationRecord, type RqlEngine, type TypeAdapter } from '@rql/execution';
import { Node, NodeKind, Special, Vec2 } from './graph.js';

const asciiCase = (s: string, upper: boolean): string => (upper ? s.replace(/[a-z]+/g, (m) => m.toUpperCase()) : s.replace(/[A-Z]+/g, (m) => m.toLowerCase()));
const length = (v: Vec2): number => Math.sqrt(v.x * v.x + v.y * v.y);
const VEC_TEXT = /^\(\s*([-+0-9.eE]+)\s*,\s*([-+0-9.eE]+)\s*\)$/;

/** "(x, y)" text, a [x, y] list of two numbers, or a Vec2. */
function toVec(value: unknown): Vec2 | undefined {
  if (value instanceof Vec2) return value;
  if (typeof value === 'string') {
    const m = VEC_TEXT.exec(value);
    if (m === null) return undefined;
    const x = Number(m[1]);
    const y = Number(m[2]);
    return Number.isNaN(x) || Number.isNaN(y) ? undefined : new Vec2(x, y);
  }
  if (Array.isArray(value) && value.length === 2 && typeof value[0] === 'number' && typeof value[1] === 'number') return new Vec2(value[0], value[1]);
  return undefined;
}

export const vec2Adapter: TypeAdapter<Vec2> = {
  target: Vec2,
  description: 'Vec2: write as "(x, y)" or [x, y]',
  literal: {
    oneOf: [
      { type: 'string' },
      { type: 'array', items: { type: 'number' }, minItems: 2, maxItems: 2 },
      { type: 'object', properties: { x: { type: 'number' }, y: { type: 'number' } } },
    ],
  },
  members: (m) => m.add('len', { type: t.number, get: length, description: 'vector length sqrt(x*x+y*y)' }),
  encode: (v) => `(${formatNumber(v.x)}, ${formatNumber(v.y)})`,
  coerce: (value) => {
    if (value instanceof ObjectValue) return undefined; // object literals: default construction ({x: 3, y: 4})
    const v = toVec(value);
    return v !== undefined ? { ok: true, value: v } : { ok: false, reason: 'expected (x, y) or [x, y]' };
  },
  equals: (v, other) => {
    const o = toVec(other);
    return o === undefined ? undefined : Math.abs(v.x - o.x) <= 1e-9 && Math.abs(v.y - o.y) <= 1e-9;
  },
  compare: (v, other) => {
    const o = toVec(other);
    return o === undefined ? undefined : Math.sign(length(v) - length(o));
  },
  // Component-wise arithmetic (spec §4.2): components [x, y].
  components: (v) => [v.x, v.y],
  fromComponents: (c) => (c.length === 2 ? new Vec2(c[0]!, c[1]!) : undefined),
};

export const nodeAdapter: TypeAdapter<Node> = {
  target: Node,
  description: 'Node: a conformance graph node',
  isAlive: (n) => !n.Tags.includes('destroyed'),
  members: (m) =>
    m
      .add('childCount', { type: t.int, get: (n) => n.Children.length, description: 'number of direct children' })
      .add<string>('title', {
        type: t.string,
        get: (n) => asciiCase(n.Name, true),
        set: (n, v) => {
          if (n.Id === 3) throw new Error('node 3 is locked');
          n.Name = asciiCase(v, false);
        },
        validate: (_n, v) => (v === '' || v === null ? 'title must not be empty' : undefined),
        description: 'upper-cased Name; assigning sets Name lower-cased',
      })
      .add<string>('command', {
        type: t.string,
        set: (n, v) => {
          if (v === 'refuse') throw new Error('command refused');
          n.Value = v.length;
        },
        validate: (_n, v) => (v === '' || v === null ? 'command must not be empty' : undefined),
        description: 'sets Value to the length of the text',
      })
      .hide('Note')
      .explicitOnly('Children')
      .map<number>(
        'stats',
        {
          keys: (n) => n.Props.keys(),
          get: (n, k) => n.Props.get(k)!,
          set: (n, k, v) => void n.Props.set(k, v),
          validate: (n, k, v) => (!n.Props.has(k) ? `unknown stat '${k}'` : v < 0 ? 'stats must be non-negative' : undefined),
        },
        t.number,
        'Props as a validated map',
      )
      .map<string>('labels', { keys: () => LABELS, get: (n, k) => (k === 'name' ? n.Name : NodeKind[n.Kind]) }, t.string, 'read-only labels')
      .method('greet', [{ name: 'who', type: t.string }], t.string, (n, who: string) => `hi ${who}, I am ${n.Name}`, 'a greeting (no state change)')
      .method(
        'fail',
        [{ name: 'why', type: t.string }],
        t.string,
        (_n, why: string): string => {
          throw new Error(why);
        },
        'always throws (call-threw)',
      )
      .method(
        'bump',
        [{ name: 'by', type: t.number, default: 1 }],
        t.number,
        (n, by: number) => {
          n.Value += by;
          return n.Value;
        },
        'Value += by; returns the new Value',
        (n, by: number) => (by < 0 ? 'by must be non-negative' : n.Id === 5 ? 'node 5 is frozen' : undefined),
      )
      .method(
        'spawn',
        [{ name: 'name', type: t.string }],
        t.of(Node),
        (n, name: string) => {
          // The fixture's creation method: a child with Id = parent Id * 100 + its position (from 1).
          const child = Object.assign(new Node(), { Id: n.Id * 100 + n.Children.length + 1, Name: name, Kind: NodeKind.Alpha, Enabled: true, Parent: n });
          n.Children.push(child);
          return child;
        },
        'append a new child node named name; returns it',
        (_n, name: string) => (name.length === 0 ? 'name must not be empty' : undefined),
      )
      // Overloads (spec §8): an object literal never builds a Node (an engine object here: it has a liveness adapter), so
      // probe({x: 1, y: 2}) resolves to the Vec2 overload without constructing anything.
      .method('probe', [{ name: 'peer', type: t.of(Node) }], t.number, (_n, peer: Node) => peer.Id, "the peer's Id")
      .method(
        'probe',
        [
          { name: 'at', type: t.of(Vec2) },
          { name: 'scale', type: t.number, default: 1 },
        ],
        t.number,
        (_n, at: Vec2, scale: number) => (at.x + at.y) * scale,
        '(at.x + at.y) * scale',
      )
      .method('pin', [{ name: 'peer', type: t.of(Node) }], t.number, (_n, peer: Node) => peer.Id, "the peer's Id")
      // Literal kinds (spec §4.5): a Special literal is an instanced subobject built for the call's target.
      .method('adopt', [{ name: 'child', type: t.of(Node) }], t.string, (_n, child: Node) => child.Parent?.Name ?? null, "the Name of the child's Parent (no state change)")
      // Arguments by name: place({name: "box", side: "up"}).
      .method(
        'place',
        [
          { name: 'name', type: t.string },
          { name: 'side', type: t.string, default: 'left' },
          { name: 'weight', type: t.number, default: 1 },
        ],
        t.string,
        (_n, name: string, side: string, _weight: number) => `${name}/${side}`,
        'name/side',
        (_n, _name: string, _side: string, weight: number) => (weight < 0 ? 'weight must be non-negative' : undefined),
      )
      .method('scale', [{ name: 'by', type: t.of(Vec2) }], t.number, (_n, by: Vec2) => by.x * by.y, 'by.x * by.y')
      .method(
        'scale',
        [
          { name: 'x', type: t.number },
          { name: 'y', type: t.number },
        ],
        t.number,
        (_n, x: number, y: number) => x + y,
        'x + y',
      )
      .method('echo', [{ name: 'node', type: t.of(Node) }], t.of(Node), (_n, node: Node) => node, 'the node itself')
      // They change nothing: a call of them may be followed by read stages (spec §8 "Reading call results").
      .readOnlyMethods('greet', 'probe', 'echo')
      .add<string[]>('tagsCopy', {
        type: t.list(t.string),
        get: (n) => [...n.Tags],
        set: (n, v) => {
          n.Tags = [...v];
        },
        description: 'a copy of Tags (copy-on-read)',
      })
      .copyOnRead('tagsCopy')
      .mixedMap(
        'fields',
        {
          keys: () => FIELDS,
          entryType: (_n, k) => (k === 'Name' ? t.string : k === 'Value' ? t.number : t.bool),
          get: (n, k) => (k === 'Name' ? n.Name : k === 'Value' ? n.Value : n.Enabled),
          set: (n, k, v) => {
            if (k === 'Name') n.Name = v as string;
            else if (k === 'Value') n.Value = v as number;
            else n.Enabled = v as boolean;
          },
        },
        'Name / Value / Enabled with per-key types',
      ),
};

const FIELDS = ['Name', 'Value', 'Enabled'];

const LABELS = ['name', 'kind'];

export const specialAdapter: TypeAdapter<Special> = {
  target: Special,
  members: (m) => m.add('powerLevel', { type: t.number, get: (s) => s.Power / 1000, description: 'Power / 1000' }).display('title'),
  // Literal kinds (spec §4.5, §13): a Special is an instanced subobject although Node is an engine object (liveness adapter);
  // the factory makes it a child of its outer (Parent = the owning Node).
  literalKind: () => 'instanced',
  createForLiteral: (_target, outer) => {
    const s = new Special();
    s.Parent = outer instanceof Node ? outer : null;
    s.Kind = NodeKind.Alpha;
    s.Enabled = true;
    return s;
  },
};

/** The fixture's batch validator ("engine" in fixtures/adapters/cases.json). */
const validateBatch = (batch: readonly MutationRecord[]): string | undefined => {
  const names = new Set<string>();
  let bump = 0;
  for (const r of batch) {
    if (r.method === undefined && r.member === 'Name' && typeof r.new === 'string') {
      if (names.has(r.new)) return `duplicate Name '${r.new}'`;
      names.add(r.new);
    }
    if (r.method !== undefined && r.method.name === 'bump') bump += r.args[0] as number;
  }
  return bump > 100 ? `bump total ${formatNumber(bump)} exceeds 100` : undefined;
};

export function registerTestAdapters(engine: RqlEngine): RqlEngine {
  engine.mutations.validateBatch = validateBatch;
  return engine.addAdapter(vec2Adapter).addAdapter(nodeAdapter).addAdapter(specialAdapter);
}
