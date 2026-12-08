using System.Buffers.Binary;
using System.Diagnostics;
using CdBurner.Core.Abstractions;
using CdBurner.Core.Primitives;
using CdBurner.Hardware.Scsi;

namespace CdBurner.Hardware.NativeWriting;

/// <summary>What to write: a 2,048-byte-sector data image.</summary>
/// <param name="Image">The image, read from <paramref name="StartPosition"/>. Must be seekable so a test write and the
/// real write can both read it from the start.</param>
/// <param name="StartPosition">Where the image starts in the stream.</param>
/// <param name="ImageBytes">Bytes of image from <paramref name="StartPosition"/>; the last sector is padded with zeros.</param>
/// <param name="TestWrite">True: laser off, the disc stays blank.</param>
/// <param name="CloseDisc">True: no more sessions can be added afterwards.</param>
/// <param name="WriteSpeedKiloBytesPerSecond">Speed to set in kB/s (176.4 per 1x on CD, 1,385 per 1x on DVD), or null
/// for the fastest the drive lists for this disc.</param>
/// <param name="OverwriteExistingData">True: the user allowed replacing what is on an overwritable disc (DVD+RW). Without
/// it, a DVD+RW that holds a file system is left alone.</param>
/// <param name="LayerBreakSectors">Dual-layer DVD+R: the sectors to put on layer 0 (a multiple of 16, at least half the
/// image). Null: chosen automatically, as growisofs does.</param>
/// <param name="SessionStartLba">Adding a session to a disc that already holds one: the sector the image's file system was
/// laid out to start at (the next writable address the disc reported when it was built). The drive's own next writable
/// address must be the same, or nothing is written. Null or 0: the disc must be blank.</param>
public sealed record NativeDataWriteRequest(
    Stream Image,
    long StartPosition,
    long ImageBytes,
    bool TestWrite,
    bool CloseDisc = true,
    int? WriteSpeedKiloBytesPerSecond = null,
    bool OverwriteExistingData = false,
    int? LayerBreakSectors = null,
    int? SessionStartLba = null)
{
    /// <summary>True when the image is a new session for a disc that already holds one.</summary>
    public bool AppendsSession => SessionStartLba is > 0;

    /// <summary>True to disable buffer-underrun protection (BUFE) in Mode Page 0x05.</summary>
    public bool DisableBufferUnderrunFree { get; init; }

    /// <summary>CD only: write the track as CD-ROM XA Mode 2 Form 1 (data block type 10, session format 20h) instead of
    /// Mode 1. The image stays 2,048-byte sectors; the drive adds the sub-header. Refused on DVD and Blu-ray.</summary>
    public bool Mode2Form1 { get; init; }

    /// <summary>Overwritable BD-RE / DVD-RAM only: send WRITE (12) with the Streaming bit (byte 10 bit 7 = 0x80) to
    /// skip hardware defect-management read-after-write slowdown. Off by default.</summary>
    public bool StreamingWrite { get; init; }

    /// <summary>Blu-ray only: how a blank BD-R, or an unformatted BD-RE, is formatted before writing. The default leaves it
    /// to the drive (BD-R is formatted by the drive at the first write; BD-RE gets format type 00h).</summary>
    public BdFormatMode BdFormat { get; init; }

    /// <summary>Opt-in overburning of a CD-R. This writer records Track-at-Once, which cannot overburn: with the policy
    /// allowed, an image that does not fit is refused with that reason, and any DVD, Blu-ray or CD-RW is refused outright.
    /// Disc-at-Once overburning is <see cref="NativeSaoAudioWriter"/>'s. Null is the same as <see cref="CdOverburnPolicy.Off"/>.</summary>
    public CdOverburnPolicy? Overburn { get; init; }
}

/// <summary>Which FORMAT UNIT type a Blu-ray disc is formatted with (MMC-6 Table 242).</summary>
public enum BdFormatMode
{
    /// <summary>BD-R: no FORMAT UNIT, the drive formats at the first write. BD-RE: type 00h, as before.</summary>
    Automatic = 0,

    /// <summary>BD-R: type 32h, full format with spare areas. BD-RE: type 30h, full format with spare areas.</summary>
    SpareAreas = 1,

    /// <summary>Type 00h: the drive's default size and allocations (the sparing is the drive's choice).</summary>
    DriveDefault = 2,

    /// <summary>BD-RE only: type 31h, full format without spare areas. MMC defines no such BD-R format.</summary>
    NoSpareAreas = 3
}

/// <summary>Outcome of a native Track-at-Once data write.</summary>
public sealed record NativeDataWriteResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }

    /// <summary>True when the writer stopped before the first WRITE command: the disc was not touched.</summary>
    public bool StoppedBeforeWriting { get; init; }

    /// <summary>True when the disc is one this writer does not handle yet (the message says which).</summary>
    public bool UnsupportedDisc { get; init; }

    public string Message { get; init; } = string.Empty;

    /// <summary>Image sectors sent (without the padding to the minimum track length).</summary>
    public int DataSectorsWritten { get; init; }

    /// <summary>Zero sectors added after the image: a CD track is at least 300 sectors, a DVD track whole 16-sector blocks.</summary>
    public int PaddingSectors { get; init; }

    public TimeSpan Elapsed { get; init; }

    /// <summary>Time spent sending the data alone (no lead-in, lead-out or closing), for the speed figure.</summary>
    public TimeSpan WritingTime { get; init; }

    /// <summary>The write speed asked for with SET CD SPEED, in kB/s; null when none was set.</summary>
    public int? SpeedSetKiloBytesPerSecond { get; init; }

    /// <summary>The drive's own write speeds for this disc (GET PERFORMANCE), fastest first, in kB/s.</summary>
    public IReadOnlyList<int> DriveSpeedsKiloBytesPerSecond { get; init; } = Array.Empty<int>();

    /// <summary>True when a real write sent every sector and the session was closed.</summary>
    public bool DiscRecorded { get; init; }

    public bool TestWriteNotOffered { get; init; }
    public bool? DiscStillBlankAfterTestWrite { get; init; }

    /// <summary>True when the disc was a DVD (speeds then count 1,385 kB/s per 1x).</summary>
    public bool IsDvd { get; init; }

    /// <summary>True when the disc was a Blu-ray disc (speeds then count 4,495.5 kB/s per 1x).</summary>
    public bool IsBluRay { get; init; }

    /// <summary>Dual-layer DVD+R: the sectors on layer 0 as the drive reported them before writing; null otherwise.</summary>
    public int? Layer0Sectors { get; init; }

    /// <summary>How the disc was written, for logs and JSON (for example "disc-at-once (DVD-R)").</summary>
    public string WriteMode { get; init; } = "track-at-once, mode 1";

    /// <summary>True when the session or disc was closed after writing.</summary>
    public bool SessionClosed { get; init; }

    /// <summary>True when the drive's table of contents was read back and matched what was written.</summary>
    public bool TocChecked { get; init; }

    /// <summary>True when the track was written using WRITE (12) with the MMC-5 Streaming bit (0x80).</summary>
    public bool StreamingWriteUsed { get; init; }

    /// <summary>Blu-ray: layers the drive's BD Disc Information reported (READ DISC STRUCTURE format 00h); null when it gave none.</summary>
    public int? BdLayerCount { get; init; }

    /// <summary>Blu-ray: sectors per layer, the disc's capacity split evenly across <see cref="BdLayerCount"/> layers
    /// (64-bit: a 128 GB disc is 62.5 million sectors, 128 billion bytes); empty when the capacity was not read.</summary>
    public IReadOnlyList<long> BdLayerSectors { get; init; } = Array.Empty<long>();

    /// <summary>Blu-ray: the FORMAT UNIT type sent before writing; null when none was sent.</summary>
    public byte? BdFormatTypeSent { get; init; }

    /// <summary>Blu-ray: the 24-bit type-dependent parameter of the FORMAT UNIT the drive accepted; null when none was sent.</summary>
    public uint? BdFormatTypeParameterSent { get; init; }

    /// <summary>How long the drive stayed not ready after FORMAT UNIT (Immed) until TEST UNIT READY passed; null when no format ran.</summary>
    public TimeSpan? FormatWait { get; init; }

    /// <summary>The drive's kB/s for 1x on this disc: 176.4 on CD (audio units, as drives count), 1,385 on DVD, 4,495.5 on
    /// Blu-ray.</summary>
    public double OneXKiloBytesPerSecond => IsBluRay ? 4495.5 : IsDvd ? 1385.0 : 176.4;

    /// <summary>Average speed while sending the data, as an "x" figure for this kind of disc.</summary>
    public double AverageWriteMultiplier
    {
        get
        {
            double seconds = WritingTime.TotalSeconds;
            if (seconds <= 0) return 0;
            long sectors = DataSectorsWritten + (long)PaddingSectors;
            // CD: data sectors per second over 75, the figure Windows' writer reports; DVD and Blu-ray: bytes over 1x.
            return IsDvd || IsBluRay ? sectors * 2048.0 / seconds / (OneXKiloBytesPerSecond * 1000.0) : sectors / seconds / 75.0;
        }
    }
}

