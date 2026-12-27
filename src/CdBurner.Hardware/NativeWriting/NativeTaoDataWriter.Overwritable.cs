using System.Diagnostics;
using System.Text;
using CdBurner.Core.Abstractions;
using CdBurner.Hardware.Scsi;

namespace CdBurner.Hardware.NativeWriting;

/// <summary>
/// Overwritable DVDs: DVD+RW, DVD-RW in restricted overwrite mode and DVD-RAM. There is no track to reserve, no test
/// write and no session to open: the image goes on from LBA 0 with WRITE (10), then SYNCHRONIZE CACHE. Per disc, from
/// libburn's cookbook (libburnia, doc/cookbook.txt):
/// <list type="bullet">
/// <item>DVD+RW: a never-formatted disc (READ DISC INFORMATION byte 7, background format status 0) gets FORMAT UNIT
/// type 26h, run by the drive in the background while writing goes on. 2 KiB alignment. CLOSE SESSION (010b) at the end
/// stops a background format and leaves the disc readable elsewhere.</item>
/// <item>DVD-RW restricted overwrite: 32 KiB alignment, so the image is padded to whole 16-sector blocks. A partly
/// formatted disc (READ FORMAT CAPACITIES offers format 13h with blocks) is first expanded with format 13h and 0
/// blocks, which leaves it in the intermediate state; CLOSE SESSION (010b) at the end brings it out of that state.</item>
/// <item>DVD-RAM: usually sold formatted. A never-formatted one (READ FORMAT CAPACITIES current descriptor type 01b)
/// gets FORMAT UNIT type 00h with the blocks the drive offers for it and the block length 2,048 (MMC-5 6.5), without
/// certification; the drive answers 2/04/04 with a progress indication until it is done. 2 KiB alignment; nothing
/// to close.</item>
/// </list>
/// A disc that holds a file system is only written over when <see cref="NativeDataWriteRequest.OverwriteExistingData"/>
/// says the user allowed it. A refused CLOSE SESSION is logged, not fatal: the data is already on the disc.
/// </summary>
public sealed partial class NativeTaoDataWriter
{
    public const ushort ProfileDvdRam = 0x0012;
    public const ushort ProfileDvdMinusRwRestricted = 0x0013;
    public const ushort ProfileDvdPlusRw = 0x001A;

    private enum OverwritableKind { DvdPlusRw, DvdMinusRwRestricted, DvdRam, BdRe }

    private static OverwritableKind? OverwritableKindOf(ushort profile) => profile switch
    {
        ProfileDvdPlusRw => OverwritableKind.DvdPlusRw,
        ProfileDvdMinusRwRestricted => OverwritableKind.DvdMinusRwRestricted,
        ProfileDvdRam => OverwritableKind.DvdRam,
        _ => null
    };

