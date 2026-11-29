using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RTSharp.Shared.Utils;

/// <summary>
/// Parses release names which are commonly used on .torrent folder names or single-file file names
/// </summary>
public static partial class ReleaseNameParser
{
    /// <summary>
    /// Release name as parsed by github.com/autobrr/rls
    /// </summary>
    public record ReleaseName
    {
        /// <summary>
        /// Release type: "app", "audiobook", "book", "comic", "education", "episode", "game", "magazine", "movie", "music", "series", or empty if unknown
        /// </summary>
        public required string Type { get; init; }

        public required string Artist { get; init; }

        public required string Title { get; init; }

        public required string Subtitle { get; init; }

        /// <summary>
        /// Alternative title, written after "AKA"
        /// </summary>
        public required string Alt { get; init; }

        /// <summary>
        /// Software platform, such as "Win64" or "PS4"
        /// </summary>
        public required string Platform { get; init; }

        /// <summary>
        /// Processor architecture, such as "ARM64" or "64bit"
        /// </summary>
        public required string Arch { get; init; }

        /// <summary>
        /// Such as "BluRay", "WEB-DL" or "HDTV"
        /// </summary>
        public required string Source { get; init; }

        /// <summary>
        /// Such as "1080p" or "2160p"
        /// </summary>
        public required string Resolution { get; init; }

        /// <summary>
        /// Streaming service or collection the release is from, such as "NF" or "AMZN"
        /// </summary>
        public required string Collection { get; init; }

        public required int Year { get; init; }

        public required int Month { get; init; }

        public required int Day { get; init; }

        /// <summary>
        /// Season number
        /// </summary>
        public required int Series { get; init; }

        public required int Episode { get; init; }

        /// <summary>
        /// Such as "v2" of a re-release
        /// </summary>
        public required string Version { get; init; }

        /// <summary>
        /// Such as "CD1" or "DVD2"
        /// </summary>
        public required string Disc { get; init; }

        /// <summary>
        /// Such as "x264" or "HEVC"
        /// </summary>
        public required string[] Codec { get; init; }

        /// <summary>
        /// Such as "HDR10" or "DV"
        /// </summary>
        public required string[] HDR { get; init; }

        /// <summary>
        /// Such as "10BIT"
        /// </summary>
        public required string BitDepth { get; init; }

        /// <summary>
        /// Such as "DTS-HD.MA" or "FLAC"
        /// </summary>
        public required string[] Audio { get; init; }

        /// <summary>
        /// Such as "5.1"
        /// </summary>
        public required string Channels { get; init; }

        /// <summary>
        /// Other tags, such as "REPACK" or "PROPER"
        /// </summary>
        public required string[] Other { get; init; }

        /// <summary>
        /// Such as "Directors.Cut" or "Extended.Cut"
        /// </summary>
        public required string[] Cut { get; init; }

        /// <summary>
        /// Such as "Remastered.Edition" or "Special.Edition"
        /// </summary>
        public required string[] Edition { get; init; }

        /// <summary>
        /// Such as "GERMAN" or "MULTi"
        /// </summary>
        public required string[] Language { get; init; }

        /// <summary>
        /// Size written in the name, such as "4.7GB"
        /// </summary>
        public required string Size { get; init; }

        /// <summary>
        /// Such as "R2" or "EUR"
        /// </summary>
        public required string Region { get; init; }

        /// <summary>
        /// Such as "MKV" or "ISO"
        /// </summary>
        public required string Container { get; init; }

        public required string Genre { get; init; }

        /// <summary>
        /// Identifier written in the name, such as a catalogue number
        /// </summary>
        public required string ID { get; init; }

        /// <summary>
        /// Release group
        /// </summary>
        public required string Group { get; init; }

        /// <summary>
        /// Bracketed <c>[key:value]</c> metadata other than site, sum, pass and req, each as "key:value"
        /// </summary>
        public required string[] Meta { get; init; }

        /// <summary>
        /// From <c>[site:...]</c> metadata
        /// </summary>
        public required string Site { get; init; }

        /// <summary>
        /// From <c>[sum:...]</c> metadata
        /// </summary>
        public required string Sum { get; init; }

        /// <summary>
        /// From <c>[pass:...]</c> metadata
        /// </summary>
        public required string Pass { get; init; }

        /// <summary>
        /// Has <c>[req]</c> metadata, marking a requested release
        /// </summary>
        public required bool Req { get; init; }

        /// <summary>
        /// File extension of a single-file name, such as "mkv"
        /// </summary>
        public required string Ext { get; init; }
    }

    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(ReleaseName))]
    private partial class ReleaseNameJsonContext : JsonSerializerContext;

    private static readonly SemaphoreSlim HelperLock = new(1, 1);
    private static Process? Helper;

    public static async Task<ReleaseName> Parse(string Name, CancellationToken CancellationToken = default)
    {
        await HelperLock.WaitAsync(CancellationToken);

        try {
            if (Helper is null or { HasExited: true }) {
                Helper?.Dispose();
                Helper = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "rls.exe" : "rls")) {
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = Encoding.UTF8
                })!;
            }

            await Helper.StandardInput.WriteLineAsync(JsonSerializer.Serialize(Name, ReleaseNameJsonContext.Default.String));
            await Helper.StandardInput.FlushAsync();

            var response = await Helper.StandardOutput.ReadLineAsync() ?? throw new IOException("The rls helper exited");

            return JsonSerializer.Deserialize(response, ReleaseNameJsonContext.Default.ReleaseName)!;
        } finally {
            HelperLock.Release();
        }
    }
}
