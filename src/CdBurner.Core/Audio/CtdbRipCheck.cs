namespace CdBurner.Core.Audio;

/// <summary>Outcome of checking (and, if needed, repairing) a rip against the CUETools Database.</summary>
/// <param name="Rip">The rip, with new checksums when it was repaired.</param>
/// <param name="Status"><c>checked</c>, <c>not-in-database</c>, <c>unavailable</c> or <c>failed</c>.</param>
/// <param name="DiscMatch">Whole-disc match, when the database has the disc.</param>
/// <param name="Tracks">Per-track verdicts (null verdict: not in the database).</param>
/// <param name="Repair">The repair attempt, when the rip differed from the database.</param>
/// <param name="Warning">Why the check failed, if it did.</param>
/// <param name="UnrepairedSectors">Unreadable sectors that are still silence in the ripped files.</param>
public sealed record CtdbRipCheckResult(
    AudioCdRipResult Rip,
    string Status,
    (bool Matched, int Confidence, int TotalSubmissions)? DiscMatch,
    IReadOnlyList<(AudioTrackRipInfo Info, CtdbTrackVerdict? Verdict)> Tracks,
    CtdbRepairResult? Repair,
    string? Warning,
    int UnrepairedSectors)
{
    /// <summary>
    /// Null when the rip may be kept. Otherwise the reason it counts as failed: it passed unreadable sectors only because
    /// they might be repaired, and they were not. Its files with silence in them are deleted.
    /// </summary>
    public string? RejectIfUnrepaired(bool continueOnUnreadable)
    {
        if (UnrepairedSectors == 0 || continueOnUnreadable || Rip.RecoveryRepair is { RecoverySessionFound: true })
        {
            return null;
        }

        var damaged = Rip.TrackInfos.Where(t => t.UnreadableSectors > 0).Select(t => t.FilePath)
            .Append(Rip.CueSheetPath)
            .Append(Rip.BadSectorLbas.Any(lba => Rip.TrackInfos.Count > 0 && lba < Rip.TrackInfos.Min(t => t.StartLba)) ? Rip.HiddenTrackOneAudioPath : null);
        foreach (string? path in damaged.Where(p => p != null).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { File.Delete(path!); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        return $"{UnrepairedSectors} sector(s) could not be read, and the CUETools database could not repair them" +
            (Repair == null ? "." : $": {Repair.Message}");
    }
}

/// <summary>
/// The CUETools Database check every rip gets unless it is switched off: look the disc up before reading it, then
/// compare the finished rip and repair it from the database's parity when it differs. A lookup or repair that fails
/// never fails a rip that was read cleanly.
/// </summary>
public sealed class CtdbRipCheck
{
    /// <summary>
    /// The longest unreadable stretch parity can rebuild: 8 wrong samples in each parity column (16 parity values), and
    /// a row of columns is 10 sectors.
    /// </summary>
    public const int MaxRepairableSectors = CtdbParityLayout.MaxNpar / 2 * SectorsPerRow;

    private const int SectorsPerRow = CtdbChecksum.StrideSamples / CtdbChecksum.SamplesPerSector;

    private readonly DiscIdentifiers? _ids;
    private IReadOnlyList<CtdbEntry>? _entries;

    private CtdbRipCheck(DiscIdentifiers? ids) => _ids = ids;

    /// <summary>
    /// Unreadable sectors the rip may pass because they might be repaired
    /// (<see cref="AudioRipOptions.RepairableUnreadableSectors"/>). Zero when the database has no parity for the disc.
    /// </summary>
    public int RepairableUnreadableSectors =>
        _entries?.Any(e => !string.IsNullOrWhiteSpace(e.HasParity) && !string.IsNullOrWhiteSpace(e.SyndromeBase64)) == true
            ? MaxRepairableSectors
            : 0;

    /// <summary>Looks the disc up. A failure is not reported here: <see cref="CheckAsync"/> tries once more.</summary>
    public static async Task<CtdbRipCheck> LookUpAsync(HttpClient httpClient, DiscIdentifiers? ids, CancellationToken cancellationToken = default)
    {
        var check = new CtdbRipCheck(string.IsNullOrWhiteSpace(ids?.CtdbToc) ? null : ids);
        if (check._ids != null)
        {
            try
            {
                check._entries = await CueToolsDatabase.FetchAsync(httpClient, check._ids, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Tried again after the rip.
            }
        }

        return check;
    }

    /// <summary>Checks a successful rip and repairs it when it differs from the database.</summary>
    /// <param name="httpClient">Used for the database and its parity files.</param>
    /// <param name="rip">The finished rip.</param>
    /// <param name="repair">False to compare only.</param>
    /// <param name="fetchAccurateRip">Returns the disc's AccurateRip pressings, to confirm a correction.</param>
    /// <param name="encodeFlacImage">See <see cref="CtdbRepairService.RepairAsync"/>.</param>
    /// <param name="onRepairing">Called before a repair is attempted.</param>
    /// <param name="cancellationToken">Cancels the check; files are left unchanged.</param>
    public async Task<CtdbRipCheckResult> CheckAsync(
        HttpClient httpClient,
        AudioCdRipResult rip,
        bool repair,
        Func<CancellationToken, Task<IReadOnlyList<AccurateRipPressing>>>? fetchAccurateRip,
        Func<string, string, CancellationToken, Task>? encodeFlacImage = null,
        Action? onRepairing = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rip);
        if (_ids == null)
        {
            return new CtdbRipCheckResult(rip, "unavailable", null, [], null, null, rip.BadSectorLbas.Count);
        }

        try
        {
            _entries ??= await CueToolsDatabase.FetchAsync(httpClient, _ids, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (_entries.Count == 0)
            {
                return new CtdbRipCheckResult(rip, "not-in-database", null,
                    rip.TrackInfos.Select(i => (i, (CtdbTrackVerdict?)null)).ToList(), null, null, rip.BadSectorLbas.Count);
            }

            var match = CueToolsDatabase.MatchDisc(_entries, rip.CtdbDiscCrc);
            CtdbRepairResult? repairResult = null;
            if (!match.Matched && repair && rip.CtdbDiscCrc != null)
            {
                onRepairing?.Invoke();
                repairResult = await CtdbRepairService.RepairAsync(
                    httpClient, rip, _entries, _ids.CtdbToc, fetchAccurateRip,
                    cancellationToken: cancellationToken, encodeFlacImage: encodeFlacImage).ConfigureAwait(false);
                if (repairResult.UpdatedRip is { } repaired)
                {
                    rip = repaired;
                    match = CueToolsDatabase.MatchDisc(_entries, rip.CtdbDiscCrc);
                }
            }

            bool verified = match.Matched || repairResult?.Status is CtdbRepairStatus.Repaired or CtdbRepairStatus.NotNeeded;
            var tracks = rip.TrackInfos
                .Select(i => (i, (CtdbTrackVerdict?)CueToolsDatabase.MatchTrack(_entries, i.AudioTrackIndex, i.CtdbTrackCrc, rip.CtdbDiscCrc)))
                .ToList();
            return new CtdbRipCheckResult(rip, "checked", match, tracks, repairResult, null,
                verified ? UnreadableOutsideTheCheck(rip) : rip.BadSectorLbas.Count);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new CtdbRipCheckResult(rip, "failed", null, [], null, $"CTDB lookup failed: {ex.Message}", rip.BadSectorLbas.Count);
        }
    }

    /// <summary>
    /// The database leaves out the first and last 10 sectors of the audio and any hidden audio before track 1, so a
    /// match says nothing about unreadable sectors there. One more sector each side allows for the read offset.
    /// </summary>
    internal static int UnreadableOutsideTheCheck(AudioCdRipResult rip)
    {
        int first = rip.TrackInfos.Min(t => t.StartLba) + SectorsPerRow + 1;
        int last = rip.TrackInfos.Max(t => t.StartLba + t.SectorCount) - SectorsPerRow - 1;
        return rip.BadSectorLbas.Count(lba => lba < first || lba >= last);
    }
}
