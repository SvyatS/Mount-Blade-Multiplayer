using LiteNetLib.Utils;
using MbMultiplayer.Core.Protocol;
using System.Collections.Generic;
using System.Linq;

namespace MbMultiplayer.Core.Commands
{
    /// <summary>What the player chose for one hero of their clan.</summary>
    public sealed class HeroDevelopment
    {
        public string HeroId = "";

        /// <summary>Perks in the order they were chosen.</summary>
        public List<string> Perks = new List<string>();

        /// <summary>Attribute id → points added.</summary>
        public Dictionary<string, int> Attributes = new Dictionary<string, int>();

        /// <summary>Skill id → focus points added.</summary>
        public Dictionary<string, int> Focus = new Dictionary<string, int>();

        public bool IsEmpty => Perks.Count == 0 && Attributes.Count == 0 && Focus.Count == 0;

        public int AttributePoints => Attributes.Values.Sum();

        public int FocusPoints => Focus.Values.Sum();

        public override string ToString() => $"{HeroId}: {Perks.Count} perks, {AttributePoints} attribute and {FocusPoints} focus points";
    }

    /// <summary>
    /// Client → host (reliable, ordered): perks, attributes and focus points chosen in the character
    /// screen (M2.6c), for any heroes of the player's clan. The host checks and applies them; a
    /// <see cref="CommandResult"/> answers.
    /// </summary>
    public sealed class DevelopmentCommand : IMessage
    {
        public const int MaxHeroes = 256;
        public const int MaxEntries = 1024;
        public const int MaxPoints = 1000;

        public MessageType Type => MessageType.DevelopmentCommand;

        public uint Sequence;
        public List<HeroDevelopment> Heroes = new List<HeroDevelopment>();

        public void Write(NetDataWriter w)
        {
            w.PutVarUInt(Sequence);
            w.PutVarUInt((uint)Heroes.Count);
            foreach (HeroDevelopment hero in Heroes)
            {
                w.Put(hero.HeroId);
                w.PutVarUInt((uint)hero.Perks.Count);
                foreach (string perk in hero.Perks) w.Put(perk);
                WritePoints(w, hero.Attributes);
                WritePoints(w, hero.Focus);
            }
        }

        public void Read(NetDataReader r)
        {
            Sequence = r.GetVarUInt();
            uint heroes = ReadCount(r, MaxHeroes, "heroes");
            Heroes = new List<HeroDevelopment>((int)heroes);
            for (int i = 0; i < heroes; i++)
            {
                var hero = new HeroDevelopment { HeroId = r.GetString() };
                uint perks = ReadCount(r, MaxEntries, "perks");
                for (int p = 0; p < perks; p++) hero.Perks.Add(r.GetString());
                hero.Attributes = ReadPoints(r);
                hero.Focus = ReadPoints(r);
                Heroes.Add(hero);
            }
        }

        private static void WritePoints(NetDataWriter w, Dictionary<string, int> points)
        {
            w.PutVarUInt((uint)points.Count);
            foreach (KeyValuePair<string, int> p in points)
            {
                w.Put(p.Key);
                w.PutVarUInt((uint)p.Value);
            }
        }

        private static Dictionary<string, int> ReadPoints(NetDataReader r)
        {
            uint count = ReadCount(r, MaxEntries, "entries");
            var points = new Dictionary<string, int>((int)count);
            for (int i = 0; i < count; i++)
            {
                string id = r.GetString();
                uint value = r.GetVarUInt();
                // Zero or huge numbers never come from the screen; a repeated id would hide points from the checks.
                if (value == 0 || value > MaxPoints) throw new ProtocolException($"{value} points for {id}");
                if (points.ContainsKey(id)) throw new ProtocolException($"{id} listed twice");
                points[id] = (int)value;
            }
            return points;
        }

        private static uint ReadCount(NetDataReader r, uint max, string what)
        {
            uint count = r.GetVarUInt();
            if (count > max) throw new ProtocolException($"{count} {what} in one development command");
            return count;
        }

        public override string ToString() => $"#{Sequence} {string.Join("; ", Heroes)}";
    }
}