    private NativeDataWriteResult RunOverwritable(NativeDataWriteRequest request, OverwritableKind kind, IProgress<BurnProgressSnapshot>? progress,
        CancellationToken ct, Stopwatch clock, RunState state)
    {
        if (kind != OverwritableKind.BdRe)
        {
            state.IsDvd = true;
        }
        string name = kind switch
        {
            OverwritableKind.DvdPlusRw => "DVD+RW",
            OverwritableKind.DvdMinusRwRestricted => "DVD-RW",
            OverwritableKind.BdRe => "BD-RE",
            _ => "DVD-RAM"
        };
        state.WriteMode = kind == OverwritableKind.DvdMinusRwRestricted ? "restricted overwrite (DVD-RW)" : $"overwrite ({name})";
        _note($"Disc: a {name}; write mode {state.WriteMode}.");
        if (request.TestWrite)
        {
            state.TestWriteNotOffered = true;
            throw Stop($"{name} discs have no test-write mode.");
        }

        // 1. Formatting state.
        var report = MmcMediaReport.Query(_transport, ShortTimeout);
        var formats = report.FormattedCapacity;
        byte? formatType = null;          // the format to start before writing, if any
        uint formatBlocks = 0;            // BD-RE and DVD-RAM: the blocks the drive offered for format 00h
        uint bdReTypeParameter = 0x000800; // BD-RE: type-dependent parameter (block length, or the offered spare area size for 30h)
        long? formatCapacity = null;       // BD-RE: user blocks the chosen format will leave, when it is not the default one
        bool dvdPlusRwRestart = false;    // DVD+RW background format status 1 (partly formatted): restart=true
        bool mayHoldData = true;
        switch (kind)
        {
            case OverwritableKind.DvdPlusRw:
            {
                var disc = ReadDiscInformation() ?? throw Stop("The drive did not return disc information.");
                int background = disc.BackgroundFormat;
                _note($"Background format status {background} ({background switch { 0 => "not formatted", 1 => "partly formatted", 2 => "formatting", _ => "formatted" }}).");
                if (background is 0 or 1)
                {
                    formatType = NativeWriteCommands.FormatTypeDvdPlusRw;
                    dvdPlusRwRestart = background == 1;
                    if (background == 0)
                    {
                        mayHoldData = false;
                    }
                }
                break;
            }
            case OverwritableKind.DvdMinusRwRestricted:
            {
                // Cookbook: "formatted" with format 13h (or 11h) still offering blocks means partly formatted;
                // a current descriptor of unknown capacity means the intermediate state, written as it is.
                bool partly = formats is { State: FormattedCapacityState.Formatted } &&
                              formats.Formats.Any(f => f.FormatType is NativeWriteCommands.FormatTypeDvdMinusRwExpand or 0x11 && f.Blocks > 0);
                _note(formats is null
                    ? "No current capacity reported: intermediate state."
                    : partly ? $"Partly formatted ({formats.Blocks} blocks); it will be expanded." : $"Formatted ({formats.Blocks} blocks).");
                if (partly)
                {
                    formatType = NativeWriteCommands.FormatTypeDvdMinusRwExpand;
                }
                break;
            }
            case OverwritableKind.BdRe:
                // Cookbook: BD-RE is sold unformatted and must be formatted first; type 00h is the fast default.
                if (formats is not { State: FormattedCapacityState.Formatted })
                {
                    // Automatic and DriveDefault: type 00h. SpareAreas: 30h. NoSpareAreas: 31h (only where READ FORMAT
                    // CAPACITIES lists it, which is the RENoSA bit of the Formattable feature). Each is sent as offered.
                    byte wanted = request.BdFormat switch
                    {
                        BdFormatMode.SpareAreas => NativeWriteCommands.FormatTypeBdReSpareAreas,
                        BdFormatMode.NoSpareAreas => NativeWriteCommands.FormatTypeBdReNoSpareAreas,
                        _ => NativeWriteCommands.FormatTypeDefault
                    };
                    var offer = formats?.Formats.Where(f => f.FormatType == wanted && f.Blocks > 0).OrderByDescending(f => f.Blocks).FirstOrDefault();
                    if (offer is null)
                    {
                        throw Stop(wanted == NativeWriteCommands.FormatTypeDefault
                            ? "This BD-RE is not formatted, and the drive offers no default format for it."
                            : $"This BD-RE is not formatted, and the drive offers no format type {wanted:X2}h for it.");
                    }
                    formatType = wanted;
                    formatBlocks = (uint)Math.Min(uint.MaxValue, offer.Blocks);
                    bdReTypeParameter = wanted switch
                    {
                        NativeWriteCommands.FormatTypeBdReSpareAreas => (uint)offer.TypeParameter,
                        NativeWriteCommands.FormatTypeDefault => BdReDefaultTypeParameter(offer.TypeParameter),
                        _ => NativeWriteCommands.BdBlockLengthTypeParameter
                    };
                    formatCapacity = offer.Blocks;
                    mayHoldData = false;
                    _note($"Not formatted; format {wanted:X2}h offered with {offer.Blocks} blocks, type-dependent parameter 0x{offer.TypeParameter:X6}.");
                }
                else
                {
                    _note($"Formatted ({formats.Blocks} blocks).");
                }
                break;
            default:
                // MMC-5 6.24.3: format type 00h on DVD-RAM is the full format; its type-dependent parameter is the
                // block length, 2,048 on every DVD-RAM.
                if (formats is not { State: FormattedCapacityState.Formatted })
                {
                    var offer = formats?.Formats.FirstOrDefault(f => f.FormatType == NativeWriteCommands.FormatTypeDefault && f.Blocks > 0);
                    if (offer is null)
                    {
                        throw Stop("This DVD-RAM is not formatted, and the drive offers no format for it.");
                    }
                    if (offer.TypeParameter != NativeWriteCommands.DvdRamBlockLength)
                    {
                        throw Stop($"This DVD-RAM is not formatted, and the drive offers it only with {offer.TypeParameter}-byte blocks, not 2,048.");
                    }
                    formatType = NativeWriteCommands.FormatTypeDefault;
                    formatBlocks = (uint)Math.Min(uint.MaxValue, offer.Blocks);
                    mayHoldData = false;
                    _note($"Not formatted; format 00h offered with {offer.Blocks} blocks of {offer.TypeParameter} bytes.");
                }
                else
                {
                    _note($"Formatted ({formats.Blocks} blocks).");
                }
                break;
        }

        // 2. Leave a disc with data alone unless the user allowed replacing it.
        if (mayHoldData && !request.OverwriteExistingData && FileSystemAtSector16() is string found)
        {
            throw Stop($"The {name} holds data ({found} at sector 16). Allow replacing it (--overwrite, or \"replace\" in the app) to write over it.");
        }

        // 3. How much fits: the formatted size, the most any listed format offers, or the track size.
        long capacity = formats?.Blocks ?? 0;
        if (formats != null)
        {
            foreach (var f in formats.Formats)
            {
                long blocks = f.FormatType == NativeWriteCommands.FormatTypeDvdMinusRwExpand ? formats.Blocks + f.Blocks : f.Blocks;
                if (f.FormatType is 0x00 or 0x10 or 0x15 or NativeWriteCommands.FormatTypeDvdMinusRwExpand or NativeWriteCommands.FormatTypeDvdPlusRw)
                {
                    capacity = Math.Max(capacity, blocks);
                }
            }
        }
        if (kind == OverwritableKind.BdRe && formatType == null && formats is { State: FormattedCapacityState.Formatted, Blocks: > 0 })
        {
            // No format runs on this disc, so only its current size counts. The list may offer more (a format with
            // smaller spare areas), and an image let through on that figure would fail at the end of the disc.
            capacity = formats.Blocks;
        }
        if (formatCapacity is long chosen)
        {
            // The format about to run decides the size (30h and 31h offer different block counts than 00h).
            capacity = chosen;
        }
        if (capacity <= 0)
        {
            // No format information (a DVD-RW in the intermediate state): the track size. Never the larger of the two,
            // so an image is not let through on a figure bigger than what the disc is formatted to.
            capacity = ReadTrackInformation(1)?.TrackSize ?? 0;
        }
        if (capacity <= 0)
        {
            throw Stop($"The drive did not report the size of this {name}.");
        }
        if (state.IsBluRay)
        {
            PlanBdLayers(state, capacity);
        }
        // Streaming WRITE(12) (BD-RE, DVD-RAM) turns off the drive's read-modify-write, so every WRITE must cover whole
        // error-correction blocks: 32 sectors on Blu-ray, 16 on DVD-RAM. The LG BP50NB40 refused a last streaming WRITE of
        // 27 sectors with 5/24/00 (2026-11-26) after accepting a last plain WRITE (10) of 18. So the track is padded.
        bool useStreamingWrite = request.StreamingWrite && kind is OverwritableKind.BdRe or OverwritableKind.DvdRam;
        int alignment = kind switch
        {
            OverwritableKind.DvdMinusRwRestricted => WriteParametersPage.DvdPacketBlocks,
            OverwritableKind.BdRe when useStreamingWrite => BdClusterSectors,
            OverwritableKind.DvdRam when useStreamingWrite => DvdRamEccBlockSectors,
            _ => 1
        };
        int sectors = (int)((state.ImageSectors + (long)alignment - 1) / alignment * alignment);
        if (sectors > capacity)
        {
            throw Stop($"The image ({state.ImageSectors:N0} sectors) does not fit on this disc ({capacity:N0} sectors).");
        }
        _note($"Writing {sectors} sectors from LBA 0" +
              (sectors > state.ImageSectors ? $" ({sectors - state.ImageSectors} padding to a whole {alignment * SectorSize / 1024} KiB block)" : "") +
              $"; the disc holds {capacity}.");

        // 4. Speed from the drive's own list.
        ChooseAndSetSpeed(request.WriteSpeedKiloBytesPerSecond, state, streamingEndLba: (int)Math.Min(int.MaxValue, capacity - 1), report: report);
        Check(ct, state);

        // 5. Format first where needed. From here the disc changes.
        var reporter = new ProgressReporter(this, progress, clock, sectors, state.IsBluRay ? BdSectorsPerSecondAt1x : DvdSectorsPerSecondAt1x);
        if (formatType is byte type)
        {
            byte[] parameters = kind switch
            {
                OverwritableKind.DvdPlusRw => NativeWriteCommands.BuildDvdPlusRwFormatParameters(restart: dvdPlusRwRestart),
                OverwritableKind.BdRe when type == NativeWriteCommands.FormatTypeDefault => NativeWriteCommands.BuildBdReDefaultFormatParameters(formatBlocks, bdReTypeParameter),
                OverwritableKind.BdRe => NativeWriteCommands.BuildBdFormatParameters(type, NativeWriteCommands.FormatSubTypeBdReNoCertification,
                    formatBlocks, bdReTypeParameter),
                OverwritableKind.DvdRam => NativeWriteCommands.BuildDvdRamFormatParameters(formatBlocks),
                _ => NativeWriteCommands.BuildDvdMinusRwExpandParameters()
            };
            var format = _transport.ExecuteCommand(NativeWriteCommands.BuildFormatUnit(), parameters, ScsiPassThroughNative.SCSI_IOCTL_DATA_OUT, ShortTimeout);
            if (!format.IsSuccess && kind == OverwritableKind.BdRe && type == NativeWriteCommands.FormatTypeDefault &&
                bdReTypeParameter != NativeWriteCommands.BdBlockLengthTypeParameter && format.SenseInfo is { SenseKey: 0x05 })
            {
                // ILLEGAL REQUEST: the drive did not run the command, so nothing changed. Try libburn's block length once.
                _note($"FORMAT UNIT 00h with type parameter 0x{bdReTypeParameter:X6} refused ({Describe(format)}); trying the block length 0x000800.");
                bdReTypeParameter = NativeWriteCommands.BdBlockLengthTypeParameter;
                format = _transport.ExecuteCommand(NativeWriteCommands.BuildFormatUnit(),
                    NativeWriteCommands.BuildBdReDefaultFormatParameters(formatBlocks, bdReTypeParameter),
                    ScsiPassThroughNative.SCSI_IOCTL_DATA_OUT, ShortTimeout);
            }
            if (!format.IsSuccess)
            {
                throw Stop($"The drive refused to format the {name}: {Describe(format)}");
            }
            state.WritingStarted = true;
            state.FormattingInProgress = true;
            if (kind == OverwritableKind.BdRe)
            {
                state.BdFormatTypeSent = type;
                state.BdFormatTypeParameterSent = bdReTypeParameter;
            }
            _note($"FORMAT UNIT type {type:X2}h{(dvdPlusRwRestart ? " (restart)" : "")}" +
                  (kind == OverwritableKind.BdRe ? $", {formatBlocks:N0} blocks, type parameter 0x{bdReTypeParameter:X6}" : "") + " sent.");
            var formatClock = Stopwatch.StartNew();
            WaitForFormat(kind == OverwritableKind.DvdRam ? DvdRamFormatTimeout : FlushTimeout, ct, state, reporter);
            state.FormatWait = formatClock.Elapsed;
            state.FormattingInProgress = false;
            _note($"The drive was not ready for {formatClock.Elapsed.TotalSeconds:F1} s after FORMAT UNIT.");
            if (kind == OverwritableKind.BdRe)
            {
                CheckBdWriteAfterFormat(state);
            }
        }

        // 6. The data, in 64 KiB WRITEs from LBA 0 (WRITE(12) with Streaming bit 0x80 when opted in for BD-RE / DVD-RAM).
        if (useStreamingWrite)
        {
            _note($"Streaming write enabled on {name}: sending WRITE(12) with Streaming bit (0x80), whole {alignment}-sector blocks only.");
        }
        byte[]? alignedClosingAvdp = TryBuildAlignedClosingAvdp(request, state.ImageSectors, sectors, startLba: 0);
        request.Image.Position = request.StartPosition;
        var writing = Stopwatch.StartNew();
        WriteTrack(request, 0, sectors, DvdSectorsPerWrite, state, reporter, ct, Math.Max(DvdMinimumSectorsPerWrite, alignment),
            lastSectorOverride: alignedClosingAvdp, streamingWrite: useStreamingWrite);
        writing.Stop();

        reporter.Report(sectors, "Finishing");
        Flush("after the data");
        WaitUntilReady(FlushTimeout, CancellationToken.None, state, "after writing");

        // 7. DVD+RW and DVD-RW: CLOSE SESSION. DVD-RAM and BD-RE: nothing to close.
        string closeNote = string.Empty;
        if (kind is OverwritableKind.DvdPlusRw or OverwritableKind.DvdMinusRwRestricted)
        {
            reporter.Report(sectors, "Closing");
            var close = Close(NativeWriteCommands.CloseFunctionSession, 0, state);
            if (!close.IsSuccess)
            {
                _note($"CLOSE SESSION refused: {Describe(close)}");
                closeNote = " The drive refused to close the session; the data is written.";
            }
        }

        reporter.Report(sectors, "Done");
        string written = formatType is null
            ? $"The data was written over the {name} from sector 0."
            : $"The {name} was {(kind == OverwritableKind.DvdMinusRwRestricted ? "expanded" : "formatted")} and the data written from sector 0.";
        return DvdResult(state, clock, writing, sectors) with
        {
            Success = true,
            Message = written + closeNote,
            DiscRecorded = true,
            SessionClosed = closeNote.Length == 0,
            TocChecked = false
        };
    }

