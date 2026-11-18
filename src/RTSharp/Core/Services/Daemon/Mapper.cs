using Ben.Collections.Specialized;

using RTSharp.Shared.Abstractions.DataProvider;
using RTSharp.Shared.Utils;

using System;
using System.Collections.Generic;
using System.Net;

namespace RTSharp.Core.Services.Daemon;

public static class Mapper
{
    public static Shared.Abstractions.TORRENT_STATE MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentState In)
    {
        return FlagsMapper.Map(In, x => x switch {
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Downloading => Shared.Abstractions.TORRENT_STATE.DOWNLOADING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Seeding => Shared.Abstractions.TORRENT_STATE.SEEDING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Hashing => Shared.Abstractions.TORRENT_STATE.HASHING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Paused => Shared.Abstractions.TORRENT_STATE.PAUSED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Stopped => Shared.Abstractions.TORRENT_STATE.STOPPED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Complete => Shared.Abstractions.TORRENT_STATE.COMPLETE,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Active => Shared.Abstractions.TORRENT_STATE.ACTIVE,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Inactive => Shared.Abstractions.TORRENT_STATE.INACTIVE,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Errored => Shared.Abstractions.TORRENT_STATE.ERRORED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentState.Moving => Shared.Abstractions.TORRENT_STATE.MOVING,
            _ => Shared.Abstractions.TORRENT_STATE.NONE
        });
    }

    public static Shared.Abstractions.TORRENT_PRIORITY MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentPriority In)
    {
        return In switch {
            RTSharp.Daemon.Protocols.DataProvider.TorrentPriority.Off => Shared.Abstractions.TORRENT_PRIORITY.OFF,
            RTSharp.Daemon.Protocols.DataProvider.TorrentPriority.Low => Shared.Abstractions.TORRENT_PRIORITY.LOW,
            RTSharp.Daemon.Protocols.DataProvider.TorrentPriority.Normal => Shared.Abstractions.TORRENT_PRIORITY.NORMAL,
            RTSharp.Daemon.Protocols.DataProvider.TorrentPriority.High => Shared.Abstractions.TORRENT_PRIORITY.HIGH,
            _ => Shared.Abstractions.TORRENT_PRIORITY.NA
        };
    }

    public static Shared.Abstractions.Torrent MapFromProto(RTSharp.Daemon.Protocols.DataProvider.Torrent In, IDataProvider owner)
    {
        try {
            return new Shared.Abstractions.Torrent(In.Hash.ToByteArray()) {
                Name = In.Name,
                DataOwner = owner,
                State = MapFromProto(In.State),
                IsPrivate = In.IsPrivate,
                Size = In.Size,
                WantedSize = In.WantedSize,
                PieceSize = In.ChunkSize,
                Wasted = In.Wasted,
                Done = In.WantedSize == 0 ? -1 : (float)In.CompletedSize / In.WantedSize * 100,
                Downloaded = In.Downloaded,
                CompletedSize = In.CompletedSize,
                Uploaded = In.Uploaded,
                DLSpeed = In.DLSpeed,
                IOSpeed = In.IOSpeed,
                UPSpeed = In.UPSpeed,
                ETA = In.ETA == null ? TimeSpan.MaxValue : In.ETA.ToTimeSpan(),
                Labels = InternLabels(In.Labels),
                Peers = (In.PeersConnected, In.PeersTotal),
                Seeders = (In.SeedersConnected, In.SeedersTotal),
                Priority = MapFromProto(In.Priority),
                CreatedOnDate = In.CreatedOn?.ToDateTime(),
                RemainingSize = In.WantedSize - In.CompletedSize,
                FinishedOnDate = In.FinishedOn == null ? null : In.FinishedOn.ToDateTime() == DateTime.UnixEpoch ? null : In.FinishedOn.ToDateTime(),
                TimeElapsed = (In.FinishedOn == null || In.FinishedOn.ToDateTime() == DateTime.UnixEpoch) ? DateTime.UtcNow - In.AddedOn.ToDateTime() : In.FinishedOn.ToDateTime() - In.AddedOn.ToDateTime(),
                AddedOnDate = In.AddedOn.ToDateTime(),
                TrackerSingle = In.PrimaryTracker == null ? null : In.PrimaryTracker.Uri,
                StatusMessage = StringCache.Intern(In.StatusMessage),
                Comment = StringCache.Intern(In.Comment),
                RemotePath = StringCache.Intern(In.RemotePath),
                MagnetDummy = In.MagnetDummy,
                IsSequentialDownload = In.SequentialDownload
            };
        } catch {
            throw;
        }
    }

    public static void ApplyFromProto(Shared.Abstractions.Torrent Existing, RTSharp.Daemon.Protocols.DataProvider.IncompleteDeltaTorrentResponse In, IDataProvider owner)
    {
        try {
            Existing.Wasted = In.Wasted;
            Existing.Done = Existing.WantedSize == 0 ? -1 : (float)In.CompletedSize / Existing.WantedSize * 100;
            Existing.Downloaded = In.Downloaded;
            Existing.CompletedSize = In.CompletedSize;
            Existing.Uploaded = In.Uploaded;
            Existing.DLSpeed = In.DLSpeed;
            Existing.IOSpeed = In.IOSpeed;
            Existing.UPSpeed = In.UPSpeed;
            Existing.ETA = In.ETA == null ? TimeSpan.MaxValue : In.ETA.ToTimeSpan();
            Existing.Peers = (In.PeersConnected, In.PeersTotal);
            Existing.Seeders = (In.SeedersConnected, In.SeedersTotal);
            Existing.RemainingSize = Existing.WantedSize - In.CompletedSize;
            Existing.FinishedOnDate = null;
            Existing.TimeElapsed = DateTime.UtcNow - Existing.AddedOnDate;
        } catch {
            throw; // probe point
        }
    }

    public static void ApplyFromProto(Shared.Abstractions.Torrent Existing, RTSharp.Daemon.Protocols.DataProvider.CompleteDeltaTorrentResponse In, IDataProvider owner)
    {
        try {
            Existing.Uploaded = In.Uploaded;
            Existing.UPSpeed = In.UPSpeed;
            Existing.Peers = (In.PeersConnected, In.PeersTotal);
            Existing.Seeders = (Existing.Seeders.Connected, In.SeedersTotal);
        } catch {
            throw; // probe point
        }
    }

    private static HashSet<string> InternLabels(Google.Protobuf.Collections.RepeatedField<string> In)
    {
        var ret = new HashSet<string>(In.Count);
        for (var i = 0; i < In.Count; i++)
            ret.Add(StringCache.Intern(In[i])!);

        return ret;
    }

    public static Shared.Abstractions.File.DOWNLOAD_STRATEGY MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FileDownloadStrategy In)
    {
        return In switch {
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FileDownloadStrategy.Normal => Shared.Abstractions.File.DOWNLOAD_STRATEGY.NORMAL,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FileDownloadStrategy.PrioritizeFirst => Shared.Abstractions.File.DOWNLOAD_STRATEGY.PRIORITIZE_FIRST,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FileDownloadStrategy.PrioritizeLast => Shared.Abstractions.File.DOWNLOAD_STRATEGY.PRIORITIZE_LAST,
            _ => Shared.Abstractions.File.DOWNLOAD_STRATEGY.NA
        };
    }

    public static Shared.Abstractions.File.PRIORITY MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority In)
    {
        return In switch {
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.DontDownload => Shared.Abstractions.File.PRIORITY.DONT_DOWNLOAD,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.Normal => Shared.Abstractions.File.PRIORITY.NORMAL,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.High => Shared.Abstractions.File.PRIORITY.HIGH,
            _ => Shared.Abstractions.File.PRIORITY.NA
        };
    }

    public static RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority MapToProto(Shared.Abstractions.File.PRIORITY In)
    {
        return In switch {
            Shared.Abstractions.File.PRIORITY.DONT_DOWNLOAD => RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.DontDownload,
            Shared.Abstractions.File.PRIORITY.NORMAL => RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.Normal,
            Shared.Abstractions.File.PRIORITY.HIGH => RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.FilePriority.High,
            _ => throw new ArgumentOutOfRangeException(nameof(In))
        };
    }

    public static Shared.Abstractions.File MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentsFilesReply.Types.File In)
    {
        return new Shared.Abstractions.File() {
            Path = In.Path,
            Size = In.Size,
            DownloadedPieces = In.DownloadedPieces,
            Downloaded = In.Downloaded,
            DownloadStrategy = MapFromProto(In.DownloadStrategy),
            Priority = MapFromProto(In.Priority)
        };
    }

    public static Shared.Abstractions.Peer.PEER_FLAGS MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags In)
    {
        return FlagsMapper.Map(In, x => x switch {
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Downloading => Shared.Abstractions.Peer.PEER_FLAGS.DOWNLOADING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.InterestedChoked => Shared.Abstractions.Peer.PEER_FLAGS.INTERESTED_CHOKED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Uploading => Shared.Abstractions.Peer.PEER_FLAGS.UPLOADING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.PeerInterestedChoked => Shared.Abstractions.Peer.PEER_FLAGS.PEER_INTERESTED_CHOKED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.UninterestedUnchoked => Shared.Abstractions.Peer.PEER_FLAGS.UNINTERESTED_UNCHOKED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.PeerUninterestedUnchoked => Shared.Abstractions.Peer.PEER_FLAGS.PEER_UNINTERESTED_UNCHOKED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.OptimisticUnchoke => Shared.Abstractions.Peer.PEER_FLAGS.OPTIMISTIC_UNCHOKE,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Snubbed => Shared.Abstractions.Peer.PEER_FLAGS.SNUBBED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Incoming => Shared.Abstractions.Peer.PEER_FLAGS.INCOMING,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.FromDht => Shared.Abstractions.Peer.PEER_FLAGS.FROM_DHT,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.FromPex => Shared.Abstractions.Peer.PEER_FLAGS.FROM_PEX,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.FromLsd => Shared.Abstractions.Peer.PEER_FLAGS.FROM_LSD,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Encrypted => Shared.Abstractions.Peer.PEER_FLAGS.ENCRYPTED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Obfuscated => Shared.Abstractions.Peer.PEER_FLAGS.OBFUSCATED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Utp => Shared.Abstractions.Peer.PEER_FLAGS.UTP,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Holepunch => Shared.Abstractions.Peer.PEER_FLAGS.HOLEPUNCH,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Preferred => Shared.Abstractions.Peer.PEER_FLAGS.PREFERRED,
            RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.PeerFlags.Unwanted => Shared.Abstractions.Peer.PEER_FLAGS.UNWANTED,
            _ => throw new ArgumentOutOfRangeException(nameof(In), In, null)
        });
    }

    public static Shared.Abstractions.Peer MapFromProto(RTSharp.Daemon.Protocols.DataProvider.TorrentsPeersReply.Types.Peer In)
    {
        return new Shared.Abstractions.Peer() {
            PeerId = In.PeerID,
            IPPort = new IPEndPoint(new IPAddress(In.IPAddress.ToByteArray()), (ushort)In.Port),
            Client = In.Client,
            Flags = MapFromProto(In.Flags),
            Done = In.Done,
            Downloaded = In.Downloaded,
            Uploaded = In.Uploaded,
            DLSpeed = In.DLSpeed,
            UPSpeed = In.UPSpeed,
            PeerDLSpeed = In.PeerDLSpeed
        };
    }
}