/// <summary>
/// Writes one Mode 1 data track to a blank CD-R or CD-RW Track-at-Once with MMC commands: mode page 0x05 (write
/// type 1, data block type 8), SET CD SPEED from the drive's own list, WRITE (10) of 2,048-byte sectors from the next
/// writable address, SYNCHRONIZE CACHE, then CLOSE SESSION. The same write / close-track / close-session order is what
/// DVD±R uses, so this is the base for those discs too. Like the audio writer, every check runs before the first WRITE
/// and a failure up to there leaves the disc untouched. The sector-by-sector read-back check is done afterwards by
/// <see cref="CdBurner.Core.Burning.DataBurnService"/> (READ (10) with FUA), as for the Windows writer.
/// </summary>
public sealed partial class NativeTaoDataWriter
{
    public const ushort SectorsPerWrite = 31;       // 63,488 bytes, under the common 64 KiB transfer limit
    public const int MinimumTrackSectors = 300;     // a CD track is at least 4 seconds
    public const int RunOutSectors = 2;             // Track-at-Once ends each track with 2 run-out blocks
    public const int SectorSize = 2048;

    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Windows refuses a pass-through whose transfer is larger than the adapter allows with this code.</summary>
    private const int ErrorInvalidParameter = 87;
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The first WRITE of each run of writes: the drive may hold it while it calibrates the laser. The GP60NB50 held it
    /// for more than 60 s on a blank DVD+R DL (Windows' own writer reported 66 s of calibration on that disc type) and
    /// 23 s on a DVD+R; Windows then fails the command with error 121 although nothing was recorded.
    /// </summary>
    internal static readonly TimeSpan FirstWriteTimeout = TimeSpan.FromMinutes(4);

    /// <summary>
    /// SYNCHRONIZE CACHE, where a Disc-At-Once or closing drive writes the lead-out. The GP60NB50 took 376 s for a
    /// 63 MB Disc-At-Once DVD-RW at 2x (122 s for 372 MB on DVD-R); a 1x disc could take twice that, and a timeout here
    /// would report a failed burn while the drive goes on closing the disc.
    /// </summary>
    private static readonly TimeSpan FlushTimeout = TimeSpan.FromMinutes(20);

    private readonly IScsiTransport _transport;
    private readonly Action<string> _note;
    private readonly Action<TimeSpan> _sleep;

    public NativeTaoDataWriter(IScsiTransport transport, Action<string>? note = null, Action<TimeSpan>? sleep = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _note = note ?? (_ => { });
        _sleep = sleep ?? Thread.Sleep;
    }

    public NativeDataWriteResult Write(NativeDataWriteRequest request, IProgress<BurnProgressSnapshot>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var clock = Stopwatch.StartNew();
        var state = new RunState();
        try
        {
            return Run(request, progress, cancellationToken, clock, state);
        }
        catch (WriteStop stop)
        {
            _note(stop.Message);
            if (state.WritingStarted && !state.FormattingInProgress)
            {
                TryFlush();
            }
            return new NativeDataWriteResult
            {
                Success = false,
                Cancelled = stop.Cancelled,
                StoppedBeforeWriting = !state.WritingStarted,
                UnsupportedDisc = state.UnsupportedDisc,
                TestWriteNotOffered = state.TestWriteNotOffered,
                Message = stop.Message,
                DataSectorsWritten = Math.Min(state.SectorsSent, state.ImageSectors),
                Elapsed = clock.Elapsed,
                SpeedSetKiloBytesPerSecond = state.SpeedSet,
                DriveSpeedsKiloBytesPerSecond = state.DriveSpeeds,
                IsDvd = state.IsDvd,
                IsBluRay = state.IsBluRay,
                Layer0Sectors = state.Layer0Sectors,
                WriteMode = state.WriteMode,
                StreamingWriteUsed = state.StreamingWriteUsed,
                BdFormatTypeSent = state.BdFormatTypeSent,
                BdFormatTypeParameterSent = state.BdFormatTypeParameterSent,
                FormatWait = state.FormatWait
            };
        }
    }

