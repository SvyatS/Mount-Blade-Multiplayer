using System;
using System.Collections.Generic;

namespace MbMultiplayer.Core.Replication
{
    /// <summary>Host's current state of one party (already quantized).</summary>
    public struct PartyState
    {
        public uint PartyId;
        public ushort X, Y;
        public bool Active;

        /// <summary>Near the client's party (or otherwise important to it): updated at full rate.</summary>
        public bool Relevant;
    }

    /// <summary>
    /// Decides, per client and tick, which parties to send. Loss-tolerant without acknowledgements:
    /// entries are absolute and every party is re-sent periodically even if unchanged.
    ///
    ///   relevant parties: on change every tick, refresh every <see cref="RelevantRefresh"/>
    ///   other parties:    on change at most every <see cref="FarChangeInterval"/>, refresh every <see cref="FarRefresh"/>
    /// </summary>
    public sealed class SnapshotPlanner
    {
        public double RelevantRefresh = 1.0;
        public double FarChangeInterval = 2.0;
        public double FarRefresh = 6.0;

        /// <summary>
        /// Payload budget per packet. LiteNetLib refuses unreliable packets above its current MTU
        /// payload (1023 bytes before MTU discovery), and unreliable packets are never fragmented.
        /// </summary>
        public int MaxPacketBytes = 1000;

        /// <summary>Per-client memory of what was last sent.</summary>
        public sealed class ClientView
        {
            internal readonly Dictionary<uint, Sent> LastSent = new Dictionary<uint, Sent>();
            internal ushort NextSeq = 1;

            /// <summary>Cumulative statistics, for logs.</summary>
            public long PacketsSent, BytesSent, EntriesSent;

            public void Forget(uint partyId) => LastSent.Remove(partyId);
        }

        internal struct Sent
        {
            public ushort X, Y;
            public bool Active;
            public double Time;
        }

        /// <summary>
        /// Plans this tick's packets for one client. Always returns at least one packet, so the
        /// client's clock keeps advancing even when nothing moves.
        /// </summary>
        public List<PartySnapshot> Plan(ClientView view, IReadOnlyList<PartyState> parties, double now, long campaignTicks, byte timeMode)
        {
            var packets = new List<PartySnapshot>();
            PartySnapshot current = NewPacket(view, campaignTicks, timeMode);
            int currentBytes = PartySnapshot.HeaderBytes;
            packets.Add(current);

            for (int i = 0; i < parties.Count; i++)
            {
                PartyState p = parties[i];
                if (!ShouldSend(view, p, now)) continue;

                var entry = new PartyEntry { PartyId = p.PartyId, X = p.X, Y = p.Y, Active = p.Active };
                int size = PartySnapshot.EntryBytes(entry);
                if (currentBytes + size > MaxPacketBytes)
                {
                    current = NewPacket(view, campaignTicks, timeMode);
                    currentBytes = PartySnapshot.HeaderBytes;
                    packets.Add(current);
                }
                current.Entries.Add(entry);
                currentBytes += size;
                view.LastSent[p.PartyId] = new Sent { X = p.X, Y = p.Y, Active = p.Active, Time = now };
            }

            foreach (PartySnapshot packet in packets)
            {
                view.PacketsSent++;
                view.EntriesSent += packet.Entries.Count;
            }
            return packets;
        }

        private bool ShouldSend(ClientView view, in PartyState p, double now)
        {
            if (!view.LastSent.TryGetValue(p.PartyId, out Sent last)) return true;

            bool changed = last.X != p.X || last.Y != p.Y || last.Active != p.Active;
            double age = now - last.Time;
            if (p.Relevant)
            {
                return changed || age >= RelevantRefresh;
            }
            return (changed && age >= FarChangeInterval) || age >= FarRefresh;
        }

        private static PartySnapshot NewPacket(ClientView view, long campaignTicks, byte timeMode) => new PartySnapshot
        {
            Seq = view.NextSeq++,
            CampaignTicks = campaignTicks,
            TimeMode = timeMode,
        };
    }
}
