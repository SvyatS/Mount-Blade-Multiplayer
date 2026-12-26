using System.Collections.Generic;
using System.Linq;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// Host side: which state the bytes of the general channel go to, for all clients together.
    /// Three kinds of entries: a changed member, the contents of a container (by its owner's type), and
    /// objects sent whole because they are new to the client.
    /// </summary>
    internal sealed class TrafficStats
    {
        private struct Entry
        {
            public long Bytes;
            public int Count;
        }

        // Keys are pairs of existing objects, so counting creates no strings.
        private readonly Dictionary<(object What, object Detail), Entry> _entries = new Dictionary<(object, object), Entry>();

        public void Add(object what, object detail, int bytes)
        {
            _entries.TryGetValue((what, detail), out Entry entry);
            entry.Bytes += bytes;
            entry.Count++;
            _entries[(what, detail)] = entry;
        }

        /// <summary>The largest entries since the last call.</summary>
        public string TakeTop(int count, double seconds)
        {
            long total = _entries.Values.Sum(e => e.Bytes);
            string top = string.Join(", ", _entries.OrderByDescending(e => e.Value.Bytes).Take(count).Select(e =>
                $"{Name(e.Key.What)}{(e.Key.Detail == null ? "" : " " + Name(e.Key.Detail))} {100.0 * e.Value.Bytes / System.Math.Max(1, total):F0}% ({e.Value.Bytes / 1024.0:F0} KB, {e.Value.Count})"));
            _entries.Clear();
            return $"{total / 1024.0 / seconds:F1} KB/s in the last {seconds:F0} s: {top}";
        }

        private static string Name(object key)
        {
            if (!(key is System.Type type)) return key.ToString();
            if (type.IsArray) return Name(type.GetElementType()) + "[]";
            return type.IsGenericType ? $"{type.Name.Split('`')[0]}<{string.Join(",", type.GetGenericArguments().Select(Name))}>" : type.Name;
        }
    }
}