    private NativeDataWriteResult Run(NativeDataWriteRequest request, IProgress<BurnProgressSnapshot>? progress, CancellationToken ct, Stopwatch clock, RunState state)
    {
        if (!request.Image.CanSeek || !request.Image.CanRead)
        {
            throw Stop("The image cannot be read from the start again (not a seekable file).");
        }
        if (request.ImageBytes <= 0)
        {
            throw Stop("The image is empty.");
        }
        if (request.ImageBytes > (long)int.MaxValue * SectorSize)
        {
            throw Stop("The image is too large for a disc.");
        }

        state.ImageSectors = (int)((request.ImageBytes + SectorSize - 1) / SectorSize);
        int trackSectors = Math.Max(state.ImageSectors, MinimumTrackSectors);
        Check(ct, state);

        // 1. Drive ready, disc type, Track-at-Once support. A DVD goes its own way from here (NativeTaoDataWriter.Dvd.cs).
        WaitUntilReady(TimeSpan.FromSeconds(30), ct, state, "before writing");
        var tao = ReadTrackAtOnceFeature();
        if (request.Mode2Form1 && (IsDvdProfile(tao.Profile) || IsBluRayProfile(tao.Profile) || OverwritableKindOf(tao.Profile) != null))
        {
            throw Stop($"Mode 2 Form 1 (CD-ROM XA) is a CD format; the disc in the drive has profile 0x{tao.Profile:X4}.");
        }
        if (request.AppendsSession && (IsBluRayProfile(tao.Profile) || OverwritableKindOf(tao.Profile) != null))
        {
            state.UnsupportedDisc = true;
            throw Stop($"Direct writing adds sessions to CD-R, CD-RW, DVD-R, DVD-RW and DVD+R so far (the disc in the drive has profile 0x{tao.Profile:X4}).");
        }
        if (request.Overburn is { Allowed: true } && tao.Profile != NativeSaoAudioWriter.ProfileCdR)
        {
            throw Stop($"Overburning is only allowed on a CD-R; the disc in the drive has profile 0x{tao.Profile:X4}. Nothing was written.");
        }
        if (IsDvdProfile(tao.Profile))
        {
            return RunDvd(request, tao.Profile, progress, ct, clock, state);
        }
        if (IsBluRayProfile(tao.Profile))
        {
            return RunBluRay(request, tao.Profile, progress, ct, clock, state);
        }
        if (tao.Profile is not (NativeSaoAudioWriter.ProfileCdR or NativeSaoAudioWriter.ProfileCdRw))
        {
            state.UnsupportedDisc = true;
            throw Stop($"Direct writing of data discs covers CD-R, CD-RW, DVD-R, DVD-RW and DVD+R so far (the disc in the drive has profile 0x{tao.Profile:X4}).");
        }
        if (!tao.Present || !tao.Current)
        {
            // Nothing written yet: the engine hands the disc to the Windows writer with this reason, which matters now
            // that CD-R and CD-RW go to direct writing by default (DirectWritingDefault).
            state.UnsupportedDisc = true;
            throw Stop("The drive does not offer Track-at-Once writing for this disc.");
        }
        if (request.TestWrite && !tao.TestWrite)
        {
            state.TestWriteNotOffered = true;
            throw Stop("The drive does not offer test writes in Track-at-Once mode.");
        }

        // 2. A blank disc, or an open one with room for another session; where writing starts and how much fits.
        var disc = ReadDiscInformation() ?? throw Stop("The drive did not return disc information.");
        int startLba = 0;
        long freeSectors;
        AppendTarget? append = null;
        if (request.AppendsSession)
        {
            append = FindAppendTarget(request, disc, state.ImageSectors, state, ct);
            startLba = append.Value.StartLba;
            freeSectors = append.Value.FreeSectors;
        }
        else if (disc.Status != 0)
        {
            throw Stop("The disc is not blank. Direct writing needs a blank CD-R or an erased CD-RW.");
        }
        else if (ReadTrackInformation(1) is { NextWritableAddressValid: true } t)
        {
            if (t.NextWritableAddress != 0)
            {
                throw Stop($"The blank disc's first writable sector is {t.NextWritableAddress}, not 0; the image would not be readable.");
            }
            startLba = t.NextWritableAddress;
            freeSectors = t.FreeBlocks;
        }
        else
        {
            // No track information: fall back on the disc's last possible lead-out.
            freeSectors = disc.LastLeadOutStart.Minute < 90 ? disc.LastLeadOutStart.ToLba() : 0;
            _note($"No next writable address from READ TRACK INFORMATION; using the last lead-out start {disc.LastLeadOutStart} ({freeSectors} sectors).");
        }

        if (disc.LastLeadOutStart != default)
        {
            _note($"ATIP capacity: the last possible lead-out starts at {disc.LastLeadOutStart}; the image is {state.ImageSectors:N0} sectors, {freeSectors:N0} sectors free.");
        }
        if (freeSectors > 0 && trackSectors + RunOutSectors > freeSectors)
        {
            if (request.Overburn is { Allowed: true })
            {
                throw Stop($"The image ({state.ImageSectors:N0} sectors) does not fit on this disc ({freeSectors:N0} sectors free), and it cannot be overburned: "
                    + "overburning needs Disc-at-Once writing, while direct data writing records Track-at-Once. Nothing was written.");
            }
            throw Stop($"The image ({state.ImageSectors:N0} sectors) does not fit on this disc ({freeSectors:N0} sectors free).");
        }
        _note($"{(append != null ? $"Adding session {append.Value.SessionNumber}" : "Disc blank")}; writing starts at LBA {startLba}; {state.ImageSectors} image sectors" +
              (trackSectors > state.ImageSectors ? $" + {trackSectors - state.ImageSectors} padding" : "") + $"; {freeSectors} free.");

        // 3. Write parameters, then read them back.
        var current = ReadWriteParameters() ?? throw Stop("The drive did not return its write parameters (mode page 0x05).");
        bool useBufe = tao.BufferUnderrunFree && !request.DisableBufferUnderrunFree;
        string modeName = request.Mode2Form1 ? "Mode 2 Form 1" : "Mode 1";
        if (request.Mode2Form1)
        {
            state.WriteMode = "track-at-once, mode 2 form 1 (CD-ROM XA)";
            if (!current.HasSubHeader)
            {
                throw Stop("The drive's write parameters page has no sub-header bytes, so it cannot write Mode 2 Form 1.");
            }
        }
        var wanted = current.ForTrackAtOnceData(request.TestWrite, useBufe, request.CloseDisc, request.Mode2Form1);
        if (!SelectWriteParameters(wanted))
        {
            throw Stop($"The drive rejected the Track-at-Once {modeName} data write parameters.");
        }
        var confirmed = ReadWriteParameters() ?? throw Stop("The drive did not report its write parameters after they were set.");
        byte blockType = request.Mode2Form1 ? WriteParametersPage.DataBlockTypeMode2Form1 : WriteParametersPage.DataBlockTypeMode1;
        byte sessionFormat = request.Mode2Form1 ? WriteParametersPage.SessionFormatCdRomXa : WriteParametersPage.SessionFormatCdDaOrCdRom;
        if (confirmed.WriteType != WriteParametersPage.WriteTypeTrackAtOnce || confirmed.DataBlockType != blockType || confirmed.SessionFormat != sessionFormat)
        {
            throw Stop($"The drive did not switch to Track-at-Once {modeName} (write type {confirmed.WriteType}, data block type {confirmed.DataBlockType}, session format 0x{confirmed.SessionFormat:X2}).");
        }
        if (request.Mode2Form1 && !confirmed.SubHeader.SequenceEqual(wanted.SubHeader))
        {
            throw Stop("The drive did not keep the Mode 2 sub-header that was set.");
        }
        if (confirmed.TestWrite != request.TestWrite)
        {
            throw Stop("The drive did not confirm test-write mode, so nothing was written.");
        }
        _note($"Write parameters confirmed: TAO, {modeName}, test write {confirmed.TestWrite}, BUFE {confirmed.BufferUnderrunFree}, multi-session {confirmed.MultiSession}.");

        // 4. Speed from the drive's own list for this disc, never left to chance.
        ChooseAndSetSpeed(request.WriteSpeedKiloBytesPerSecond, state);
        Check(ct, state);
        if (!request.TestWrite)
        {
            NativeWriteCommands.PerformPreWriteOpc(_transport, _note, _sleep, FirstWriteTimeout, () => Check(ct, state));
        }

        // 5. The data. From here on the drive is writing (laser at read power during a test write).
        request.Image.Position = request.StartPosition;
        var reporter = new ProgressReporter(this, progress, clock, trackSectors);
        var writing = Stopwatch.StartNew();
        WriteTrack(request, startLba, trackSectors, SectorsPerWrite, state, reporter, ct);
        writing.Stop();
        _note($"Sent exactly {state.SectorsSent:N0} sectors ({state.ImageSectors:N0} image + {trackSectors - state.ImageSectors:N0} padding) from LBA {startLba}.");

        // 6. Flush: the drive empties its buffer and writes the run-out.
        reporter.Report(trackSectors, "Finishing the track");
        Flush("after the data");
        WaitUntilReady(FlushTimeout, CancellationToken.None, state, "after writing");

        if (request.TestWrite)
        {
            bool stillBlank = CheckUnwrittenAfterTestWrite(startLba, out string extra);
            reporter.Report(trackSectors, "Done");
            return new NativeDataWriteResult
            {
                Success = stillBlank,
                Message = stillBlank
                    ? "Test write finished; the disc was not written." + extra
                    : "The drive reported a recorded disc after a test write: it did not honour the test-write setting. Do not use direct writing with this drive.",
                DataSectorsWritten = state.ImageSectors,
                PaddingSectors = trackSectors - state.ImageSectors,
                Elapsed = clock.Elapsed,
                WritingTime = writing.Elapsed,
                SpeedSetKiloBytesPerSecond = state.SpeedSet,
                DriveSpeedsKiloBytesPerSecond = state.DriveSpeeds,
                DiscStillBlankAfterTestWrite = stillBlank
            };
        }

        // 7. Close the session: the drive writes the lead-in and lead-out. Cancelling is no longer offered.
        reporter.Report(trackSectors, request.CloseDisc ? "Closing the disc" : "Closing the session");
        var close = _transport.ExecuteCommand(NativeWriteCommands.BuildCloseTrackSession(NativeWriteCommands.CloseFunctionSession),
            Span<byte>.Empty, ScsiPassThroughNative.SCSI_IOCTL_DATA_UNSPECIFIED, FlushTimeout);
        if (!close.IsSuccess)
        {
            throw Stop($"The data was written, but the drive could not close the session: {Describe(close)}. The disc may not be readable.");
        }
        WaitUntilReady(FlushTimeout, CancellationToken.None, state, "while closing the session");

        // 8. A quick look at what the drive now reports: the data track where it was written.
        string tocNote;
        if (append is { } added)
        {
            tocNote = CheckAddedSession(added, state.ImageSectors, request.Mode2Form1);
        }
        else
        {
            (bool tocOk, tocNote) = CheckTableOfContents(startLba, state.ImageSectors);
            if (!tocOk)
            {
                throw Stop($"The data was written, but the drive's table of contents did not match what was planned: {tocNote}");
            }
        }
        reporter.Report(trackSectors, "Done");
        return new NativeDataWriteResult
        {
            Success = true,
            Message = (append != null ? $"Session {append.Value.SessionNumber} was added at sector {startLba:N0} and the " : "The data track was written and the ")
                + (request.CloseDisc ? "disc closed. " : "session closed. ") + tocNote,
            DataSectorsWritten = state.ImageSectors,
            PaddingSectors = trackSectors - state.ImageSectors,
            Elapsed = clock.Elapsed,
            WritingTime = writing.Elapsed,
            SpeedSetKiloBytesPerSecond = state.SpeedSet,
            DriveSpeedsKiloBytesPerSecond = state.DriveSpeeds,
            DiscRecorded = true,
            WriteMode = state.WriteMode,
            SessionClosed = true,
            TocChecked = true
        };
    }

