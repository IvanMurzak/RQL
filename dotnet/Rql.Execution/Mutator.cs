using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Rql.Execution
{
    /// <summary>Permissioned, all-or-nothing `set` / `call` (spec §8).</summary>
    internal sealed class Mutator
    {
        private readonly Exec _x;
        private readonly Compiler _c;
        private readonly Encoder _enc;

        public Mutator(Exec x, Compiler c, Encoder enc) { _x = x; _c = c; _enc = enc; }

        private void CheckPolicy(string op)
        {
            if (!_x.Engine.Mutations.Enabled)
                throw new RqlException("permission-denied", $"'{op}' is not allowed: this host does not permit mutations");
            if (!_x.Options.AllowMutation)
                throw new RqlException("permission-denied", $"'{op}' requires a mutation request: run it with {_x.Engine.MutateTool}");
        }

        /// <summary>A target with the scope its expressions see: its path, depth and position in the stage's input (spec §8).</summary>
        private readonly struct Target
        {
            public Target(Item item, long index) { Item = item; Index = index; }
            public Item Item { get; }
            public long Index { get; }
            public object Value => Item.Value!;
        }

        /// <summary>Compiles set values / call arguments, where `$count` is defined (spec §3, §8).</summary>
        private T MutationValues<T>(Func<T> compile)
        {
            _c.MutationValues = true;
            try { return compile(); }
            finally { _c.MutationValues = false; }
        }

        /// <summary>`$`, `$index`, `$path` and `$depth` in a set value / call argument are the target's (spec §8).</summary>
        private void EnterScope(Target t) => _x.Enter(t.Item, t.Index);

        /// <param name="method">For <c>call</c>: the method (hints); <paramref name="perItem"/>: a source-qualified call, whose
        /// items are only the scope of its arguments, so any value may be one (spec §8).</param>
        private List<Target> Targets(IEnumerable<Item> stream, string op, string? method = null, bool perItem = false)
        {
            var list = new List<Target>();
            long index = -1;
            using var rest = stream.GetEnumerator();
            while (rest.MoveNext())
            {
                var it = rest.Current;
                index++; // skipped null/destroyed items keep their positions: $index is the position in the stage's input
                if (it.Value == null) continue;
                if (perItem)
                {
                    if (_x.Types.IsDead(it.Value)) continue;
                    list.Add(new Target(it, index));
                    if (list.Count > _x.MaxMutationTargets) throw LimitExceeded(rest, list.Count, op, "items reached");
                    continue;
                }
                if (it.Value is RowValue)
                    throw new RqlException("invalid-plan", $"'{op}' needs objects, not projected rows; remove 'select' before '{op}'");
                if (_x.Types.IsDead(it.Value)) continue; // destroyed objects read as null: skipped like null items
                if (it.Value is MapEntry entry)
                {
                    // set Value… writes through the entry's map (spec §8)
                    if (op != "set" || entry.Origin == null)
                        throw new RqlException("invalid-plan", op == "set"
                                ? "'set' cannot target these map entries (they do not come from a map it can write to); set the map member with a key path instead (Stats[\"key\"] = ...)"
                                : $"'{op}' cannot target map entries; call the method on the values instead: … | get Value | {op} …");
                }
                else if ((it.Value.GetType().IsValueType && !_x.Types.Info(it.Value.GetType()).WritesThrough) || TypeModel.IsScalarType(it.Value.GetType()))
                    throw new RqlException("invalid-plan", $"'{op}' needs objects with identity; '{_x.Types.Info(it.Value.GetType()).ShortName}' items are value copies, so the change would be lost",
                        null, method != null ? _x.Engine.PerItemCallHint(method)
                            : "set the member from its owner instead, e.g. objects | where … | set Transform.Position.x = 0");
                list.Add(new Target(it, index));
                if (list.Count > _x.MaxMutationTargets) throw LimitExceeded(rest, list.Count, op);
            }
            _x.Count = index + 1; // $count: the stage's input, skipped items included, so $index runs 0 … $count - 1
            return list;
        }

        /// <summary>
        /// mutation-limit (spec §8, §10): counts the rest of the stage's input up to the host ceiling (counting only) so the
        /// message states how many items matched, and builds the hint for the host's limit argument.
        /// </summary>
        private RqlException LimitExceeded(IEnumerator<Item> rest, int matched, string op, string matchedText = "objects matched")
        {
            var m = _x.Engine.Mutations;
            int limit = _x.MaxMutationTargets;
            int ceiling = Math.Max(m.HardMaxTargets, limit);
            // A budget error while counting propagates: it, not the limit, is what the caller must fix first.
            while (matched <= ceiling && rest.MoveNext())
            {
                var v = rest.Current.Value;
                if (v != null && !_x.Types.IsDead(v)) matched++;
            }
            int? exact = matched <= ceiling ? matched : (int?)null;
            string message = exact != null
                ? $"{matched} {matchedText} '{op}', more than the limit of {limit}; nothing was changed"
                : $"more than {ceiling} {matchedText} '{op}' (the limit is {limit}); nothing was changed";
            string? argument = _x.LimitArgument;
            string? hostHint = m.LimitHint?.Invoke(op, limit);
            return new RqlException("mutation-limit", message, null,
                !string.IsNullOrEmpty(hostHint) ? hostHint : Exec.MutationLimitHint(op, limit, exact, argument, ceiling));
        }

        /// <summary>
        /// Where a set target writes (spec §8): the item itself, or — for a map entry streamed from a map — the entry's origin,
        /// with <c>Value.p</c> (or <c>p</c>, which reads through to the value like member access) rewritten to
        /// <c>prefix[key].p</c>: the ordinary write path from the object the map was read from.
        /// </summary>
        private static (object root, IReadOnlyList<Segment> segments) WriteRoot(object item, MapEntry? e, IReadOnlyList<Segment> segments, string label)
        {
            if (e == null) return (item, segments);
            if (Pipeline.IsMember(segments[0], "key"))
                throw new RqlException("readonly-member", $"'{label}': a map entry's key cannot be set", null,
                    "keys are fixed: set the value (set Value… = …) or assign the whole map");
            var o = e.Origin!;
            var rewritten = new List<Segment>(o.Prefix.Count + segments.Count + 1);
            rewritten.AddRange(o.Prefix);
            rewritten.Add(Segment.ForKey(e.Key!));
            rewritten.AddRange(Pipeline.IsMember(segments[0], "value") ? segments.Skip(1) : segments);
            return (o.Root, rewritten);
        }

        // ------------------------------------------------------------ set

        private sealed class PlannedWrite
        {
            /// <summary>Where the write navigates from: the target, or the map of a streamed entry (<see cref="WriteRoot"/>).</summary>
            public object Item = null!;
            /// <summary>The stream item (host records).</summary>
            public object Target = null!;
            /// <summary>The receipt's $ref: the target's, or for an entry the owner of the change (spec §8).</summary>
            public string Ref = "";
            public IReadOnlyList<Segment> Segments = null!;
            public string Label = "";
            public object? Old;
            /// <summary><see cref="Old"/> as it is stored: a destroyed object, not the null it reads as.</summary>
            public object? Stored;
            public object? New;
            /// <summary>The coerced value the query asked for (New becomes the read-back after the write).</summary>
            public object? Planned;
            /// <summary>The value as the query computed it, for messages.</summary>
            public object? Asked;
            public IReadOnlyList<Slot> Slots = null!;
            public object Owner = null!;
            public IReadOnlyList<object> Owners = null!;
            /// <summary>What the segments are parts of, as it was checked.</summary>
            public IReadOnlyList<object> Containers = null!;
            public object Container => Containers[Containers.Count - 1];
            /// <summary>What each segment names: a member, a key, an index.</summary>
            public IReadOnlyList<object> Steps = null!;
            /// <summary>What is written into is made anew on each read; null: it is not.</summary>
            public MadeAnew? Anew;
            public Type Type = null!;
            /// <summary>Refused when it was to be written: there is nothing to put back.</summary>
            public bool Refused;
            /// <summary>The member is write-only: there is no old value (spec §8).</summary>
            public bool WriteOnly;
        }

        private IReadOnlyList<MutationRecord> Records(IEnumerable<PlannedWrite> writes) =>
            writes.Select(w => new MutationRecord(w.Target, w.Owner, w.Label, w.Old, w.New, null, w.Owners, oldKnown: !w.WriteOnly)).ToList();

        /// <summary>
        /// Runs a host hook (never on dry-run). Before-write failures veto the mutation (nothing written yet);
        /// commit failures are warnings because the writes already happened.
        /// </summary>
        private void RunHook(Action<IReadOnlyList<MutationRecord>>? hook, IReadOnlyList<MutationRecord> records, bool veto)
        {
            if (hook == null || _x.Options.DryRun || records.Count == 0) return;
            try { hook(records); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                if (veto) throw new RqlException("permission-denied", $"the host rejected the change before anything was written: {ex.Message}");
                _x.Diagnostics.Add(Diagnostic.Warning("hook-threw", $"host commit hook threw {ex.GetType().Name}: {ex.Message}; the writes were applied"));
            }
        }

        private bool HooksOn => !_x.Options.DryRun && (_x.Engine.Mutations.BeforeWrite != null || _x.Engine.Mutations.Committed != null);

        /// <summary>The host's batch validation (spec §8): every planned change at once, before any write or call, dry runs too.</summary>
        private void ValidateBatch(string op, Func<IReadOnlyList<MutationRecord>> records)
        {
            var validate = _x.Engine.Mutations.ValidateBatch;
            if (validate == null) return;
            var batch = records();
            if (batch.Count == 0) return;
            string? rejected;
            try { rejected = validate(batch); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { rejected = $"the batch check threw {ex.GetType().Name}: {ex.Message}"; }
            if (rejected != null)
                throw new RqlException("invalid-value", $"the host refused this '{op}' of {batch.Count} change(s): {rejected}; nothing was changed");
        }

        /// <summary>
        /// A set target member that some targets lack while others have it (a mixed stream): unknown-member naming the types that
        /// have it, so the agent filters to them (spec §10). All other cases are reported per target by <see cref="SlotOf"/>.
        /// </summary>
        private void CheckMixedTargets(List<Target> targets, IEnumerable<PathExpr> paths)
        {
            var types = targets.Select(t => t.Value).Where(v => !(v is MapEntry)).Select(v => _x.Types.Info(v.GetType())).Where(i => i.IsObject || i.IsStruct).Distinct().ToList();
            if (types.Count < 2) return;
            foreach (var p in paths)
            {
                if (p.Segments[0].Kind != SegmentKind.Member) continue;
                var name = p.Segments[0].Name!;
                var lacking = types.Where(i => i.Find(name) == null).ToList();
                if (lacking.Count == 0 || lacking.Count == types.Count) continue;
                var having = types.Where(i => i.Find(name) != null).Select(i => i.ShortName).Distinct().Take(3).ToList();
                int n = targets.Count(t => !(t.Value is MapEntry) && lacking.Any(i => i.Type == t.Value.GetType())); // by type: another model may clear the cached infos meanwhile
                throw new RqlException("unknown-member",
                    $"no member '{name}' on {string.Join(", ", lacking.Select(i => i.ShortName).Take(4))} ({n} of {targets.Count} targets); nothing was changed", null,
                    FilterHint(having, $"'{name}'", "set …") + $", or … | where has({name}) | set …");
            }
        }

        /// <summary>"only A, B have X: filter first, e.g. … | where $ is A | stage" (spec §10 mixed streams).</summary>
        private static string FilterHint(IReadOnlyList<string> having, string what, string stage) =>
            $"only {string.Join(", ", having)} {(having.Count == 1 ? "has" : "have")} {what}: filter first, e.g. … | where $ is {having[0]} | {stage}";

        public QueryResult Set(IEnumerable<Item> stream, SetStage s)
        {
            CheckPolicy("set");
            var assigns = MutationValues(() => s.Assignments.Select(a => (target: a.Target, value: _c.Compile(a.Value), label: Label(a.Target))).ToList());
            var targets = Targets(stream, "set");
            CheckMixedTargets(targets, s.Assignments.Select(a => a.Target));
            var writes = new List<PlannedWrite>();
            foreach (var t in targets)
            {
                var item = t.Value;
                var entry = item as MapEntry;
                var origin = entry?.Origin;
                // Without a path from the object the map was read from, the write starts at the map: that object (when known)
                // still owns the change unless an object inside the value does.
                var holder = origin != null && origin.Prefix.Count == 0 ? origin.Holder : null;
                var itemRef = _x.Engine.RefOf(origin != null ? origin.Holder ?? origin.Root : item);
                foreach (var (target, value, assignLabel) in assigns)
                {
                    var (root, segments) = WriteRoot(item, entry, target.Segments, assignLabel);
                    var label = entry == null ? assignLabel : Label(segments);
                    EnterScope(t);
                    var nv = value(_x);
                    if (nv is Missing || nv is Unknown)
                        throw new RqlException("coercion-failed", $"value for '{label}' on {itemRef} is missing");
                    if (nv is RqlError err)
                        throw new RqlException(err.Code == "stale-ref" ? "stale-ref" : "coercion-failed", $"value for '{label}' on {itemRef} failed: {err.Detail ?? err.Code}");
                    var slots = Resolve(root, segments, out var containers, out var steps, out var owner, out var owners, out var bound);
                    var slot = slots[slots.Count - 1];
                    var container = containers[containers.Count - 1];
                    if (holder != null)
                    {
                        if (ReferenceEquals(owner, root)) owner = holder;
                        owners = owners.Where(o => !ReferenceEquals(o, root)).Append(holder).ToList();
                    }
                    if (!slot.Writable(_x))
                        throw new RqlException(slot.DenyCode, $"'{label}' on {itemRef} is not writable{slot.DenyReason}");
                    if (!Coerce.TryToMember(_x.Kernel, nv, slot.Type, slot.Conversion, out var coerced, out var why, _x.Types.Info(owner.GetType()).IsObject ? owner : null))
                        throw new RqlException("coercion-failed", $"cannot assign {V.Describe(nv)} to '{label}' ({_x.Types.FriendlyNameOf(slot.Type)}): {why}");
                    if (slot.Validate(container, coerced) is string rejected)
                        throw new RqlException("invalid-value", $"invalid value {ValueText(nv)} for '{label}' on {itemRef}: {rejected}");
                    var stored = slot.CanRead ? SafeGet(slot, container, label, stored: true) : null;
                    // A wrapper reads null where there is no value (spec §13 "Members"): putting null back would write a zero.
                    if (stored == null && slot is MemberSlot { M: { IsNeverNull: true } })
                        throw new RqlException("invalid-value", $"invalid value {ValueText(nv)} for '{label}' on {itemRef}: the member has no value now, which a failed change could not restore");
                    var anew = FindMadeAnew(slots, containers);
                    if (anew is { IsStored: true })
                        throw new RqlException("readonly-member", $"'{label}' on {itemRef} is not writable: {NewEachTime(bound[anew.By])}, so the change would be lost", null,
                            slots[anew.By].Writable(_x) ? WholeValueHint(bound, anew.By) : null);
                    writes.Add(new PlannedWrite
                    {
                        Anew = anew, Item = root, Target = item, Ref = entry != null ? _x.Engine.RefOf(owner) : itemRef, Segments = bound, Label = label, Old = _x.Types.Live(stored), Stored = stored, WriteOnly = !slot.CanRead, New = coerced, Planned = coerced, Asked = nv, Slots = slots,
                        Owner = owner, Owners = owners, Containers = containers, Steps = steps, Type = slot.Type,
                    });
                }
            }

            CheckOrder(writes);
            // Write-only members last: they cannot be restored, so everything that can fail before them does (spec §8).
            var order = writes.Any(w => w.WriteOnly) ? writes.OrderBy(w => w.WriteOnly).ToList() : writes;
            new PlannedCopies(this).Check(order);
            IReadOnlyList<MutationRecord>? planned = null;
            ValidateBatch("set", () => planned ??= Records(writes));
            var records = HooksOn ? planned ?? Records(writes) : Array.Empty<MutationRecord>();
            RunHook(_x.Engine.Mutations.BeforeWrite, records, veto: true);
            if (!_x.Options.DryRun)
            {
                int applied = 0;
                try
                {
                    for (; applied < order.Count; applied++)
                    {
                        var w = order[applied];
                        var written = Assign(w.Item, w.Segments, w.New, w);
                        if (w.Anew != null && IsLost(w, w.Anew, written))
                            throw new InvalidOperationException($"{NewEachTime(w.Segments[w.Anew.By])}, and the change of the one that was read is lost");
                    }
                }
                catch (Exception ex)
                {
                    // The failed write itself is restored too: adapter setters may change state before throwing.
                    bool selfRestored = !order[applied].WriteOnly;
                    if (selfRestored) selfRestored = order[applied].Refused || Restore(order[applied]);
                    int rollbackFailures = 0, unrestorable = 0;
                    for (int k = applied - 1; k >= 0; k--)
                    {
                        if (order[k].WriteOnly) { unrestorable++; continue; }
                        if (!Restore(order[k])) rollbackFailures++;
                    }
                    var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                    int restorable = applied - unrestorable;
                    var rolled = rollbackFailures == 0
                        ? $"{restorable} earlier write(s) were rolled back"
                        : $"rolling back {restorable} earlier write(s) FAILED for {rollbackFailures} of them — state may be partially modified";
                    if (unrestorable > 0)
                        rolled += $"; {unrestorable} earlier write(s) to write-only members ({string.Join(", ", order.Take(applied).Where(w => w.WriteOnly).Select(w => w.Label).Distinct())}) could NOT be restored: they have no readable old value";
                    if (order[applied].WriteOnly) rolled += $"; '{order[applied].Label}' is write-only, so what it changed before it failed could not be restored";
                    else if (!selfRestored) rolled += $"; restoring '{order[applied].Label}' itself also failed, so it may be partially modified";
                    throw new RqlException("coercion-failed", $"write '{order[applied].Label}' failed ({inner.Message}); {rolled}");
                }
                // What is written is reported, however much of the query's time the writing took.
                _x.BeginOutput();
                // The receipt (and the committed hook) report what the host stored, which a setter may have clamped (spec §8).
                foreach (var w in writes) w.New = ReadBack(w);
                if (HooksOn) records = Records(writes);
            }

            RunHook(_x.Engine.Mutations.Committed, records, veto: false);
            // No-op assignments (the asked-for value and the stored one both equal the old one) are counted, not listed
            // (spec §8 receipt); a write the host refused or clamped back to the old value stays listed.
            var changed = writes.Where(w => w.WriteOnly || !(Same(w.Old, w.Planned) && Same(w.Old, w.New))).ToList();
            var rows = changed.Select(w => new object?[] { w.Ref, w.Label, w.WriteOnly ? WriteOnlyText : w.Old, w.New }).ToList();
            var r = Receipt(new[] { "$ref", "member", "old", "new" }, rows, "changes");
            r.DryRun = _x.Options.DryRun;
            if (changed.Count < writes.Count) r.Unchanged = writes.Count - changed.Count;
            return r;
        }

        // Whether a change changes nothing; host code that fails, or values too long to compare, say nothing.
        private bool Same(object? a, object? b)
        {
            try { return Compiler.Equal(_x.Types, a, b) == true; }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; }
        }

        // The changes are made: a value that cannot be shown is an error in its cell.
        private QueryResult Receipt(string[] columns, List<object?[]> rows, string receipt)
        {
            try { return _enc.Rows(columns, rows, receipt: receipt); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            foreach (var row in rows)
                for (int i = 0; i < row.Length; i++)
                {
                    try { _enc.Encode(row[i]); }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { row[i] = new RqlError(ex is RqlException e ? e.Code : "getter-threw", ex.Message); }
                }
            return _enc.Rows(columns, rows, receipt: receipt);
        }

        /// <summary>
        /// A part of something that the same <c>set</c> assigns before it (write-only members are written last) would be written into
        /// another object than the one that was checked, and put back into it (spec §8). Parts of a struct are parts of the same owner.
        /// </summary>
        private static void CheckOrder(List<PlannedWrite> writes)
        {
            // Only writes from one object can be parts of each other.
            foreach (var of in writes.GroupBy(w => w.Item, RefEq.Instance).Select(g => g.ToList()))
                for (int i = 0; i < of.Count; i++)
                {
                    var w = of[i];
                    for (int k = 0; w.Steps.Count > 1 && k < of.Count; k++)
                    {
                        var o = of[k];
                        if (o.WriteOnly || (!w.WriteOnly && k >= i) || o.Steps.Count >= w.Steps.Count || !o.Steps.Select((step, n) => Equals(step, w.Steps[n])).All(same => same)) continue;
                        if (!w.WriteOnly && o.Type.IsValueType && w.Container.GetType().IsValueType && ReferenceEquals(o.Owner, w.Owner)) continue;
                        throw new RqlException("invalid-plan", w.WriteOnly
                            ? $"'{w.Label}' is write-only and written last, but '{o.Label}' is assigned in the same set; nothing was changed"
                            : $"'{w.Label}' is a part of '{o.Label}', which is assigned before it in the same set; nothing was changed", null, "use two statements, in the order you mean");
                    }
                }
        }

        /// <summary>The <c>old</c> cell of a write-only member's receipt row (spec §8).</summary>
        private const string WriteOnlyText = "(write-only)";

        /// <summary>The written member's value after the writes; the planned value (plus a warning) when it cannot be read.</summary>
        private object? ReadBack(PlannedWrite w)
        {
            try
            {
                object cur = w.Item;
                for (int i = 0; ; i++)
                {
                    var slot = SlotOf(cur, w.Segments[i], w.Label);
                    if (!slot.CanRead) return w.New;
                    var v = slot.Get(cur);
                    if (i == w.Segments.Count - 1) return v;
                    if (v == null || v is Missing) return w.New;
                    cur = v;
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                _x.WarnOnce("getter-threw", $"reading back '{w.Label}' after the write failed ({inner.GetType().Name}: {inner.Message}); the receipt shows the planned value", "read-back");
                return w.New;
            }
        }

        /// <summary>A value as the query wrote it (99, "Tag", true), for invalid-value messages; other kinds by description.</summary>
        private static string ValueText(object? v) => v switch
        {
            null => "null",
            string s => "\"" + s + "\"",
            bool b => b ? "true" : "false",
            _ when V.TryNumber(v, out var d) => V.FormatNumber(d),
            _ => V.Describe(v),
        };

        private static string Label(PathExpr p) => Label(p.Segments);

        private static string Label(IReadOnlyList<Segment> segs) =>
            string.Concat(segs.Select((s, i) => s.Kind == SegmentKind.Member ? (i == 0 ? "" : ".") + s.Name : s.ToString()));

        private abstract class Slot
        {
            public abstract Type Type { get; }
            public abstract object? Get(object container);
            public abstract void Set(object container, object? value);
            public virtual bool Writable(Exec x) => true;
            public virtual bool CanRead => true;
            /// <summary>Adapter validation of a coerced value before any write: rejection reason or null.</summary>
            public virtual string? Validate(object container, object? value) => null;
            /// <summary>Whether <see cref="Validate"/> may refuse a value.</summary>
            public virtual bool Validates(object container) => false;
            /// <summary><see cref="Get"/> with a destroyed object as it is stored.</summary>
            public virtual object? GetStored(object container) => Get(container);
            /// <summary>The member's own converter, which reads what it wrote into a result.</summary>
            public virtual JsonConversion? Conversion => null;
            public virtual string DenyCode => "readonly-member";
            public virtual string DenyReason => "";
            /// <summary>The host says that what is read here is not changed, in part neither: not only a place that cannot be assigned.</summary>
            public virtual bool Denied(Exec x) => false;
        }

        private sealed class MemberSlot : Slot
        {
            private readonly Type _declaring;
            public MemberSlot(Type declaring, MemberAccessor m) { _declaring = declaring; M = m; }
            public MemberAccessor M { get; }
            public override Type Type => M.Type;
            public override JsonConversion? Conversion => M.Conversion;
            public override object? Get(object container) => M.Getter(container);
            public override object? GetStored(object container) => M.StoredGetter(container);
            public override bool CanRead => M.CanRead;
            public override void Set(object container, object? value) => M.SetValue(container, value);
            public override string? Validate(object container, object? value) => M.Validate?.Invoke(container, value);
            public override bool Validates(object container) => M.Validate != null;
            private bool _policyDenied;
            public override bool Writable(Exec x)
            {
                if (!M.CanWrite) return false;
                var policy = x.Engine.Mutations.CanWrite;
                if (policy != null && !policy(_declaring, M)) { _policyDenied = true; return false; }
                return true;
            }
            public override bool Denied(Exec x)
            {
                if (M.WriteDenied) return true;
                var policy = x.Engine.Mutations.CanWrite;
                return policy != null && (_policyDenied = !policy(_declaring, M));
            }
            public override string DenyCode => _policyDenied ? "permission-denied" : "readonly-member";
            public override string DenyReason => _policyDenied ? " (denied by host policy)" : M.InitOnly && !M.WriteDenied ? " (init-only member: set the whole value)" : " (read-only member)";
        }

        private sealed class ListSlot : Slot
        {
            private readonly long _index;
            private readonly Type _elem;
            public ListSlot(long index, Type elem) { _index = index; _elem = elem; }
            public override Type Type => _elem;
            private int Idx(IList l) => (int)(_index < 0 ? l.Count + _index : _index);
            public long Index(object container) => Idx((IList)container);
            public override object? Get(object container) => ((IList)container)[Idx((IList)container)];
            public override void Set(object container, object? value) => ((IList)container)[Idx((IList)container)] = value;
        }

        private sealed class MapSlot : Slot
        {
            private readonly object _key;
            private readonly Type _value;
            public MapSlot(object key, Type value) { _key = key; _value = value; }
            public object Key => _key;
            public override Type Type => _value;
            public override object? Get(object container) => ((IDictionary)container).Contains(_key) ? ((IDictionary)container)[_key] : Missing.Value;
            public override bool Validates(object container) => container is IVirtualMap;
            // Virtual maps only take writes to existing entries: a new key could not be removed again on rollback.
            public override string? Validate(object container, object? value) =>
                container is IVirtualMap vm && _key is string k
                    ? (((IDictionary)container).Contains(k) ? vm.ValidateEntry(k, value) : $"no entry '{k}'")
                    : null;
            public override void Set(object container, object? value)
            {
                if (value is Missing) ((IDictionary)container).Remove(_key);
                else ((IDictionary)container)[_key] = value;
            }
        }

        /// <summary>A set target only replaces an existing element; adding one means assigning the whole list.</summary>
        internal static string ListGrowHint(string label, Segment seg)
        {
            int at = label.LastIndexOf(seg.ToString(), StringComparison.Ordinal);
            var list = at > 0 ? label.Substring(0, at) : "List";
            return $"an indexed set replaces an existing element only; to add elements assign the whole list: set {list} = append({list}, value), "
                   + $"set {list} = insert({list}, {seg.Index}, value) or set {list} = [ ... ]";
        }

        /// <param name="top">The segment is read on the target itself: its unknown-member hint may suggest filtering the stream.</param>
        private Slot SlotOf(object container, Segment seg, string label, bool top = false)
        {
            var info = _x.Types.Info(container.GetType());
            if (info.IsContent && !info.IsMap && !info.IsList)
                throw new RqlException("readonly-member", $"'{label}': a {info.ShortName} is set as a whole");
            if (info.IsMap)
            {
                if (!(container is IDictionary dict))
                    throw new RqlException("unsupported", $"map type {info.FriendlyName} does not support writes");
                if (dict.IsReadOnly)
                    throw new RqlException("readonly-member", $"'{label}': map is read-only");
                if (seg.Kind == SegmentKind.Member && (string.Equals(seg.Name, "Count", StringComparison.OrdinalIgnoreCase)))
                    throw new RqlException("readonly-member", $"'{label}': Count of a map is read-only (use [\"Count\"] to address a key literally named Count)");
                object? key = seg.Kind == SegmentKind.Member ? seg.Name : seg.Kind == SegmentKind.Key ? seg.Key : seg.Kind == SegmentKind.Index ? (object)(double)seg.Index : null;
                // Writes address an existing key case-insensitively, like reads do (spec §3); new keys keep the given spelling.
                if (seg.Kind == SegmentKind.Member && key is string ks && container is IDictionary existing && !existing.Contains(ks))
                {
                    foreach (var de in V.Entries(existing))
                        if (de.Key is string dk && string.Equals(dk, ks, StringComparison.OrdinalIgnoreCase)) { key = dk; break; }
                }
                // Of an excluded type a path makes no new key (spec §4.5): one the map has, or the host's own.
                bool excluded = info.KeyType != null && _x.Types.Info(info.KeyType).IsExcluded;
                if (key == null || !((Coerce.FindKey(_x, container, info, key, out var k) && (!excluded || (k != null && Coerce.Holds(container, info, k)))) || Coerce.TryKey(_x.Kernel, key, info.KeyType, out k)) || k == null)
                    throw new RqlException("coercion-failed", $"invalid map key in '{label}'");
                var entryType = container is IVirtualMap vm && k is string sk ? vm.EntryType(sk) : null;
                return new MapSlot(k, entryType ?? info.ElementType ?? typeof(object));
            }
            if (info.IsList)
            {
                if (seg.Kind != SegmentKind.Index)
                    throw new RqlException("invalid-plan", $"'{label}': lists can only be indexed ([i]) in set targets");
                if (container is Array grid && !V.IsPlain(grid))
                    throw new RqlException("readonly-member", $"'{label}': elements of a multi-dimensional or not zero-based array cannot be set one by one", null,
                        "assign the whole array: set <Member> = [[…], […]]");
                if (!(container is IList list) || list.IsReadOnly)
                    throw new RqlException("readonly-member", $"'{label}': collection is not writable by index");
                long i = seg.Index < 0 ? list.Count + seg.Index : seg.Index;
                if (i < 0 || i >= list.Count)
                    throw new RqlException("invalid-plan", $"'{label}': index {seg.Index} out of range (count {list.Count})", null, ListGrowHint(label, seg));
                return new ListSlot(seg.Index, info.ElementType ?? typeof(object));
            }
            string? name = seg.Kind == SegmentKind.Member ? seg.Name : seg.Kind == SegmentKind.Key ? seg.Key as string : null;
            if (name == null) throw new RqlException("invalid-plan", $"'{label}': invalid segment {seg} on {info.ShortName}");
            var m = info.Find(name);
            if (m == null)
                throw new RqlException("unknown-member", $"no member '{name}' on {info.ShortName}", null,
                    Suggest.MemberHint(name, info.Members.Select(mm => mm.Name).ToList(), top ? _x.Engine.TypesDeclaring(name, new[] { info }) : new List<string>(),
                        Suggest.NestedMembers(_x.Types, new[] { info })));
            return new MemberSlot(container.GetType(), m);
        }

        private IReadOnlyList<Slot> Resolve(object root, IReadOnlyList<Segment> segs, out IReadOnlyList<object> containers, out IReadOnlyList<object> steps, out object owner, out IReadOnlyList<object> owners, out IReadOnlyList<Segment> bound)
        {
            string label = Label(segs);
            object cur = root;
            var chain = new List<(Slot slot, object value)>();
            for (int i = 0; i < segs.Count; i++)
            {
                var slot = SlotOf(cur, segs[i], label, top: i == 0);
                if (i == segs.Count - 1)
                {
                    var way = chain.Select(c => c.slot).ToList();
                    containers = chain.Select(c => c.value).Prepend(root).ToArray();
                    if (Refusing(way, containers, out bool isCopy, out int at) is Slot by)
                        throw new RqlException(by.DenyCode, $"'{label}' on {_x.Engine.RefOf(root)} is not writable: "
                            + (isCopy ? $"'{segs[at]}' is a copy (value type or copy-on-read member) that must be written back through a non-writable member"
                                : $"it is a part of '{(at >= 0 ? segs[at].ToString() : ((MemberSlot)by).M.Name)}'") + by.DenyReason);
                    // The owner whose state changes: the nearest enclosing object (never a collection, map view or struct),
                    // e.g. the Material for Uniforms["_Color"], the ParticleSystem for main.duration (spec §13). What a
                    // copy-on-read member holds is not the real state, up to an engine object that it refers to.
                    var enclosing = new List<object>();
                    for (int k = chain.Count - 1; k >= 0; k--)
                        if (_x.Types.Info(chain[k].value.GetType()).IsObject && CopyRoot(way.Take(k + 1).ToList(), containers) < 0) enclosing.Add(chain[k].value);
                    enclosing.Add(root);
                    owner = enclosing[0];
                    owners = enclosing;
                    // A key that had to be made is made once: writing, reading back and restoring mean the same one.
                    var path = chain.Select(c => c.slot).Append(slot).ToArray();
                    var through = containers;
                    steps = path.Select((p, k) => p switch { MapSlot m => m.Key, ListSlot at => at.Index(through[k]), _ => (object)((MemberSlot)p).M }).ToArray();
                    bound = segs.Select((s, k) => path[k] switch { MapSlot m => Segment.ForKey(m.Key), ListSlot at => Segment.At(at.Index(through[k])), _ => s }).ToList();
                    return path;
                }
                if (!slot.CanRead)
                    throw new RqlException("writeonly-member", $"cannot set '{label}' on {_x.Engine.RefOf(root)}: '{segs[i]}' is write-only, so its value cannot be changed in part", null,
                        WholeValueHint(segs, i));
                object? next = _x.Types.Live(SafeGet(slot, cur, label));
                if (next == null || next is Missing)
                    throw new RqlException("coercion-failed", $"cannot set '{label}': '{segs[i]}' is null on {_x.Engine.RefOf(root)}");
                chain.Add((slot, next));
                cur = next;
            }
            throw new InvalidOperationException("empty set target");
        }

        private static object? SafeGet(Slot slot, object container, string label, bool stored = false)
        {
            try { return stored ? slot.GetStored(container) : slot.Get(container); }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
                throw new RqlException("getter-threw", $"reading '{label}' failed: {inner.GetType().Name}: {inner.Message}");
            }
        }

        /// <summary>Puts back what was stored; a setter that refuses a destroyed object gets the null it reads as.</summary>
        private bool Restore(PlannedWrite w)
        {
            try { Assign(w.Item, w.Segments, w.Stored); return true; }
            catch (Exception) when (!ReferenceEquals(w.Stored, w.Old))
            {
                try { Assign(w.Item, w.Segments, w.Old); return true; } catch { return false; }
            }
            catch { return false; }
        }

        /// <summary>Navigate fresh, write, then write back modified value-type copies up the chain.</summary>
        /// <param name="planned">The write that is made; null: one that is put back.</param>
        /// <returns>What each segment was read from.</returns>
        private IReadOnlyList<object> Assign(object root, IReadOnlyList<Segment> segs, object? value, PlannedWrite? planned = null)
        {
            string label = Label(segs);
            var containers = new List<object> { root };
            var slots = new List<Slot>();
            object cur = root;
            for (int i = 0; i < segs.Count; i++)
            {
                var slot = SlotOf(cur, segs[i], label);
                slots.Add(slot);
                if (i == segs.Count - 1) break;
                cur = slot.Get(cur)!;
                containers.Add(cur);
            }
            if (planned != null) CheckMoved(planned, slots, containers);
            slots[slots.Count - 1].Set(containers[containers.Count - 1], value);
            int copyRoot = CopyRoot(slots.Take(slots.Count - 1).ToList(), containers);
            for (int j = containers.Count - 1; j >= 1; j--)
            {
                if (NeedsWriteBack(slots[j - 1], containers[j]))
                {
                    // Planning does not see every change of a copy (PlannedCopies).
                    if (planned != null && slots[j - 1].Validate(containers[j - 1], containers[j]) is string rejected) throw new RqlException("invalid-value", rejected);
                    slots[j - 1].Set(containers[j - 1], containers[j]);
                }
                else if (copyRoot >= 0 && j - 1 > copyRoot) continue; // an object inside the copy: changed in place, keep going up
                else break;
            }
            return containers;
        }

        /// <summary>
        /// A write into a copy (value type or copy-on-read member) assigns the changed copy to the member it was read from, and that
        /// member's validation has to see it before anything is written (spec §13). So the writes of a <c>set</c> are made on copies
        /// first, in their order: each is checked with the ones before it, as when it is made. What cannot be tried without running
        /// host code that may change more than the copy is left to <see cref="Assign"/>, which asks the members again.
        /// </summary>
        private sealed class PlannedCopies
        {
            private readonly Mutator _m;
            private readonly Dictionary<object, List<Planned>> _copies = new Dictionary<object, List<Planned>>(RefEq.Instance);

            /// <summary>The copy of one member, whose validation or that of a member inside it is asked.</summary>
            private sealed class Planned
            {
                /// <summary>From the object, list or map that holds the member.</summary>
                public object[] Steps = null!;
                public object? Copy;
                /// <summary>A change was not made on the copy, so it says nothing any more.</summary>
                public bool Unknown;
            }

            public PlannedCopies(Mutator m) { _m = m; }

            public void Check(IReadOnlyList<PlannedWrite> writes)
            {
                foreach (var w in writes)
                {
                    int last = w.Slots.Count - 1, top = WrittenBackFrom(w, last);
                    if (Enumerable.Range(top, last - top).Any(i => w.Slots[i].Validates(w.Containers[i]))) Find(w, top, add: true);
                }
                if (_copies.Count == 0) return;
                foreach (var w in writes)
                    if (Refusal(w) is string rejected)
                        throw new RqlException("invalid-value", $"invalid value {ValueText(w.Asked)} for '{w.Label}' on {w.Ref}: {rejected}");
            }

            /// <summary>Why a member on the way refuses its changed copy; null: accepted, or only the write itself can tell.</summary>
            private string? Refusal(PlannedWrite w)
            {
                var (slots, containers) = (w.Slots, w.Containers);
                int last = slots.Count - 1, top = WrittenBackFrom(w, last);
                // Changed in place, inside a copy further out.
                for (int i = top - 1; i >= 0 && !_m.IsEngineObject(containers[i + 1]); i--)
                    if (_m.NeedsWriteBack(slots[i], containers[i + 1]))
                    {
                        i = WrittenBackFrom(w, i);
                        if (Find(w, i) is Planned outer) outer.Unknown = true;
                    }
                if (!(Find(w, top) is Planned planned)) return null;
                if (top == last)
                {
                    // A part of a struct can be set after the struct.
                    planned.Copy = CopyOfStruct(w.New);
                    planned.Unknown = planned.Copy == null;
                    return null;
                }
                if (planned.Unknown) return null;
                planned.Unknown = true; // until the change is made
                // values[i] is what slots[i] is read from.
                var values = new object?[last + 1];
                values[top + 1] = planned.Copy ??= Read(slots[top], containers[top], containers[top + 1]);
                for (int i = top + 1; i < last && values[i] != null; i++) values[i + 1] = Read(slots[i], values[i]!, containers[i + 1]);
                if (values[last] == null) return null;
                for (int i = last; i > top; i--)
                {
                    if (slots[i] is MemberSlot { M: { IsPlainData: false } }) return null;
                    var value = i == last ? w.New : values[i + 1];
                    if (i < last && slots[i].Validate(values[i]!, value) is string rejected) return rejected;
                    slots[i].Set(values[i]!, value);
                }
                planned.Unknown = false;
                return slots[top].Validate(containers[top], values[top + 1]);
            }

            /// <summary>The outermost slot that a change of what <c>Slots[at]</c> names is written back through.</summary>
            private int WrittenBackFrom(PlannedWrite w, int at)
            {
                while (at > 0 && _m.NeedsWriteBack(w.Slots[at - 1], w.Containers[at])) at--;
                return at;
            }

            private Planned? Find(PlannedWrite w, int at, bool add = false)
            {
                // What a copy holds is another object each time it is read; a struct and a map view have no identity.
                int copyRoot = _m.CopyRoot(w.Slots.Take(at).ToList(), w.Containers), holder = copyRoot >= 0 ? copyRoot : at;
                while (holder > 0 && (w.Containers[holder] is ValueType || w.Containers[holder] is IVirtualMap)) holder--;
                var steps = w.Steps.Skip(holder).Take(at - holder + 1);
                if (_copies.TryGetValue(w.Containers[holder], out var known))
                {
                    if (known.Find(k => k.Steps.SequenceEqual(steps)) is Planned found) return found;
                }
                else if (add) _copies[w.Containers[holder]] = known = new List<Planned>();
                if (!add) return null;
                var made = new Planned { Steps = steps.ToArray() };
                known!.Add(made);
                return made;
            }

            /// <summary>
            /// A copy that can be changed, null: of an object, a handle or a host's map it is not known what else holds it. Read again:
            /// hosts are shown the values the write was planned with. A getter that fails now fails the write too, or never.
            /// </summary>
            /// <param name="seen">What the slot gave before: the same object again is no copy, whatever its member says.</param>
            private object? Read(Slot slot, object container, object seen)
            {
                object? value;
                try { value = slot.Get(container); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { return null; }
                if (value is ValueType) return CopyOfStruct(value);
                return IsCopyOnRead(slot) && (value is IList || value is IDictionary) && !(value is IVirtualMap) && !ReferenceEquals(value, seen)
                    ? value : null;
            }

            // The items of a struct that is a collection can be anywhere.
            private object? CopyOfStruct(object? value) =>
                value is ValueType && !(value is IList || value is IDictionary) && !_m._x.Types.Info(value.GetType()).WritesThrough ? RuntimeHelpers.GetObjectValue(value) : null;
        }

        // Another object than the one that was checked (an earlier write changed what a getter returns): checked as that one was, and
        // what it holds is what a failed change puts back.
        private void CheckMoved(PlannedWrite w, IReadOnlyList<Slot> slots, IReadOnlyList<object> containers)
        {
            int last = containers.Count - 1;
            bool same = true;
            for (int i = 0; i <= last; i++) same &= ReferenceEquals(containers[i], w.Containers[i]) || containers[i].GetType().IsValueType;
            if (same) return;
            w.Refused = true;
            var way = slots.Take(last).ToList();
            var by = !slots[last].Writable(_x) ? slots[last] : Refusing(way, containers, out _, out _);
            if (by != null) throw new RqlException(by.DenyCode, $"'{w.Label}' is not writable{by.DenyReason} on the object that an earlier write put there");
            if (slots[last].Validate(containers[last], w.New) is string rejected) throw new RqlException("invalid-value", rejected);
            if (slots[last].CanRead)
            {
                w.Stored = SafeGet(slots[last], containers[last], w.Label, stored: true);
                w.Old = _x.Types.Live(w.Stored);
            }
            w.Refused = false;
        }

        /// <summary>
        /// The step of the way to what is written that refuses the write, or null. Every copy (value type or copy-on-read member) is
        /// written back into its parent: that must be writable and allowed too (readonly struct fields, get-only properties, policy).
        /// Below a copy-on-read member everything is part of the copy, objects included (but no engine object), so the write-back goes all
        /// the way up to that member. What a list, a map or a struct holds is a part of the member that holds it, up to the first object: a member that is
        /// denied (not only unassignable, like a get-only collection) is not changed in part either.
        /// </summary>
        /// <param name="containers">What each step is read from, then what is written.</param>
        /// <param name="at">Its position; -1: a member that the stream itself was read through.</param>
        private Slot? Refusing(IReadOnlyList<Slot> way, IReadOnlyList<object> containers, out bool isCopy, out int at)
        {
            int copyRoot = CopyRoot(way, containers);
            bool copied = true, part = true;
            isCopy = false;
            for (at = way.Count - 1; at >= 0 && (copied || part); at--)
            {
                var value = containers[at + 1];
                bool writeBack = NeedsWriteBack(way[at], value);
                copied &= writeBack || at > copyRoot && copyRoot >= 0;
                isCopy = copied && writeBack;
                if (isCopy && !way[at].Writable(_x)) return way[at];
                part &= IsPart(value);
                if (part && !isCopy && way[at].Denied(_x)) return way[at];
            }
            at = -1;
            return part && IsPart(containers[0]) ? DeniedInStream() : null;
        }

        private bool _streamAsked;
        private Slot? _deniedInStream;

        /// <summary>
        /// A stream of lists, maps, entries or structs does not say what holds them: a denied member that is named where the stream is read
        /// from (a source path, get, recurse, select, group-by), on any type met so far, is taken to. What can name any member (recurse
        /// without members, a computed index) names all of them.
        /// </summary>
        private Slot? DeniedInStream()
        {
            if (_streamAsked) return _deniedInStream;
            _streamAsked = true;
            bool any = PlanScan.StreamNames(_x.Plan, out var names);
            foreach (var type in _x.Types.Known())
            {
                var info = _x.Types.Info(type);
                foreach (var m in any ? info.Members : names.Select(n => info.Find(n)).Where(m => m != null).Select(m => m!))
                {
                    var slot = new MemberSlot(type, m);
                    if (MayHoldParts(m.Type) && slot.Denied(_x)) return _deniedInStream = slot;
                }
            }
            return null;
        }

        private bool MayHoldParts(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type == typeof(object) || type.IsInterface) return true;
            var info = _x.Types.Info(type);
            return info.IsList || info.IsMap || info.IsStruct;
        }

        /// <summary>A value without an identity of its own: it changes with the member that holds it.</summary>
        private bool IsPart(object value)
        {
            var info = _x.Types.Info(value.GetType());
            return info.IsList || info.IsMap || (value.GetType().IsValueType && !info.WritesThrough);
        }

        /// <summary>
        /// Index of the outermost copy-on-read member slot whose copy holds what the path ends at, or -1. An engine object in a copy
        /// (a Material in Unity's sharedMaterials) is no part of it: the array is a copy, the object is the real one.
        /// </summary>
        /// <param name="containers">What each slot is read from, then what the path ends at.</param>
        private int CopyRoot(IReadOnlyList<Slot> slots, IReadOnlyList<object> containers)
        {
            int root = -1;
            for (int i = 0; i < slots.Count; i++)
                if (IsCopyOnRead(slots[i])) root = root < 0 ? i : root;
                else if (root >= 0 && IsEngineObject(containers[i + 1])) root = -1;
            return root;
        }

        private static bool IsCopyOnRead(Slot slot) => slot is MemberSlot { M: { CopyOnRead: true } };

        private bool IsEngineObject(object value) => _x.Types.Info(value.GetType()) is { IsObject: true, IsHostIdentified: true };

        private sealed class MadeAnew
        {
            /// <summary>The step whose getter makes another value on each read.</summary>
            public int By;
            /// <summary>Which of the containers is changed in place.</summary>
            public int Changed;
            /// <summary>A new array, list or map keeps its items itself: the change is lost. Another object may be a handle to what is
            /// changed (a view, a wrapper): only the write tells (<see cref="IsLost"/>).</summary>
            public bool IsStored;
        }

        /// <summary>
        /// Whether what is written into is made anew on each read and not assigned back (spec §8); null: no. The getters are read again
        /// to find out; what fails then says nothing.
        /// </summary>
        private MadeAnew? FindMadeAnew(IReadOnlyList<Slot> slots, IReadOnlyList<object> containers)
        {
            try
            {
                for (int at = containers.Count - 1; at > 0;)
                {
                    var changed = containers[at];
                    if (NeedsWriteBack(slots[at - 1], changed)) // assigned back: into an object that has to stay as well
                    {
                        at--;
                        continue;
                    }
                    if (changed is ValueType || changed is IVirtualMap) return null;
                    var again = Read(slots.Take(at), containers[0]);
                    if (again == null || again is Missing || ReferenceEquals(again, changed)) return null;
                    int by = at - 1, inStruct = -1;
                    for (; by >= 0; by--)
                        if (containers[by + 1] is ValueType) inStruct = inStruct < 0 ? by : inStruct;
                        else if (!ReferenceEquals(slots[by].Get(containers[by]), containers[by + 1])) break;
                    // Boxed anew by every getter, a struct does not tell whether what it holds is new: here it is.
                    if (by < 0) by = CopyRoot(slots.Take(at).ToList(), containers) is var root && root >= 0 ? root : inStruct;
                    if (by < 0) return null;
                    if (!IsCopyOnRead(slots[by])) return new MadeAnew { By = by, Changed = at, IsStored = _x.Types.Info(changed.GetType()).IsStored };
                    at = by; // an object inside the copy goes back with it
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { }
            return null;
        }

        private static object? Read(IEnumerable<Slot> slots, object? from)
        {
            foreach (var slot in slots)
            {
                if (from == null || from is Missing) return from;
                from = slot.Get(from);
            }
            return from;
        }

        /// <summary>
        /// After a write into a new object: whether that object has a value now that a new read does not see. A setter that declined or
        /// changed the value did so for both; a list that the write put in another order has it in another item.
        /// </summary>
        /// <param name="written">What each segment was read from for the write.</param>
        private bool IsLost(PlannedWrite w, MadeAnew anew, IReadOnlyList<object> written)
        {
            if (w.WriteOnly) return false;
            bool Equal(object? a, object? b) => ReferenceEquals(a, b) || Same(a, b);
            object? Kept() => Read(w.Slots.Skip(anew.Changed), written[anew.Changed]);
            object? Now() => Read(w.Slots, w.Item);
            try
            {
                object? kept = Kept(), now = Now();
                // Values that are made anew themselves cannot be compared.
                if (Equal(kept, now) || !Equal(kept, Kept())) return false;
                // Neither the old value nor another one on each read: the write changed it.
                if (!Equal(now, w.Old) && Equal(now, Now())) return false;
                for (int i = anew.By + 1; i < w.Slots.Count; i++)
                    if (w.Slots[i] is ListSlot && Read(w.Slots.Take(i), w.Item) is IEnumerable items)
                        foreach (var item in items)
                            if (Equal(Read(w.Slots.Skip(i + 1), item), kept)) return false;
                return true;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { return false; }
        }

        private static string NewEachTime(Segment step) => $"'{Label(new[] { step })}' returns a new object each time it is read";

        private static string WholeValueHint(IReadOnlyList<Segment> segs, int at) => $"set the whole value: set {Label(segs.Take(at + 1).ToList())} = …";

        /// <summary>
        /// Whether a container read through <paramref name="slot"/> is a copy that must be assigned back after writing into it:
        /// value types (unless handles that write through) and members whose getter returns a copy (spec §13).
        /// </summary>
        private bool NeedsWriteBack(Slot slot, object container)
        {
            if (IsCopyOnRead(slot)) return true;
            return container.GetType().IsValueType && !_x.Types.Info(container.GetType()).WritesThrough;
        }

        // ------------------------------------------------------------ call

        /// <param name="resolveReceiver">A source-qualified call's object (spec §8): its method runs once per stream item, with `$` and
        /// the other metas the item's; null: the method runs on each item.</param>
        public QueryResult Call(IEnumerable<Item> stream, CallStage s, Func<object>? resolveReceiver = null)
        {
            var rows = RunCalls(stream, s, resolveReceiver, readOnly: false);
            var r = Receipt(CallColumns, rows, "calls");
            r.DryRun = _x.Options.DryRun;
            return r;
        }

        /// <summary>The columns of a call's rows: its receipt, and the items read stages after it see (spec §8).</summary>
        internal static readonly string[] CallColumns = { "$ref", "method", "result" };

        /// <summary>
        /// A call followed by read stages (spec §8 "Reading call results"): every planned call must be of a read-only method
        /// (else the terminal-stage <c>invalid-plan</c>, before anything is called); its rows, with the live result, are the read
        /// stages' items.
        /// </summary>
        public List<RowValue> CallRows(IEnumerable<Item> stream, CallStage s, Func<object>? resolveReceiver) =>
            RunCalls(stream, s, resolveReceiver, readOnly: true).ConvertAll(row => new RowValue(CallColumns, row));

        /// <summary>Plans, checks and runs the calls; one row per invocation ($ref, signature, result).</summary>
        private List<object?[]> RunCalls(IEnumerable<Item> stream, CallStage s, Func<object>? resolveReceiver, bool readOnly)
        {
            CheckPolicy("call");
            var receiver = resolveReceiver?.Invoke(); // after the policy check: a read request never evaluates the target
            var args = MutationValues(() => s.Args.Select(_c.Compile).ToArray());
            // A source-qualified call checks its receiver's method before reading the stream: a typo fails even with no items.
            var fixedCandidates = receiver != null ? Candidates(receiver, null) : null;
            var targets = Targets(stream, "call", s.Method, perItem: receiver != null);
            var planned = new List<(object item, CallableMethod method, object?[] args, long index)>();
            // Where a failure is: the target, or for a source-qualified call the receiver and the item's position.
            string At(object item, long index) => _x.Engine.RefOf(item) + (receiver != null ? $" for item {index}" : "");
            foreach (var t in targets)
            {
                var item = receiver ?? t.Value;
                var candidates = fixedCandidates ?? Candidates(item, targets);
                EnterScope(t);
                var vals = args.Select(a => a(_x)).ToArray();
                var (chosen, coerced, why, denied) = Overloads.Resolve(_x.Kernel, candidates, vals, item);
                if (chosen == null)
                    throw new RqlException(denied ? "permission-denied" : "coercion-failed", $"cannot call {s.Method} on {At(item, t.Index)}: {why}", null,
                        denied ? null : "signature: " + string.Join(", ", candidates.Select(m => m.Signature)));
                // The method's own check, for every target before the first call (and on dry runs): all-or-nothing (spec §8).
                if (chosen.Validate != null)
                {
                    string? rejected;
                    try { rejected = chosen.Validate(item, coerced!); }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { rejected = $"its check threw {ex.GetType().Name}: {ex.Message}"; }
                    if (rejected != null)
                        throw new RqlException("invalid-value", $"cannot call {chosen.Signature} on {At(item, t.Index)}: {rejected}; nothing was called");
                }
                planned.Add((item, chosen, coerced!, t.Index));
            }
            int changing = readOnly ? planned.FindIndex(p => !p.method.ReadOnly) : -1;
            if (changing >= 0)
                throw PlanCodec.TerminalNotLast(s, $"{planned[changing].method.Signature} on {At(planned[changing].item, planned[changing].index)} is not read-only: "
                    + "only calls of read-only methods can be followed by where / sort / first / skip / select; end the query with the call");

            List<MutationRecord> CallRecords() =>
                planned.Select(p => new MutationRecord(p.item, p.item, p.method.Signature, null, null, p.method, null, p.args)).ToList();
            List<MutationRecord>? plannedCalls = null;
            ValidateBatch("call", () => plannedCalls ??= CallRecords());
            var callRecords = HooksOn ? plannedCalls ?? CallRecords() : new List<MutationRecord>();
            RunHook(_x.Engine.Mutations.BeforeWrite, callRecords, veto: true);
            var rows = new List<object?[]>();
            int done = 0;
            foreach (var (item, method, cargs, index) in planned)
            {
                object? result = "(dry-run)";
                if (!_x.Options.DryRun)
                {
                    try
                    {
                        result = method.Invoke(item, cargs);
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException))
                    {
                        // Completed calls are not rolled back, so the host still learns about them.
                        int completed = done;
                        RunHook(_x.Engine.Mutations.Committed, callRecords.Take(completed).ToList(), veto: false);
                        throw new RqlException("call-threw", $"{method.Name} on {At(item, index)} threw {ex.GetType().Name}: {ex.Message}; {done} earlier call(s) completed and are NOT rolled back");
                    }
                }
                done++;
                // A source-qualified call reports what each invocation returned (the created object, spec §8).
                var refOf = receiver != null && result != null && !_x.Options.DryRun && IsIdentified(result) ? result : item;
                string made;
                try { made = _x.Engine.RefOf(refOf); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { made = _x.Types.NameOf(refOf.GetType()); } // it was called all the same
                rows.Add(new object?[] { made, method.Signature, result });
            }
            RunHook(_x.Engine.Mutations.Committed, callRecords, veto: false);
            return rows;

            // The callable overloads of the method on a target; none: unknown-function (or permission-denied for a public method
            // the host does not expose), naming the targets' types and the sources that have it (spec §10).
            List<CallableMethod> Candidates(object item, List<Target>? stream)
            {
                var info = _x.Types.Info(item.GetType());
                var found = info.Callable.Where(m => string.Equals(m.Name, s.Method, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count > 0) return found;
                var all = info.Callable.Select(m => m.Signature).ToList();
                bool exists = item.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Any(m => string.Equals(m.Name, s.Method, StringComparison.OrdinalIgnoreCase));
                // In a mixed stream, name the targets' types that do have the method (filter to them first).
                var having = stream == null ? new List<string>() : stream.Select(o => _x.Types.Info(o.Value.GetType())).Distinct()
                    .Where(o => o.Callable.Any(m => string.Equals(m.Name, s.Method, StringComparison.OrdinalIgnoreCase))).Select(o => o.ShortName).Take(3).ToList();
                var filter = having.Count > 0 ? FilterHint(having, s.Method, $"call {s.Method}(…)") + "; " : "";
                throw new RqlException(exists ? "permission-denied" : "unknown-function",
                    $"no callable method '{s.Method}' on {(stream == null ? _x.Engine.RefOf(item) : info.ShortName)}", null,
                    filter + (all.Count > 0 ? "callable: " + string.Join(", ", all) : $"{info.ShortName} has no callable methods")
                    + (exists ? "" : _x.Engine.SourcesWithCallable(s.Method)));
            }
        }

        /// <summary>An object with identity (not a list, map, struct or scalar): a receipt row can carry its $ref.</summary>
        private bool IsIdentified(object v)
        {
            return !v.GetType().IsValueType && !TypeModel.IsScalarType(v.GetType()) && _x.Types.Info(v.GetType()).IsObject;
        }
    }

    /// <summary>
    /// Overload resolution and argument binding for <c>call</c> (spec §8 "Overloads"): candidates are checked with the
    /// side-effect-free <see cref="Coerce.CanConvert"/>, only the chosen one's arguments are coerced; a single object literal
    /// that no overload takes binds by parameter name; a failure reports the best-matching candidate.
    /// </summary>
    internal static class Overloads
    {
        /// <summary>Why one candidate does not fit, ranked by how close it came.</summary>
        private readonly struct Miss
        {
            public Miss(CallableMethod method, bool arityFits, int matched, int depth, string why, bool misspelt = false)
            { Method = method; ArityFits = arityFits; Matched = matched; Depth = depth; Why = why; Misspelt = misspelt; }
            public CallableMethod Method { get; }
            public bool ArityFits { get; }
            public int Matched { get; }
            public int Depth { get; }
            public string Why { get; }
            /// <summary>Bound by name except one key that is a parameter's name misspelt (spec §8): closer than any failure depth.</summary>
            public bool Misspelt { get; }
            public int CompareTo(Miss o) =>
                ArityFits != o.ArityFits ? (ArityFits ? 1 : -1)
                : Matched != o.Matched ? Matched.CompareTo(o.Matched)
                : Misspelt != o.Misspelt ? (Misspelt ? 1 : -1)
                : Depth.CompareTo(o.Depth);
        }

        /// <summary>
        /// The chosen overload and its coerced arguments (defaults filled in); or none, with the reason and whether it is a
        /// host policy denial (permission-denied) rather than a coercion failure.
        /// </summary>
        /// <param name="outer">The call's target: instanced object literals among the arguments are built for it (spec §4.5).</param>
        public static (CallableMethod? method, object?[]? args, string why, bool denied) Resolve(RqlKernel kernel, IReadOnlyList<CallableMethod> candidates, object?[] given, object? outer)
        {
            // Tier by tier: a later one only when a value needs it and nothing fits without it.
            var before = kernel.Allowed;
            using var sequences = RqlKernel.ReadOnce();
            (kernel.Allowed, kernel.NeedsScalars, kernel.NeedsAll) = (RqlKernel.Tier.Base, false, false);
            try
            {
                while (true)
                {
                    var r = ResolveOnce(kernel, candidates, given, outer);
                    if (r.method != null) return r;
                    if (kernel.Allowed < RqlKernel.Tier.Scalars && kernel.NeedsScalars) kernel.Allowed = RqlKernel.Tier.Scalars;
                    else if (kernel.Allowed < RqlKernel.Tier.All && kernel.NeedsAll) kernel.Allowed = RqlKernel.Tier.All;
                    else return r;
                }
            }
            finally { kernel.Allowed = before; }
        }

        private static (CallableMethod? method, object?[]? args, string why, bool denied) ResolveOnce(RqlKernel kernel, IReadOnlyList<CallableMethod> candidates, object?[] given, object? outer)
        {
            var misses = new List<Miss>();
            string? denied = null;
            // 1. Positional: in order, each candidate whose arity fits is checked without side effects; the first that passes
            //    is coerced for real, and only when that fails is the next one tried.
            foreach (var m in candidates)
            {
                var ps = m.Parameters;
                if (ps.Count < given.Length || ps.Skip(given.Length).Any(p => !p.HasDefault)) { misses.Add(new Miss(m, false, 0, 0, "")); continue; }
                var slots = Enumerable.Range(0, given.Length).ToArray();
                if (Bind(kernel, m, given, slots, "argument", outer, misses, ref denied) is object?[] args) return (m, args, "", false);
            }
            // 2. By name: a single object literal that no overload took positionally names the parameters (missing ones take
            //    their defaults).
            if (given.Length == 1 && given[0] is ObjectValue literal)
            {
                var vals = literal.Values.ToArray();
                foreach (var m in candidates)
                {
                    var slots = BindNames(m, literal, misses);
                    if (slots != null && Bind(kernel, m, vals, slots, "parameter", outer, misses, ref denied) is object?[] args) return (m, args, "", false);
                }
            }
            // A host policy denial met on the way is what blocked the call; otherwise the best candidate's reason.
            return denied != null ? (null, null, denied, true) : (null, null, Explain(misses, given.Length), false);
        }

        /// <summary>
        /// Checks every bound value against its parameter without side effects, then coerces them for real; the coerced
        /// arguments (defaults filled in), or null with a miss recorded. A policy denial is remembered (the first one), not
        /// thrown, so an overload that would not be chosen cannot veto the call.
        /// </summary>
        private static object?[]? Bind(RqlKernel kernel, CallableMethod m, object?[] vals, int[] slots, string kind, object? outer, List<Miss> misses, ref string? denied)
        {
            var ps = m.Parameters;
            int matched = 0, depth = 0;
            string? first = null;
            for (int k = 0; k < slots.Length; k++)
            {
                var p = ps[slots[k]];
                bool ok;
                string w;
                int d;
                try { ok = Coerce.CanConvert(kernel, vals[k], p.Type, out w, out d, outer); }
                catch (RqlException ex) when (ex.Code == "permission-denied")
                {
                    denied ??= $"{kind} '{p.Name}': {ex.Message}";
                    ok = false;
                    w = ex.Message;
                    d = 0;
                }
                if (ok) { matched++; continue; }
                if (first == null) { first = $"{kind} '{p.Name}': {w}"; depth = d; }
            }
            if (first != null)
            {
                // By name, every bound key names a parameter (spec §8): an exact name whose value fails ranks above a misspelt one.
                misses.Add(new Miss(m, true, kind == "parameter" ? slots.Length : matched, depth, first));
                return null;
            }
            var cv = ps.Select(p => p.Default).ToArray();
            for (int k = 0; k < slots.Length; k++)
            {
                var p = ps[slots[k]];
                if (Coerce.TryTo(kernel, vals[k], p.Type, out cv[slots[k]], out var w, outer)) continue;
                // Only the real coercion sees what the probe cannot (member validators, constructors that throw); a candidate
                // that passed the probe is the closest match, so its reason is the one reported.
                misses.Add(new Miss(m, true, int.MaxValue, 0, $"{kind} '{p.Name}': {w}"));
                return null;
            }
            return cv;
        }

        /// <summary>The fewest arguments a call can pass: up to the last parameter without a default.</summary>
        private static int MinArity(IReadOnlyList<CallableParameter> ps)
        {
            int min = 0;
            for (int i = 0; i < ps.Count; i++) if (!ps[i].HasDefault) min = i + 1;
            return min;
        }

        private static bool AsciiEqualsIgnoreCase(string a, string b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
            {
                char x = a[i], y = b[i];
                if (x >= 'A' && x <= 'Z') x = (char)(x + 32);
                if (y >= 'A' && y <= 'Z') y = (char)(y + 32);
                if (x != y) return false;
            }
            return true;
        }

        /// <summary>
        /// The parameter index of each literal key (exact name, else the only case-insensitive match), or null with a miss
        /// when a key names no parameter or a parameter without a default is not named.
        /// </summary>
        private static int[]? BindNames(CallableMethod m, ObjectValue literal, List<Miss> misses)
        {
            var ps = m.Parameters;
            var slots = new int[literal.Count];
            var named = new bool[ps.Count];
            int k = 0, known = 0;
            string? unknown = null;
            foreach (var key in literal.Keys)
            {
                int i = -1;
                for (int j = 0; j < ps.Count; j++) if (ps[j].Name == key) { i = j; break; }
                if (i < 0)
                {
                    var ci = Enumerable.Range(0, ps.Count).Where(j => AsciiEqualsIgnoreCase(ps[j].Name, key)).ToList();
                    if (ci.Count == 1) i = ci[0];
                }
                if (i < 0) { unknown ??= key; slots[k++] = -1; continue; }
                if (named[i])
                {
                    misses.Add(new Miss(m, true, known, 0, $"parameter '{ps[i].Name}' is named twice"));
                    return null;
                }
                named[i] = true;
                slots[k++] = i;
                known++;
            }
            string all = string.Join(", ", ps.Select(p => p.Name));
            if (unknown != null)
            {
                // A key close to a parameter not named yet is that parameter misspelt, so "no parameter 'klass' (did you mean
                // 'className'?)" beats an overload that cannot take the literal at all (spec §8).
                var close = Suggest.ClosestParameter(unknown, ps.Where((p, j) => !named[j]).Select(p => p.Name).ToList());
                misses.Add(new Miss(m, true, known, 0, $"no parameter '{unknown}'" + (close != null ? $" (did you mean '{close}'?)" : "")
                    + (ps.Count > 0 ? $"; parameters: {all}" : "; it takes no parameters"), misspelt: close != null));
                return null;
            }
            for (int j = 0; j < ps.Count; j++)
            {
                if (named[j] || ps[j].HasDefault) continue;
                misses.Add(new Miss(m, true, known, 0, $"missing parameter '{ps[j].Name}'; parameters: {all}"));
                return null;
            }
            return slots;
        }

        /// <summary>The best candidate's reason; candidates that came equally close are listed with their signatures.</summary>
        private static string Explain(List<Miss> misses, int given)
        {
            var fits = misses.Where(x => x.ArityFits).ToList();
            if (fits.Count == 0)
            {
                // Each overload accepts from its last parameter without a default up to all of them.
                var counts = misses.Select(x => (min: MinArity(x.Method.Parameters), max: x.Method.Parameters.Count))
                    .Distinct().OrderBy(r => r.min).ThenBy(r => r.max).Select(r => r.min == r.max ? $"{r.min}" : $"{r.min} to {r.max}");
                return $"expects {string.Join(" or ", counts)} argument(s), got {given}";
            }
            var best = fits[0];
            foreach (var x in fits) if (x.CompareTo(best) > 0) best = x;
            // One entry per method (a single literal argument can miss both positionally and by name).
            var tied = fits.Where(x => x.CompareTo(best) == 0).GroupBy(x => x.Method).Select(g => g.First()).ToList();
            if (tied.Count == 1) return best.Why;
            return "no overload fits: " + string.Join("; ", tied.Select(x => x.Method.Signature + ": " + x.Why));
        }
    }

    internal static class Coerce
    {
        // Per target type: public concrete assignable types by full and short name (spec §4.5 "$type"); rebuilt when new
        // assemblies load (plugins, domain reloads).
        private static readonly TypeCache<Subtypes> SubtypeIndex = new TypeCache<Subtypes>();

        private sealed class Subtypes
        {
            private readonly Dictionary<string, TypeRef[]> _byName;
            private readonly Type _target;
            public Subtypes(int assemblies, Type target, Dictionary<string, TypeRef[]> byName) { Assemblies = assemblies; _target = target; _byName = byName; }
            /// <summary>The assemblies that were loaded.</summary>
            public int Assemblies { get; }
            public Type[] Named(string name) => _byName.TryGetValue(name, out var hits) ? Live(hits).ToArray() : Array.Empty<Type>();
            /// <summary>A constructed generic type by its C#-like name, "Pair&lt;int, Vector3&gt;".</summary>
            public Type[] Constructed(TypeModel model, string name)
            {
                if (name.IndexOf('<') <= 0 || name.Length > 500) return Array.Empty<Type>();
                // Every loaded type is looked at: once per name (display names are the model's own).
                if (model.TypeDisplayName != null) return TypeNames.Find(model, name).Where(Concrete).ToArray();
                if (!_constructed.TryGetValue(name, out var found))
                {
                    found = TypeNames.Find(model, name).Where(Concrete).Select(t => new TypeRef(t)).ToArray();
                    if (_constructed.Count >= 256) _constructed.Clear();
                    _constructed[name] = found;
                }
                return Live(found).ToArray();
            }

            private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TypeRef[]> _constructed = new System.Collections.Concurrent.ConcurrentDictionary<string, TypeRef[]>(StringComparer.Ordinal);

            private bool Concrete(Type t) => t.IsConstructedGenericType && t.GetGenericArguments().All(IsData) && Nullable.GetUnderlyingType(t) == null && !t.IsAbstract && !t.IsInterface && !t.ContainsGenericParameters && _target.IsAssignableFrom(t);
            // What a place never declared is named by its arguments: of the runtime's libraries only values and collections of data.
            private static bool IsData(Type t)
            {
                if (t.HasElementType) return IsData(t.GetElementType()!);
                if (t.IsConstructedGenericType && !t.GetGenericArguments().All(IsData)) return false;
                return t.IsValueType || TypeModel.IsScalarType(t) || t == typeof(object) || Content.IsJson(t) || !Construction.IsOfRuntime(t) || typeof(System.Collections.IEnumerable).IsAssignableFrom(t) && !Construction.IsResource(t);
            }

            public IEnumerable<Type> All => _byName.Values.SelectMany(Live).Distinct();
            private static IEnumerable<Type> Live(TypeRef[] types) => types.Select(t => t.Type).Where(t => t != null)!;
        }

        // Their number alone does not tell when one was unloaded and another loaded.
        private static int LoadedAssemblies()
        {
            int hash = 17;
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) hash = unchecked(hash * 31 + System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a));
            return hash;
        }

        private static Subtypes SubtypesOf(Type target)
        {
            int loaded = LoadedAssemblies();
            if (!SubtypeIndex.TryGetValue(target, out var subtypes) || subtypes.Assemblies != loaded)
                SubtypeIndex.Set(target, subtypes = new Subtypes(loaded, target, BuildSubtypeIndex(target)));
            return subtypes;
        }

        // ------------------------------------------------------------ "$type" of shown values (spec §6 "Results", §8)

        /// <summary>
        /// The <c>"$type"</c> that a literal for a place declared as <paramref name="declared"/> names <paramref name="type"/> by; null: such a
        /// place takes no literal of it (a type of the runtime's own libraries, of the host's objects, not public).
        /// </summary>
        internal static string? NameIn(RqlKernel kernel, Type type, Type declared)
        {
            if (!Nameable(kernel, type) || !declared.IsAssignableFrom(type)) return null;
            var model = kernel.Types;
            if (model.Info(type).Find("$type") != null) return null;
            if (declared == typeof(object)) return type.FullName is string full && NamedType(kernel, full) == type ? full : null;
            if (type.IsConstructedGenericType) return SubtypesOf(declared).Constructed(model, model.FriendlyNameOf(type)) is { Length: 1 } one && one[0] == type ? model.FriendlyNameOf(type) : null;
            var name = TypeModel.ShortName(type);
            return SubtypesOf(declared).Named(name).Count(t => !model.IsExcludedType(t)) == 1
                && (!(model.Info(declared).Discriminators?.Find(name) is Type author) || author == type) ? name : type.FullName;
        }

        private static bool Nameable(RqlKernel kernel, Type type) => type.IsVisible && !type.IsAbstract && !type.ContainsGenericParameters && !type.IsPointer && !type.IsByRef
            && type.Assembly != typeof(Construction).Assembly && !Construction.IsOfRuntime(type) && !Construction.IsResource(type) && !kernel.Types.IsExcludedType(type) && kernel.KindOf(type) != LiteralKind.Engine;

        // By full name: looked up once per name while the same assemblies are loaded. Only their own types, in the order they were loaded.
        private static readonly object FullNamesGate = new object();
        private static Dictionary<string, TypeRef[]> _fullNames = new Dictionary<string, TypeRef[]>(StringComparer.Ordinal);
        private static int _fullNamesOf;

        private static TypeRef[] FullNamed(string name)
        {
            int loaded = LoadedAssemblies();
            lock (FullNamesGate)
            {
                if (_fullNamesOf != loaded || _fullNames.Count >= 1024) (_fullNamesOf, _fullNames) = (loaded, new Dictionary<string, TypeRef[]>(StringComparer.Ordinal));
                if (_fullNames.TryGetValue(name, out var known)) return known;
            }
            var found = new List<TypeRef>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type? t;
                try { t = assembly.GetType(name, throwOnError: false); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { continue; } // no name of a type
                if (t != null) found.Add(new TypeRef(t));
            }
            var types = found.ToArray();
            lock (FullNamesGate) if (_fullNamesOf == loaded) _fullNames[name] = types;
            return types;
        }

        private static readonly char[] NoTypeName = { '[', ']', ',', '*', '&', '`' };

        /// <summary>The type an object literal for a place of any value names; null: the literal is a map.</summary>
        private static Type? NamedType(RqlKernel kernel, string name)
        {
            if (name.Length == 0 || name.Length > 500 || name.IndexOfAny(NoTypeName) >= 0) return null; // nothing that loads an assembly
            Type? found = null;
            foreach (var reference in FullNamed(name))
                // A plugin loaded again: the last copy, and none of a context that can be unloaded where there is another.
                if (reference.Type is Type t && Nameable(kernel, t) && (found == null || !Collectible.IsForeign(t) || Collectible.IsForeign(found))) found = t;
            return found != null && kernel.Types.Info(found) is { } info && (info.IsObject || info.IsStruct) ? found : null;
        }

        /// <summary>
        /// A literal where any value is taken: the maps and lists in it stay what they are, except that those which are references or name a
        /// type become that, and nothing in it may have failed. <paramref name="build"/> false: only references.
        /// </summary>
        private static bool TryAny(RqlKernel kernel, object? v, Type target, bool probe, bool build, object? outer, out object? result, out string why, out int depth)
        {
            result = v;
            why = "";
            depth = 0;
            if (v is Missing || v is Unknown || v is RqlError)
            {
                why = "value is " + V.Describe(v);
                return false;
            }
            if (!(v is ObjectValue) && !(v is List<object?>)) return true;
            return Any(kernel, v, target == typeof(object) ? null : target, probe, build, outer, new Dictionary<object, object?>(RefEq.Instance), ref result, ref why, ref depth);
        }

        // {$ref:Enemy#12} without quotes is how an object is shown: a map's own text has them, or it is no map.
        private static bool NotItsRef(RqlKernel kernel, ObjectValue literal, Type map, out string why)
        {
            why = "";
            if (!literal.TryGetValue("$ref", out var given) || given == null || given is string || given is RqlError || !kernel.Types.Info(given.GetType()).IsObject) return false;
            why = $"{{$ref: …}} is an object, not {TypeModel.FriendlyName(map)} (a map's own $ref is a text, in quotes)";
            return true;
        }

        private static bool Any(RqlKernel kernel, object v, Type? map, bool probe, bool build, object? outer, Dictionary<object, object?> done, ref object? result, ref string why, ref int depth, int nested = 0)
        {
            // Each part once: lists of the host's may hold themselves and each other.
            if (done.TryGetValue(v, out result)) return true;
            result = v;
            if (nested > RqlParser.MaxValueNesting) return true;
            done[v] = v;
            if (!Whole(ref result, ref why, ref depth)) return false;
            done[v] = result;
            return true;

            bool Whole(ref object? result, ref string why, ref int depth)
            {
                if (v is ObjectValue literal)
                {
                    if (map != null && NotItsRef(kernel, literal, map, out why)) return false;
                    object found = v;
                    switch (map != null ? false : Referenced(kernel, literal, typeof(object), null, out found, out why))
                    {
                        case null: return false;
                        case true: result = found; return true;
                    }
                    if (build && map == null && literal.TryGetValue("$type", out var named) && named is string name && NamedType(kernel, name) is Type type)
                    {
                        var made = new ObjectValue();
                        foreach (var kv in literal) if (kv.Key != "$type") made[kv.Key] = kv.Value;
                        return Convert(kernel, made, type, probe, outer, out result, out why, out depth); // adapters and converters first, as anywhere
                    }
                    ObjectValue? copy = null;
                    foreach (var kv in literal)
                    {
                        if (!Part(kv.Value, out var part, ref why, ref depth)) { why = $"'{kv.Key}': {why}"; return false; }
                        if (ReferenceEquals(part, kv.Value)) continue;
                        if (copy == null)
                        {
                            copy = new ObjectValue();
                            foreach (var all in literal) copy[all.Key] = all.Value;
                        }
                        copy[kv.Key] = part;
                    }
                    result = copy ?? v;
                    return true;
                }
                var list = (List<object?>)v;
                List<object?>? changed = null;
                for (int i = 0; i < list.Count; i++)
                {
                    if (!Part(list[i], out var part, ref why, ref depth)) { why = $"[{i}]: {why}"; return false; }
                    if (ReferenceEquals(part, list[i])) continue;
                    changed ??= new List<object?>(list);
                    changed[i] = part;
                }
                result = changed ?? v;
                return true;
            }

            bool Part(object? value, out object? part, ref string reason, ref int at)
            {
                part = value;
                if (value is Missing || value is Unknown || value is RqlError) { reason = "value is " + V.Describe(value); at = 1; return false; }
                if (!(value is ObjectValue) && !(value is List<object?>)) return true;
                if (Any(kernel, value, null, probe, build, outer, done, ref part, ref reason, ref at, nested + 1)) return true;
                at++;
                return false;
            }
        }

        // ------------------------------------------------------------ references (spec §7 "References as text")

        /// <summary>
        /// An object by what results show of it: its <c>$ref</c> as text, with its name or not, or a literal with that <c>$ref</c>. True: the value
        /// is that object; false: it is another value; null: it is a reference that names no object of use (<paramref name="why"/>).
        /// </summary>
        private static bool? Referenced(RqlKernel kernel, object v, Type target, JsonConversion? conversion, out object found, out string why)
        {
            why = "";
            found = v;
            var literal = v as ObjectValue;
            object? given = v;
            if (literal != null) { if (!literal.TryGetValue("$ref", out given)) return false; }
            else if (!(v is string { Length: > 2 } typed) || (typed.IndexOfAny(Parsing.ReferenceText.Marks) < 0 && typed.IndexOf("ref", StringComparison.Ordinal) < 0)) return false;
            if (!(Exec.Running is Exec x) || !ReferenceEquals(x.Types, kernel.Types)) return false;
            var info = kernel.Types.Info(target);
            bool any = target == typeof(object);
            if (any ? literal == null : !info.IsObject || info.IsReflection || info.IsContent) return false;
            // Its own code reads what it wrote (spec §13), except of the host's objects.
            bool adapted = info.CoerceAdapters.Length > 0;
            if (!any && ((conversion != null && info.IdentityAdapters.Length == 0) || (info.ReadConversion != null && !adapted && kernel.KindOf(target) != LiteralKind.Engine))) return false;
            if (literal != null ? info.FindKey("$ref") != null : !(info.HasHostIdentity || info.IdMember != null || adapted)) return false;
            try
            {
                if (given is string text)
                {
                    if (!(Parsing.ReferenceText.TypeOf(text) is string type))
                    {
                        if (literal != null && !any && (info.HasHostIdentity || adapted)) why = $"malformed reference '{text}' (expected Type#id or Type@handle)";
                        else if (literal == null && Written.IsMatch(text)) why = "a reference is written without quotes, not as text";
                        return why.Length > 0 ? (bool?)null : false;
                    }
                    bool named = Parsing.ReferenceText.TryParse(text, out _, out bool hasName) && hasName;
                    // "Enemy#2" may be a name as well, where no type is named so, and a map's data where any value is taken.
                    // Whether it must be one is not whether it is looked up as one: a literal is, with the query's budget.
                    bool sure = any ? IsReference(kernel, text, target) : literal != null || named || KnownType(kernel, type, target);
                    object? resolved = null;
                    string? error = null;
                    foreach (var form in Parsing.ReferenceText.Forms(text))
                        if ((resolved = sure || literal != null ? x.Engine.ResolveExactRef(form, out error, x) : x.Engine.FindUnsure(form, x)) != null) break;
                    if (resolved == null)
                    {
                        if (!sure) return false;
                        why = error ?? $"reference '{text}' does not resolve to a live object";
                        return null;
                    }
                    found = resolved;
                }
                else if (literal != null && (given is Missing || given is Unknown || given is RqlError))
                {
                    why = "value is " + V.Describe(given);
                    return null;
                }
                // As written without quotes, {$ref: Enemy#12}.
                else if (literal != null && given != null && kernel.Types.Info(given.GetType()).IsObject) found = given;
                else return false;
                if (!any && !target.IsInstanceOfType(found) && !adapted)
                {
                    why = $"{x.Engine.RefOf(found)} is no {info.ShortName}";
                    return null;
                }
                if (literal != null && Contradicts(kernel, x, literal, found) is string other)
                {
                    why = other;
                    return null;
                }
                return true;
            }
            catch (Exception ex) when (V.Host(ex)) { why = $"reading the reference failed: {ex.Message}"; return null; } // the host's lookup or a source
        }

        // ref("…") or {$ref: …} that was quoted once more.
        private static readonly System.Text.RegularExpressions.Regex Written =
            new System.Text.RegularExpressions.Regex(@"^\s*(ref\s*\(\s*[""'].*\)|\{\s*[""']?\$ref[""']?\s*:.*\})\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // The other keys beside a "$ref" are what the result showed of the object: one that says something else is no reference to it.
        private static string? Contradicts(RqlKernel kernel, Exec x, ObjectValue literal, object found)
        {
            var info = x.Types.Info(found.GetType());
            Encoder? encoder = null;
            foreach (var kv in literal)
            {
                if (kv.Key == "$ref" || (kv.Key == "name" && literal.Count == 2)) continue; // the name only says which it is
                if (kv.Key == "$type")
                {
                    if (kv.Value is string named && (info.IsA(named) || found.GetType().FullName == named)) continue;
                    return $"{x.Engine.RefOf(found)} is no {Compiler.ToText(kv.Value)}";
                }
                if (!TryAny(kernel, kv.Value, typeof(object), probe: false, build: false, null, out var part, out var why, out _)) return $"'{kv.Key}': {why}";
                var m = info.FindKey(kv.Key);
                if (m == null || !m.CanRead) return $"no member '{kv.Key}' on {info.ShortName} (a literal with $ref is that object)";
                object? now;
                try { now = m.Getter(found); }
                catch (Exception ex) when (V.Host(ex)) { return $"{kv.Key} of {x.Engine.RefOf(found)} cannot be read: {ex.Message}"; }
                if (!(encoder ??= new Encoder(x, RqlEngine.MaxPresentLevels)).Shows(m, now, part))
                    return $"{kv.Key} of {x.Engine.RefOf(found)} is another value now: a literal with $ref is that object and changes nothing of it (leave the key out; set changes it)";
            }
            return null;
        }

        /// <summary>Whether a text is a reference and no other text (spec §7 "References as text"): it has a name in parentheses, or a type of the host's is called so.</summary>
        internal static bool IsReference(RqlKernel kernel, string text, Type target)
        {
            bool strict = Parsing.ReferenceText.TryParse(text, out _, out bool named);
            if (target == typeof(object)) return strict && KnownType(kernel, Parsing.ReferenceText.TypeOf(text)!, target);
            return (strict && named) || (Parsing.ReferenceText.TypeOf(text) is string type && KnownType(kernel, type, target));
        }

        // A type the host's objects, or those of the target, may have.
        private static bool KnownType(RqlKernel kernel, string name, Type target)
        {
            var model = kernel.Types;
            bool Has(Type t) => SubtypesOf(t) is var known && (known.Named(name).Length > 0 || (model.TypeDisplayName != null && known.All.Any(s => model.NameOf(s) == name)));
            if (target != typeof(object) && !target.ContainsGenericParameters && (model.Info(target).ShortName == name || Has(target))) return true;
            foreach (var t in model.Adapters.Select(a => a.Target).Distinct())
                if (t != typeof(object) && !t.ContainsGenericParameters && model.Info(t).HasHostIdentity && Has(t)) return true;
            return false;
        }

        private static bool TryInstantiate(Type t, out object instance, out string why)
        {
            why = "";
            try { instance = Activator.CreateInstance(t)!; return true; }
            catch (TargetInvocationException ex)
            {
                instance = null!;
                why = $"the constructor of {TypeModel.FriendlyName(t)} failed: {(ex.InnerException ?? ex).Message}";
                return false;
            }
            catch (Exception ex) when (ex is MissingMethodException || ex is MemberAccessException
                                       || ex is NotSupportedException || ex is ArgumentException || ex is InvalidOperationException)
            {
                instance = null!;
                why = NotConstructible(t);
                return false;
            }
        }

        /// <summary>Whether no literal builds <paramref name="t"/> because the host excluded it (spec §4.5).</summary>
        private static bool Excluded(RqlKernel kernel, Type t, out string why)
        {
            why = "";
            if (!kernel.Types.Info(t).IsExcluded) return false;
            why = $"{TypeModel.FriendlyName(t)} is excluded by the host" + (kernel.RefusalHint(t) is string hint ? "; " + hint : "");
            return true;
        }

        private static string NotConstructible(Type t) =>
            $"cannot construct {TypeModel.FriendlyName(t)} (needs a public parameterless constructor, or an adapter that coerces literals)";

        /// <summary>What <see cref="TryInstantiate"/> needs, checked without constructing anything (probe mode).</summary>
        private static bool Instantiable(Type t, out string why)
        {
            why = "";
            if (t.IsValueType || t.GetConstructor(Type.EmptyTypes) != null) return true;
            why = NotConstructible(t);
            return false;
        }

        /// <summary>
        /// Build <paramref name="target"/> from an object literal: concrete type, construction, member assignment (spec §4.5).
        /// A <paramref name="probe"/> checks the same rules without constructing, assigning or validating anything.
        /// </summary>
        private static bool TryConstruct(RqlKernel kernel, ObjectValue literal, Type target, bool probe, object? outer, out object? result, out string why, out int depth)
        {
            var model = kernel.Types;
            result = null;
            why = "";
            depth = 0;
            var info = model.Info(target);
            if (info.IsMap)
            {
                var keyType = info.KeyType ?? typeof(string);
                var valueType = info.ElementType ?? typeof(object);
                var concreteMap = target.IsInterface || target.IsAbstract ? typeof(Dictionary<,>).MakeGenericType(keyType, valueType) : target;
                if (!target.IsAssignableFrom(concreteMap) || !typeof(IDictionary).IsAssignableFrom(concreteMap)) { why = "unsupported map type " + TypeModel.FriendlyName(target); return false; }
                if (Excluded(kernel, target, out why) || Excluded(kernel, concreteMap, out why)) return false;
                IDictionary? map = null;
                if (probe)
                {
                    if (!Instantiable(concreteMap, out why)) return false;
                }
                else
                {
                    if (!TryInstantiate(concreteMap, out var mapObj, out why)) return false;
                    map = (IDictionary)mapObj;
                }
                // A key's converter is run neither while a value is only checked nor before every overload without it was tried.
                bool converted = model.Info(keyType).ReadConversion != null && kernel.KindOf(keyType) != LiteralKind.Engine && !model.Info(keyType).IsExcluded;
                bool convert = converted && !probe && (kernel.Allowed == RqlKernel.Tier.All || keyType.IsEnum);
                if (literal.Count > 0 && (((V.TextExample(keyType) != null || V.IsWideNumber(keyType)) && !kernel.Allows(RqlKernel.Tier.Scalars))
                                          || (((converted && !keyType.IsEnum) || HasNoKeyText(model, keyType)) && !kernel.Allows(RqlKernel.Tier.All))))
                {
                    why = $"invalid key '{literal.Keys.First()}' for {TypeModel.FriendlyName(target)}";
                    depth = 1;
                    return false;
                }
                if (NotItsRef(kernel, literal, target, out why)) return false;
                var keys = new HashSet<object>(); // the literal's: the map may have entries of its own
                foreach (var kv in literal)
                {
                    if (!TryKey(kernel, kv.Key, keyType, out var key, probe, convert, outer) || (key == null && !probe))
                    {
                        if (converted && probe && kernel.Allows(RqlKernel.Tier.All)) key = kv.Key; // its converter may take it
                        else
                        {
                            if (!Excluded(kernel, keyType, out why)) why = $"invalid key '{kv.Key}' for {TypeModel.FriendlyName(target)}";
                            depth = 1;
                            return false;
                        }
                    }
                    if (!Convert(kernel, kv.Value, valueType, probe, outer, out var mv, out var w, out var d)) { why = $"'{kv.Key}': {w}"; depth = d + 1; return false; }
                    try
                    {
                        if (map != null && !keys.Add(key!)) { why = $"the key '{kv.Key}' is named twice"; depth = 1; return false; }
                        if (map != null) map[key!] = mv;
                    }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { why = $"'{kv.Key}': {ex.Message}"; return false; }
                }
                result = map;
                return true;
            }
            if ((info.Kind != TypeKind.Object && info.Kind != TypeKind.Struct) || info.InlineLength > 0) { why = $"an object literal cannot become {TypeModel.FriendlyName(target)}"; return false; }

            var concrete = target;
            var discriminators = info.Discriminators;
            // The author's name for "$type" (spec §13 "Serializer attributes").
            if (discriminators?.Key is string typeKey && literal.ContainsKey(typeKey) && !literal.ContainsKey("$type") && info.Find(typeKey) == null)
            {
                var named = new ObjectValue();
                foreach (var kv in literal) named[kv.Key == typeKey ? "$type" : kv.Key] = kv.Value;
                literal = named;
            }
            if (literal.TryGetValue("$type", out var typeName) && discriminators?.Find(Compiler.ToText(typeName)) is Type derived && !model.IsExcludedType(derived)) concrete = derived;
            else if (typeName != null || literal.ContainsKey("$type"))
            {
                if (!(typeName is string tn)) { why = "\"$type\" must be a type name string"; return false; }
                var subtypes = SubtypesOf(target);
                var found = subtypes.Named(tn).Where(t => !model.IsExcludedType(t)).ToArray();
                if (found.Length == 0) found = subtypes.Constructed(model, tn).Where(t => !model.IsExcludedType(t)).ToArray();
                // The host's display name of a type (spec §13) names it too.
                if (found.Length == 0 && model.TypeDisplayName != null)
                    found = subtypes.All.Where(t => !model.IsExcludedType(t) && model.NameOf(t) == tn).ToArray();
                if (found.Length == 0 && subtypes.Named(tn).Contains(target)) found = new[] { target }; // excluded: refused below
                if (found.Length == 0)
                {
                    why = $"no concrete type named '{tn}' derives from {TypeModel.FriendlyName(target)}" + Suggest.TypeNameHint(tn, SubtypeNames(model, subtypes, tn));
                    return false;
                }
                if (found.Length > 1) { why = $"'{tn}' is ambiguous: " + string.Join(", ", found.Select(t => t.FullName)); return false; }
                concrete = found[0];
            }
            if (Excluded(kernel, concrete, out why)) return false;
            // Engine objects are never built from literals (spec §4.5), abstract or not: only existing ones can be passed.
            var kind = kernel.KindOf(concrete);
            if (kind == LiteralKind.Engine)
            {
                why = $"{model.Info(concrete).ShortName} is an engine object and cannot be built from an object literal; {kernel.RefusalAdvice(concrete)}";
                return false;
            }
            if (concrete != target && model.Info(concrete).ReadConversion is JsonConversion conversion)
            {
                var given = new ObjectValue();
                foreach (var kv in literal) if (kv.Key != "$type") given[kv.Key] = kv.Value;
                return ReadJson(kernel, conversion, given, concrete, probe, out result, out why);
            }
            if (concrete.IsAbstract || concrete.IsInterface)
            {
                why = $"{TypeModel.FriendlyName(concrete)} is abstract; add \"$type\" to choose a concrete type";
                return false;
            }
            // An instanced subobject is built for the object that owns it (spec §4.5).
            if (kind == LiteralKind.Instanced && outer == null)
            {
                why = $"{model.Info(concrete).ShortName} is an instanced subobject: it is built only for the object that owns it (write it to a member of that object or pass it to a call)";
                return false;
            }
            object? instance = null;
            var ci = model.Info(concrete);
            // Only plain values: an instanced type's outer reaches factories, not constructors.
            bool byConstructor = kind == LiteralKind.Value && ByConstructor(ci, literal);
            byConstructor = byConstructor && kernel.Allows(RqlKernel.Tier.Scalars);
            // In a probe, whether a factory answers is not known: what its value can be assigned passes as for any factory type,
            // and so does what a constructor takes.
            bool factory = probe && kernel.HasFactory(concrete);
            if (probe)
            {
                if (factory) byConstructor &= !literal.Keys.All(k => k == "$type" || ci.FindKey(k)?.InLiterals == true);
                else if (!byConstructor && !Instantiable(concrete, out why)) return false;
            }
            else
            {
                try { instance = kernel.Create(concrete, outer); }
                catch (Exception ex) when (!(ex is OutOfMemoryException) && !(ex is RqlException))
                {
                    why = $"building {model.Info(concrete).ShortName} failed: {ex.Message}";
                    return false;
                }
                if (instance != null && !concrete.IsInstanceOfType(instance))
                    throw new InvalidOperationException($"the literal factory built {instance.GetType().Name}, not {concrete.Name}");
                if (instance != null) byConstructor = false;
                else if (!byConstructor && !TryInstantiate(concrete, out instance, out why)) return false;
            }
            ConstructorCandidate? constructor = null;
            int[]? slots = null; // per key of the literal: its constructor parameter, or -1 for an assigned member
            if (byConstructor)
            {
                if (!ChooseConstructor(kernel, ci, literal, out constructor, out slots, out why))
                {
                    if (!factory) { depth = 1; return false; }
                }
                else if (!ConstructBound(kernel, ci, literal, constructor!, slots!, probe, outer, out instance, out why, out depth)) return false;
            }
            // Values nested in an object literal belong to the object it builds; a struct passes its own outer on.
            var inner = ci.IsObject ? instance ?? ProbeOuter : outer;
            int k = -1;
            var assigned = new HashSet<MemberAccessor>();
            foreach (var kv in literal)
            {
                k++;
                if (kv.Key == "$type" || (slots != null && slots[k] >= 0)) continue;
                depth = 1;
                var m = ci.FindKey(kv.Key);
                if (m == null) { why = $"no member '{kv.Key}' on {ci.ShortName}"; return false; }
                if (!m.InLiterals) { why = NotInLiterals(m, ci); return false; }
                if (!assigned.Add(m)) { why = $"member '{m.Name}' is named twice"; return false; }
                // Building a value assigns members, so the host's per-member write policy applies as for `set`.
                if (kernel.WritePolicy != null) CheckWritePolicy(kernel, ci, m);
                if (!Convert(kernel, kv.Value, m.Type, probe, inner, out var mv, out var w, out var d, m.Conversion))
                {
                    why = $"'{m.Name}': {w}" + (kv.Value == null && w.StartsWith(NoNull(m.Type), StringComparison.Ordinal) && !w.Contains("leave the key out") ? " (leave the key out)" : "");
                    depth = d + 1;
                    return false;
                }
                if (probe) continue;
                if (m.Validate?.Invoke(instance!, mv) is string rejected) { why = $"'{m.Name}': {rejected}"; return false; }
                try { m.SetValue(instance!, mv); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { why = $"'{m.Name}': {ex.Message}"; return false; }
            }
            depth = 0;
            result = instance;
            return true;
        }

        private static string NotInLiterals(MemberAccessor m, TypeInfo info) => m.IgnoredBy != null
            ? $"member '{m.Name}' of {info.ShortName} is marked {m.IgnoredBy}: a literal cannot set it"
            : $"member '{m.Name}' of {info.ShortName} is read-only";

        private static void CheckWritePolicy(RqlKernel kernel, TypeInfo info, MemberAccessor member)
        {
            if (!kernel.WritePolicy!(info.Type, member))
                throw new RqlException("permission-denied", $"member '{member.Name}' of {info.ShortName} may not be written (denied by host policy)");
        }

        // ------------------------------------------------------------ constructors (spec §4.5 "Constructors")

        /// <summary>
        /// Whether a literal is built through a constructor with parameters: a type without a parameterless one, or a key that
        /// names a read-only member some public constructor takes.
        /// </summary>
        private static bool ByConstructor(TypeInfo info, ObjectValue literal)
        {
            if (!info.Parameterless) return info.Construction.ByConstructor;
            // Its other constructors are looked up only when a key needs one: such types are built as fast as ever.
            foreach (var key in literal.Keys)
                if (key != "$type" && info.FindKey(key) is MemberAccessor m && !m.InLiterals && info.Construction.Candidates.Any(c => c.Find(key, m) >= 0)) return true;
            return false;
        }

        /// <summary>
        /// The constructor a literal's keys choose, and the parameter each key is bound to (-1: an assigned member). Among the
        /// constructors that, with the writable members, take every key: the most keys bound, then the fewest parameters left
        /// without a value or default, then the fewest parameters; a tie is broken by which take the values, else refused.
        /// </summary>
        private static bool ChooseConstructor(RqlKernel kernel, TypeInfo info, ObjectValue literal, out ConstructorCandidate? chosen, out int[]? slots, out string why)
        {
            chosen = null;
            slots = null;
            why = "";
            var best = new List<(ConstructorCandidate c, int[] slots)>();
            (int bound, int missing, int count) bestRank = default;
            int fewest = int.MaxValue;
            ConstructorCandidate? nearest = null;
            string nearestKey = "";
            foreach (var c in info.Construction.Candidates)
            {
                var bound = new int[literal.Count];
                var named = new bool[c.Parameters.Length];
                int k = -1, known = 0, unknown = 0;
                string? failing = null;
                foreach (var key in literal.Keys)
                {
                    k++;
                    bound[k] = -1;
                    if (key == "$type") continue;
                    int p = c.FindKey(info, key, out var m);
                    if (p >= 0)
                    {
                        if (!named[p])
                        {
                            named[p] = true;
                            bound[k] = p;
                            known++;
                            continue;
                        }
                    }
                    else if (m != null && m.InLiterals) continue;
                    unknown++;
                    failing ??= key;
                }
                if (unknown > 0)
                {
                    // Reported when no constructor fits: the one that takes the most keys, the first of equals.
                    if (unknown < fewest) { fewest = unknown; nearest = c; nearestKey = failing!; }
                    continue;
                }
                var rank = (-known, Enumerable.Range(0, named.Length).Count(i => !named[i] && !c.Parameters[i].HasDefault), named.Length);
                int order = best.Count == 0 ? -1 : rank.CompareTo(bestRank);
                if (order > 0) continue;
                if (order < 0) best.Clear();
                bestRank = rank;
                best.Add((c, bound));
            }
            if (best.Count == 0)
            {
                var assigned = info.Members.Where(m => m.InLiterals).Select(m => m.Name).ToList();
                why = FailingKey(info, nearest!, nearestKey) + "; constructors: "+ Signatures(kernel.Types, info.Construction.Candidates) + (assigned.Count > 0 ? "; " + Suggest.MemberList(assigned) : "");
                return false;
            }
            if (best.Count > 1)
            {
                var values = literal.Values.ToList();
                List<(ConstructorCandidate c, int[] slots)> Taking() =>
                    best.Where(b => b.slots.Select((p, i) => p < 0 || MayTake(kernel, values[i], b.c.Parameters[p].Type)).All(ok => ok)).ToList();
                // As in overload resolution: the one that takes the values without the later conversions, else with them.
                var allowed = kernel.Allowed;
                var fit = new List<(ConstructorCandidate c, int[] slots)>();
                try
                {
                    for (kernel.Allowed = RqlKernel.Tier.Base; fit.Count == 0 && kernel.Allowed <= allowed; kernel.Allowed++) fit = Taking();
                }
                finally { kernel.Allowed = allowed; }
                if (fit.Count != 1)
                {
                    why = $"the keys fit {best.Count} constructors of {info.ShortName} equally well: {Signatures(kernel.Types, best.Select(b => b.c))}; name the parameters of one";
                    return false;
                }
                best = fit;
            }
            (chosen, slots) = best[0];
            return true;
        }

        private static string Signatures(TypeModel model, IEnumerable<ConstructorCandidate> candidates) =>
            string.Join(" | ", candidates.Select(c => c.Signature(model)));

        private static string FailingKey(TypeInfo info, ConstructorCandidate c, string key)
        {
            int p = c.FindKey(info, key, out var m);
            if (p >= 0) return $"parameter '{c.Parameters[p].Name}' is named twice";
            if (m != null) return NotInLiterals(m, info);
            var names = info.Construction.Candidates.SelectMany(x => x.Parameters).Where(x => x.Nameable).Select(x => x.Label)
                .Concat(info.Members.Where(x => x.InLiterals).Select(x => x.Name)).Distinct().ToList();
            var close = Suggest.Closest(key, names, 1);
            return $"no parameter or member '{key}' on {info.ShortName}" + (close.Count > 0 ? $" (did you mean '{close[0]}'?)" : "");
        }

        /// <summary>
        /// Breaks a tie of constructors by the values' own kinds only: a nested literal or list is not looked into (nested ties
        /// would multiply): it fits by the parameter type's kind.
        /// </summary>
        private static bool MayTake(RqlKernel kernel, object? value, Type type)
        {
            if (type.IsInstanceOfType(value)) return true;
            var of = value == null ? null : kernel.Types.Info(value.GetType());
            bool literal = value is ObjectValue;
            if (of == null || !(literal || of.IsList || of.IsMap)) return Convert(kernel, value, type, probe: true, null, out _, out _, out _);
            var info = kernel.Types.Info(Nullable.GetUnderlyingType(type) ?? type);
            return info.CoerceAdapters.Length > 0 || (literal ? info.IsObject || info.IsStruct || info.IsMap : info.IsList || info.IsMap);
        }

        /// <summary>
        /// Coerces the bound keys (policy first, as for an assigned member) and runs the constructor. Bound values are made
        /// before the object exists, so it is not their outer.
        /// </summary>
        private static bool ConstructBound(RqlKernel kernel, TypeInfo info, ObjectValue literal, ConstructorCandidate constructor, int[] slots, bool probe, object? outer,
            out object? instance, out string why, out int depth)
        {
            instance = null;
            why = "";
            depth = 1;
            var ps = constructor.Parameters;
            var args = Array.ConvertAll(ps, p => p.Default);
            int k = -1;
            foreach (var kv in literal)
            {
                int slot = slots[++k];
                if (slot < 0) continue;
                var p = ps[slot];
                if (kernel.WritePolicy != null) CheckWritePolicy(kernel, info, p.PolicyMember);
                if (!Convert(kernel, kv.Value, p.Type, probe, info.IsObject ? null : outer, out var v, out var w, out var d, p.Member?.Conversion)) { why = $"'{p.Label}': {w}"; depth = d + 1; return false; }
                args[slot] = v;
            }
            if (probe) { depth = 0; return true; }
            try { instance = constructor.Invoke(args); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                why = $"the constructor {constructor.Signature(kernel.Types)} failed: {ex.Message}";
                return false;
            }
            // A wrapped member's validation holds for what a constructor takes for it too, once there is an object to ask about.
            foreach (int i in slots)
            {
                if (i < 0 || !(ps[i].Member is { Validate: { } validate } m)) continue;
                // What the constructor made of a value of another type is asked of the object.
                var v = args[i];
                if (ps[i].Type != m.Type)
                {
                    bool read = m.CanRead;
                    try { v = read ? m.Getter(instance) : null; }
                    catch (Exception ex) when (!(ex is OutOfMemoryException)) { read = false; }
                    if (!read || (v == null && m.IsNeverNull)) { why = $"'{ps[i].Label}': its value cannot be read, so it cannot be checked"; return false; }
                }
                if (validate(instance, v) is string rejected) { why = $"'{ps[i].Label}': {rejected}"; return false; }
            }
            depth = 0;
            return true;
        }

        /// <summary>
        /// The names a misspelt "$type" is compared with (spec §4.5, §10): the short and display names of the indexed subtypes
        /// that are not excluded, and their full names when the name is qualified.
        /// </summary>
        private static List<string> SubtypeNames(TypeModel model, Subtypes subtypes, string name)
        {
            bool qualified = name.IndexOf('.') >= 0;
            var names = new List<string>();
            foreach (var t in subtypes.All)
            {
                if (model.IsExcludedType(t)) continue;
                names.Add(TypeModel.ShortName(t));
                if (model.TypeDisplayName != null) names.Add(model.NameOf(t));
                if (qualified && t.FullName != null) names.Add(t.FullName);
            }
            return names;
        }

        private static Dictionary<string, TypeRef[]> BuildSubtypeIndex(Type target)
        {
            var byName = new Dictionary<string, List<Type>>(StringComparer.Ordinal);
            void Add(string? key, Type t)
            {
                if (key == null) return;
                if (!byName.TryGetValue(key, out var list)) byName[key] = list = new List<Type>();
                if (!list.Contains(t)) list.Add(t);
            }
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (var t in TypeModel.LoadableTypes(asm))
                {
                    if (!t.IsVisible || t.IsAbstract || t.IsInterface || t.ContainsGenericParameters || !target.IsAssignableFrom(t)) continue;
                    Add(t.FullName, t);
                    Add(TypeModel.ShortName(t), t);
                }
            }
            // A full name is unique by construction, so it always resolves to exactly one type.
            return byName.ToDictionary(kv => kv.Key, kv => kv.Value.Select(t => new TypeRef(t)).ToArray(), StringComparer.Ordinal);
        }

        /// <summary>The one coercion pipeline (spec §8, §13): adapters, object literals, lists, scalars. Nested coercions reuse the kernel.</summary>
        /// <param name="outer">The object that will own the value (spec §4.5): instanced literals are built for it.</param>
        internal static bool TryTo(RqlKernel kernel, object? v, Type target, out object? result, out string why, object? outer = null) =>
            Convert(kernel, v, target, probe: false, outer, out result, out why, out _);

        /// <summary>
        /// As <see cref="TryTo"/> for a member with its own converter (null: none): what its type takes, as queries show the member, else what
        /// the converter reads, as results show it.
        /// </summary>
        internal static bool TryToMember(RqlKernel kernel, object? v, Type target, JsonConversion? conversion, out object? result, out string why, object? outer)
        {
            if (TryTo(kernel, v, target, out result, out why, outer)) return true;
            return conversion != null && v != null && Convert(kernel, v, target, probe: false, outer, out result, out why, out _, conversion);
        }

        /// <summary>
        /// Whether <paramref name="v"/> converts to <paramref name="target"/>, checked without side effects (overload resolution,
        /// spec §8): nothing is constructed, assigned or validated (member validators need the instance); adapters and the
        /// host's text coercion answer as usual. On failure <paramref name="depth"/> is how deep inside the value it failed
        /// (0: the value itself, 1: a member or element of it, …).
        /// </summary>
        internal static bool CanConvert(RqlKernel kernel, object? v, Type target, out string why, out int depth, object? outer = null) =>
            Convert(kernel, v, target, probe: true, outer, out _, out why, out depth);

        /// <summary>A coercion asked for by an adapter through the kernel: a probe when the adapter runs inside one.</summary>
        internal static bool Nested(RqlKernel kernel, object? v, Type target, out object? result, out string why, object? outer, bool probe) =>
            Convert(kernel, v, target, probe, outer, out result, out why, out _);

        // Keys of these types came from no text before: an overload that fits without them wins.
        private static bool HasNoKeyText(TypeModel model, Type keyType)
        {
            if (Nullable.GetUnderlyingType(keyType) != null) return true;
            var t = keyType;
            return t == typeof(bool) || t == typeof(char) || V.IsHalf(t) || (t != typeof(object) && !TypeModel.IsScalarType(t) && model.Info(t).ReadConversion == null);
        }

        /// <summary>
        /// A map's key from what names it (spec §3, §8): a scalar from its text or number; an object from its <c>$ref</c>; a value
        /// of another type from the text an adapter (or the host's text coercion) reads, or from its members as JSON.
        /// </summary>
        internal static bool TryKey(RqlKernel kernel, object? key, Type? keyType, out object? result, bool probe = false, bool convert = true, object? outer = null)
        {
            if (Compiler.TryCoerceKey(key, keyType, out result, kernel.Types, convert)) 
            {
                if (result == null || ReferenceEquals(result, key) || !kernel.Types.Info(keyType!).IsExcluded) return true;
                result = null; // only the host's own code makes one, also of a scalar
                return key is string own && Convert(kernel, own, Nullable.GetUnderlyingType(keyType!) ?? keyType!, probe, outer, out result, out _, out _);
            }
            result = null;
            if (!(key is string text) || TypeModel.IsScalarType(keyType!)) return false;
            var type = Nullable.GetUnderlyingType(keyType!) ?? keyType!;
            var info = kernel.Types.Info(type);
            if (info.ReadConversion != null && !info.IsExcluded) return false; // its converter decided
            if (Exec.Running is Exec x && TryReference(x, text, info, out result)) return true;
            if (Convert(kernel, text, type, probe, outer, out result, out _, out _)) return true;
            return Literal(text) is object literal && Convert(kernel, literal, type, probe, outer, out result, out _, out _);
        }

        /// <summary>
        /// The key of a map that a path names (spec §3), found without building anything: a scalar, an object by its <c>$ref</c>, what an
        /// adapter reads of the text, else the key that is shown as the text.
        /// </summary>
        internal static bool FindKey(Exec x, object map, TypeInfo info, object? key, out object? result)
        {
            if (Compiler.TryCoerceKey(key, info.KeyType, out result, x.Types))
            {
                // A time given with its offset is the same instant as a key in UTC.
                if (result is DateTime { Kind: DateTimeKind.Local } local && !Holds(map, info, local)) result = local.ToUniversalTime();
                return true;
            }
            result = null;
            if (!(key is string text) || TypeModel.IsScalarType(info.KeyType!)) return false;
            var type = Nullable.GetUnderlyingType(info.KeyType!) ?? info.KeyType!;
            var ki = x.Types.Info(type);
            if (ki.ReadConversion != null && !ki.IsExcluded) return false; // its converter decided
            // What the text means, if the map has it; else the key that is shown as it (a shortened display); else a new key.
            bool meant = TryReference(x, text, ki, out result)
                || (ki.CoerceAdapters.Length > 0 && Convert(x.Types.ReadKernel, text, type, probe: false, null, out result, out _, out _) && result != null);
            if (meant && Holds(map, info, result!)) return true;
            var encoder = new Encoder(x);
            foreach (MapEntry e in V.EnumerateMap(map, info)!)
            {
                x.ReadTick();
                if (e.Key == null || encoder.KeyText(e.Key) != text) continue;
                result = e.Key;
                return true;
            }
            if (!meant) result = null;
            return meant;
        }

        // The map's comparer and the key's equality are host code.
        internal static bool Holds(object map, TypeInfo info, object key)
        {
            try { return map is IDictionary d ? d.Contains(key) : V.EnumerateMap(map, info).Any(e => key.Equals(((MapEntry)e!).Key)); }
            catch (Exception ex) when (V.Host(ex)) { throw V.ReadFailed(map, ex); }
        }

        private static bool TryReference(Exec x, string text, TypeInfo type, out object? result)
        {
            result = type.IsObject && text.IndexOfAny(Parsing.ReferenceText.Marks) > 0 ? x.Engine.ResolveRef(text, out _, x) : null;
            if (type.Type.IsInstanceOfType(result)) return true;
            result = null;
            return false;
        }

        /// <summary>A key that is the JSON of a value's members, as a literal; null: it is none.</summary>
        private static object? Literal(string text)
        {
            if (text.Length < 2 || (text[0] != '{' && text[0] != '[')) return null;
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(text);
                return JsonForm.Literal(json.RootElement);
            }
            catch (System.Text.Json.JsonException) { return null; }
        }

        /// <summary>A literal as a JSON value, a text buffer or a memory (spec §8).</summary>
        private static bool ToContent(RqlKernel kernel, object? v, Type target, bool probe, object? outer, out object? result, out string why, out int depth)
        {
            result = null;
            depth = 0;
            why = "expected " + (Content.IsText(target) ? "a text" : kernel.Types.FriendlyNameOf(target));
            if (!kernel.Allows(RqlKernel.Tier.All)) return false;
            if (Content.IsText(target))
            {
                if (!V.IsString(v)) return false;
                if (!probe) result = Content.FromText(target, V.AsString(v!));
                return true;
            }
            if (Content.IsJson(target))
            {
                if (!JsonForm.TryOf(kernel.Types, v, probe, out var json, out var no)) { why = no; return false; }
                if (probe && json == null) return true; // a value whose converter decides
                result = Content.FromJson(target, json);
                return result != null;
            }
            if (!Convert(kernel, v, Content.ArrayOf(target), probe, outer, out var items, out why, out depth)) return false;
            if (probe || (result = Content.FromArray(target, (Array)items!)) != null) return true;
            why = $"{kernel.Types.FriendlyNameOf(target)} cannot be made on this runtime";
            return false;
        }

        /// <summary>An integer as <paramref name="target"/> by its exact value, never through a double.</summary>
        private static bool Integer(BigInteger v, Type target, out object? result, out string why)
        {
            why = "";
            if (V.TryInteger(v, target, out result)) return true;
            why = "out of range for " + TypeModel.FriendlyName(target);
            return false;
        }

        /// <summary>A literal with more digits than its double: whether it is a value of a decimal or an integer type; null: its double says it.</summary>
        internal static bool? FromDigits(string digits, Type target, out object? result, out string why)
        {
            result = null;
            why = "";
            if (target == typeof(decimal))
            {
                if (!decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var m)) { why = "out of range for decimal"; return false; }
                result = m;
                return true;
            }
            if (target == typeof(double) || target == typeof(float) || V.IsHalf(target)) return null;
            if (V.TryDigits(digits, NumberStyles.Float, out var n)) return Integer(n, target, out result, out why);
            why = "expected an integer";
            return false;
        }

        [ThreadStatic] private static int _lists;

        /// <summary>Stands for the object a probed literal would build (nothing is constructed), so its nested values have an outer.</summary>
        private static readonly object ProbeOuter = new object();

        /// <summary>
        /// A literal through the converter of its type or member (spec §13 "Serializer attributes"), which is the author's code: a
        /// probe does not run it, and overload resolution asks for it only when nothing else fits.
        /// </summary>
        private static bool ReadJson(RqlKernel kernel, JsonConversion conversion, object? v, Type target, bool probe, out object? result, out string why, bool nullable = false)
        {
            result = null;
            if ((probe || !target.IsEnum) && !kernel.Allows(RqlKernel.Tier.All))
            {
                why = "expected " + TypeModel.FriendlyName(target);
                return false;
            }
            if (probe) return JsonForm.TryOf(kernel.Types, v, true, out _, out why);
            if (!conversion.TryRead(kernel.Types, v, target, nullable, out result, out why)) return false;
            // It may make one of a derived type.
            if (result == null || !Excluded(kernel, result.GetType(), out why)) return true;
            result = null;
            return false;
        }

        /// <summary>What an enum takes whose converter writes other texts than its names; null: its names.</summary>
        private static string? EnumTexts(TypeModel model, Type type) =>
            model.Info(type).EnumTexts is { } texts && !texts.SequenceEqual(EnumNames.Names(type)) ? "expected one of " + string.Join(", ", texts) : null;

        /// <summary>
        /// A number without an entry is a value of its enum as well (spec §8), which results show as that number, where no converter
        /// decides what numbers mean; an overload or constructor that takes it without this wins.
        /// </summary>
        private static bool Unnamed(RqlKernel kernel) => kernel.Allows(RqlKernel.Tier.All);

        // A number its converter read and would write as a number too, as results show it.
        private static bool WrittenAsNumber(JsonConversion conversion, TypeModel model, object value)
        {
            try { return conversion.Write(model, value).ValueKind == System.Text.Json.JsonValueKind.Number; }
            catch (RqlException) { return false; }
        }

        private static bool IsLiteral(object? v) => v is string || v is bool || v is double || v is ObjectValue || v is List<object?> || ((v is long || v is ulong) && V.Exact(v) != null);

        /// <summary>The first answer of the target type's adapters.</summary>
        private static AdapterOutcome ByAdapters(RqlKernel kernel, object? v, Type target, bool probe, object? outer, out object? result, out string why)
        {
            why = "";
            foreach (var ad in kernel.Types.Info(target).CoerceAdapters)
            {
                // An adapter that asks the kernel for its own target type (to reuse the default behaviour) is skipped.
                if (!RqlKernel.Enter(ad, target, RqlKernel.OpCoerce)) continue;
                AdapterOutcome outcome;
                string? reason;
                var (ambient, ambientProbe) = (RqlKernel.AmbientOuter, RqlKernel.AmbientProbe);
                // The adapter's nested kernel coercions build for the same owner, and inside a probe they only check (spec §8).
                (RqlKernel.AmbientOuter, RqlKernel.AmbientProbe) = (outer, probe);
                try { outcome = ad.TryCoerce(v, target, kernel, out result, out reason); }
                finally { RqlKernel.Exit(); (RqlKernel.AmbientOuter, RqlKernel.AmbientProbe) = (ambient, ambientProbe); }
                if (outcome == AdapterOutcome.NotHandled) continue;
                if (outcome == AdapterOutcome.Failed) why = reason ?? "rejected by " + ad.Name;
                else if (result != null && !target.IsInstanceOfType(result))
                    throw new InvalidOperationException($"adapter {ad.Name} coerced to {result.GetType().Name}, not {target.Name}");
                return outcome;
            }
            result = null;
            return AdapterOutcome.NotHandled;
        }

        private static string NoNull(Type target) => "null is not allowed for " + TypeModel.FriendlyName(target);

        // A value given to a host (RqlEngine.TryEvaluateValue) that names what is gone is stale, not null: null is another value.
        private static bool RefusesDead(RqlKernel kernel, object v, out string why)
        {
            why = "";
            if (!(Exec.Running is { RefusesDead: true } x) || !ReferenceEquals(x.Types, kernel.Types)) return false;
            why = x.DeadText(v);
            return true;
        }

        /// <param name="conversion">The converter of the member the value is for; null: that of the target type, if any.</param>
        private static bool Convert(RqlKernel kernel, object? v, Type target, bool probe, object? outer, out object? result, out string why, out int depth, JsonConversion? conversion = null)
        {
            var model = kernel.Types;
            why = "";
            result = null;
            depth = 0;
            if (v is Missing || v is Unknown || v is RqlError) { why = "value is " + V.Describe(v); return false; }
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) { why = "the value is nested too deep for the stack of this thread"; return false; }
            if (v != null && model.IsDead(v))
            {
                if (RefusesDead(kernel, v, out why)) return false;
                v = null; // a destroyed object reached through a host's function or variable is null, as where it is read
            }
            var under = Nullable.GetUnderlyingType(target);
            if (v == null)
            {
                if (!target.IsValueType || under != null) return true;
                // Null is a value of JSON, and of a struct whose converter takes it.
                bool excluded = model.Info(target).IsExcluded;
                if (Content.IsJson(target) && !excluded) return ToContent(kernel, null, target, probe, outer, out result, out why, out depth);
                conversion ??= model.Info(target).ReadConversion;
                if (conversion != null && !target.IsEnum && !excluded) return ReadJson(kernel, conversion, null, target, probe, out result, out why);
                why = NoNull(target);
                // A type of its adapter may have a null (an engine's variant); one that is not asked for null, or fails at it, has none.
                if ((model.Caps & AdapterCaps.Coerce) == 0 || model.Info(target).CoerceAdapters.Length == 0 || !kernel.Allows(RqlKernel.Tier.All)) return false;
                try
                {
                    switch (ByAdapters(kernel, null, target, probe, outer, out result, out var refused))
                    {
                        case AdapterOutcome.Ok when result != null: return true;
                        case AdapterOutcome.Failed when refused.Length > 0: why += ": " + refused; break;
                    }
                }
                catch (Exception ex) when (V.Host(ex)) { }
                result = null;
                return false;
            }
            if (under != null) target = under;
            switch (Referenced(kernel, v, target, IsLiteral(v) ? conversion : null, out var referenced, out var unresolved))
            {
                case null:
                    why = unresolved;
                    return false;
                case true:
                    v = referenced;
                    if (model.IsDead(v)) return RefusesDead(kernel, v, out why) ? false : Convert(kernel, null, target, probe, outer, out result, out why, out depth);
                    conversion = null;
                    break;
            }
            if ((v is ObjectValue || v is List<object?>) && conversion == null && target.IsInstanceOfType(v)) return TryAny(kernel, v, target, probe, build: true, outer, out result, out why, out depth);
            // A literal for a member with its own converter is its JSON form, also where it happens to be of the member's type.
            if ((conversion == null || !IsLiteral(v)) && (target == typeof(object) || target.IsInstanceOfType(v))) { result = RqlKernel.Unread(v, target); return true; }

            if ((model.Caps & AdapterCaps.Coerce) != 0)
                switch (ByAdapters(kernel, v, target, probe, outer, out result, out var reason))
                {
                    case AdapterOutcome.Ok: return true;
                    case AdapterOutcome.Failed:
                        why = reason;
                        return false;
                }

            // The host's text form for struct / object types no adapter handled (spec §8).
            if (kernel.TextCoercion != null && V.IsString(v) && target != typeof(string) && !target.IsEnum && !target.IsPrimitive
                && !V.IsNumericType(target) && (target.IsValueType || model.Info(target).Kind == TypeKind.Object))
            {
                object? parsed;
                try { parsed = kernel.TextCoercion(target, V.AsString(v)); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { why = ex.Message; return false; }
                if (parsed != null)
                {
                    if (!target.IsInstanceOfType(parsed))
                        throw new InvalidOperationException($"the host's text coercion returned {parsed.GetType().Name}, not {target.Name}");
                    result = parsed;
                    return true;
                }
            }

            if (conversion == null || model.Info(target).IdentityAdapters.Length > 0) conversion = model.Info(target).ReadConversion;
            // Only the host's own code above makes a value of an excluded type (spec §4.5); the "$type" of a literal may name another one.
            if ((conversion != null || !(v is ObjectValue) || Content.Is(target)) && Excluded(kernel, target, out why)) return false;
            if (conversion != null && kernel.KindOf(target) != LiteralKind.Engine)
            {
                bool read = ReadJson(kernel, conversion, v, target, probe, out result, out why, under != null);
                if (read && result == null && !probe) return true; // a converter of T? made null
                if (!target.IsEnum || (probe && read)) return read;
                if (read && (EnumNames.IsDefined(target, result!) || EnumNames.IsFlags(target) || (WrittenAsNumber(conversion, model, result!) && Unnamed(kernel)))) return true;
                result = null;
                // The text or number it writes an entry as, given another way ("1" as 1), then an entry's name.
                if (!probe && Compiler.ScalarKey(v) is string written && model.Info(target).EntriesByText is { } entries && entries.TryGetValue(written, out result)) return true;
                result = null;
            }
            if (Content.Is(target)) return ToContent(kernel, v, target, probe, outer, out result, out why, out depth);
            if (v is ObjectValue literal) return TryConstruct(kernel, literal, target, probe, outer, out result, out why, out depth);

            if (target.IsEnum)
            {
                if (v is string s)
                {
                    // Enum name resolution (spec §8): exact, qualified, case-insensitive, entry prefix; ambiguity refused.
                    if (EnumNames.Resolve(target, s, model.AliasesOf(target), out var parsed, out var refused) != EnumNames.Outcome.Found)
                    {
                        why = EnumTexts(model, target) ?? refused!;
                        return false;
                    }
                    if (EnumNames.IsDefined(target, parsed!) || EnumNames.IsFlags(target) || (conversion == null && Unnamed(kernel))) { result = parsed; return true; }
                    why = EnumTexts(model, target) ?? EnumNames.Expected(target);
                    return false;
                }
                if (PlanCodec.DigitsOf(v) is string written && FromDigits(written, target, out _, out _) == false) { why = EnumTexts(model, target) ?? EnumNames.Expected(target); return false; }
                if (V.Integer(v) is BigInteger n && V.TryInteger(n, target, out var number) && (EnumNames.IsDefined(target, number!) || (conversion == null && Unnamed(kernel))))
                {
                    result = number;
                    return true;
                }
                why = EnumTexts(model, target) ?? EnumNames.Expected(target);
                return false;
            }

            if (V.IsNumericType(target))
            {
                if (target == typeof(decimal) && v is decimal) { result = v; return true; }
                if (PlanCodec.DigitsOf(v) is string digits && FromDigits(digits, target, out result, out why) is bool exactly) return exactly;
                if (!V.TryNumber(v, out var d)) { why = "expected a number"; return false; }
                if (V.Exact(v) is BigInteger exact) return Integer(exact, target, out result, out why);
                var code = Type.GetTypeCode(target);
                if (V.IsIntegral(target) && (Math.Floor(d) != d || V.IsFraction(v))) { why = "expected an integer"; return false; }
                try
                {
                    result = code == TypeCode.Single ? float.IsInfinity((float)d) && !double.IsInfinity(d) ? throw new OverflowException() : (float)d : System.Convert.ChangeType(d, target, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (OverflowException) { why = "out of range for " + TypeModel.FriendlyName(target); return false; }
            }

            // Forms that were no value of these types before: an overload or constructor that takes the value as it is wins.
            bool text = V.IsString(v) && V.TextExample(target) != null;
            if ((text || V.IsWideNumber(target)) && !kernel.Allows(RqlKernel.Tier.Scalars))
            {
                why = $"expected {TypeModel.FriendlyName(target)}";
                return false;
            }
            if (V.IsWideNumber(target))
            {
                if (V.IsString(v) && V.TryDigits(V.AsString(v), NumberStyles.AllowLeadingSign, out var parsed) && !V.IsHalf(target))
                    return Integer(parsed, target, out result, out why);
                if (PlanCodec.DigitsOf(v) is string digits && FromDigits(digits, target, out result, out why) is bool exactly) return exactly;
                if (!V.TryNumber(v, out var d)) { why = V.IsHalf(target) ? "expected a number" : "expected an integer (or its digits as text)"; return false; }
                if (V.IsHalf(target))
                {
                    try { result = V.ToHalf(d); return true; }
                    catch (OverflowException) { why = "out of range for " + TypeModel.FriendlyName(target); return false; }
                }
                if (V.Integer(v) is BigInteger whole) return Integer(whole, target, out result, out why);
                why = "expected an integer";
                return false;
            }

            if (target == typeof(string))
            {
                if (V.IsString(v)) { result = V.AsString(v); return true; }
                why = "expected a string";
                return false;
            }
            if (target == typeof(char) && v is string cs && cs.Length == 1) { result = cs[0]; return true; }
            if (target == typeof(bool)) { why = "expected true or false"; return false; }
            if (text)
            {
                if (V.TryText(V.AsString(v), target, out result)) return true;
                why = $"expected {TypeModel.FriendlyName(target)} as text, e.g. \"{V.TextExample(target)}\"";
                return false;
            }

            // A list literal or computed list, or any other value RQL reads as a list (a host array, another member's list),
            // converts element by element to a list or array target (spec §8).
            if (model.Info(target).IsList && model.Info(v.GetType()).IsList)
            {
                var info = TypeModel.Get(target);
                var elem = info.ElementType ?? typeof(object);
                var items = new List<object?>();
                // Lists of the host's may hold themselves, and each other many times.
                if (_lists > RqlParser.MaxValueNesting) { why = $"lists nested deeper than {RqlParser.MaxValueNesting} levels"; return false; }
                _lists++;
                try
                {
                    foreach (var el in RqlKernel.Elements(v))
                    {
                        Exec.Running?.ReadTick();
                        if (!Convert(kernel, model.Live(el), elem, probe, outer, out var ce, out var w, out var d)) { why = $"[{items.Count}]: " + w; depth = d + 1; return false; }
                        items.Add(ce);
                    }
                }
                finally { _lists--; }
                if (info.InlineLength > 0)
                {
                    if (items.Count != info.InlineLength) { why = $"expected {info.InlineLength} elements, got {items.Count}"; return false; }
                    if (probe) return true;
                    InlineArrays.Write(result = InlineArrays.Make(target), items.ToArray());
                    return true;
                }
                if (probe && target.IsArray) return true;
                var concrete = target.IsInterface ? typeof(List<>).MakeGenericType(elem) : target;
                if (!target.IsAssignableFrom(concrete)) { why = "unsupported collection type"; return false; }
                if (concrete != target && Excluded(kernel, concrete, out why)) return false;
                if (probe)
                {
                    if (!Instantiable(concrete, out why)) return false;
                    if (concrete.GetMethod("Add", new[] { elem }) == null) { why = "collection has no Add"; return false; }
                    return true;
                }
                if (target.IsArray && target.GetArrayRank() > 1)
                {
                    result = V.FromRows(target, items);
                    if (result == null) why = "the rows differ in length";
                    return result != null;
                }
                if (target.IsArray)
                {
                    var arr = Array.CreateInstance(elem, items.Count);
                    for (int i = 0; i < items.Count; i++) arr.SetValue(items[i], i);
                    result = arr;
                    return true;
                }
                if (!TryInstantiate(concrete, out var inst, out why)) return false;
                var add = concrete.GetMethod("Add", new[] { elem });
                if (add == null) { why = "collection has no Add"; return false; }
                if (concrete.IsValueType && add.ReturnType == concrete) { why = $"{TypeModel.FriendlyName(concrete)} is immutable"; return false; }
                try
                {
                    foreach (var it in items)
                    {
                        // An Add that returns another collection (an immutable one's) did not change this one.
                        var added = add.Invoke(inst, new[] { it });
                        if (ReferenceEquals(added, inst) || ReferenceEquals(added, it) || !concrete.IsInstanceOfType(added)) continue;
                        why = $"{TypeModel.FriendlyName(concrete)} is immutable";
                        return false;
                    }
                }
                catch (TargetInvocationException ex)
                {
                    why = $"adding to {TypeModel.FriendlyName(concrete)} failed: {(ex.InnerException ?? ex).Message}";
                    return false;
                }
                result = inst;
                return true;
            }
            why = $"expected {TypeModel.FriendlyName(target)}";
            return false;
        }
    }
}
