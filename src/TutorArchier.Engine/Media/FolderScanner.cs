using System.Runtime.InteropServices;

namespace TutorArchier.Engine.Media;

/// <param name="Language">"en", "tr", another two-letter code, or "" when the file name doesn't say.</param>
public sealed record SubtitleFile(string FullPath, string Language);

public sealed record ScannedVideo(string FullPath, string RelativePath, IReadOnlyList<SubtitleFile> Subtitles);

/// <param name="UnsupportedSubtitles">Image subtitles: found, but not merged.</param>
/// <param name="OtherFiles">Everything else (PDFs, code, images…): never merged, but bundled as resources.</param>
public sealed record ScanResult(
    IReadOnlyList<ScannedVideo> Videos,
    IReadOnlyList<string> OrphanSubtitles,
    IReadOnlyList<string> UnsupportedSubtitles,
    IReadOnlyList<string> OtherFiles);

/// <summary>Finds videos and their subtitle files in a folder tree by name. Only ".ts" files are opened, see <see cref="IsTransportStream"/>.</summary>
public static class FolderScanner
{
    /// <summary>Merge work folders end with this; skipped so a merge in progress never scans itself.</summary>
    public const string WorkDirectorySuffix = ".tutorarchier-parts";

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts", ".flv", ".wmv", ".mpg", ".mpeg",
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase) { ".srt", ".vtt", ".ass", ".ssa" };

    private static readonly HashSet<string> UnsupportedSubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sub", ".idx", ".sup",
    };

    public static ScanResult Scan(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };
        var files = Directory.EnumerateFiles(root, "*", options)
            .Where(path => !path.Contains(WorkDirectorySuffix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        return Match(root, files, IsTransportStream);
    }

    /// <summary>
    /// Programming courses ship TypeScript next to their videos, sometimes a whole node_modules of it, and each of those
    /// ".ts" files would be probed and reported as an unreadable video. MPEG-TS packets are 188 bytes and start with 0x47.
    /// </summary>
    internal static bool IsTransportStream(string path)
    {
        const int packet = 188;
        const byte sync = 0x47;
        try
        {
            using var file = File.OpenRead(path);
            var head = new byte[packet + 1];
            return file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head[0] == sync && head[packet] == sync;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // can't tell; the probe will say what's wrong with it
        }
    }

    /// <summary>Pairs each subtitle with the video whose name it starts with, e.g. "01 Intro.mp4" ← "01 Intro.en.srt".</summary>
    /// <param name="isTransportStream">Decides whether a ".ts" file is a video; null takes them all as videos.</param>
    internal static ScanResult Match(string root, IEnumerable<string> files, Func<string, bool>? isTransportStream = null)
    {
        var videos = new List<string>();
        var subtitles = new List<string>();
        var unsupported = new List<string>();
        var others = new List<string>();
        foreach (var path in files)
        {
            var extension = Path.GetExtension(path);
            if (extension.Equals(".ts", StringComparison.OrdinalIgnoreCase) && isTransportStream?.Invoke(path) == false)
                others.Add(path);
            else if (VideoExtensions.Contains(extension))
                videos.Add(path);
            else if (SubtitleExtensions.Contains(extension))
                subtitles.Add(path);
            else if (UnsupportedSubtitleExtensions.Contains(extension))
                unsupported.Add(path);
            else
                others.Add(path);
        }

        var byVideo = videos.ToDictionary(v => v, _ => new List<SubtitleFile>(), StringComparer.OrdinalIgnoreCase);
        var videosByDirectory = videos.ToLookup(v => Path.GetDirectoryName(v), StringComparer.OrdinalIgnoreCase);
        var orphans = new List<string>();

        foreach (var subtitle in subtitles)
        {
            var name = Path.GetFileNameWithoutExtension(subtitle);
            var owner = videosByDirectory[Path.GetDirectoryName(subtitle)]
                .Select(video => (Video: video, Base: Path.GetFileNameWithoutExtension(video)))
                .Where(c => name.StartsWith(c.Base, StringComparison.OrdinalIgnoreCase)
                    && (name.Length == c.Base.Length || IsSeparator(name[c.Base.Length])))
                .OrderByDescending(c => c.Base.Length)
                .FirstOrDefault(); // MaxBy throws on an empty sequence of value tuples

            if (owner.Video is null)
                orphans.Add(subtitle);
            else
                byVideo[owner.Video].Add(new SubtitleFile(subtitle, SubtitleLanguage.FromFileName(name[owner.Base.Length..])));
        }

        var scanned = videos
            .Select(v => new ScannedVideo(
                v,
                Path.GetRelativePath(root, v),
                // SRT before VTT before ASS, so the plan picks the simplest when a lecture ships several for one language.
                byVideo[v].OrderBy(s => Path.GetExtension(s.FullPath).ToUpperInvariant() switch { ".SRT" => 0, ".VTT" => 1, _ => 2 }).ToList()))
            .OrderBy(v => v.RelativePath, ExplorerOrder.Instance)
            .ToList();

        return new ScanResult(
            scanned,
            orphans.Order(ExplorerOrder.Instance).ToList(),
            unsupported.Order(ExplorerOrder.Instance).ToList(),
            others.Order(ExplorerOrder.Instance).ToList());
    }

    private static bool IsSeparator(char c) => c is '.' or '_' or '-' or ' ' or '[' or '(';

    /// <summary>Windows Explorer's ordering: "Lecture 2" before "Lecture 10", case-insensitive.</summary>
    public sealed class ExplorerOrder : IComparer<string>
    {
        public static ExplorerOrder Instance { get; } = new();

        public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");

#pragma warning disable SYSLIB1054 // DllImport keeps this file free of unsafe code / source-generated marshalling.
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
        private static extern int StrCmpLogicalW(string x, string y);
#pragma warning restore SYSLIB1054
    }
}
