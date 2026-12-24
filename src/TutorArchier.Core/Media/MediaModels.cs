namespace TutorArchier.Core.Media;

/// <summary>What ffprobe reports about one file. Codec names are ffmpeg's (<c>h264</c>, <c>aac</c>, …).</summary>
/// <param name="EmbeddedSubtitleCount">Every subtitle stream, picture-based ones included.</param>
/// <param name="AudioStreamCount">Only the first one is merged; more than one is reported to the user.</param>
/// <param name="TextSubtitles">The embedded subtitles that can become SRT, forced ones last.</param>
public sealed record MediaInfo(
    TimeSpan Duration,
    long SizeBytes,
    string Container,
    VideoStreamInfo? Video,
    AudioStreamInfo? Audio,
    int EmbeddedSubtitleCount,
    int AudioStreamCount = 0,
    IReadOnlyList<EmbeddedSubtitle>? TextSubtitles = null);

/// <param name="Index">Stream index in the file; ffmpeg's concat demuxer pairs streams by index.</param>
/// <param name="FrameRate">Average frame rate; 0 when ffprobe can't tell.</param>
/// <param name="TimeBase">e.g. "1/15360". The concat demuxer reads every file in the first file's time base.</param>
/// <param name="ExtradataHash">Hash of the codec header (parameter sets); equal hashes can share one header in a join.</param>
public sealed record VideoStreamInfo(
    int Index, string Codec, int Width, int Height, string PixelFormat, double FrameRate, string TimeBase, string? ExtradataHash = null);

/// <param name="Profile">e.g. "LC" or "HE-AAC"; both are "aac", but a decoder set up for one misreads the other.</param>
public sealed record AudioStreamInfo(int Index, string Codec, int SampleRate, int Channels, string TimeBase, string? Profile = null);

/// <param name="Language">Same codes as subtitle files: "en", "tr", another two-letter code, or "" when unlabelled.</param>
public sealed record EmbeddedSubtitle(int Index, string Language);

/// <summary>Cached ffprobe results, keyed by path and invalidated by size or modification time.</summary>
public interface IProbeCache
{
    MediaInfo? Get(string path, long sizeBytes, long lastWriteTicks);

    void Set(string path, long sizeBytes, long lastWriteTicks, MediaInfo info);
}
