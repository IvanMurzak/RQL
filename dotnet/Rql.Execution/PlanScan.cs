using System;
using System.Collections.Generic;
using System.Linq;

namespace Rql.Execution
{
    /// <summary>Static plan analysis used for execution-time optimizations.</summary>
    internal static class PlanScan
    {
        public static bool UsesMeta(QueryPlan plan, string meta) =>
            AllExprs(plan).Any(e => UsesSegment(e, s => s.Kind == SegmentKind.Meta && s.Name == meta));

        /// <summary>
        /// Whether a stage after <paramref name="stage"/> names a member <paramref name="name"/> (case-insensitive), e.g. the
        /// <c>items</c> of group rows (spec §5).
        /// </summary>
        public static bool UsesMemberAfter(QueryPlan plan, Stage stage, string name)
        {
            int at = -1;
            for (int i = 0; i < plan.Stages.Count; i++) if (ReferenceEquals(plan.Stages[i], stage)) { at = i; break; }
            return plan.Stages.Skip(at + 1).SelectMany(StageExprs)
                .Any(e => UsesSegment(e, s => s.Kind == SegmentKind.Member && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>The names by which a plan may read what its last stage gets, its source's own excepted; true: there may be any other.</summary>
        public static bool StreamNames(QueryPlan plan, out HashSet<string> names)
        {
            var found = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool any = plan.Stages.Any(s => s is RecurseStage { Via: null });
            var from = plan.Stages.Where(s => s is SelectStage || s is GroupByStage || s is RecurseStage || s is GenericStage || s is ExprStage { Op: "get" }).SelectMany(StageExprs);
            foreach (var e in from) Add(e, 0);
            Add(plan.Source, plan.Source is PathExpr { On: null } ? 1 : 0);
            return any;

            void Add(Expr e, int skip)
            {
                switch (e)
                {
                    case PathExpr p:
                        foreach (var s in p.Segments.Skip(skip))
                            if (s.Kind == SegmentKind.Member) found.Add(s.Name!);
                            else if (s.Kind == SegmentKind.Key && s.Key is string key) found.Add(key);
                        if (p.On != null) Add(p.On, 0);
                        break;
                    case OpExpr o: any |= o.Op == "index"; foreach (var a in o.Args) Add(a, 0); break;
                    case CallExpr c: foreach (var a in c.Args) Add(a, 0); if (c.On != null) Add(c.On, 0); break;
                    case ListExpr l: foreach (var i in l.Items) Add(i, 0); break;
                    case ObjectExpr m: foreach (var kv in m.Entries) Add(kv.Value, 0); break;
                }
            }
        }

        private static bool UsesSegment(Expr e, Func<Segment, bool> test) => e switch
        {
            PathExpr p => p.Segments.Any(test) || (p.On != null && UsesSegment(p.On, test)),
            OpExpr o => o.Args.Any(a => UsesSegment(a, test)),
            CallExpr c => c.Args.Any(a => UsesSegment(a, test)) || (c.On != null && UsesSegment(c.On, test)),
            ListExpr l => l.Items.Any(a => UsesSegment(a, test)),
            ObjectExpr o => o.Entries.Any(kv => UsesSegment(kv.Value, test)),
            _ => false,
        };

        public static IEnumerable<Expr> AllExprs(QueryPlan plan) => new[] { plan.Source }.Concat(plan.Stages.SelectMany(StageExprs));

        private static IEnumerable<Expr> StageExprs(Stage st)
        {
            switch (st)
            {
                case WhereStage w: yield return w.Pred; break;
                case SelectStage s: foreach (var f in s.Fields) yield return f.Expr; break;
                case GroupByStage g: foreach (var k in g.Keys) yield return k.Expr; break;
                case SortStage s: foreach (var k in s.Keys) yield return k.Expr; break;
                case ExprStage e when e.Expr != null: yield return e.Expr; break;
                case RecurseStage r when r.Via != null: foreach (var v in r.Via) yield return v; break;
                case SetStage s: foreach (var a in s.Assignments) { yield return a.Target; yield return a.Value; } break;
                case CallStage c: if (c.On != null) yield return c.On; foreach (var a in c.Args) yield return a; break;
                case GenericStage g: foreach (var a in g.Args.Concat(g.Named.Values)) yield return a; break;
            }
        }
    }
}
