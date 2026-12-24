using TutorArchier.Core.Media;
using TutorArchier.Engine.Media;

namespace TutorArchier.Tests.Media;

public sealed class MediaProberTests
{
    [Fact]
    public void Parse_reads_what_a_join_depends_on()
    {
        const string json = """
            {
              "streams": [
                { "index": 0, "codec_type": "video", "codec_name": "hevc", "width": 1920, "height": 1080, "pix_fmt": "yuv420p",
                  "avg_frame_rate": "30/1", "time_base": "1/1000", "extradata_size": 100, "extradata_hash": "MD5:abc" },
                { "index": 1, "codec_type": "audio", "codec_name": "aac", "profile": "HE-AAC", "sample_rate": "44100", "channels": 2, "time_base": "1/1000" },
                { "index": 2, "codec_type": "audio", "codec_name": "ac3", "sample_rate": "48000", "channels": 6, "time_base": "1/1000" },
                { "index": 3, "codec_type": "subtitle", "codec_name": "subrip", "disposition": { "forced": 1 }, "tags": { "language": "tur" } },
                { "index": 4, "codec_type": "subtitle", "codec_name": "ass", "tags": { "language": "tur" } },
                { "index": 5, "codec_type": "subtitle", "codec_name": "hdmv_pgs_subtitle", "tags": { "language": "eng" } }
              ],
              "format": { "format_name": "matroska,webm", "duration": "12.5" }
            }
            """;

        var info = MediaProber.Parse(json, 1000)!;

        Assert.Equal("MD5:abc", info.Video!.ExtradataHash);
        Assert.Equal((1, "aac", "HE-AAC"), (info.Audio!.Index, info.Audio.Codec, info.Audio.Profile)); // the first one
        Assert.Equal(2, info.AudioStreamCount);
        Assert.Equal(3, info.EmbeddedSubtitleCount);
        // Pictures can't become text, and the full track comes before the forced one.
        Assert.Equal([new EmbeddedSubtitle(4, "tr"), new EmbeddedSubtitle(3, "tr")], info.TextSubtitles);
    }

    [Fact]
    public void Length_is_that_of_picture_and_sound()
    {
        // MP4: the chapter track runs to the planned end although the video stopped early.
        const string mp4 = """
            { "streams": [
              { "codec_type": "video", "duration": "60.0" }, { "codec_type": "audio", "duration": "60.02" }, { "codec_type": "data", "duration": "180.0" } ] }
            """;
        const string mkv = """
            { "streams": [
              { "codec_type": "video", "tags": { "DURATION": "01:00:02.500000000" } }, { "codec_type": "subtitle", "tags": { "DURATION": "02:00:00.000000000" } } ] }
            """;

        Assert.Equal(TimeSpan.FromSeconds(60.02), MediaProber.ParseLength(mp4));
        Assert.Equal(TimeSpan.FromSeconds(3602.5), MediaProber.ParseLength(mkv));
        Assert.Null(MediaProber.ParseLength("""{ "streams": [] }"""));
    }
}
