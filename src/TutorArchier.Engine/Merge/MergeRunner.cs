using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging;
using TutorArchier.Core;
using TutorArchier.Core.Hardware;
using TutorArchier.Engine.Ffmpeg;
using TutorArchier.Engine.Media;

namespace TutorArchier.Engine.Merge;

/// <param name="Fraction">0..1 of the whole job; every step weighs the same.</param>
/// <param name="Text">What's running now; several steps at once are joined with " · ".</param>
public sealed record MergeProgress(double Fraction, string Text);

/// <param name="OutputPath">Where the video ended up; numbered if the planned name was taken in the meantime.</param>
/// <param name="Warnings">What the user should look at although the video was made, e.g. a source that ended early.</param>
public sealed record MergeResult(string OutputPath, IReadOnlyList<string> Warnings);

/// <summary>
/// Runs a <see cref="MergePlan"/>: prepares the segments that need it and zips the resources, several at a time,
/// then joins everything into one MKV (or MP4) with chapters and one subtitle track per language. Each finished step stays
/// on disk, so a resumed job skips it. Source files are only ever read.
/// ffmpeg ends successfully even when it stops reading a damaged input halfway, so lengths are compared with the plan.
/// </summary>
public sealed class MergeRunner(FfmpegRunner runner, ILogger<MergeRunner> logger)
{
    // ponytail: fixed slot counts. Consumer NVENC/AMF chips have one or two engines (more sessions just share them),
    // and x264/x265 already use every core, so a second software encode would only fight the first. Remux and audio
    // steps are disk-bound; two keep a disk busy without making a spinning one seek itself to death.
    private const int HardwareEncodeSlots = 2;
    private const int SoftwareEncodeSlots = 1;
    private const int LightSlots = 2;

    /// <summary>Container and stream lengths differ by a few frames; more than this is missing content.</summary>
    private static readonly TimeSpan LengthTolerance = TimeSpan.FromSeconds(3);

