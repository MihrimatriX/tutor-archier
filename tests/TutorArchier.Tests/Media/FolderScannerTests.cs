using TutorArchier.Engine.Media;

namespace TutorArchier.Tests.Media;

public sealed class FolderScannerTests
{
    private const string Root = @"C:\Course";

    [Fact]
    public void Subtitles_pair_with_their_video_and_carry_a_language()
    {
        var result = FolderScanner.Match(Root,
        [
            @"C:\Course\01 Intro.mp4",
            @"C:\Course\01 Intro.en.srt",
            @"C:\Course\01 Intro_tr.vtt",
            @"C:\Course\01 Intro [Turkish].srt",
            @"C:\Course\01 Introduction.mp4",
            @"C:\Course\01 Introduction.srt",
            @"C:\Course\notes.srt",
            @"C:\Course\01 Intro.ass",
            @"C:\Course\01 Intro.sup",
            @"C:\Course\code\main.py",
        ]);

        var intro = result.Videos.Single(v => v.RelativePath == "01 Intro.mp4");
        // The longest matching video name wins, so "01 Introduction.srt" isn't stolen by "01 Intro".
        Assert.Equal(["en", "tr", "tr", ""], intro.Subtitles.Select(s => s.Language));
        Assert.Equal([".srt", ".srt", ".vtt", ".ass"], intro.Subtitles.Select(s => Path.GetExtension(s.FullPath))); // the plan takes the first of a language
        Assert.Equal([""], result.Videos.Single(v => v.RelativePath == "01 Introduction.mp4").Subtitles.Select(s => s.Language));
        Assert.Equal([@"C:\Course\notes.srt"], result.OrphanSubtitles);
        Assert.Equal([@"C:\Course\01 Intro.sup"], result.UnsupportedSubtitles);
        Assert.Equal([@"C:\Course\code\main.py"], result.OtherFiles);
    }

    [Fact]
    public void Typescript_is_not_a_video()
    {
        var root = Directory.CreateTempSubdirectory("tutorarchier-ts").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "app.component.ts"), "Go: " + new string('x', 400)); // 'G' is 0x47, the sync byte
            var stream = new byte[188 * 3];
            stream[0] = stream[188] = stream[376] = 0x47;
            File.WriteAllBytes(Path.Combine(root, "01 Intro.ts"), stream);

            var result = FolderScanner.Scan(root);

            Assert.Equal(["01 Intro.ts"], result.Videos.Select(v => v.RelativePath));
            Assert.Equal(["app.component.ts"], result.OtherFiles.Select(Path.GetFileName));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Videos_are_in_explorer_order_across_folders()
    {
        var result = FolderScanner.Match(Root,
        [
            @"C:\Course\Section 10\1 a.mp4",
            @"C:\Course\Section 2\10 b.mp4",
            @"C:\Course\Section 2\9 c.mp4",
        ]);

        Assert.Equal([@"Section 2\9 c.mp4", @"Section 2\10 b.mp4", @"Section 10\1 a.mp4"], result.Videos.Select(v => v.RelativePath));
    }

    [Theory]
    [InlineData(".en", "en")]
    [InlineData("_English", "en")]
    [InlineData(" - eng-US", "en")]
    [InlineData(".tr", "tr")]
    [InlineData("_Türkçe", "tr")]
    [InlineData(".de", "de")]
    [InlineData("", "")]
    [InlineData(" (2)", "")]
    public void Language_comes_from_the_name_suffix(string suffix, string expected) =>
        Assert.Equal(expected, SubtitleLanguage.FromFileName(suffix));

    [Theory]
    [InlineData("tur", "tr", "tur")]
    [InlineData("en-US", "en", "eng")]
    [InlineData("deu", "de", "ger")]
    [InlineData("ger", "de", "ger")]
    [InlineData("und", "", "und")]
    [InlineData(null, "", "und")]
    public void Stream_tags_become_two_letters_and_back(string? tag, string language, string iso)
    {
        Assert.Equal(language, SubtitleLanguage.FromTag(tag));
        Assert.Equal(iso, SubtitleLanguage.ToIso6392(language));
    }
}
