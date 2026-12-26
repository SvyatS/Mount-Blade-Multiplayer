using System.Linq;
using MbMultiplayer.Core.Protocol;

namespace MbMultiplayer.Core.Session
{
    /// <summary>What must match between host and client for a session to work.</summary>
    public sealed class VersionInfo
    {
        /// <summary>Bump on any incompatible wire-format change.</summary>
        public const int CurrentProtocol = 10;

        public int ProtocolVersion = CurrentProtocol;
        public string ModVersion = "";
        public string GameVersion = "";

        /// <summary>Active module ids with versions, e.g. "Native v1.4.8", in load order.</summary>
        public string[] Modules = new string[0];

        /// <summary>Returns null when compatible, otherwise the reason the client must be rejected.</summary>
        public Reject CheckClient(Hello hello)
        {
            if (hello.ProtocolVersion != ProtocolVersion)
            {
                return new Reject { Reason = RejectReason.ProtocolMismatch, Details = $"host {ProtocolVersion}, client {hello.ProtocolVersion}" };
            }
            if (hello.ModVersion != ModVersion)
            {
                return new Reject { Reason = RejectReason.ModVersionMismatch, Details = $"host {ModVersion}, client {hello.ModVersion}" };
            }
            if (hello.GameVersion != GameVersion)
            {
                return new Reject { Reason = RejectReason.GameVersionMismatch, Details = $"host {GameVersion}, client {hello.GameVersion}" };
            }
            if (!hello.Modules.SequenceEqual(Modules))
            {
                string missing = string.Join(", ", Modules.Except(hello.Modules));
                string extra = string.Join(", ", hello.Modules.Except(Modules));
                return new Reject { Reason = RejectReason.ModuleMismatch, Details = $"missing: [{missing}], extra: [{extra}]" };
            }
            return null;
        }
    }
}
