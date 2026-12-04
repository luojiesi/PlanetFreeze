using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

// PlanetFreeze 1.2.0: the game-independent part of frozen launchers (EM-rail ejectors, vertical launching silos).
// Measured: sails per swarm orbit and rockets per window (WindowRecord.Sails / Rockets). Frozen: the averaged launches are
// handed out every tick with the exact integer carry (Carry), sails per orbit and rockets; rockets only while the sphere
// has something to build (a target), otherwise they wait in a small bank and the factory wakes after NoTargetWakeTicks.
// The game glue (FreezeLaunch.cs) puts the sails into the swarm and builds the structure points.
namespace PlanetFreeze
{
    public sealed partial class FreezeCore
    {
        /// <summary>Per swarm orbit id: sails launched over the K windows (null = no sails); carry per orbit.</summary>
        public long[] NumSails, AccSails;
        /// <summary>Rockets launched over the K windows; carry.</summary>
        public long NumRockets, AccRockets;
        /// <summary>Rockets due while the sphere had no target (launched as soon as it has one again).</summary>
        public long RocketBank;
        /// <summary>Consecutive frozen ticks with rockets due and no target.</summary>
        public int NoTargetRun;
        /// <summary>Frozen with rockets due and no target this many ticks: Dyson wake (the silos would stand still).</summary>
        public const int NoTargetWakeTicks = 60;

        /// <summary>The frozen factory replays launches.</summary>
        public bool HasLaunches => NumSails != null || NumRockets > 0;

        /// <summary>Freeze(): sums of the K windows' launches.</summary>
        void FreezeLaunches()
        {
            NumSails = null; AccSails = null; NumRockets = 0; AccRockets = 0; RocketBank = 0; NoTargetRun = 0;
            int len = 0;
            foreach (var r in Recent) if (r.Sails != null) len = Math.Max(len, r.Sails.Length);
            if (len > 0)
            {
                var num = new long[len];
                bool any = false;
                foreach (var r in Recent) if (r.Sails != null) for (int o = 1; o < r.Sails.Length; o++) { num[o] += r.Sails[o]; any |= r.Sails[o] != 0; }
                if (any) { NumSails = num; AccSails = new long[len]; }
            }
            foreach (var r in Recent) NumRockets += r.Rockets;
        }

        /// <summary>This tick's sails per orbit (exact carry: over M ticks trunc(M x num / den) per orbit). <paramref name="due"/> has NumSails.Length entries.</summary>
        public void SailStep(long[] due)
        {
            if (NumSails == null) return;
            for (int o = 1; o < NumSails.Length; o++) due[o] = NumSails[o] != 0 ? Carry(ref AccSails[o], NumSails[o], Den) : 0;
        }

        /// <summary>
        /// This tick's rockets. With a target: the carried amount plus what waited in the bank. Without: it waits in the bank,
        /// and after <see cref="NoTargetWakeTicks"/> such ticks in a row <paramref name="wake"/> is set.
        /// </summary>
        public long RocketStep(bool hasTarget, out bool wake)
        {
            wake = false;
            if (NumRockets <= 0) return 0;
            long q = Carry(ref AccRockets, NumRockets, Den);
            if (hasTarget)
            {
                long n = q + RocketBank;
                RocketBank = 0; NoTargetRun = 0;
                return n;
            }
            RocketBank += q;
            if (++NoTargetRun >= NoTargetWakeTicks) wake = true;
            return 0;
        }

        public double SailsPerMinute(int orbit) => NumSails != null && orbit > 0 && orbit < NumSails.Length && Den > 0 ? NumSails[orbit] * 3600.0 / Den : 0;
        public double AllSailsPerMinute()
        {
            if (NumSails == null || Den <= 0) return 0;
            long s = 0; foreach (long v in NumSails) s += v;
            return s * 3600.0 / Den;
        }
        public double RocketsPerMinute => Den > 0 ? NumRockets * 3600.0 / Den : 0;

        /// <summary>"sails 1234.5/min (orbit 1 600, orbit 2 634.5), rockets 120/min" of the frozen rates.</summary>
        public string LaunchText()
        {
            if (!HasLaunches) return "";
            var sb = new StringBuilder();
            var inv = CultureInfo.InvariantCulture;
            if (NumSails != null)
            {
                sb.Append("sails ").Append(AllSailsPerMinute().ToString("0.#", inv)).Append("/min (");
                bool first = true;
                for (int o = 1; o < NumSails.Length; o++)
                    if (NumSails[o] != 0) { if (!first) sb.Append(", "); first = false; sb.Append("orbit ").Append(o).Append(' ').Append(SailsPerMinute(o).ToString("0.#", inv)); }
                sb.Append(')');
            }
            if (NumRockets > 0)
            {
                if (sb.Length > 0) sb.Append(", ");
                sb.Append("rockets ").Append(RocketsPerMinute.ToString("0.#", inv)).Append("/min");
                if (RocketBank > 0 || NoTargetRun > 0) sb.Append($" (waiting {RocketBank}, no target for {NoTargetRun} ticks)");
            }
            return sb.ToString();
        }

        /// <summary>Launches of windows a minute (measuring diagnostics): "sails 1234/min (orbit 1 600), rockets 12/min".</summary>
        public static string WindowLaunchText(IList<WindowRecord> w, long ticks)
        {
            if (w == null || w.Count == 0 || ticks <= 0) return "";
            var sails = new SortedDictionary<int, long>(); long rk = 0, all = 0;
            foreach (var r in w)
            {
                rk += r.Rockets;
                if (r.Sails != null) for (int o = 1; o < r.Sails.Length; o++) if (r.Sails[o] != 0) { sails.TryGetValue(o, out long v); sails[o] = v + r.Sails[o]; all += r.Sails[o]; }
            }
            if (all == 0 && rk == 0) return "";
            var inv = CultureInfo.InvariantCulture;
            var parts = new List<string>();
            foreach (var kv in sails) parts.Add("orbit " + kv.Key + " " + (kv.Value * 3600.0 / ticks).ToString("0.#", inv));
            string s = all != 0 ? "sails " + (all * 3600.0 / ticks).ToString("0.#", inv) + "/min (" + string.Join(", ", parts.ToArray()) + ")" : "";
            if (rk != 0) s += (s.Length > 0 ? ", " : "") + "rockets " + (rk * 3600.0 / ticks).ToString("0.#", inv) + "/min";
            return s;
        }
    }
}