    /// <summary>
    /// The longest wait for a DVD-RAM format. Without certification drives take minutes; the margin covers one that
    /// certifies anyway.
    /// </summary>
    private static readonly TimeSpan DvdRamFormatTimeout = TimeSpan.FromMinutes(90);

    /// <summary>
    /// Waits for a FORMAT UNIT sent with Immed to finish: TEST UNIT READY until it succeeds, as
    /// <see cref="WaitUntilReady"/> does. While the drive answers 2/04/xx with a progress indication (sense byte 15
    /// bit 7, bytes 16–17 the fraction done of 65,536; SPC-4 4.5.2.4.4) it is shown as "Formatting n %" and noted in
    /// the log at each further tenth.
    /// </summary>
    private void WaitForFormat(TimeSpan limit, CancellationToken ct, RunState state, ProgressReporter reporter)
    {
        int lastTenth = -1;
        WaitUntilReady(limit, ct, state, "after starting the format", sense =>
        {
            if (FormatProgress(sense) is not double done)
            {
                return;
            }
            int percent = (int)(done * 100);
            reporter.Report(0, $"Formatting {percent} %");
            if (percent / 10 > lastTenth)
            {
                lastTenth = percent / 10;
                _note($"Format in progress: {percent} %.");
            }
        });
        _note("Format finished; the drive is ready.");
    }

    /// <summary>The progress indication of a fixed-format "not ready" sense (key 2, SKSV set), 0 to 1; null if none.</summary>
    public static double? FormatProgress(ReadOnlySpan<byte> sense)
    {
        if (sense.Length < 18 || (sense[0] & 0x7E) != 0x70 || (sense[2] & 0x0F) != 0x02 || (sense[15] & 0x80) == 0)
        {
            return null;
        }
        return ((sense[16] << 8) | sense[17]) / 65536.0;
    }

    /// <summary>The volume descriptor identifier at sector 16 (ISO 9660 "CD001", UDF "BEA01"), or null if none is readable.</summary>
    private string? FileSystemAtSector16()
    {
        byte[] sector = new byte[SectorSize];
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildRead10Cdb(16, 1, forceUnitAccess: true), sector, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, ShortTimeout);
        if (!r.IsSuccess || r.DataTransferLength < 6)
        {
            return null;
        }
        string id = Encoding.ASCII.GetString(sector, 1, 5);
        return id is "CD001" or "BEA01" or "NSR02" or "NSR03" ? id : null;
    }
}
