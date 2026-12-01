using System;
using System.Collections.Generic;

// PlanetFreeze fork 0.9.3: mass balance (steady-state) test of measuring windows. No game types.
namespace PlanetFreeze
{
    public sealed partial class FreezeCore
    {
        /// <summary>
        /// Item id of each production-statistics index of this factory (FactoryProductionStat.productPool[i].itemId), set by
        /// the game glue while measuring (indices are only ever appended, so one table serves every window). Null: the
        /// frozen core's <see cref="StatItems"/> is used; both null = no statistics known, the balance test passes.
        /// </summary>
        public int[] StatItemIds;
        /// <summary>Items our PlanetMiner fork reported mined in this factory (shared with its FactoryManager; null = none).</summary>
        public HashSet<int> MinedItems;
        /// <summary>The last balance test (at freeze time once frozen): worst item, "" = every item within tolerance or nothing to test.</summary>
        public string BalanceWorst = "";
        /// <summary>The last balance test passed (at freeze time once frozen: diagnostic for freezes by the normal rule).</summary>
        public bool BalanceOk = true;

        /// <summary>
        /// Items that do not balance even in a steady state, so they are left out of the test:
        ///  1210 warpers: a belt / sorter puts them straight into the station's warper count (WindowRecord.Warp, not a slot), the
        ///       ships use them in the transport step, and their consumption is excluded from the measured statistics;
        ///  11901..11903: the Dyson statistics ids (sail, SP, CP; excluded registers, never station items);
        ///  what PlanetMiner mined: it fills the towers in the transport window (not in ItemTotals) and its registration is
        ///       subtracted from Prod (TakeMined); in theory that cancels, but with slow measuring (StatDivisor N) and at window
        ///       edges it need not, and mined ore is a source, never the one-way drain this test is for.
        /// Ore of vein collectors (advanced mining machines) is NOT exempt: the miner registers it as produced in the factory
        /// step (MinerComponent.InternalUpdate) and UpdateVeinCollection moves it into slot 0 in the transport step, recorded
        /// as WindowRecord.Mineral, which is added to the tower flow below.
        /// Everything else registers what it makes / uses (game code checked: assemblers, labs, fractionators, generators'
        /// fuel and catalysts, ray receivers, spray coaters, energy exchangers (full / empty accumulators), miners).
        /// </summary>
        public bool BalanceExempt(int item) =>
            item <= 0 || item == 1210 || item == 11901 || item == 11902 || item == 11903 || (MinedItems != null && MinedItems.Contains(item));

        /// <summary>
        /// Steady state of the windows <paramref name="w"/>: per item, accumulation A = taken from the towers + produced - consumed
        /// (taken = -ItemTotals - vein-collector mineral; produced / consumed = the measured statistics, leaving out what the fork
        /// excludes: sail / rocket registers, warper consumption, PlanetMiner's own registrations) summed over the windows is
        /// what piled up inside the factory (belts, buffers, boxes) or vanished / appeared unregistered. Steady: for every
        /// non-exempt item |A| &lt;= FreezeBalanceAbsPerMin x (window minutes) x windows + FreezeBalanceRelTol x max(|taken|, |produced|, |consumed|).
        /// An item without a statistics index has produced = consumed = 0. Sets <see cref="BalanceWorst"/>; <paramref name="why"/>
        /// = the worst item when the test fails.
        /// </summary>
        public bool WindowsBalanced(IList<WindowRecord> w, out string why)
        {
            why = "";
            int[] map = StatItemIds ?? StatItems;
            if (map == null || w == null || w.Count == 0) { BalanceWorst = ""; BalanceOk = true; return true; }
            var taken = new Dictionary<int, long>();
            var prod = new Dictionary<int, long>();
            var cons = new Dictionary<int, long>();
            var l = Layout;
            foreach (var r in w)
            {
                if (r.ItemTotals != null)
                    foreach (var kv in r.ItemTotals) { taken.TryGetValue(kv.Key, out long v); taken[kv.Key] = v - kv.Value; }
                if (r.Mineral != null)
                    for (int s = 0; s < l.SlotCount; s++)
                    {
                        int so = l.SlotStation[s];
                        if (l.StoreIndex[s] != 0 || !l.VeinCollector[so] || so >= r.Mineral.Length || r.Mineral[so] == 0) continue;
                        taken.TryGetValue(l.ItemId[s], out long v); taken[l.ItemId[s]] = v - r.Mineral[so];
                    }
                int len = Math.Min(Math.Min(map.Length, r.StatLength), Math.Min(r.Prod.Length, r.Cons.Length));
                for (int i = 1; i < len; i++)
                {
                    int id = map[i];
                    if (id <= 0 || (r.Prod[i] == 0 && r.Cons[i] == 0)) continue;
                    prod.TryGetValue(id, out long p); prod[id] = p + r.Prod[i];
                    cons.TryGetValue(id, out long c); cons[id] = c + r.Cons[i];
                }
            }
            var items = new HashSet<int>(taken.Keys);
            items.UnionWith(prod.Keys);
            double abs = Opt.BalanceAbsPerMin * Window / 3600.0 * w.Count;
            double worstRatio = -1;
            string worst = "";
            foreach (int item in items)
            {
                if (BalanceExempt(item)) continue;
                taken.TryGetValue(item, out long t); prod.TryGetValue(item, out long p); cons.TryGetValue(item, out long c);
                long a = t + p - c;
                double tol = abs + Opt.BalanceRelTol * Math.Max(Math.Abs(t), Math.Max(Math.Abs(p), Math.Abs(c)));
                double ratio = tol > 0 ? Math.Abs(a) / tol : (a == 0 ? 0 : double.PositiveInfinity);
                if (ratio <= worstRatio || (a == 0 && t == 0 && p == 0 && c == 0)) continue;
                worstRatio = ratio;
                worst = $"item {item} {(t >= 0 ? "left towers " + t : "entered towers " + (-t))}, consumed {c}, produced {p} (piled up {a}, tolerance {tol:0})";
            }
            BalanceWorst = worst;
            BalanceOk = worstRatio <= 1;
            if (!BalanceOk) why = worst;
            return BalanceOk;
        }
    }
}
