using System.Collections.Generic;

namespace MbMultiplayer.Replication.State
{
    /// <summary>
    /// The state the desync check compares: every swept, non-volatile member of an object (volatile
    /// members are eventually consistent by design), and full container contents. References are
    /// hashed through the caller's numbering, so host and client get equal hashes for equal state.
    /// </summary>
    internal static class StateHash
    {
        public const ulong UnknownReference = 0xFFFF_FFFF_FFFF_FFF1UL;

        public static ulong Object(object obj, IRefHasher refs)
        {
            ClassInfo info = ClassInfo.For(obj.GetType());
            if (info.IsWholeTypeExcluded) return 0;
            ulong h = Fnv.Offset;
            for (int i = 0; i < info.Members.Length; i++)
            {
                if (!info.IsChecked(i)) continue;
                h = Fnv.Mix(h, info.Members[i].Codec.Hash(info.Members[i].Get(obj), refs));
            }
            return h;
        }

        public static ulong Container(object container, IRefHasher refs) =>
            ContainerInfo.For(container.GetType()).Hash(container, refs);

        public static ulong Combine(ulong blockHash, ulong itemHash) => Fnv.Mix(blockHash, itemHash);

        /// <summary>Per-member hashes and value previews (non-checked members get hash 0), for detail.</summary>
        public static void ObjectDetail(object obj, IRefHasher refs, out ulong[] hashes, out string[] previews, out string[] names)
        {
            ClassInfo info = ClassInfo.For(obj.GetType());
            int n = info.Members.Length;
            hashes = new ulong[n];
            previews = new string[n];
            names = new string[n];
            for (int i = 0; i < n; i++)
            {
                names[i] = info.Members[i].Name;
                if (info.IsWholeTypeExcluded || !info.IsChecked(i)) continue;
                object value = info.Members[i].Get(obj);
                hashes[i] = info.Members[i].Codec.Hash(value, refs);
                previews[i] = Preview(value);
            }
        }

        /// <summary>Per-element hashes (dictionary: key and value combined) and previews.</summary>
        public static void ContainerDetail(object container, IRefHasher refs, out ulong[] hashes, out string[] previews)
        {
            var texts = new List<string>();
            if (container is System.Collections.IDictionary dictionary)
            {
                foreach (System.Collections.DictionaryEntry e in dictionary) texts.Add(Preview(e.Key) + "=" + Preview(e.Value));
            }
            else
            {
                foreach (object item in (System.Collections.IEnumerable)container) texts.Add(Preview(item));
            }
            hashes = ContainerInfo.For(container.GetType()).ElementHashes(container, refs).ToArray();
            previews = texts.ToArray();
        }

        public static string Preview(object value)
        {
            string s;
            try
            {
                s = value == null ? "null"
                    : value is TaleWorlds.ObjectSystem.MBObjectBase mb ? mb.GetType().Name + ":" + mb.StringId
                    : value is TaleWorlds.Core.EquipmentElement slot && slot.Item == null ? "empty slot" // its ToString throws
                    : value.ToString();
            }
            catch
            {
                s = value.GetType().Name + "(?)";
            }
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }
    }
}
