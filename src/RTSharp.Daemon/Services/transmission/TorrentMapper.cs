using Google.Protobuf.WellKnownTypes;

using Transmission.Net.Api.Entity;

namespace RTSharp.Daemon.Services.transmission;

public class TorrentMapper
{
    public static Protocols.DataProvider.TorrentState MapFromExternal(global::Transmission.Net.Core.Enums.TorrentStatus In)
    {
        return In switch {
            global::Transmission.Net.Core.Enums.TorrentStatus.Stopped => Protocols.DataProvider.TorrentState.Stopped,
            global::Transmission.Net.Core.Enums.TorrentStatus.VerifyQueue => Protocols.DataProvider.TorrentState.Hashing | Protocols.DataProvider.TorrentState.Queued,
            global::Transmission.Net.Core.Enums.TorrentStatus.Verifying => Protocols.DataProvider.TorrentState.Hashing,
            global::Transmission.Net.Core.Enums.TorrentStatus.DownloadQueue => Protocols.DataProvider.TorrentState.Downloading | Protocols.DataProvider.TorrentState.Queued,
            global::Transmission.Net.Core.Enums.TorrentStatus.Downloading => Protocols.DataProvider.TorrentState.Downloading,
            global::Transmission.Net.Core.Enums.TorrentStatus.QueueSeed => Protocols.DataProvider.TorrentState.Seeding | Protocols.DataProvider.TorrentState.Hashing,
            global::Transmission.Net.Core.Enums.TorrentStatus.Seeding => Protocols.DataProvider.TorrentState.Seeding,
            _ => Protocols.DataProvider.TorrentState.None
        };
    }

    public static Protocols.DataProvider.TorrentPriority MapFromExternal(global::Transmission.Net.Core.Enums.Priority In)
    {
        return In switch {
            global::Transmission.Net.Core.Enums.Priority.Low => Protocols.DataProvider.TorrentPriority.Low,
            global::Transmission.Net.Core.Enums.Priority.Normal => Protocols.DataProvider.TorrentPriority.Normal,
            global::Transmission.Net.Core.Enums.Priority.High => Protocols.DataProvider.TorrentPriority.High,
            _ => Protocols.DataProvider.TorrentPriority.Na
        };
    }