    /// <summary>Already compressed: deflating them again costs time and saves nothing.</summary>
    private static readonly HashSet<string> Stored = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".gz", ".xz", ".bz2", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac",
        ".mp4", ".m4v", ".mkv", ".webm", ".mov", ".avi", ".ts", ".flv", ".wmv", ".mpg", ".mpeg",
    };

    /// <param name="onStepCompleted">Called with the new completed-step count after each step, never concurrently.</param>
    public async Task<MergeResult> RunAsync(
        FfmpegInfo ffmpeg,
        MergePlan plan,
        Action<MergeProgress> onProgress,
        Action<int> onStepCompleted,
        CancellationToken cancellationToken = default)
    {
        CheckSources(plan);
        Directory.CreateDirectory(plan.WorkDirectory);
        var prepared = plan.Prepared;
        var steps = plan.StepCount;
        var fractions = new double[steps];
        var running = new List<string>();
        var gate = new Lock();
        var completed = 0;

        void Report()
        {
            lock (gate)
                onProgress(new MergeProgress(Math.Clamp(fractions.Sum() / steps, 0, 1), string.Join(" · ", running)));
        }

        // Kept on disk with the parts: the lecture that ended early may have been prepared before a pause.
        var warningsPath = Path.Combine(plan.WorkDirectory, "warnings.txt");
        void Warn(string warning)
        {
            logger.LogWarning("{Output}: {Warning}", plan.OutputPath, warning);
            lock (gate)
                File.AppendAllLines(warningsPath, [warning]);
        }

        // Steps run in any order, so the files on disk say what's done: each one only leaves ".partial" on success.
        async Task Step(int step, string text, string donePath, Func<Action<double>, CancellationToken, Task> work, CancellationToken token)
        {
            if (File.Exists(donePath))
            {
                lock (gate)
                {
                    fractions[step] = 1;
                    onStepCompleted(++completed);
                }
                return;
            }

            lock (gate)
                running.Add(text);
            Report();
            try
            {
                await work(f => { lock (gate) fractions[step] = Math.Clamp(f, 0, 1); Report(); }, token);
            }
            finally
            {
                lock (gate)
                    running.Remove(text);
            }

            lock (gate)
            {
                fractions[step] = 1;
                onStepCompleted(++completed);
            }
            Report();
        }

        // One failure stops the siblings too, instead of encoding for an hour toward a join that can't happen.
        using var failFast = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        async Task Lane(IEnumerable<int> items, int slots)
        {
            try
            {
                await Parallel.ForEachAsync(
                    items,
                    new ParallelOptions { MaxDegreeOfParallelism = slots, CancellationToken = failFast.Token },
                    async (i, token) =>
                    {
                        var segment = prepared[i];
                        var verb = segment.Action == SegmentAction.EncodeVideo ? "kodlanıyor" : "hazırlanıyor";
                        await Step(i, $"{segment.Title} {verb}", segment.EncodedPath!, (report, t) => PrepareAsync(ffmpeg, segment, report, Warn, t), token);
                    });
            }
            catch
            {
                await failFast.CancelAsync();
                throw;
            }
        }

        // Steps that aren't tied to one segment, next to the encodes.
        Task Side(int step, string text, string donePath, Func<Action<double>, CancellationToken, Task> work) => Task.Run(async () =>
        {
            try
            {
                await Step(step, text, donePath, work, failFast.Token);
            }
            catch
            {
                await failFast.CancelAsync();
                throw;
            }
        }, failFast.Token);

        var hardware = plan.EncoderId is { } id && EncoderCatalog.Find(id) is { IsHardware: true };
        var indices = Enumerable.Range(0, prepared.Count).ToList();
        var lanes = new List<Task>
        {
            Lane(indices.Where(i => prepared[i].Action == SegmentAction.EncodeVideo), hardware ? HardwareEncodeSlots : SoftwareEncodeSlots),
            Lane(indices.Where(i => prepared[i].Action != SegmentAction.EncodeVideo), LightSlots),
        };
        var next = prepared.Count;
        if (plan.Resources is { } resources)
        {
            // A marker, not the zip itself: a file with the zip's name may be somebody else's.
            var done = Path.Combine(plan.WorkDirectory, "resources.done");
            lanes.Add(Side(next++, "Ek dosyalar zipleniyor", done, (report, t) => ZipAsync(plan, resources, done, report, Warn, t)));
        }
        if (plan.Extractions is { } extractions)
        {
            var done = Path.Combine(plan.WorkDirectory, "embedded.done");
            lanes.Add(Side(next, "Gömülü altyazılar çıkarılıyor", done, (report, t) => ExtractSubtitlesAsync(ffmpeg, plan, extractions, done, report, Warn, t)));
        }
        // A faulted lane wins over the ones it cancelled, so the real error is the one reported.
        await Task.WhenAll(lanes);

        const string joining = "Bölümler tek dosyada birleştiriliyor";
        lock (gate)
            running.Add(joining);
        Report();
        var output = await JoinAsync(ffmpeg, plan, f => { lock (gate) fractions[steps - 1] = Math.Clamp(f, 0, 1); Report(); }, Warn, cancellationToken);
        onStepCompleted(steps);

        var warnings = File.Exists(warningsPath) ? File.ReadAllLines(warningsPath).Distinct().ToList() : [];
        AppPaths.TryDeleteDirectory(plan.WorkDirectory);
        logger.LogInformation("Merged {Count} videos into {Output}", plan.Segments.Count, output);
        return new MergeResult(output, warnings);
    }

    /// <summary>
    /// A job can wait for days. Moved files or an unplugged drive should stop it right away, not after hours of
    /// encoding when the join gets to them.
    /// </summary>
    private static void CheckSources(MergePlan plan)
    {
        var extracted = (plan.Extractions ?? []).Select(e => e.OutputPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = plan.Segments
            .Where(s => s.EncodedPath is null || !File.Exists(s.EncodedPath))
            .Select(s => s.SourcePath)
            .Concat(plan.SubtitleTracks.SelectMany(t => t.Files).OfType<string>().Where(f => !extracted.Contains(f)))
            .Where(f => !File.Exists(f))
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Kaynak dosya bulunamadı: {missing[0]}{(missing.Count > 1 ? $" (ve {missing.Count - 1} dosya daha)" : "")}. Dosyayı geri koyup Devam et'e bas ya da klasörü yeniden kuyruğa ekle.");
        }
    }

    private async Task PrepareAsync(FfmpegInfo ffmpeg, MergeSegment segment, Action<double> report, Action<string> warn, CancellationToken cancellationToken)
    {
        var partial = segment.EncodedPath + ".partial";
        var result = await runner.RunAsync(
            ffmpeg.FfmpegPath,
            segment.Arguments!,
            new FfmpegRunOptions { LowPriority = true, OnProgress = p => report(p.OutTime / segment.Duration) },
            cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"{segment.Title} dönüştürülemedi: {LastLine(result.StdErr)}");
        if (await LengthAsync(ffmpeg, partial, cancellationToken) is { } length && segment.Duration - length > LengthTolerance)
            warn($"{segment.Title}: süresi {Clock(segment.Duration)} görünüyor ama {Clock(length)} kadarı okunabildi; dosya eksik ya da bozuk olabilir.");

        File.Move(partial, segment.EncodedPath!, overwrite: true);
    }

    /// <summary>How far picture and sound really go in a file we wrote; null when ffprobe can't tell.</summary>
    private async Task<TimeSpan?> LengthAsync(FfmpegInfo ffmpeg, string path, CancellationToken cancellationToken)
    {
        var probe = await runner.RunAsync(
            ffmpeg.FfprobePath, ["-v", "error", "-print_format", "json", "-show_streams", path], cancellationToken: cancellationToken);
        return probe.Success ? MediaProber.ParseLength(probe.StdOut) : null;
    }

    /// <summary>
    /// Writes the embedded text subtitles out as SRT, one ffmpeg run per lecture. A track that can't be read costs
    /// its lecture's subtitles, not the whole job.
    /// </summary>
    private async Task ExtractSubtitlesAsync(
        FfmpegInfo ffmpeg, MergePlan plan, IReadOnlyList<SubtitleExtraction> extractions, string donePath, Action<double> report, Action<string> warn, CancellationToken cancellationToken)
    {
        var lectures = extractions.GroupBy(e => e.SourcePath, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < lectures.Count; i++)
        {
            var args = new List<string> { "-hide_banner", "-v", "error", "-y", "-i", lectures[i].Key };
            foreach (var extraction in lectures[i])
                args.AddRange(["-map", string.Create(CultureInfo.InvariantCulture, $"0:{extraction.StreamIndex}"), "-c:s", "srt", "-f", "srt", extraction.OutputPath]);

            var result = await runner.RunAsync(ffmpeg.FfmpegPath, args, new FfmpegRunOptions { LowPriority = true }, cancellationToken);
            if (!result.Success)
            {
                var title = plan.Segments.First(s => string.Equals(s.SourcePath, lectures[i].Key, StringComparison.OrdinalIgnoreCase)).Title;
                warn($"{title}: videonun içindeki altyazı okunamadı ({LastLine(result.StdErr)}).");
            }
            report((i + 1.0) / lectures.Count);
        }
        await File.WriteAllTextAsync(donePath, "", cancellationToken);
    }

    /// <summary>
    /// Written inside the work folder first, so cancelling the job cleans it up with the rest. Fastest deflate, and
    /// none at all for files that are compressed already: this is about keeping the files, not about size.
    /// </summary>
    private static async Task ZipAsync(
        MergePlan plan, ResourceBundle resources, string donePath, Action<double> report, Action<string> warn, CancellationToken cancellationToken)
    {
        var partial = Path.Combine(plan.WorkDirectory, "resources.zip.partial");
        File.Delete(partial); // a run cut off mid-zip; Create mode won't open an existing file
        long done = 0;
        await using (var zip = await ZipFile.OpenAsync(partial, ZipArchiveMode.Create, cancellationToken))
        {
            foreach (var file in resources.Files)
            {
                var name = Path.GetRelativePath(resources.Root, file).Replace(Path.DirectorySeparatorChar, '/');
                try
                {
                    var level = Stored.Contains(Path.GetExtension(file)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest;
                    await zip.CreateEntryFromFileAsync(file, name, level, cancellationToken);
                    done += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Deleted since the analysis; the rest is still worth keeping.
                    warn($"{name} zip'e konamadı: dosya artık yerinde değil.");
                }
                report(resources.Bytes == 0 ? 1 : (double)done / resources.Bytes);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(resources.ArchivePath)!);
        await File.WriteAllTextAsync(donePath, MoveToFreeName(partial, resources.ArchivePath), CancellationToken.None);
    }

    /// <summary>
    /// Never overwrites: the name was free when the job was planned, but that may be days ago. Hours of work shouldn't
    /// fail over a name either, so the file gets the next free number.
    /// </summary>
    internal static string MoveToFreeName(string source, string target)
    {
        foreach (var path in MergePlanner.Numbered(target))
        {
            try
            {
                File.Move(source, path, overwrite: false);
                return path;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken; try the next one.
            }
        }
        throw new InvalidOperationException("unreachable: the numbering never ends");
    }

    /// <returns>The finished video's path.</returns>
    private async Task<string> JoinAsync(FfmpegInfo ffmpeg, MergePlan plan, Action<double> onFraction, Action<string> warn, CancellationToken cancellationToken)
    {
        var work = plan.WorkDirectory;
        var list = Path.Combine(work, "segments.ffconcat");
        var chapters = Path.Combine(work, "chapters.ffmeta");
        await File.WriteAllTextAsync(list, ConcatList(plan), new UTF8Encoding(false), cancellationToken);
        await File.WriteAllTextAsync(chapters, ChapterMetadata(plan), new UTF8Encoding(false), cancellationToken);

        var subtitles = new List<(SubtitleTrack Track, string Path)>();
        for (var i = 0; i < plan.SubtitleTracks.Count; i++)
        {
            var cues = ShiftedCues(plan, plan.SubtitleTracks[i], warn).ToList();
            if (cues.Count == 0)
                continue; // only unreadable files for this language; an empty SRT would fail the whole join
            var path = Path.Combine(work, $"subtitles-{i}.srt");
            SubtitleFiles.WriteSrt(path, cues);
            subtitles.Add((plan.SubtitleTracks[i], path));
        }

        // In the work folder (same drive, so the final move is instant): cancelling deletes it with the other parts.
        var mp4 = MergePlanner.IsMp4(plan.OutputPath);
        var joined = Path.Combine(work, mp4 ? "joined.mp4" : "joined.mkv");
        var args = new List<string>
        {
            "-hide_banner", "-v", "error", "-y",
            "-f", "concat", "-safe", "0", "-i", list,
            "-f", "ffmetadata", "-i", chapters,
        };
        foreach (var (_, path) in subtitles)
            args.AddRange(["-i", path]);

        args.AddRange(["-map", "0:V:0"]);
        if (plan.Target.AudioCodec is not null)
            args.AddRange(["-map", "0:a:0"]);
        for (var i = 0; i < subtitles.Count; i++)
            args.AddRange(["-map", $"{i + 2}:0"]);
        args.AddRange(["-map_metadata", "1", "-map_chapters", "1", "-c", "copy"]);
        if (mp4)
        {
            // MP4 text subtitles are mov_text; hvc1 is the HEVC tag Apple players and most TVs insist on. It promises
            // that all parameter sets are in the header, so parts that carry their own have to be hev1.
            args.AddRange(["-c:s", "mov_text"]);
            if (plan.Target.VideoCodec == "hevc")
                args.AddRange(["-tag:v", plan.InBandHevc ? "hev1" : "hvc1"]);
        }
        for (var i = 0; i < subtitles.Count; i++)
        {
            args.AddRange([
                $"-metadata:s:s:{i}", $"language={SubtitleLanguage.ToIso6392(subtitles[i].Track.Language)}",
                $"-metadata:s:s:{i}", $"{(mp4 ? "handler_name" : "title")}={subtitles[i].Track.Title}",
            ]);
        }
        args.AddRange(["-f", mp4 ? "mp4" : "matroska", joined]);

        var total = plan.TotalDuration;
        var result = await runner.RunAsync(
            ffmpeg.FfmpegPath,
            args,
            new FfmpegRunOptions { OnProgress = p => onFraction(p.OutTime / total) },
            cancellationToken);
        if (!result.Success)
            throw new InvalidOperationException($"Birleştirme başarısız: {LastLine(result.StdErr)}");

        // When a part can't be opened or read, the concat demuxer drops it and everything after it, and ffmpeg still
        // exits with 0. Such a video must not be handed over as finished: the user might delete the originals.
        var length = await LengthAsync(ffmpeg, joined, cancellationToken)
            ?? throw new InvalidOperationException("Birleşen dosya doğrulanamadı: süresi okunamıyor.");
        if (CutShortAt(plan, length) is { } lecture)
        {
            throw new InvalidOperationException(
                $"Birleştirme \"{lecture.Title}\" dersinde yarıda kaldı ({Clock(length)} / {Clock(plan.TotalDuration)}). Bu dersin dosyası bozuk ya da eksik olabilir: {lecture.SourcePath}");
        }
        // A re-encoded last lecture that is short has been reported when it was prepared.
        if (plan.TotalDuration - length > LengthTolerance && plan.Segments[^1].Action == SegmentAction.Copy)
            warn($"{plan.Segments[^1].Title}: son ders beklenenden {Clock(plan.TotalDuration - length)} kısa; dosya eksik ya da bozuk olabilir.");

        return MoveToFreeName(joined, plan.OutputPath);
    }

    /// <summary>The lecture the joined video stops in, or null when it reaches the last one.</summary>
    internal static MergeSegment? CutShortAt(MergePlan plan, TimeSpan length)
    {
        var end = TimeSpan.Zero;
        foreach (var segment in plan.Segments.SkipLast(1))
        {
            end += segment.Duration;
            if (length < end - LengthTolerance)
                return segment;
        }
        // Stopping about where the last lecture starts means that one is missing altogether.
        return plan.Segments.Count > 1 && plan.Segments[^1].Duration > LengthTolerance && length < end + TimeSpan.FromSeconds(1) ? plan.Segments[^1] : null;
    }

    /// <summary>
    /// Durations are given explicitly so the join offsets are exactly the ones used for chapters and subtitles.
    /// H.264 parameter sets are made in-band by the demuxer's auto_convert, so segments from different
    /// encoders still decode; HEVC parts bring theirs along when they need to (<see cref="MergePlan.InBandHevc"/>).
    /// </summary>
    internal static string ConcatList(MergePlan plan)
    {
        var builder = new StringBuilder("ffconcat version 1.0\n");
        foreach (var segment in plan.Segments)
        {
            builder.Append("file '").Append(segment.ConcatPath.Replace("'", @"'\''", StringComparison.Ordinal)).Append("'\n");
            builder.Append(CultureInfo.InvariantCulture, $"duration {segment.Duration.TotalSeconds:0.######}\n");
        }
        return builder.ToString();
    }

    internal static string ChapterMetadata(MergePlan plan)
    {
        var builder = new StringBuilder(";FFMETADATA1\n").Append("title=").Append(Escape(plan.Title)).Append('\n');
        var start = TimeSpan.Zero;
        foreach (var segment in plan.Segments)
        {
            var end = start + segment.Duration;
            builder.Append("[CHAPTER]\nTIMEBASE=1/1000\n")
                .Append(CultureInfo.InvariantCulture, $"START={(long)start.TotalMilliseconds}\nEND={(long)end.TotalMilliseconds}\n")
                .Append("title=").Append(Escape(segment.Title)).Append('\n');
            start = end;
        }
        return builder.ToString();

        // ffmetadata treats these as syntax.
        static string Escape(string value) => new StringBuilder(value)
            .Replace("\\", "\\\\").Replace("=", "\\=").Replace(";", "\\;").Replace("#", "\\#").Replace("\n", "\\\n")
            .ToString();
    }

    /// <summary>Each lecture's cues moved to where the lecture starts; cues running past its end are cut there.</summary>
    internal static IEnumerable<SubtitleCue> ShiftedCues(MergePlan plan, SubtitleTrack track, Action<string>? warn = null)
    {
        var embedded = (plan.Extractions ?? []).Select(e => e.OutputPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var offset = TimeSpan.Zero;
        for (var i = 0; i < plan.Segments.Count; i++)
        {
            var duration = plan.Segments[i].Duration;
            if (track.Files[i] is { } file)
            {
                // An embedded one that couldn't be extracted has been reported already.
                var fromVideo = embedded.Contains(file);
                var cues = fromVideo && !File.Exists(file) ? [] : SubtitleFiles.Read(file);
                if (cues.Count == 0 && !fromVideo)
                    warn?.Invoke($"{Path.GetFileName(file)}: içinde okunabilir altyazı bulunamadı.");
                foreach (var cue in cues.Where(c => c.Start < duration))
                    yield return new SubtitleCue(cue.Start + offset, (cue.End < duration ? cue.End : duration) + offset, cue.Text);
            }
            offset += duration;
        }
    }

    /// <summary>"1:02:03", for messages.</summary>
    private static string Clock(TimeSpan time) =>
        string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}");

    internal static string LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "bilinmeyen hata";
}
