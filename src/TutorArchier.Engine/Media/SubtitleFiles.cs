using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace TutorArchier.Engine.Media;

public sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>Reads SRT/VTT/ASS cues and writes SRT. Only timing and text survive; styling beyond i/b/u is dropped.</summary>
public static partial class SubtitleFiles
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly Encoding Turkish = LoadCodePage(1254);

    public static IReadOnlyList<SubtitleCue> Read(string path)
    {
        var text = Decode(File.ReadAllBytes(path));
        return Path.GetExtension(path).ToUpperInvariant() is ".ASS" or ".SSA" ? ParseAss(text) : Parse(text);
    }

    public static void WriteSrt(string path, IEnumerable<SubtitleCue> cues)
    {
        var builder = new StringBuilder();
        var number = 1;
        foreach (var cue in cues)
        {
            builder.Append(number++).Append('\n')
                .Append(Timestamp(cue.Start)).Append(" --> ").Append(Timestamp(cue.End)).Append('\n')
                .Append(cue.Text).Append("\n\n");
        }
        File.WriteAllText(path, builder.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// UTF-8 when the bytes are valid UTF-8, otherwise Windows-1254: Turkish subtitles made with older
    /// tools are almost always in that code page, and reading them as UTF-8 would mangle ş, ğ, ı.
    /// UTF-16 ("Unicode" in Notepad) is recognised by its byte order mark.
    /// </summary>
    internal static string Decode(byte[] bytes)
    {
        if (bytes is [0xFF, 0xFE, ..])
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes is [0xFE, 0xFF, ..])
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return StrictUtf8.GetString(bytes).TrimStart('﻿');
        }
        catch (DecoderFallbackException)
        {
            return Turkish.GetString(bytes);
        }
    }

    private static Encoding LoadCodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage);
    }

    internal static IReadOnlyList<SubtitleCue> Parse(string text)
    {
        var cues = new List<SubtitleCue>();
        // VTT writes a literal "<div>" as "&lt;div&gt;"; SRT has no escapes.
        var escaped = text.StartsWith("WEBVTT", StringComparison.Ordinal);
        foreach (var block in BlankLines().Split(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')))
        {
            var lines = block.Split('\n');
            var timingLine = Array.FindIndex(lines, line => line.Contains("-->", StringComparison.Ordinal));
            if (timingLine < 0 || Timing().Match(lines[timingLine]) is not { Success: true } timing)
                continue; // WEBVTT header, NOTE/STYLE blocks, garbage

            var body = Tags().Replace(string.Join('\n', lines.Skip(timingLine + 1)).Trim(), "");
            if (escaped)
                body = WebUtility.HtmlDecode(body);
            if (body.Length == 0)
                continue;

            var start = Time(timing, 1);
            var end = Time(timing, 5);
            if (end > start)
                cues.Add(new SubtitleCue(start, end, body));
        }
        return cues;
    }

    /// <summary>
    /// The "Dialogue:" lines of an ASS/SSA script, without their styling. Drawings are skipped: their text is
    /// a list of vector coordinates.
    /// </summary>
    internal static IReadOnlyList<SubtitleCue> ParseAss(string text)
    {
        // The usual column order; a "Format:" line in [Events] overrides it.
        string[] columns = ["layer", "start", "end", "style", "name", "marginl", "marginr", "marginv", "effect", "text"];
        var inEvents = false;
        var cues = new List<SubtitleCue>();
        foreach (var line in text.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('['))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inEvents)
                continue;
            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                columns = line["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                continue;
            }
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;

            // Text is the last column and may contain commas itself.
            var fields = line["Dialogue:".Length..].Split(',', columns.Length);
            var (startAt, endAt, textAt) = (Array.IndexOf(columns, "start"), Array.IndexOf(columns, "end"), Array.IndexOf(columns, "text"));
            if (fields.Length != columns.Length || startAt < 0 || endAt < 0 || textAt < 0
                || Timing().Match($"{fields[startAt].Trim()} --> {fields[endAt].Trim()}") is not { Success: true } timing
                || AssDrawing().IsMatch(fields[textAt]))
                continue;

            var body = AssOverrides().Replace(fields[textAt], "")
                .Replace(@"\N", "\n", StringComparison.Ordinal)
                .Replace(@"\n", "\n", StringComparison.Ordinal)
                .Replace(@"\h", " ", StringComparison.Ordinal)
                .Trim();
            var (start, end) = (Time(timing, 1), Time(timing, 5));
            if (body.Length > 0 && end > start)
                cues.Add(new SubtitleCue(start, end, body));
        }
        // Scripts are often grouped by style or speaker rather than by time.
        return cues.OrderBy(c => c.Start).ToList();
    }

    private static TimeSpan Time(Match match, int first)
    {
        int Group(int offset) => match.Groups[first + offset].Success
            ? int.Parse(match.Groups[first + offset].Value, CultureInfo.InvariantCulture)
            : 0;
        // A fraction, not a count: ".5" is 500 ms and ASS's ".25" is 250 ms.
        var milliseconds = int.Parse(match.Groups[first + 3].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
        return new TimeSpan(0, Group(0), Group(1), Group(2), milliseconds);
    }

    private static string Timestamp(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00},{time.Milliseconds:000}");

    [GeneratedRegex(@"\n[ \t]*\n+")]
    private static partial Regex BlankLines();

    // Hours are optional in VTT ("01:02.500"); SRT uses a comma, VTT and ASS a dot. ASS has two decimals, sloppy SRTs fewer than three.
    [GeneratedRegex(@"(?:(\d+):)?(\d{1,2}):(\d{2})[,.](\d{1,3})\s*-->\s*(?:(\d+):)?(\d{1,2}):(\d{2})[,.](\d{1,3})")]
    private static partial Regex Timing();

    // Font and VTT voice/class/timestamp tags and "{\an8}" overrides would show up literally. Only those are removed:
    // in a programming course "<div>" or "List<string>" is what the teacher said.
    [GeneratedRegex(@"</?(?:font|c|v|lang|ruby|rt)(?:[.\s][^>\n]*)?>|<\d[\d:.]*>|\{\\[^}\n]*\}", RegexOptions.IgnoreCase)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\{[^}]*\}")]
    private static partial Regex AssOverrides();

    [GeneratedRegex(@"\\p[1-9]")]
    private static partial Regex AssDrawing();
}
