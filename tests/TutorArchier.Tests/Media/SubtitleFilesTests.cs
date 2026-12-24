using System.Text;
using TutorArchier.Engine.Media;

namespace TutorArchier.Tests.Media;

public sealed class SubtitleFilesTests
{
    [Fact]
    public void Srt_and_vtt_parse_to_the_same_cues()
    {
        const string srt = "1\r\n00:00:01,500 --> 00:00:03,000\r\n<i>Merhaba</i>\r\ndünya\r\n\r\n2\r\n00:01:00,000 --> 00:01:02,250\r\nİkinci\r\n";
        const string vtt = "WEBVTT\n\nNOTE generated\n\nintro\n00:01.500 --> 00:03.000 align:start\n<i>Merhaba</i>\ndünya\n\n01:00.000 --> 01:02.250\n<v Narrator>İkinci</v>\n";

        var expected = new[]
        {
            new SubtitleCue(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), "<i>Merhaba</i>\ndünya"),
            new SubtitleCue(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(62.25), "İkinci"),
        };
        Assert.Equal(expected, SubtitleFiles.Parse(srt));
        Assert.Equal(expected, SubtitleFiles.Parse(vtt));
    }

    [Fact]
    public void Code_in_the_text_stays_and_styling_goes()
    {
        const string srt = "1\n00:00:01,5 --> 00:00:03,000\n{\\an8}<font color=\"#fff\">Bir <div> ve List<string></font>\n";
        const string vtt = "WEBVTT\n\n00:01.500 --> 00:03.000\n<c.yellow>Bir &lt;div&gt; ve</c> <00:00:02.000>List&lt;string&gt;\n";

        var expected = new[] { new SubtitleCue(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), "Bir <div> ve List<string>") };
        Assert.Equal(expected, SubtitleFiles.Parse(srt));
        Assert.Equal(expected, SubtitleFiles.Parse(vtt));
    }

    [Fact]
    public void Ass_dialogue_is_read_in_time_order_without_its_styling()
    {
        const string ass = """
            [Script Info]
            Title: x

            [V4+ Styles]
            Format: Name, Fontname
            Style: Default,Arial

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:01:00.00,0:01:02.25,Default,,0,0,0,,{\an8\b1}İkinci,\Nvirgüllü
            Comment: 0,0:00:00.00,0:00:01.00,Default,,0,0,0,,not
            Dialogue: 0,0:00:05.00,0:00:06.00,Default,,0,0,0,,{\p1}m 0 0 l 100 0{\p0}
            Dialogue: 0,0:00:01.50,0:00:03.00,Default,,0,0,0,,Merhaba
            """;

        Assert.Equal(
            [
                new SubtitleCue(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3), "Merhaba"),
                new SubtitleCue(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(62.25), "İkinci,\nvirgüllü"),
            ],
            SubtitleFiles.ParseAss(ass));
    }

    [Fact]
    public void Utf16_is_recognised_by_its_byte_order_mark()
    {
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
            Assert.Equal("Şimdi ığdır", SubtitleFiles.Decode([.. encoding.GetPreamble(), .. encoding.GetBytes("Şimdi ığdır")]));
    }

    [Fact]
    public void Non_utf8_bytes_are_read_as_turkish_windows_1254()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(1254).GetBytes("Şimdi ığdır");

        Assert.Equal("Şimdi ığdır", SubtitleFiles.Decode(bytes));
        Assert.Equal("Şimdi ığdır", SubtitleFiles.Decode(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("Şimdi ığdır")).ToArray()));
    }
}
