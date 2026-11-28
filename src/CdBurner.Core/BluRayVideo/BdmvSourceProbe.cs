using System.Globalization;
using System.Text.RegularExpressions;
using CdBurner.Core.DvdVideo;
using CdBurner.Core.Subtitles;

namespace CdBurner.Core.BluRayVideo;

/// <summary>An embedded PGS bitmap subtitle stream discovered inside an input movie container.</summary>
public sealed record BdmvSourceSubtitleStream(int StreamIndex, string Language, string Codec, string? Title);

/// <summary>A chapter entry parsed from an input movie container.</summary>
public sealed record BdmvSourceChapter(TimeSpan Start, TimeSpan End, string? Title);

/// <summary>Metadata extracted from a single read-only <c>ffmpeg -hide_banner -i</c> report.</summary>
public sealed record BdmvSourceInfo(
    VideoColorInfo Color,
    TimeSpan? Duration,
    IReadOnlyList<BdmvSourceChapter> Chapters)
{
    /// <summary>Embedded PGS subtitle streams (<c>hdmv_pgs_subtitle</c>) discovered in the source container.</summary>
    public IReadOnlyList<BdmvSourceSubtitleStream> EmbeddedPgsSubtitles { get; init; } = Array.Empty<BdmvSourceSubtitleStream>();
}

/// <summary>
/// Parses duration, colour space, embedded PGS subtitle streams, and chapter timestamps from FFmpeg's input report without invoking a second probe.
/// </summary>
public static partial class BdmvSourceProbe
{
    [GeneratedRegex(@"Duration:\s*(?<h>\d+):(?<m>\d+):(?<s>\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"Chapter\s+#\d+:\d+:\s*start\s+(?<start>\d+(?:\.\d+)?),\s*end\s+(?<end>\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ChapterRegex();

    [GeneratedRegex(@"Stream\s+#0:(?<idx>\d+)(?:\((?<lang>[a-zA-Z]{2,3})\))?(?:\[[^\]]*\])?:\s*Subtitle:\s*(?<codec>[^\s,]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SubtitleStreamRegex();

    /// <summary>Parses FFmpeg's stderr report lines.</summary>
    public static BdmvSourceInfo ParseReport(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var list = lines as IReadOnlyList<string> ?? lines.ToList();
        var color = HdrToneMapping.ParseFfmpegInputReport(list);
        TimeSpan? duration = null;
        var chapters = new List<BdmvSourceChapter>();
        var pgsSubtitles = new List<BdmvSourceSubtitleStream>();

        TimeSpan? pendingStart = null;
        TimeSpan? pendingEnd = null;
        string? pendingTitle = null;
        bool inChapterMeta = false;

        int? pendingSubIndex = null;
        string? pendingSubLang = null;
        string? pendingSubCodec = null;
        string? pendingSubTitle = null;
        bool inSubMeta = false;

        void FlushChapter()
        {
            if (pendingStart is { } s && pendingEnd is { } e)
            {
                chapters.Add(new BdmvSourceChapter(s, e, pendingTitle));
            }
            pendingStart = null;
            pendingEnd = null;
            pendingTitle = null;
            inChapterMeta = false;
        }

        void FlushSubtitle()
        {
            if (pendingSubIndex is { } idx && !string.IsNullOrEmpty(pendingSubCodec))
            {
                string normLang = DvdLanguageCodes.NormalizeIso639Part2(string.IsNullOrWhiteSpace(pendingSubLang) ? "eng" : pendingSubLang);
                pgsSubtitles.Add(new BdmvSourceSubtitleStream(idx, normLang, pendingSubCodec, pendingSubTitle));
            }
            pendingSubIndex = null;
            pendingSubLang = null;
            pendingSubCodec = null;
            pendingSubTitle = null;
            inSubMeta = false;
        }

        foreach (string raw in list)
        {
            if (duration == null)
            {
                var dm = DurationRegex().Match(raw);
                if (dm.Success &&
                    int.TryParse(dm.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                    int.TryParse(dm.Groups["m"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                    double.TryParse(dm.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                {
                    duration = TimeSpan.FromHours(h) + TimeSpan.FromMinutes(m) + TimeSpan.FromSeconds(sec);
                }
            }

            var cm = ChapterRegex().Match(raw);
            if (cm.Success)
            {
                FlushChapter();
                FlushSubtitle();
                if (double.TryParse(cm.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double startSec) &&
                    double.TryParse(cm.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double endSec))
                {
                    pendingStart = TimeSpan.FromSeconds(startSec);
                    pendingEnd = TimeSpan.FromSeconds(endSec);
                }
                continue;
            }

            string trimmed = raw.TrimStart();
            if (trimmed.StartsWith("Stream #", StringComparison.Ordinal))
            {
                FlushChapter();
                FlushSubtitle();
                var sm = SubtitleStreamRegex().Match(trimmed);
                if (sm.Success &&
                    int.TryParse(sm.Groups["idx"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int subIdx) &&
                    string.Equals(sm.Groups["codec"].Value, "hdmv_pgs_subtitle", StringComparison.OrdinalIgnoreCase))
                {
                    pendingSubIndex = subIdx;
                    pendingSubLang = sm.Groups["lang"].Success ? sm.Groups["lang"].Value : null;
                    pendingSubCodec = sm.Groups["codec"].Value;
                }
                continue;
            }

            if (trimmed.StartsWith("Output #", StringComparison.Ordinal))
            {
                FlushChapter();
                FlushSubtitle();
                continue;
            }

            if (pendingStart.HasValue)
            {
                if (trimmed.StartsWith("Metadata:", StringComparison.Ordinal))
                {
                    inChapterMeta = true;
                    continue;
                }
                if (inChapterMeta && trimmed.StartsWith("title", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = trimmed.IndexOf(':');
                    if (colon >= 0)
                    {
                        pendingTitle = trimmed[(colon + 1)..].Trim();
                    }
                    continue;
                }
            }

            if (pendingSubIndex.HasValue)
            {
                if (trimmed.StartsWith("Metadata:", StringComparison.Ordinal))
                {
                    inSubMeta = true;
                    continue;
                }
                if (inSubMeta && trimmed.StartsWith("title", StringComparison.OrdinalIgnoreCase))
                {
                    int colon = trimmed.IndexOf(':');
                    if (colon >= 0)
                    {
                        pendingSubTitle = trimmed[(colon + 1)..].Trim();
                    }
                    continue;
                }
                if (!trimmed.StartsWith("Side data", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith("DISPLAYMATRIX", StringComparison.OrdinalIgnoreCase))
                {
                    inSubMeta = false;
                }
            }
        }
        FlushChapter();
        FlushSubtitle();

        return new BdmvSourceInfo(color, duration, chapters)
        {
            EmbeddedPgsSubtitles = pgsSubtitles,
        };
    }

    /// <summary>Runs <c>ffmpeg -hide_banner -i &lt;movie&gt;</c> once and returns the parsed metadata.</summary>
    public static async Task<BdmvSourceInfo> ProbeAsync(
        IExternalToolRunner runner,
        string ffmpeg,
        string moviePath,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var lines = new List<string>();
        await runner.RunAsync(ffmpeg, HdrToneMapping.ProbeArguments(moviePath), workingDirectory, lines.Add, cancellationToken).ConfigureAwait(false);
        return ParseReport(lines);
    }
}
