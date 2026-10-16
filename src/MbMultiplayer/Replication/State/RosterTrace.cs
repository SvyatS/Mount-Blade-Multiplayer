using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.Core;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host diagnostics for the D14-class roster error (a client's roster count larger than its filled
    /// elements): every write of a roster or of its element array to a client is recorded with the
    /// path that wrote it, the frame and what it held. When the client reports the error, the host
    /// logs that roster's history.
    /// </summary>
    internal static class RosterTrace
    {
        private const int Depth = 16;
        private const int MaxDumps = 40;

        /// <summary>MBMP_ROSTER_TRACE=1 (host) turns the recording on.</summary>
        public static readonly bool Enabled = System.Environment.GetEnvironmentVariable("MBMP_ROSTER_TRACE") == "1";

        /// <summary>Which replicator path is writing (set around each call site).</summary>
        public static string Path = "?";

        public static int Frame;

        private static readonly FieldInfo TroopData = typeof(TroopRoster).GetField("data", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ItemData = typeof(ItemRoster).GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly Dictionary<object, Queue<string>> History = new Dictionary<object, Queue<string>>(ReferenceComparer.Instance);
        private static readonly Dictionary<object, object> RosterOfArray = new Dictionary<object, object>(ReferenceComparer.Instance);
        private static int _dumps;

        public static string Swap(string path)
        {
            string old = Path;
            Path = path;
            return old;
        }

        private static object DataOf(object roster) =>
            roster is TroopRoster ? TroopData.GetValue(roster) : roster is ItemRoster ? ItemData.GetValue(roster) : null;

        private static int CountOf(object roster) => roster is TroopRoster t ? t.Count : roster is ItemRoster i ? i.Count : -1;

        private static int Filled(object array)
        {
            if (array is TroopRosterElement[] troops) return troops.Count(e => e.Character != null);
            if (array is ItemRosterElement[] items) return items.Count(e => e.EquipmentElement.Item != null);
            return -1;
        }

        private static string Id(object o) => o == null ? "null" : "@" + RuntimeHelpers.GetHashCode(o).ToString("X");

        private static void Add(object roster, string entry)
        {
            if (!History.TryGetValue(roster, out Queue<string> q)) History[roster] = q = new Queue<string>();
            q.Enqueue($"f{Frame} {Path}: {entry}");
            while (q.Count > Depth) q.Dequeue();
        }

        public static void OnWriteObject(object obj, int clientId)
        {
            if (!Enabled || (!(obj is TroopRoster) && !(obj is ItemRoster))) return;
            object data = DataOf(obj);
            if (data != null) RosterOfArray[data] = obj;
            Add(obj, $"roster #{clientId} count {CountOf(obj)}, data {Id(data)} len {(data as System.Array)?.Length} filled {Filled(data)}");
        }

        public static void OnWriteContainer(object container, int clientId)
        {
            if (!Enabled || !RosterOfArray.TryGetValue(container, out object roster)) return;
            bool current = ReferenceEquals(DataOf(roster), container);
            Add(roster, $"array #{clientId} {Id(container)} len {((System.Array)container).Length} filled {Filled(container)}" +
                        $"{(current ? "" : " (not the roster's data any more)")}; roster count now {CountOf(roster)}");
        }

        /// <summary>Logs the history of the roster this object or array belongs to.</summary>
        public static void Dump(object item, MasterTracker master)
        {
            if (!Enabled) return;
            object roster = item is TroopRoster || item is ItemRoster ? item : RosterOfArray.TryGetValue(item, out object r) ? r : null;
            if (!Enabled || roster == null || _dumps >= MaxDumps) return;
            _dumps++;
            object data = DataOf(roster);
            ModLog.Info($"[RosterTrace] f{Frame} {roster.GetType().Name} {Id(roster)} now: count {CountOf(roster)}, data {Id(data)} len {(data as System.Array)?.Length} " +
                        $"filled {Filled(data)}, object clean {master.IsObjectClean(roster)}, array clean {(data != null && master.IsContainerClean(data))}");
            if (History.TryGetValue(roster, out Queue<string> q))
            {
                foreach (string line in q) ModLog.Info("[RosterTrace]   " + line);
            }
            else
            {
                ModLog.Info("[RosterTrace]   no writes recorded");
            }
        }
    }
}