    /// <param name="minimumSectorsPerWrite">When larger than this, a WRITE the adapter refuses as too large (Win32 error
    /// 87, before it reaches the drive) is sent again in halves, down to this size.</param>
    /// <param name="imageBytesAlreadyWritten">Image bytes an earlier part of the same track took (a DVD-R DL track goes on
    /// after its layer jump); the image stream is already past them.</param>
    private void WriteTrack(NativeDataWriteRequest request, int startLba, int trackSectors, int sectorsPerWrite, RunState state,
        ProgressReporter reporter, CancellationToken ct, int? minimumSectorsPerWrite = null, long imageBytesAlreadyWritten = 0,
        byte[]? lastSectorOverride = null, bool streamingWrite = false)
    {
        int minimum = minimumSectorsPerWrite ?? sectorsPerWrite;
        var source = new TrackSectorSource(request.Image,
            Math.Min(request.ImageBytes - imageBytesAlreadyWritten, (long)trackSectors * SectorSize), trackSectors,
            lastSectorOverride);

        // The image is read on a background thread into a read-ahead queue while the drive writes; its fill level is
        // the host buffer in the burn graph. Sectors taken from it wait in `pending` until a WRITE accepts them, so a
        // WRITE the adapter refuses as too large is sent again in halves from the same data.
        byte[] pending = new byte[sectorsPerWrite * SectorSize];
        int pendingStart = 0;
        int pendingCount = 0;
        int lba = startLba;
        int end = startLba + trackSectors;
        using var readAhead = new SectorReadAhead(source.Read, SectorSize,
            SectorReadAhead.CapacityFor(SectorSize, sectorsPerWrite), "IgnisDisc image read-ahead");
        readAhead.Start();
        while (lba < end)
        {
            Check(ct, state);

            if (pendingCount == 0)
            {
                try
                {
                    pendingCount = readAhead.Take(pending, Math.Min(sectorsPerWrite, end - lba), _note, ct);
                }
                catch (OperationCanceledException)
                {
                    Check(ct, state);
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw Stop($"Could not read the image at sector {source.SectorsProduced}: {ex.Message}");
                }
                pendingStart = 0;
                if (pendingCount == 0)
                {
                    throw Stop($"Internal error: the image reader ended at LBA {lba}, before the end of the track at {end}.");
                }
            }

            int n = Math.Min(sectorsPerWrite, pendingCount);
            if (!WriteBlocks(lba, (ushort)n, pending.AsSpan(pendingStart * SectorSize, n * SectorSize), state,
                    canShrink: sectorsPerWrite > minimum, first: lba == startLba, ct, streamingWrite))
            {
                sectorsPerWrite = Math.Max(minimum, sectorsPerWrite / 2);
                _note($"The adapter refused {n} sectors in one WRITE; sending {sectorsPerWrite} per WRITE from LBA {lba}.");
                continue;
            }

            pendingStart += n;
            pendingCount -= n;
            lba += n;
            state.SectorsSent += n;
            reporter.Report(state.SectorsSent, "Writing data", readAhead.FillPercent);
        }
    }

    /// <summary>
    /// The sectors of one track, in order, for <see cref="SectorReadAhead"/>: the image's bytes (no more than
    /// <c>imageBytes</c>, so a DVD-R DL track's second part finds the stream where the first part left it), zeros after
    /// the image, and <c>lastSectorOverride</c> as the track's last sector when the image does not fill that sector.
    /// Exactly <c>trackSectors</c> sectors, then the end. Used on the read-ahead thread only.
    /// </summary>
    private sealed class TrackSectorSource(Stream image, long imageBytes, int trackSectors, byte[]? lastSectorOverride)
    {
        private long _imageLeft = Math.Max(0, imageBytes);

        /// <summary>Sectors handed out so far; after a read error, the index of the sector that failed.</summary>
        public int SectorsProduced { get; private set; }

        public bool Read(Span<byte> sector)
        {
            if (SectorsProduced == trackSectors)
            {
                return false;
            }

            int fromImage = (int)Math.Min(_imageLeft, sector.Length);
            if (fromImage > 0)
            {
                ReadExactly(image, sector[..fromImage]);
                _imageLeft -= fromImage;
            }
            sector[fromImage..].Clear();

            if (lastSectorOverride != null && SectorsProduced == trackSectors - 1 && fromImage < sector.Length)
            {
                lastSectorOverride.AsSpan(0, sector.Length).CopyTo(sector);
            }
            SectorsProduced++;
            return true;
        }
    }

