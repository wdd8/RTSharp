using RTSharp.Shared.Abstractions.DataProvider;

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RTSharp.Shared.Abstractions;

public class Torrent
{
    /// <summary>
    /// Torrent owner
    /// </summary>
    public required IDataProvider DataOwner { get; init; }

    /// <summary>
    /// Torrent info hash
    /// </summary>
    public byte[] Hash { get; }

    /// <summary>
    /// Torrent name
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// Torrent state
    /// </summary>
    public required TORRENT_STATE State { get; set; }

    /// <summary>
    /// Is torrent private? (no DHT/PeX/LSD)
    /// </summary>
    public required bool? IsPrivate { get; set; }

    /// <summary>
    /// Size in bytes
    /// </summary>
    public required ulong Size { get; set; }

    /// <summary>
    /// Size we want to download (in case of 0 priority files)
    /// </summary>
    public required ulong WantedSize { get; set; }

    /// <summary>
    /// Piece size
    /// </summary>
    public required ulong? PieceSize { get; set; }

    /// <summary>
    /// Wasted bytes
    /// </summary>
    public required ulong? Wasted { get; set; }

    /// <summary>
    /// Done percentage
    /// </summary>
    public required float Done { get; set; }

    /// <summary>
    /// Total downloaded bytes
    /// </summary>
    public required ulong Downloaded { get; set; }

    /// <summary>
    /// Pieces complete * piece size
    /// </summary>
    public required ulong CompletedSize { get; set; }

    /// <summary>
    /// Is torrent fully downloaded?
    /// </summary>
    public bool IsCompleted => CompletedSize >= WantedSize;

    /// <summary>
    /// Total uploaded bytes
    /// </summary>
    public required ulong Uploaded { get; set; }

    /// <summary>
    /// Download speed, B/s
    /// </summary>
    public required ulong DLSpeed { get; set; }

    /// <summary>
    /// Hash-check (verification) or data move speed, B/s
    /// </summary>
    public required ulong IOSpeed { get; set; }

    /// <summary>
    /// Upload speed, B/s
    /// </summary>
    public required ulong UPSpeed { get; set; }

    /// <summary>
    /// ETA, <c>0</c> if already at 100%
    /// </summary>
    /// <seealso cref="Done"/>
    public required TimeSpan ETA { get; set; }

    /// <summary>
    /// Torrent labels
    /// </summary>
    public required HashSet<string> Labels { get; set; }

    /// <summary>
    /// Torrent peers. Connected, Total
    /// </summary>
    public required (uint Connected, uint Total) Peers { get; set; }
    /// <summary>
    /// Torrent seeders. Connected, Total
    /// </summary>
    public required (uint Connected, uint Total) Seeders { get; set; }

    /// <summary>
    /// Torrent priority
    /// </summary>
    public required TORRENT_PRIORITY Priority { get; set; }

    /// <summary>
    /// When .torrent file was created
    /// </summary>
    public required DateTime? CreatedOnDate { get; set; }

    /// <summary>
    /// Remaining size to download
    /// </summary>
    /// <seealso cref="Size"/>
    /// <seealso cref="Downloaded"/>
    public required ulong RemainingSize { get; set; }

    /// <summary>
    /// When torrent finished downloading
    /// </summary>
    public required DateTime? FinishedOnDate { get; set; }

    /// <summary>
    /// Time elapsed when downloading torrent.
    /// This can be provider specific, for example elapsed time can be counted from the moment torrent connects to a seeder, or from a moment it was added.
    /// </summary>
    public required TimeSpan TimeElapsed { get; set; }

    /// <summary>
    /// Unix timestamp of when torrent was added
    /// </summary>
    public required DateTime AddedOnDate { get; set; }

    /// <summary>
    /// Primary tracker URI
    /// </summary>
    public required string? TrackerSingle { get; set; }

    /// <summary>
    /// Torrent status message
    /// </summary>
    public required string StatusMessage { get; set; }

    /// <summary>
    /// Torrent comment
    /// </summary>
    public required string Comment { get; set; }

    /// <summary>
    /// Remote base path of torrent data. This does not include torrent name at the end.
    /// </summary>
    public required string RemotePath { get; set; }

    /// <summary>
    /// Is torrent a magnet link dummy waiting to be resolved?
    /// </summary>
    public required bool MagnetDummy { get; set; }

    /// <summary>
    /// Is torrent downloading its pieces sequentially?
    /// </summary>
    public required bool IsSequentialDownload { get; set; }

    /// <summary>
    /// Torrents of the torrent listing's group row this torrent was selected through, itself included
    /// </summary>
    /// <seealso cref="TorrentExt.GetGroups"/>
    public IReadOnlyList<Torrent>? Group { get; set; }

    public Torrent(byte[] Hash)
    {
        this.Hash = Hash;
    }
}

public enum TORRENT_PRIORITY
{
    /// <summary>
    /// Reserved
    /// </summary>
    NA = -1,
    /// <summary>
    /// High priority
    /// </summary>
    HIGH = 3,
    /// <summary>
    /// Default torrent priorty
    /// </summary>
    NORMAL = 2,
    /// <summary>
    /// Low priority
    /// </summary>
    LOW = 1,
    /// <summary>
    /// No priority
    /// </summary>
    OFF = 0
}

[Flags]
public enum TORRENT_STATE
{
    NONE = 0,
    DOWNLOADING = 1 << 0,
    SEEDING = 1 << 1,
    HASHING = 1 << 2,
    PAUSED = 1 << 3,
    STOPPED = 1 << 4,
    COMPLETE = 1 << 5,
    QUEUED = 1 << 6,

