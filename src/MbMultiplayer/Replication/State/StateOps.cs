using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace MbMultiplayer.Replication.State
{
    /// <summary>Operation codes of a state batch payload.</summary>
    internal static class StateOps
    {
        public const byte End = 0;
        public const byte CreateObject = 1;     // varuint id, SaveId, MBObjectBase only: string StringId, uint MBGUID
        public const byte CreateContainer = 2;  // varuint id, SaveId, varuint arrayLength
        public const byte SetMembers = 3;       // varuint id, varuint count, (varuint memberIndex, value)*
        public const byte SetContainer = 4;     // varuint id, contents
        public const byte SetElements = 6;      // varuint id, varuint count, (array: varuint index | dictionary: key, value)*
        public const byte SetBehavior = 5;      // string behavior id, byte flags, varuint count, (string key, record)*
    }

    /// <summary>Identity comparison: game types may override Equals.</summary>
    internal sealed class ReferenceComparer : IEqualityComparer<object>
    {
        public static readonly ReferenceComparer Instance = new ReferenceComparer();

        public new bool Equals(object x, object y) => ReferenceEquals(x, y);

        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