    private static byte[]? TryBuildAlignedClosingAvdp(NativeDataWriteRequest request, int imageSectors, int trackSectors, int startLba)
    {
        if (startLba != 0 || trackSectors <= imageSectors || imageSectors <= 257 || request.ImageBytes != (long)imageSectors * SectorSize)
        {
            return null;
        }

        long savedPos = request.Image.Position;
        try
        {
            byte[] sector = new byte[SectorSize];
            request.Image.Position = request.StartPosition + (long)(imageSectors - 1) * SectorSize;
            ReadExactly(request.Image, sector);
            if (!IsValidAvdpSector(sector, (uint)(imageSectors - 1)))
            {
                return null;
            }

            byte[] anchor256 = new byte[SectorSize];
            request.Image.Position = request.StartPosition + 256L * SectorSize;
            ReadExactly(request.Image, anchor256);
            if (!IsValidAvdpSector(anchor256, 256u) ||
                !sector.AsSpan(16, 16).SequenceEqual(anchor256.AsSpan(16, 16)))
            {
                return null;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(sector.AsSpan(12, 4), (uint)(trackSectors - 1));
            byte sum = 0;
            for (int i = 0; i < 16; i++)
            {
                if (i != 4)
                {
                    sum = (byte)(sum + sector[i]);
                }
            }
            sector[4] = sum;
            return sector;
        }
        finally
        {
            request.Image.Position = savedPos;
        }
    }

    private static bool IsValidAvdpSector(ReadOnlySpan<byte> sector, uint expectedLocation)
    {
        if (sector.Length < SectorSize ||
            BinaryPrimitives.ReadUInt16LittleEndian(sector) != 0x0002 ||
            BinaryPrimitives.ReadUInt16LittleEndian(sector.Slice(10, 2)) != 496 ||
            BinaryPrimitives.ReadUInt32LittleEndian(sector.Slice(12, 4)) != expectedLocation)
        {
            return false;
        }

        byte sum = 0;
        for (int i = 0; i < 16; i++)
        {
            if (i != 4)
            {
                sum = (byte)(sum + sector[i]);
            }
        }
        return sum == sector[4];
    }

    private static void ReadExactly(Stream stream, Span<byte> destination)
    {
        int done = 0;
        while (done < destination.Length)
        {
            int n = stream.Read(destination[done..]);
            if (n <= 0)
            {
                throw new EndOfStreamException("The image ended early.");
            }
            done += n;
        }
    }

    /// <param name="first">The first WRITE of a run, which the drive may hold while it calibrates
    /// (<see cref="FirstWriteTimeout"/>).</param>
    /// <returns>False only when <paramref name="canShrink"/> is set and the adapter refused the transfer as too large.</returns>
    private bool WriteBlocks(int lba, ushort count, Span<byte> data, RunState state, bool canShrink = false, bool first = false,
        CancellationToken ct = default, bool streamingWrite = false)
    {
        bool useStreaming = streamingWrite && !state.StreamingWriteFallback;
        byte[] cdb = useStreaming
            ? NativeWriteCommands.BuildWrite12(lba, count, streaming: true)
            : NativeWriteCommands.BuildWrite10(lba, count);
        TimeSpan timeout = first ? FirstWriteTimeout : WriteTimeout;
        var deadline = Stopwatch.StartNew();
        int transientRetries = 0;
        while (true)
        {
            Check(ct, state);
            state.WritingStarted = true;
            var r = _transport.ExecuteCommand(cdb, data, ScsiPassThroughNative.SCSI_IOCTL_DATA_OUT, timeout);
            if (r.IsSuccess)
            {
                if (useStreaming)
                {
                    state.StreamingWriteUsed = true;
                }
                return true;
            }
            if (first && useStreaming && r.SenseInfo is { SenseKey: 0x05, Asc: 0x20 or 0x24 })
            {
                _note($"The drive refused WRITE(12) streaming ({Describe(r)}); falling back to WRITE(10).");
                state.StreamingWriteFallback = true;
                useStreaming = false;
                cdb = NativeWriteCommands.BuildWrite10(lba, count);
                continue;
            }
            if (canShrink && r.SenseInfo == null && r.Win32Error == ErrorInvalidParameter)
            {
                return false;
            }
            if (NativeWriteCommands.IsBufferBusySense(r.SenseInfo) && deadline.Elapsed < timeout)
            {
                Check(ct, state);
                _sleep(TimeSpan.FromMilliseconds(20)); // drive buffer full
                continue;
            }
            if (NativeWriteCommands.IsTransientRetrySense(r.SenseInfo) &&
                ++transientRetries <= NativeWriteCommands.MaxTransientRetries &&
                deadline.Elapsed < timeout)
            {
                _note($"Transient drive error while writing at LBA {lba} ({Describe(r)}); retrying ({transientRetries}/{NativeWriteCommands.MaxTransientRetries}).");
                Check(ct, state);
                _sleep(TimeSpan.FromMilliseconds(50));
                continue;
            }
            throw Stop($"The drive reported an error while writing at LBA {lba}: {Describe(r)}");
        }
    }

    /// <summary>
    /// Asks the drive which write speeds it offers for this disc and sets the one wanted: the user's choice rounded down
    /// to a listed speed, or the fastest listed. A drive that lists nothing or refuses keeps its own speed (logged).
    /// On CD the speed is set with SET CD SPEED; on DVD (<paramref name="streamingEndLba"/> given) with SET STREAMING,
    /// then SET CD SPEED if the drive refuses that.
    /// </summary>
    private void ChooseAndSetSpeed(int? requested, RunState state, int? streamingEndLba = null, DriveMediaReport? report = null)
    {
        double oneX = state.IsBluRay ? 4495.5 : streamingEndLba.HasValue ? 1385.0 : 176.4;
        report ??= MmcMediaReport.Query(_transport, ShortTimeout);
        state.DriveSpeeds = report.WriteSpeeds.Select(s => s.KilobytesPerSecond).Where(k => k > 0).Distinct().OrderByDescending(k => k).ToList();
        _note(state.DriveSpeeds.Count > 0
            ? $"Drive's write speeds for this disc: {string.Join(", ", state.DriveSpeeds.Select(k => $"{k} kB/s ({k / oneX:F1}x)"))}."
            : "The drive listed no write speeds for this disc.");

        int? speed = requested is > 0 && state.DriveSpeeds.Count > 0
            ? state.DriveSpeeds.Where(k => k <= requested.Value + 1).DefaultIfEmpty(state.DriveSpeeds[^1]).First()
            : requested is > 0 ? requested
            : state.DriveSpeeds.Count > 0 ? state.DriveSpeeds[0] : null;
        if (speed is not int kb)
        {
            _note("No write speed set; the drive uses its own.");
            return;
        }

        if (streamingEndLba is int endLba)
        {
            byte[] descriptor = NativeWriteCommands.BuildPerformanceDescriptor(endLba, kb);
            var streaming = _transport.ExecuteCommand(NativeWriteCommands.BuildSetStreaming(), descriptor, ScsiPassThroughNative.SCSI_IOCTL_DATA_OUT, ShortTimeout);
            if (streaming.IsSuccess)
            {
                state.SpeedSet = kb;
                _note($"Write speed set to {kb} kB/s ({kb / oneX:F1}x) with SET STREAMING.");
                return;
            }
            _note($"SET STREAMING refused ({Describe(streaming)}); trying SET CD SPEED.");
        }

        var r = _transport.ExecuteCommand(NativeWriteCommands.BuildSetCdSpeed(kb), Span<byte>.Empty, ScsiPassThroughNative.SCSI_IOCTL_DATA_UNSPECIFIED, ShortTimeout);
        if (r.IsSuccess)
        {
            state.SpeedSet = kb;
            _note($"Write speed set to {kb} kB/s ({kb / oneX:F1}x).");
        }
        else
        {
            _note($"The drive did not accept a write speed of {kb} kB/s and keeps its own: {Describe(r)}");
        }
    }

    /// <summary>READ TOC format 0 after closing: track 1 must be a data track at the start LBA, ending after the image.</summary>
    private (bool Ok, string Note) CheckTableOfContents(int startLba, int imageSectors)
    {
        byte[] buffer = new byte[804];
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildReadTocPmaAtipCdb(0x00, 1, (ushort)buffer.Length), buffer,
            ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        if (!r.IsSuccess || r.DataTransferLength < 20)
        {
            _note($"READ TOC after closing failed: {Describe(r)}");
            return (false, "The drive did not return the table of contents.");
        }

        // Format 0: a 4-byte header (data length in bytes 0-1), then 8-byte descriptors, the lead-out (AAh) last.
        int length = Math.Min(Math.Min(BinaryPrimitives.ReadUInt16BigEndian(buffer) + 2, (int)r.DataTransferLength), buffer.Length);
        int entries = (length - 4) / 8;
        int leadOutLba = -1;
        int found = -1;
        for (int i = 0; i < entries; i++)
        {
            var entry = buffer.AsSpan(4 + 8 * i, 8);
            int lba = BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
            if (entry[2] == 0xAA)
            {
                leadOutLba = lba;
            }
            else if (found < 0 && (lba == startLba || i == entries - 2))
            {
                found = i; // the track written now, or else the last one listed
            }
        }
        if (found < 0)
        {
            return (false, "The table of contents lists no tracks.");
        }

        var track = buffer.AsSpan(4 + 8 * found, 8);
        bool data = (track[1] & 0x04) != 0;
        int trackStart = BinaryPrimitives.ReadInt32BigEndian(track[4..]);
        _note($"TOC: {entries - 1} track(s); track {track[2]} {(data ? "data" : "audio")} at LBA {trackStart}, lead-out at {leadOutLba}.");
        if (!data || trackStart != startLba || leadOutLba < startLba + imageSectors)
        {
            return (false, $"Unexpected table of contents (track {track[2]} {(data ? "data" : "audio")} at {trackStart}, lead-out {leadOutLba}).");
        }
        return (true, entries == 2
            ? $"Table of contents: one data track, {leadOutLba - trackStart:N0} sectors."
            : $"Table of contents: {entries - 1} tracks, the last a data track of {leadOutLba - trackStart:N0} sectors.");
    }

    /// <summary>Where a new session goes on an open disc: the invisible track's number, start and free space, and the
    /// number of the session it opens. On a data-only disc each session holds one track, so the two numbers match; after
    /// an audio session (CD-Extra) the track number also counts the audio tracks.</summary>
    internal readonly record struct AppendTarget(int TrackNumber, int StartLba, long FreeSectors, int SessionNumber);

    /// <summary>
    /// Checks, before anything is written, that a new session can go where the image expects it: the disc is open
    /// (status 1) with an empty last session, READ TRACK INFORMATION of the invisible track (number FFh) gives a valid
    /// next writable address, that address is the one the image was laid out for, and the image's own ISO 9660 volume
    /// says so too.
    /// </summary>
    private AppendTarget FindAppendTarget(NativeDataWriteRequest request, DiscInformation disc, int imageSectors, RunState state, CancellationToken ct)
    {
        int expected = request.SessionStartLba ?? 0;
        if (disc.Status == 0)
        {
            throw Stop($"The disc is blank, but the image was built to follow an earlier session from sector {expected:N0}; on a blank disc its files would not be found.");
        }
        if (disc.Status != 1)
        {
            throw Stop("The disc is closed (not blank): no more sessions can be added to it.");
        }
        if (disc.LastSessionState == 1)
        {
            if (request.TestWrite)
            {
                throw Stop("The disc's last session was left unfinished (an incomplete track), so no session can be added during a test write.");
            }
            disc = RecoverIncompleteSessionCore(state, ct);
        }
        else if (disc.LastSessionState != 0)
        {
            throw Stop("The disc's last session was left unfinished (an incomplete track), so no session can be added to it.");
        }

        var invisible = ReadInvisibleTrackInformation() ?? throw Stop("The drive did not report where the next session starts.");
        if (!invisible.NextWritableAddressValid || !invisible.Blank)
        {
            throw Stop("The drive reports no writable address for a new session on this disc.");
        }
        if (invisible.NextWritableAddress != expected)
        {
            throw Stop($"The drive's next writable address is sector {invisible.NextWritableAddress:N0}, but the image was built for sector {expected:N0}; written there its files would not be found. Burn again so the image is built for this disc.");
        }
        CheckImageStartsAt(request, expected, imageSectors);
        int session = invisible.SessionNumber > 0 ? invisible.SessionNumber : invisible.TrackNumber;
        _note($"Open disc: track {invisible.TrackNumber} (invisible) of session {session} starts at {invisible.NextWritableAddress}, {invisible.FreeBlocks} sectors free.");
        return new AppendTarget(invisible.TrackNumber, invisible.NextWritableAddress, invisible.FreeBlocks, session);
    }

    /// <summary>
    /// Closes an incomplete last session (READ DISC INFORMATION <c>LastSessionState == 1</c>) on an appendable disc
    /// so it becomes readable or ready for another session. Returns <c>Success = true</c> when closed or already clean.
    /// </summary>
    public NativeDataWriteResult CloseIncompleteSession(CancellationToken cancellationToken = default)
    {
        var clock = Stopwatch.StartNew();
        var state = new RunState();
        try
        {
            WaitUntilReady(TimeSpan.FromSeconds(30), cancellationToken, state, "before closing incomplete session");
            var disc = ReadDiscInformation() ?? throw Stop("The drive did not return disc information.");
            if (disc.Status != 1 || disc.LastSessionState != 1)
            {
                return new NativeDataWriteResult
                {
                    Success = disc.Status is 1 or 2 && disc.LastSessionState != 1,
                    StoppedBeforeWriting = true,
                    Message = disc.Status == 0
                        ? "The disc is blank; there is no incomplete session to close."
                        : $"The disc has no incomplete session to close (status {disc.Status}, last session state {disc.LastSessionState}).",
                    Elapsed = clock.Elapsed,
                    SessionClosed = disc.LastSessionState != 1
                };
            }

            var after = RecoverIncompleteSessionCore(state, cancellationToken, allowFinalized: true);
            return new NativeDataWriteResult
            {
                Success = true,
                StoppedBeforeWriting = false,
                Message = after.Status == 2
                    ? "The incomplete session was closed and the disc finalized."
                    : "The incomplete session was closed; the disc is ready for another session.",
                Elapsed = clock.Elapsed,
                SessionClosed = true
            };
        }
        catch (WriteStop stop)
        {
            _note(stop.Message);
            return new NativeDataWriteResult
            {
                Success = false,
                Cancelled = stop.Cancelled,
                StoppedBeforeWriting = !state.WritingStarted,
                Message = stop.Message,
                Elapsed = clock.Elapsed
            };
        }
    }

    private DiscInformation RecoverIncompleteSessionCore(RunState state, CancellationToken ct, bool allowFinalized = false)
    {
        _note("The disc's last session is incomplete (state 1); attempting close-session recovery.");
        WaitUntilReady(FlushTimeout, ct, state, "before closing the incomplete session");
        var close = Close(NativeWriteCommands.CloseFunctionSession, 0, state);
        if (!close.IsSuccess && close.SenseInfo is { SenseKey: 0x05, Asc: 0x2C })
        {
            int lastTrack = ReadLastTrackNumber() ?? 1;
            var closeTrack = Close(NativeWriteCommands.CloseFunctionTrack, lastTrack, state);
            if (closeTrack.IsSuccess)
            {
                close = Close(NativeWriteCommands.CloseFunctionSession, 0, state);
            }
        }
        if (!close.IsSuccess)
        {
            throw Stop($"The disc's last session was left unfinished (an incomplete track) and closing it failed: {Describe(close)}");
        }
        state.WritingStarted = true;
        var disc = ReadDiscInformation() ?? throw Stop("The drive did not return disc information after closing the incomplete session.");
        if (disc.Status == 2)
        {
            if (allowFinalized)
            {
                return disc;
            }
            throw Stop("The incomplete session was closed, which finalized the disc; no more sessions can be added to it.");
        }
        if (disc.Status != 1 || disc.LastSessionState != 0)
        {
            throw Stop($"The disc's last session is still not ready for another session after recovery (disc status {disc.Status}, last session state {disc.LastSessionState}).");
        }
        return disc;
    }

    /// <summary>
    /// The image's Primary Volume Descriptor (image sector 16; ECMA-119 8.4) must place the volume at
    /// <paramref name="startLba"/>: its root directory (record at byte 156, extent at byte 158, little-endian half) lies
    /// inside the new session, and the volume space size (byte 80) ends inside it. An image built for sector 0 fails.
    /// </summary>
    private void CheckImageStartsAt(NativeDataWriteRequest request, int startLba, int imageSectors)
    {
        if (imageSectors < 17)
        {
            throw Stop("The image is too small to hold a file system for a new session.");
        }
        byte[] pvd = new byte[SectorSize];
        try
        {
            request.Image.Position = request.StartPosition + 16L * SectorSize;
            ReadExactly(request.Image, pvd);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            throw Stop($"Could not read the image's volume descriptor: {ex.Message}");
        }
        finally
        {
            request.Image.Position = request.StartPosition;
        }

        if (pvd[0] != 0x01 || pvd[1] != (byte)'C' || pvd[2] != (byte)'D' || pvd[3] != (byte)'0' || pvd[4] != (byte)'0' || pvd[5] != (byte)'1')
        {
            throw Stop("The image has no ISO 9660 volume at sector 16, so it cannot be added as a session.");
        }
        long volumeEnd = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(80, 4));
        long root = BinaryPrimitives.ReadUInt32LittleEndian(pvd.AsSpan(156 + 2, 4));
        long sessionEnd = (long)startLba + imageSectors;
        if (root < startLba || root >= sessionEnd || volumeEnd <= startLba || volumeEnd > sessionEnd)
        {
            throw Stop($"The image was not built to start at sector {startLba:N0} (its root directory is at sector {root:N0}); written there its files would not be found.");
        }
        _note($"Image volume: root directory at {root}, volume ends at {volumeEnd}: laid out for a session from {startLba}.");
    }