    public static void ApplyFromExternal(Protocols.DataProvider.Torrent Stored, TorrentView External)
    {
        var peersTotal = External.TrackerStats?.Max(x => x.LeecherCount == -1 ? 0 : x.LeecherCount);
        var seedsTotal = External.TrackerStats?.Max(x => x.SeederCount == -1 ? 0 : x.SeederCount);

        if (External.Name != null)
            Stored.Name = External.Name;
        if (External.Status != null)
            Stored.State = MapFromExternal(External.Status.Value);
        if (External.RateUpload > 0 || External.RateDownload > 0)
            Stored.State |= Protocols.DataProvider.TorrentState.Active;
        if (External.IsPrivate != null)
            Stored.IsPrivate = External.IsPrivate.Value;
        if (External.TotalSize != null)
            Stored.Size = (ulong)External.TotalSize.Value;
        if (External.SizeWhenDone != null)
            Stored.WantedSize = (ulong)External.SizeWhenDone.Value;
        if (External.PieceSize != null)
            Stored.ChunkSize = (uint)External.PieceSize.Value;
        if (External.CorruptEver != null)
            Stored.Wasted = (ulong)External.CorruptEver.Value;
        if (External.DownloadedEver != null)
            Stored.Downloaded = (ulong)External.DownloadedEver.Value;
        if ((External.Status == Transmission.Net.Core.Enums.TorrentStatus.Verifying || External.Status == Transmission.Net.Core.Enums.TorrentStatus.VerifyQueue) && External.RecheckProgress != null && External.SizeWhenDone != null) {
            // We cannot report back Done% so emulate it through size
            Stored.CompletedSize = (ulong)(External.SizeWhenDone * External.RecheckProgress);
        } else if (External.SizeWhenDone != null && External.LeftUntilDone != null)
            Stored.CompletedSize = (ulong)External.SizeWhenDone! - (ulong)External.LeftUntilDone!;
        if (External.UploadedEver != null)
            Stored.Uploaded = (ulong)External.UploadedEver.Value;
        if (External.RateDownload != null)
            Stored.DLSpeed = (ulong)External.RateDownload.Value;
        if (External.RateUpload != null)
            Stored.UPSpeed = (ulong)External.RateUpload.Value;
        if (External.Eta != null)
            Stored.ETA = External.Eta == null || External.Eta < 0 ? null : Duration.FromTimeSpan(TimeSpan.FromSeconds(External.Eta.Value)); // -1 = None, -2 = inf
        if (External.Labels != null) {
            Stored.Labels.Clear();
            Stored.Labels.AddRange(External.Labels);
        }
        if (peersTotal != null)
            Stored.PeersTotal = (uint)peersTotal.Value;
        if (External.PeersGettingFromUs != null)
            Stored.PeersConnected = (uint)External.PeersGettingFromUs.Value;
        if (seedsTotal != null)
            Stored.SeedersTotal = (uint)seedsTotal.Value;
        if (External.PeersSendingToUs != null)
            Stored.SeedersConnected = (uint)External.PeersSendingToUs.Value;
        if (External.BandwidthPriority != null)
            Stored.Priority = MapFromExternal(External.BandwidthPriority.Value);
        if (External.DateCreated != null)
            Stored.CreatedOn = Timestamp.FromDateTime(External.DateCreated.Value.ToUniversalTime());
        if (External.DoneDate != null)
            Stored.FinishedOn = Timestamp.FromDateTime(External.DoneDate.Value.ToUniversalTime());
        if (External.AddedDate != null)
            Stored.AddedOn = Timestamp.FromDateTime(External.AddedDate.Value.ToUniversalTime());
        if (External.Trackers?.Length != 0) {
            var tracker = External.Trackers!.OrderBy(x => x.Tier).First();
            Stored.PrimaryTracker = new Protocols.DataProvider.TorrentTracker {
                ID = tracker.Id.ToString(),
                Uri = tracker.Announce
            };
        }
        if (External.Error != null) {
            if (External.Error == Transmission.Net.Core.Enums.TorrentError.LocalError || (Stored.IsPrivate && External.Error == Transmission.Net.Core.Enums.TorrentError.TrackerError))
                Stored.State |= Protocols.DataProvider.TorrentState.Errored;
            else
                Stored.State &= ~Protocols.DataProvider.TorrentState.Errored;
        }
        if (External.ErrorString != null)
            Stored.StatusMessage = External.ErrorString;
        if (External.Comment != null)
            Stored.Comment = External.Comment;
        if (External.DownloadDir != null)
            Stored.RemotePath = Path.TrimEndingDirectorySeparator(External.DownloadDir);
        if (External.MetadataPercentComplete != null)
            Stored.MagnetDummy = External.MetadataPercentComplete.Value < 1;
        if (External.SequentialDownload != null)
            Stored.SequentialDownload = External.SequentialDownload.Value;
    }

    public static Shared.Abstractions.File MapFromExternal(global::Transmission.Net.Core.Entity.Torrent.ITorrentFile In, int PieceSize)
    {
        return new Shared.Abstractions.File {
            Path = In.Name!,
            Size = (ulong)In.Length!.Value,
            Downloaded = (ulong)In.BytesCompleted!.Value,
            DownloadedPieces = (ulong)(In.BytesCompleted!.Value / PieceSize),
            DownloadStrategy = Shared.Abstractions.File.DOWNLOAD_STRATEGY.NA,
            Priority = Shared.Abstractions.File.PRIORITY.NA
        };
    }
}
