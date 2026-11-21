using System;
using System.Net;

using Avalonia.Media;

using CommunityToolkit.Mvvm.ComponentModel;

using RTSharp.Shared.Utils;
using static RTSharp.Shared.Abstractions.Peer;

namespace RTSharp.Models
{
    public partial class Peer : ObservableObject
    {
        /// <summary>
        /// Icon representing <see cref="Origin"/>
        /// </summary>
        [ObservableProperty]
        public partial IImage? Icon { get; set; }

        [ObservableProperty]
        public partial string? Origin { get; set; }

        /// <summary>
        /// Torrent the peer is connected for
        /// </summary>
        public required Torrent Torrent { get; init; }

        /// <summary>
        /// Peer IP:Port
        /// </summary>
        public required IPEndPoint IPPort { get; init; }
        public string IPPortDisplay => IPPort.ToString();

        /// <summary>
        /// Peer client
        /// </summary>
        public required string Client { get; init; }

        /// <summary>
        /// Peer flags as chars
        /// </summary>
        [ObservableProperty]
        public partial string Flags { get; set; }

        /// <summary>
        /// One description line per flag in <see cref="Flags"/>
        /// </summary>
        [ObservableProperty]
        public partial string? FlagsDescription { get; set; }
        private PEER_FLAGS FlagsInternal { get; set; }

        /// <summary>
        /// Done percentage
        /// </summary>
        [ObservableProperty]
        public partial float Done { get; set; }

        /// <summary>
        /// Downloaded bytes from peer
        /// </summary>
        [ObservableProperty]
        public partial ulong Downloaded { get; set; }

        /// <summary>
        /// Uploaded bytes to peer
        /// </summary>
        [ObservableProperty]
        public partial ulong Uploaded { get; set; }

        /// <summary>
        /// Download speed from peer
        /// </summary>
        [ObservableProperty]
        public partial ulong DLSpeed { get; set; }

        /// <summary>
        /// Upload speed to peer
        /// </summary>
        [ObservableProperty]
        public partial ulong UPSpeed { get; set; }

        /// <summary>
        /// Estimated peers' download speed
        /// </summary>
        [ObservableProperty]
        public partial ulong PeerDLSpeed { get; set; }

        public void UpdateFromPluginModel(Shared.Abstractions.Peer In)
        {
            if (In.Flags != this.FlagsInternal) {
                static (string Letter, string Description) describe(PEER_FLAGS Flag) => Flag switch {
                    PEER_FLAGS.DOWNLOADING => ("D", "Downloading: you're interested and the peer unchoked you"),
                    PEER_FLAGS.INTERESTED_CHOKED => ("d", "You're interested, but the peer is choking you"),
                    PEER_FLAGS.UPLOADING => ("U", "Uploading: the peer is interested and you unchoked it"),
                    PEER_FLAGS.PEER_INTERESTED_CHOKED => ("u", "The peer is interested, but you're choking it"),
                    PEER_FLAGS.UNINTERESTED_UNCHOKED => ("K", "The peer unchoked you, but you're not interested"),
                    PEER_FLAGS.PEER_UNINTERESTED_UNCHOKED => ("?", "You unchoked the peer, but it's not interested"),
                    PEER_FLAGS.OPTIMISTIC_UNCHOKE => ("O", "Optimistic unchoke"),
                    PEER_FLAGS.SNUBBED => ("S", "Snubbed, the peer hasn't sent anything for a while"),
                    PEER_FLAGS.INCOMING => ("I", "Incoming connection"),
                    PEER_FLAGS.FROM_DHT => ("H", "Peer from DHT"),
                    PEER_FLAGS.FROM_PEX => ("X", "Peer from PEX"),
                    PEER_FLAGS.FROM_LSD => ("L", "Peer from local service discovery"),
                    PEER_FLAGS.ENCRYPTED => ("E", "Encrypted traffic"),
                    PEER_FLAGS.OBFUSCATED => ("e", "Encrypted handshake, the traffic itself is not encrypted"),
                    PEER_FLAGS.UTP => ("P", "µTP connection"),
                    PEER_FLAGS.HOLEPUNCH => ("h", "NAT hole punching"),
                    PEER_FLAGS.PREFERRED => ("+", "Preferred peer"),
                    PEER_FLAGS.UNWANTED => ("-", "Unwanted peer"),
                    _ => throw new ArgumentOutOfRangeException(nameof(Flag), Flag, null)
                };

                this.Flags = FlagsMapper.MapConcat(In.Flags, x => describe(x).Letter, " ");
                this.FlagsDescription = In.Flags == 0 ? null : FlagsMapper.MapConcat(In.Flags, x => {
                    var (letter, description) = describe(x);
                    return letter + " = " + description;
                }, "\n");
                this.FlagsInternal = In.Flags;
            }

            if (In.Done != this.Done)
                this.Done = In.Done;
            if (In.Downloaded != this.Downloaded)
                this.Downloaded = In.Downloaded;
            if (In.Uploaded != this.Uploaded)
                this.Uploaded = In.Uploaded;
            if (In.DLSpeed != this.DLSpeed)
                this.DLSpeed = In.DLSpeed;
            if (In.UPSpeed != this.UPSpeed)
                this.UPSpeed = In.UPSpeed;
            if (In.PeerDLSpeed != this.PeerDLSpeed)
                this.PeerDLSpeed = In.PeerDLSpeed;
        }

        public static Peer FromPluginModel(Torrent Torrent, Shared.Abstractions.Peer In)
        {
            var ret = new Peer {
                Torrent = Torrent,
                IPPort = In.IPPort,
                Client = In.Client
            };

            ret.UpdateFromPluginModel(In);

            return ret;
        }
    }
}
