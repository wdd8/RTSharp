using System.Net;

namespace RTSharp.Shared.Abstractions
{
    public class Peer
    {
        [Flags]
        public enum PEER_FLAGS : uint
        {
            /// <summary>
            /// We're interested and the peer unchoked us
            /// </summary>
            DOWNLOADING = 1 << 0,
            /// <summary>
            /// We're interested, but the peer is choking us
            /// </summary>
            INTERESTED_CHOKED = 1 << 1,
            /// <summary>
            /// The peer is interested and we unchoked it
            /// </summary>
            UPLOADING = 1 << 2,
            /// <summary>
            /// The peer is interested, but we're choking it
            /// </summary>
            PEER_INTERESTED_CHOKED = 1 << 3,
            /// <summary>
            /// The peer unchoked us, but we're not interested
            /// </summary>
            UNINTERESTED_UNCHOKED = 1 << 4,
            /// <summary>
            /// We unchoked the peer, but it's not interested
            /// </summary>
            PEER_UNINTERESTED_UNCHOKED = 1 << 5,
            OPTIMISTIC_UNCHOKE = 1 << 6,
            SNUBBED = 1 << 7,
            INCOMING = 1 << 8,
            FROM_DHT = 1 << 9,
            FROM_PEX = 1 << 10,
            FROM_LSD = 1 << 11,
            /// <summary>
            /// Traffic is encrypted
            /// </summary>
            ENCRYPTED = 1 << 12,
            /// <summary>
            /// Only the handshake is encrypted
            /// </summary>
            OBFUSCATED = 1 << 13,
            UTP = 1 << 14,
            /// <summary>
            /// NAT hole punching
            /// </summary>
            HOLEPUNCH = 1 << 15,
            /// <summary>
            /// Peer matched preferred peer filter
            /// </summary>
            PREFERRED = 1 << 16,
            /// <summary>
            /// Peer matched unwanted peer filter
            /// </summary>
            UNWANTED = 1 << 17,
            Max = 1 << 18
        }

        /// <summary>
        /// Data provider specific peer ID
        /// </summary>
        public required object PeerId { get; set; }

        /// <summary>
        /// Peer IP address and port
        /// </summary>
        public required IPEndPoint IPPort { get; set; }

        /// <summary>
        /// Peer client
        /// </summary>
        public required string Client { get; set; }

        /// <summary>
        /// Peer flags
        /// </summary>
        public PEER_FLAGS Flags { get; set; }

        /// <summary>
        /// Done percentage
        /// </summary>
        public float Done { get; set; }

        /// <summary>
        /// Downloaded bytes from peer
        /// </summary>
        public ulong Downloaded { get; set; }

        /// <summary>
        /// Uploaded bytes to peer
        /// </summary>
        public ulong Uploaded { get; set; }

        /// <summary>
        /// Download speed from peer
        /// </summary>
        public ulong DLSpeed { get; set; }

        /// <summary>
        /// Upload speed to peer
        /// </summary>
        public ulong UPSpeed { get; set; }

        /// <summary>
        /// Estimated peers' download speed
        /// </summary>
        public ulong PeerDLSpeed { get; set; }
    }
}
