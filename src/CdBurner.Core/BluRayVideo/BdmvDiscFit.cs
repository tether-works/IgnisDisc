namespace CdBurner.Core.BluRayVideo;

/// <summary>Planned H.264 average and peak bitrates for fitting a Blu-ray Video or AVCHD compilation onto a disc.</summary>
public sealed record BdmvBitratePlan(int VideoBitrateKbps, int MaxVideoBitrateKbps, long EstimatedTotalBytes);

/// <summary>
/// Plans the average and peak H.264 video bitrate so movies fit comfortably inside a Blu-ray or AVCHD disc's capacity
/// after accounting for audio, PGS subtitles, menu clip overhead, BDAV 192-byte packetization, and UDF 2.50 metadata.
/// </summary>
public static class BdmvDiscFit
{
    /// <summary>Minimum allowed H.264 average video bitrate (kbit/s).</summary>
    public const int MinimumVideoBitrateKbps = 3000;

    /// <summary>Computes an optimal bitrate plan for <paramref name="totalDuration"/> and <paramref name="options"/>.</summary>
    public static BdmvBitratePlan Plan(TimeSpan totalDuration, BdmvAuthoringOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        long capacity = BdmvAuthoringService.CapacityFor(options);
        double seconds = Math.Max(1.0, totalDuration.TotalSeconds);

        int maxLimit = FfmpegBdmvTranscodeBuilder.VideoBitrateLimitKbps(options.Target);
        int audioKbps = options.AudioCodec == BdmvAudioCodec.Lpcm
            ? 1536
            : (options.AudioChannels == 6
                ? (options.Target == BdmvDiscTarget.BluRay ? 640 : 448)
                : 192);

        // Reserve 6% disc safety margin, 8% BDAV/TS/UDF container overhead, ~30 MB for menu clip + nav files,
        // and ~30 kbps per PGS subtitle stream.
        long menuAndNavBytes = options.CreateMenu ? 35_000_000L : 4_000_000L;
        double targetPayloadBytes = Math.Max(1_000_000.0, (capacity * 0.94 - menuAndNavBytes) * 0.92);
        double totalBudgetKbps = (targetPayloadBytes * 8.0) / 1000.0 / seconds;
        int subtitleOverheadKbps = options.Subtitles.Count * 40;
        int rawVideoKbps = (int)Math.Floor(totalBudgetKbps - audioKbps - subtitleOverheadKbps);
        int avgKbps = Math.Clamp(rawVideoKbps, MinimumVideoBitrateKbps, maxLimit);
        int peakKbps = Math.Min(maxLimit, Math.Max(avgKbps * 2, 25_000));

        long estimatedBytes = menuAndNavBytes + (long)Math.Ceiling(((avgKbps + audioKbps + subtitleOverheadKbps) * 1000.0 / 8.0) * seconds / 0.92);
        return new BdmvBitratePlan(avgKbps, peakKbps, estimatedBytes);
    }
}