    /// <summary>
    /// After adding a session: READ TRACK INFORMATION of the new track by number (the reliable source; READ TOC was seen
    /// to go stale after an added DVD session until a reload), then the table of contents as a second opinion.
    /// </summary>
    private string CheckAddedSession(AppendTarget added, int imageSectors, bool mode2Form1 = false)
    {
        var info = ReadTrackInformation(added.TrackNumber);
        string trackNote = info is { } t
            ? t.TrackStart == added.StartLba
                ? $"Track {added.TrackNumber} starts at sector {t.TrackStart:N0}."
                : $"The drive reports track {added.TrackNumber} at sector {t.TrackStart:N0}, not {added.StartLba:N0}."
            : $"The drive did not report track {added.TrackNumber}.";
        if (mode2Form1 && info is { } m)
        {
            // READ TRACK INFORMATION byte 6 bits 3-0, data mode: 1 for Mode 1, 2 for Mode 2 (MMC-5 6.27.3.4).
            trackNote += m.DataMode == 2 ? " Data mode 2 (CD-ROM XA)." : $" WARNING: the drive reports data mode {m.DataMode}, not 2.";
        }
        _note(trackNote);
        return trackNote + " " + CheckTableOfContents(added.StartLba, imageSectors);
    }

    internal readonly record struct TrackAtOnceFeature(ushort Profile, bool Present, bool Current, bool TestWrite, bool BufferUnderrunFree);

