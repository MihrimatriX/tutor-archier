using System.Text.RegularExpressions;

namespace TutorArchier.Engine.Media;

/// <summary>
/// Subtitle languages are two-letter codes here ("en", "tr"), "" when unknown. Containers use three letters,
/// and file names use anything people type.
/// </summary>
internal static partial class SubtitleLanguage
{
    /// <summary>ISO 639-2/B, the variant Matroska asks for ("ger", not "deu").</summary>
    private static readonly Dictionary<string, string> ThreeLetter = new(StringComparer.Ordinal)
    {
        ["en"] = "eng", ["tr"] = "tur", ["de"] = "ger", ["fr"] = "fre", ["es"] = "spa", ["it"] = "ita", ["ru"] = "rus",
        ["pt"] = "por", ["ar"] = "ara", ["nl"] = "dut", ["pl"] = "pol", ["ja"] = "jpn", ["zh"] = "chi", ["ko"] = "kor",
        ["hi"] = "hin", ["id"] = "ind", ["sv"] = "swe", ["uk"] = "ukr", ["ro"] = "rum", ["el"] = "gre", ["cs"] = "cze",
        ["hu"] = "hun", ["vi"] = "vie", ["he"] = "heb", ["fa"] = "per", ["az"] = "aze",
    };

    /// <summary>The 639-2/T spellings some muxers write instead.</summary>
    private static readonly Dictionary<string, string> Terminology = new(StringComparer.Ordinal)
    {
        ["deu"] = "de", ["fra"] = "fr", ["nld"] = "nl", ["zho"] = "zh", ["ron"] = "ro", ["ell"] = "el", ["ces"] = "cs", ["fas"] = "fa",
    };

    /// <summary>"_en", ".English", " [tr]", "-eng-US" → language code; anything unrecognised → "".</summary>
    public static string FromFileName(string suffix)
    {
        foreach (var token in Words().Matches(suffix).Select(m => m.Value.ToLowerInvariant()))
        {
            switch (token)
            {
                case "en" or "eng" or "english" or "ingilizce":
                    return "en";
                case "tr" or "tur" or "turkish" or "turkce" or "türkçe":
                    return "tr";
                case { Length: 2 }:
                    return token;
            }
        }
        return "";
    }

    /// <summary>A stream's language tag: "eng", "en" or "en-US" → "en"; "und" or missing → "".</summary>
    public static string FromTag(string? tag)
    {
        var code = tag?.Split('-', '_')[0].Trim().ToLowerInvariant() ?? "";
        if (code.Length == 2)
            return code;
        return Terminology.GetValueOrDefault(code) ?? ThreeLetter.FirstOrDefault(p => p.Value == code).Key ?? "";
    }

    /// <summary>What containers want; "und" when the language is unknown.</summary>
    public static string ToIso6392(string language) => ThreeLetter.GetValueOrDefault(language, "und");

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Words();
}
