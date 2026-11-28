namespace RTSharp.Daemon.Services.rtorrent;

public record ConfigModel
{
    public required string SCGIListen { get; init; }

    public required string? SessionDir { get; set; }

    public string? LogFile { get; init; }

    /// <summary>
    /// Tracker proxy enabled/disabled
    /// </summary>
    public bool TrackerProxy { get; init; }

    /// <summary>
    /// Target tracker proxy host
    /// </summary>
    public string TrackerProxyHost { get; init; } = "localhost";
}