    /// <summary>GET CONFIGURATION with RT = 2: the current profile and just the Track at Once feature (0x002D).</summary>
    private TrackAtOnceFeature ReadTrackAtOnceFeature()
    {
        byte[] cdb = MmcCommandBuilder.BuildGetConfigurationCdb(MmcCommandBuilder.FeatureTrackAtOnce, 64);
        cdb[1] = 0x02;
        byte[] buffer = new byte[64];
        var r = _transport.ExecuteCommand(cdb, buffer, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        if (!r.IsSuccess || r.DataTransferLength < 8)
        {
            throw Stop($"The drive did not answer GET CONFIGURATION: {Describe(r)}");
        }

        ushort profile = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(6, 2));
        int length = (int)Math.Min(r.DataTransferLength, (uint)buffer.Length);
        if (length < 13 || BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(8, 2)) != MmcCommandBuilder.FeatureTrackAtOnce)
        {
            return new TrackAtOnceFeature(profile, false, false, false, false);
        }

        byte flags = buffer[12];
        return new TrackAtOnceFeature(profile, true, (buffer[10] & 0x01) != 0, TestWrite: (flags & 0x04) != 0, BufferUnderrunFree: (flags & 0x40) != 0);
    }

    /// <param name="BackgroundFormat">READ DISC INFORMATION byte 7 bits 0–1 (DVD+RW): 0 not formatted, 1 partly
    /// formatted (stopped), 2 formatting, 3 fully formatted.</param>
    /// <param name="LastSessionState">Byte 2 bits 3-2: 0 empty, 1 incomplete, 3 complete. An open disc ready for another
    /// session has an empty last session.</param>
    internal readonly record struct DiscInformation(int Status, Msf LastLeadOutStart, int BackgroundFormat = 0, int LastSessionState = 0);

    private DiscInformation? ReadDiscInformation()
    {
        byte[] buffer = new byte[34];
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildReadDiscInformationCdb(34), buffer, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        if (!r.IsSuccess || r.DataTransferLength < 24)
        {
            return null;
        }
        return new DiscInformation(buffer[2] & 0x03, new Msf(buffer[21], buffer[22], buffer[23]), buffer[7] & 0x03, (buffer[2] >> 2) & 0x03);
    }

    internal readonly record struct TrackInformation(bool NextWritableAddressValid, int NextWritableAddress, long FreeBlocks, bool Blank,
        byte TrackMode = 0, long TrackSize = 0, int TrackNumber = 0, int TrackStart = 0, int SessionNumber = 0, byte DataMode = 0);

    private TrackInformation? ReadTrackInformation(int trackNumber)
    {
        byte[] buffer = new byte[36];
        var r = _transport.ExecuteCommand(NativeWriteCommands.BuildReadTrackInformation(trackNumber), buffer, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        if (!r.IsSuccess || r.DataTransferLength < 20)
        {
            _note($"READ TRACK INFORMATION failed: {Describe(r)}");
            return null;
        }
        return new TrackInformation(
            NextWritableAddressValid: (buffer[7] & 0x01) != 0,
            NextWritableAddress: BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(12, 4)),
            FreeBlocks: BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(16, 4)),
            Blank: (buffer[6] & 0x40) != 0,
            TrackMode: (byte)(buffer[5] & 0x0F),
            TrackSize: r.DataTransferLength >= 28 ? BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(24, 4)) : 0,
            TrackNumber: buffer[2] | (r.DataTransferLength >= 33 ? buffer[32] << 8 : 0),
            TrackStart: BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(8, 4)),
            // MMC READ TRACK INFORMATION: session number LSB in byte 3, MSB in byte 33.
            SessionNumber: buffer[3] | (r.DataTransferLength >= 34 ? buffer[33] << 8 : 0),
            DataMode: (byte)(buffer[6] & 0x0F));
    }

    private bool SelectWriteParameters(WriteParametersPage page)
    {
        byte[] list = page.ToModeSelect10ParameterList();
        var r = _transport.ExecuteCommand(NativeWriteCommands.BuildModeSelect10((ushort)list.Length), list, ScsiPassThroughNative.SCSI_IOCTL_DATA_OUT, ShortTimeout);
        if (!r.IsSuccess)
        {
            _note($"MODE SELECT rejected: {Describe(r)}");
        }
        return r.IsSuccess;
    }

    private WriteParametersPage? ReadWriteParameters()
    {
        byte[] buffer = new byte[255];
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildModeSense10Cdb(WriteParametersPage.PageCode, (ushort)buffer.Length, disableBlockDescriptors: true),
            buffer, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        return r.IsSuccess ? WriteParametersPage.FromModeSense10(buffer.AsSpan(0, (int)Math.Min(r.DataTransferLength, (uint)buffer.Length))) : null;
    }

    /// <summary>True when the drive reports a blank disc. Sends no write command.</summary>
    public bool DiscReadsBlank() => ReadDiscInformation() is { Status: 0 };

    /// <summary>Where the next session of an open sequential DVD-RW goes, as the drive reports it.</summary>
    public readonly record struct OpenDiscTarget(int NextWritableLba, long FreeBlocks, int SessionsOnDisc);

    /// <summary>
    /// The drive's own answer for a DVD-RW that may be open for another session: the current profile is sequential
    /// (0014h), the disc is open (status 1) with an empty last session, and the empty track there has a valid next
    /// writable address. Null for anything else, including a disc in restricted overwrite mode. Read-only: GET
    /// CONFIGURATION, READ DISC INFORMATION, READ TRACK INFORMATION. Needed because Windows' media status calls such a
    /// disc overwrite-only, with no next writable address (GP60NB50, Ritek DVD-RW, 2026-11-15).
    /// </summary>
    public OpenDiscTarget? ReadOpenSequentialDvdRw()
    {
        try
        {
            if (ReadTrackAtOnceFeature().Profile != ProfileDvdMinusRwSequential
                || ReadDiscInformation() is not { Status: 1, LastSessionState: 0 }
                || ReadInvisibleTrackInformation() is not { NextWritableAddressValid: true, Blank: true } track
                || track.NextWritableAddress <= 0)
            {
                return null;
            }
            int session = track.SessionNumber > 0 ? track.SessionNumber : track.TrackNumber;
            return new OpenDiscTarget(track.NextWritableAddress, track.FreeBlocks, Math.Max(1, session - 1));
        }
        catch (WriteStop)
        {
            return null; // the drive did not answer GET CONFIGURATION
        }
    }

    /// <summary>
    /// True when the disc is ready for the write <paramref name="request"/> describes: blank, or for a new session open
    /// with its next writable address where the image starts. Sends no write command.
    /// </summary>
    public bool DiscReadyFor(NativeDataWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.AppendsSession)
        {
            return DiscReadsBlank();
        }
        return ReadDiscInformation() is { Status: 1, LastSessionState: 0 }
            && ReadInvisibleTrackInformation() is { NextWritableAddressValid: true, Blank: true } t
            && t.NextWritableAddress == request.SessionStartLba;
    }

    /// <summary>
    /// The empty track a new session goes into on an open disc. Asked for by number first: on an open disc, READ DISC
    /// INFORMATION's last track in the last session (bytes 6 and 11) is that track. The shorthand FFh is only the
    /// fallback, because the GP60NB50 refuses it on a DVD-R (5/24/00, 2026-11-13) although it accepts it on CD.
    /// </summary>
    private TrackInformation? ReadInvisibleTrackInformation()
    {
        if (ReadLastTrackNumber() is int number && ReadTrackInformation(number) is { Blank: true } byNumber)
        {
            return byNumber;
        }
        return ReadTrackInformation(0xFF);
    }

    /// <summary>
    /// After a test write: a blank status settles it. A drive that shows the simulated session (status 1) is checked by
    /// reading sector 0: a recorded disc returns it, an unwritten one cannot.
    /// </summary>
    /// <param name="startLba">Where the test write went: 0 on a blank disc, the next session's start on an open one.</param>
    private bool CheckUnwrittenAfterTestWrite(int startLba, out string extra)
    {
        extra = string.Empty;
        var after = ReadDiscInformation();
        if (after is null)
        {
            _note("WARNING: no disc information after the test write.");
            return false;
        }
        if (after.Value.Status == 0)
        {
            return true;
        }
        if (after.Value.Status is not (1 or 2))
        {
            _note($"Disc status {after.Value.Status} after the test write.");
            return false;
        }

        // The GP60NB50 keeps showing the simulated session until the disc is reloaded: an open session (status 1)
        // after a CD test write, a closed disc (status 2) after a DVD-R Disc-At-Once one (measured 2026-11-11). The
        // sectors decide: a recorded disc returns them, an unwritten one cannot.
        ScsiExecutionResult r = default!;
        foreach (int lba in new[] { startLba, startLba + 16 })
        {
            byte[] sector = new byte[SectorSize];
            r = _transport.ExecuteCommand(MmcCommandBuilder.BuildRead10Cdb(lba, 1, forceUnitAccess: true), sector, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
            if (r.IsSuccess && r.DataTransferLength > 0)
            {
                _note($"WARNING: sector {lba} could be read back after the test write (disc status {after.Value.Status}).");
                return false;
            }
        }
        _note($"The drive reports {(startLba > 0 ? "an open disc" : $"a simulated {(after.Value.Status == 2 ? "closed disc" : "session")} until the disc is reloaded")}; sectors {startLba} and {startLba + 16} are unreadable ({Describe(r)}), so nothing was written.");
        extra = startLba > 0 ? string.Empty : " The drive still shows the simulated session: eject and reload the disc before writing to it.";
        return true;
    }

    private void WaitUntilReady(TimeSpan limit, CancellationToken ct, RunState state, string when, Action<byte[]>? whileNotReady = null)
    {
        var clock = Stopwatch.StartNew();
        int unitAttentions = 0;
        int transientErrors = 0;
        while (true)
        {
            Check(ct, state);
            var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildTestUnitReadyCdb(), Span<byte>.Empty, ScsiPassThroughNative.SCSI_IOCTL_DATA_UNSPECIFIED, ShortTimeout);
            if (r.IsSuccess)
            {
                return;
            }

            var s = r.SenseInfo;
            if (s is { SenseKey: 0x02, Asc: 0x3A })
            {
                throw Stop("There is no disc in the drive.");
            }
            if (s is { SenseKey: 0x06 } && ++unitAttentions <= 3)
            {
                continue;
            }
            if (s is { SenseKey: 0x02, Asc: 0x04 } && clock.Elapsed < limit)
            {
                whileNotReady?.Invoke(r.SenseData);
                _sleep(TimeSpan.FromMilliseconds(500));
                continue;
            }
            if (NativeWriteCommands.IsTransientCommunicationOrSeekSense(s) &&
                ++transientErrors <= NativeWriteCommands.MaxTransientRetries &&
                clock.Elapsed < limit)
            {
                Check(ct, state);
                _sleep(TimeSpan.FromMilliseconds(50));
                continue;
            }
            throw Stop($"The drive is not ready {when}: {Describe(r)}");
        }
    }

    private void Flush(string when)
    {
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildSynchronizeCacheCdb(), Span<byte>.Empty, ScsiPassThroughNative.SCSI_IOCTL_DATA_UNSPECIFIED, FlushTimeout);
        if (!r.IsSuccess && r.SenseInfo is not { SenseKey: 0x02, Asc: 0x04 })
        {
            throw Stop($"SYNCHRONIZE CACHE failed {when}: {Describe(r)}");
        }
    }

    private void TryFlush()
    {
        try
        {
            _transport.ExecuteCommand(MmcCommandBuilder.BuildSynchronizeCacheCdb(), Span<byte>.Empty, ScsiPassThroughNative.SCSI_IOCTL_DATA_UNSPECIFIED, FlushTimeout);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _note($"SYNCHRONIZE CACHE after the failure also failed: {ex.Message}");
        }
    }

    private static void Check(CancellationToken ct, RunState state)
    {
        if (ct.IsCancellationRequested)
        {
            throw new WriteStop(state.WritingStarted
                ? "Cancelled while writing; the disc is incomplete."
                : "Cancelled before writing; nothing was written.", cancelled: true);
        }
    }

    private static string Describe(ScsiExecutionResult r) =>
        r.SenseInfo?.ToString() ?? r.ErrorMessage ?? $"status 0x{r.ScsiStatus:X2}";

    private static WriteStop Stop(string message) => new(message, cancelled: false);

    private sealed class RunState
    {
        public bool WritingStarted;
        public bool FormattingInProgress;
        public bool UnsupportedDisc;
        public bool TestWriteNotOffered;
        public int ImageSectors;
        public int SectorsSent;
        public int? SpeedSet;
        public IReadOnlyList<int> DriveSpeeds = Array.Empty<int>();
        public bool IsDvd;
        public bool IsBluRay;
        public int? Layer0Sectors;
        public int? BdLayerCount;
        public IReadOnlyList<long> BdLayerSectors = Array.Empty<long>();
        public byte? BdFormatTypeSent;
        public uint? BdFormatTypeParameterSent;
        public bool BdWriteCheckAfterFormat;
        public TimeSpan? FormatWait;
        public string WriteMode = "track-at-once, mode 1";
        public bool StreamingWriteUsed;
        public bool StreamingWriteFallback;
    }

    private sealed class WriteStop : Exception
    {
        public WriteStop(string message, bool cancelled) : base(message) => Cancelled = cancelled;
        public bool Cancelled { get; }
    }

    private sealed class ProgressReporter
    {
        private readonly NativeBurnTelemetrySampler _sampler;

        /// <param name="sectorsPerSecondAt1x">75 on CD; 1,385,000 / 2,048 on DVD.</param>
        public ProgressReporter(NativeTaoDataWriter writer, IProgress<BurnProgressSnapshot>? progress, Stopwatch clock, int total,
            double sectorsPerSecondAt1x = Msf.FramesPerSecond)
        {
            _sampler = new NativeBurnTelemetrySampler(writer._transport, writer._note, progress, clock, total, SectorSize, sectorsPerSecondAt1x);
        }

        public void Report(int done, string action, double? hostBufferPercent = null)
        {
            bool activeWrite = action.StartsWith("Writing", StringComparison.OrdinalIgnoreCase);
            _sampler.Report(done, action, hostBufferPercent, activeWrite);
        }
    }
}
