using System.Globalization;
using System.Text.RegularExpressions;
using CdBurner.Core.DvdVideo;
using CdBurner.Core.Subtitles;

namespace CdBurner.Core.BluRayVideo;

/// <summary>A chapter entry parsed from an input movie container.</summary>
public sealed record BdmvSourceChapter(TimeSpan Start, TimeSpan End, string? Title);

/// <summary>Metadata extracted from a single read-only <c>ffmpeg -hide_banner -i</c> report.</summary>
public sealed record BdmvSourceInfo(
    VideoColorInfo Color,
    TimeSpan? Duration,
    IReadOnlyList<BdmvSourceChapter> Chapters);

/// <summary>
/// Parses duration, colour space, and chapter timestamps from FFmpeg's input report without invoking a second probe.
/// </summary>
public static partial class BdmvSourceProbe
{
    [GeneratedRegex(@"Duration:\s*(?<h>\d+):(?<m>\d+):(?<s>\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"Chapter\s+#\d+:\d+:\s*start\s+(?<start>\d+(?:\.\d+)?),\s*end\s+(?<end>\d+(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex ChapterRegex();

    /// <summary>Parses FFmpeg's stderr report lines.</summary>
    public static BdmvSourceInfo ParseReport(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var list = lines as IReadOnlyList<string> ?? lines.ToList();
        var color = HdrToneMapping.ParseFfmpegInputReport(list);
        TimeSpan? duration = null;
        var chapters = new List<BdmvSourceChapter>();

        TimeSpan? pendingStart = null;
        TimeSpan? pendingEnd = null;
        string? pendingTitle = null;
        bool inChapterMeta = false;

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
                if (double.TryParse(cm.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double startSec) &&
                    double.TryParse(cm.Groups["end"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double endSec))
                {
                    pendingStart = TimeSpan.FromSeconds(startSec);
                    pendingEnd = TimeSpan.FromSeconds(endSec);
                }
                continue;
            }

            if (pendingStart.HasValue)
            {
                string trimmed = raw.TrimStart();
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
                if (trimmed.StartsWith("Stream #", StringComparison.Ordinal) || trimmed.StartsWith("Output #", StringComparison.Ordinal))
                {
                    FlushChapter();
                }
            }
        }
        FlushChapter();

        return new BdmvSourceInfo(color, duration, chapters);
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