    ACTIVE = 1 << 7,
    INACTIVE = 1 << 8,
    ERRORED = 1 << 9,
    ALLOCATING = 1 << 10,
    MOVING = 1 << 11
}

public static class EnumExt
{
    /// <summary>
    /// The one state a torrent is shown as, when several are set; <see cref="TORRENT_STATE.NONE"/> when none of them are
    /// </summary>
    public static TORRENT_STATE GetDisplayedState(this TORRENT_STATE In)
    {
        if (In.HasFlag(TORRENT_STATE.MOVING))
            return TORRENT_STATE.MOVING;
        if (In.HasFlag(TORRENT_STATE.HASHING))
            return TORRENT_STATE.HASHING;
        if (In.HasFlag(TORRENT_STATE.PAUSED))
            return TORRENT_STATE.PAUSED;
        if (In.HasFlag(TORRENT_STATE.DOWNLOADING))
            return TORRENT_STATE.DOWNLOADING;
        if (In.HasFlag(TORRENT_STATE.COMPLETE))
            return TORRENT_STATE.COMPLETE;
        if (In.HasFlag(TORRENT_STATE.STOPPED))
            return TORRENT_STATE.STOPPED;
        if (In.HasFlag(TORRENT_STATE.SEEDING))
            return TORRENT_STATE.SEEDING;
        return TORRENT_STATE.NONE;
    }

    public static string ToString(this TORRENT_STATE In)
    {
        return In.GetDisplayedState() switch {
            TORRENT_STATE.MOVING => "Moving",
            TORRENT_STATE.HASHING => "Hashing",
            TORRENT_STATE.PAUSED => "Paused",
            TORRENT_STATE.DOWNLOADING => "Downloading",
            TORRENT_STATE.COMPLETE => "Complete",
            TORRENT_STATE.STOPPED => "Stopped",
            TORRENT_STATE.SEEDING => "Seeding",
            _ => "N/A"
        };
    }

    public static TORRENT_STATE ToTorrentState(string Option)
    {
        TORRENT_STATE ret = 0;
        if (Option == "Seeding")
            ret |= TORRENT_STATE.SEEDING;
        if (Option == "Stopped")
            ret |= TORRENT_STATE.STOPPED;
        if (Option == "Complete")
            ret |= TORRENT_STATE.COMPLETE;
        if (Option == "Downloading")
            ret |= TORRENT_STATE.DOWNLOADING;
        if (Option == "Paused")
            ret |= TORRENT_STATE.PAUSED;
        if (Option == "Hashing")
            ret |= TORRENT_STATE.HASHING;
        if (Option == "Moving")
            ret |= TORRENT_STATE.MOVING;
        if (Option == "Errored")
            ret |= TORRENT_STATE.ERRORED;
        if (Option == "Active")
            ret |= TORRENT_STATE.ACTIVE;
        return ret;
    }

    public static string[] GetAllTorrentStateOptions()
    {
        return [
            "Seeding",
            "Stopped",
            "Complete",
            "Downloading",
            "Paused",
            "Hashing",
            "Moving",
            "Errored",
            "Active"
        ];
    }

    public static string ToString(this TORRENT_PRIORITY In)
    {
        if (In == TORRENT_PRIORITY.HIGH)
            return "High";
        else if (In == TORRENT_PRIORITY.LOW)
            return "Low";
        else if (In == TORRENT_PRIORITY.NORMAL)
            return "Normal";
        else
            return In == TORRENT_PRIORITY.OFF ? "Off" : "N/A";
    }
}

public static class TorrentExt
{
    /// <summary>
    /// Selected torrents as the torrent listing's rows
    /// </summary>
    public static IEnumerable<IReadOnlyList<Torrent>> GetGroups(this IEnumerable<Torrent> In) =>
        In.DistinctBy(x => (object?)x.Group ?? x).Select(x => x.Group ?? [ x ]);
}

public class HashEqualityComparer : IEqualityComparer<byte[]>
{
    public static readonly HashEqualityComparer Instance = new();

    public bool Equals(byte[]? x, byte[]? y)
    {
        return x?.SequenceEqual(y) == true;
    }

    public int GetHashCode(byte[] obj)
    {
        if (obj.Length < 4) {
            switch (obj.Length) {
                case 3:
                    return HashCode.Combine(obj[0], obj[1], obj[2]);
                case 2:
                    return HashCode.Combine(obj[0], obj[1]);
                case 1:
                    return HashCode.Combine(obj[0]);
            }
        }

        return Unsafe.ReadUnaligned<int>(ref MemoryMarshal.GetReference(obj.AsSpan()));
    }
}

public unsafe class TorrentEqualityComparer : IEqualityComparer<Torrent>
{
    public bool Equals(Torrent? x, Torrent? y)
    {
        return x != null && y != null && x.Hash.SequenceEqual(y.Hash);
    }

    public int GetHashCode(Torrent obj)
    {
        if (obj.Hash.Length < 4) {
            switch (obj.Hash.Length) {
                case 3:
                    return HashCode.Combine(obj.Hash[0], obj.Hash[1], obj.Hash[2]);
                case 2:
                    return HashCode.Combine(obj.Hash[0], obj.Hash[1]);
                case 1:
                    return HashCode.Combine(obj.Hash[0]);
            }
        }

        fixed (byte* ptr = &MemoryMarshal.GetReference(obj.Hash.AsSpan())) {
            return *(int*)ptr;
        }
    }
}
