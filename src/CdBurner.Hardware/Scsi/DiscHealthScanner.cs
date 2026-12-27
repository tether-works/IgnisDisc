using System.Diagnostics;
using CdBurner.Core.Verification;

namespace CdBurner.Hardware.Scsi;

/// <summary>
/// Reads every sector of a CD once with C2 error pointers and maps where it is weak (<see cref="DiscHealthReport"/>).
/// Read-only: READ TOC and READ CD only. Sectors are read in runs of 24 (24 × 2,648 bytes stays inside the 64 KiB a
/// USB bridge passes per command); a run that fails is read again sector by sector so one bad spot does not hide its
/// neighbours, and a sector that fails twice counts as unreadable. C2 pointers are asked for in the 294-byte layout
/// first; a run that fails is tried once in the 296-byte layout before it is split, because some drives (the Lite-On
/// iHAS124) fail every multi-sector read in the 294-byte layout but read the 296-byte one. A drive that refuses both
/// layouts is read plainly and only unreadable sectors are counted.
/// </summary>
public sealed class DiscHealthScanner
{
    private const int SectorSize = 2352;
    private const int SectorsPerRun = 65_536 / (SectorSize + 296); // 24
    private const byte UserDataWithC2 = 0xFA;           // sync, header, user data, EDC/ECC (2,352 bytes) + 294-byte C2 bitmap
    private const byte UserDataWithC2AndBlockError = 0xFC; // the same + 296-byte C2 block (bitmap and block error bytes)
    private const byte UserDataOnly = 0xF8;
    private const int TaoRunOutSectors = 2;     // the two link blocks at the end of a Track-at-Once data track never read
    private const int InterSessionGap = 11_400; // before the data session of an Enhanced CD
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private enum Layout { C2Bitmap294, C2Block296, Plain }

    private readonly IScsiTransport _transport;
    private readonly HashSet<Layout> _refused = new();
    private Layout _layout = Layout.C2Bitmap294;

    public DiscHealthScanner(IScsiTransport transport) => _transport = transport ?? throw new ArgumentNullException(nameof(transport));

    /// <param name="progress">Receives (sectors read, sectors in all).</param>
    /// <exception cref="InvalidOperationException">No CD table of contents could be read.</exception>
    public DiscHealthReport Scan(Action<int, int>? progress = null, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        var ranges = ReadRanges();
        int total = ranges.Sum(r => r.Count);
        var perMinute = new int[(ranges.Max(r => r.Start + r.Count) + DiscHealthReport.SectorsPerSecond * 60 - 1) / (DiscHealthReport.SectorsPerSecond * 60)];
        var tracks = new List<TrackHealth>();
        _layout = Layout.C2Bitmap294;
        _refused.Clear();
        int done = 0;

        foreach (var range in ranges)
        {
            int flagged = 0, unreadable = 0;
            for (int lba = range.Start; lba < range.Start + range.Count;)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(SectorsPerRun, range.Start + range.Count - lba);
                var outcome = ReadRun(lba, count);
                for (int i = 0; i < count; i++)
                {
                    int sector = lba + i;
                    bool ignorable = !range.IsAudio && sector >= range.Start + range.Count - TaoRunOutSectors;
                    if (outcome[i] == SectorState.Unreadable && !ignorable)
                    {
                        unreadable++;
                        perMinute[sector / (DiscHealthReport.SectorsPerSecond * 60)]++;
                    }
                    else if (outcome[i] == SectorState.Flagged)
                    {
                        flagged++;
                        perMinute[sector / (DiscHealthReport.SectorsPerSecond * 60)]++;
                    }
                }
                lba += count;
                done += count;
                progress?.Invoke(done, total);
            }
            tracks.Add(new TrackHealth(range.Track, range.IsAudio, range.Start, range.Count, flagged, unreadable));
        }

        return new DiscHealthReport(total, tracks.Sum(t => t.FlaggedSectors), tracks.Sum(t => t.UnreadableSectors), _layout != Layout.Plain, tracks,
            perMinute, clock.Elapsed); // every minute of the disc, so "the outer fifth" means the disc's, not the problems'
    }

    private enum SectorState { Clean, Flagged, Unreadable }

    private readonly record struct TrackRange(int Track, bool IsAudio, int Start, int Count);

    /// <summary>Each track from its start to the next one (or the lead-out), less the gap before an Enhanced CD's data session.</summary>
    private List<TrackRange> ReadRanges()
    {
        // The full table of contents gives the end of every session. The plain one does not, and a scan based on it
        // counts the stretch between two data sessions (about 11,400 sectors no drive can read) as damage.
        var sessionTracks = PhysicalSectorReader.TryReadTocTracksViaScsi(_transport);
        if (sessionTracks.Count > 0)
        {
            return sessionTracks.Where(t => t.StartLba >= 0 && t.SectorCount > 0)
                .Select(t => new TrackRange(t.TrackNumber, t.IsAudio, t.StartLba, t.SectorCount)).ToList();
        }

        byte[] buffer = new byte[4 + 8 * 100];
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildReadTocPmaAtipCdb(0x00, 0, (ushort)buffer.Length), buffer,
            ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, Timeout);
        if (!r.IsSuccess || r.DataTransferLength < 12)
        {
            throw new InvalidOperationException($"The drive could not read the disc's table of contents: {r.SenseInfo?.ToString() ?? r.ErrorMessage}. Is a CD in the drive?");
        }

        var toc = MmcResponseParser.ParseToc(buffer.AsSpan(0, (int)Math.Min(r.DataTransferLength, (uint)buffer.Length)));
        var ranges = new List<TrackRange>();
        for (int i = 0; i + 1 < toc.Count; i++)
        {
            var cur = toc[i];
            var next = toc[i + 1];
            bool audio = (cur.AdrControl & 0x04) == 0;
            int end = next.StartLba;
            bool nextIsDataAfterAudio = audio && next.TrackNumber != 0xAA && (next.AdrControl & 0x04) != 0;
            if (nextIsDataAfterAudio && end - cur.StartLba > InterSessionGap)
            {
                end -= InterSessionGap;
            }
            if (cur.TrackNumber != 0xAA && end > cur.StartLba && cur.StartLba >= 0)
            {
                ranges.Add(new TrackRange(cur.TrackNumber, audio, cur.StartLba, end - cur.StartLba));
            }
        }
        if (ranges.Count == 0)
        {
            throw new InvalidOperationException("The disc's table of contents lists no tracks.");
        }
        return ranges;
    }

    private SectorState[] ReadRun(int lba, int count)
    {
        var states = new SectorState[count];
        if (TryRead(lba, count, out byte[] data) || (count > 1 && TryOtherC2Layout(lba, count, out data)))
        {
            Classify(data, count, states, 0);
            return states;
        }

        // The run failed: each sector on its own, twice before calling it unreadable.
        for (int i = 0; i < count; i++)
        {
            if (TryRead(lba + i, 1, out byte[] one) || TryRead(lba + i, 1, out one))
            {
                Classify(one, 1, states, i);
            }
            else
            {
                states[i] = SectorState.Unreadable;
            }
        }
        return states;
    }

    private void Classify(byte[] data, int count, SectorState[] states, int at)
    {
        int c2Bytes = C2Bytes(_layout);
        int stride = SectorSize + c2Bytes;
        for (int i = 0; i < count; i++)
        {
            // CountC2Bytes knows both 296-byte layouts; the Lite-On sets a status byte there even on a clean sector.
            states[at + i] = c2Bytes > 0 && PhysicalSectorReader.CountC2Bytes(data.AsSpan(i * stride + SectorSize, c2Bytes)) > 0
                ? SectorState.Flagged
                : SectorState.Clean;
        }
    }

    /// <summary>Reads in the current layout; a layout the drive refuses (5/24/00) is dropped for the other, then for a plain read.</summary>
    private bool TryRead(int lba, int count, out byte[] data)
    {
        while (true)
        {
            var (ok, refused) = ReadOnce(lba, count, _layout, out data);
            if (ok || !refused || _layout == Layout.Plain)
            {
                return ok;
            }

            _refused.Add(_layout);
            _layout = !_refused.Contains(Layout.C2Bitmap294) ? Layout.C2Bitmap294
                : !_refused.Contains(Layout.C2Block296) ? Layout.C2Block296
                : Layout.Plain; // the drive does not do C2 pointers: read plainly from here on
        }
    }

    /// <summary>
    /// A multi-sector run failed in the current C2 layout: reads it once in the other one before splitting it. If that
    /// works, the scan stays with it; the extra read is small beside the 24 to 48 single-sector reads it saves.
    /// </summary>
    private bool TryOtherC2Layout(int lba, int count, out byte[] data)
    {
        data = [];
        if (_layout == Layout.Plain)
        {
            return false;
        }

        Layout other = _layout == Layout.C2Bitmap294 ? Layout.C2Block296 : Layout.C2Bitmap294;
        if (_refused.Contains(other))
        {
            return false;
        }

        var (ok, refused) = ReadOnce(lba, count, other, out data);
        if (ok)
        {
            _layout = other;
        }
        else if (refused)
        {
            _refused.Add(other);
        }
        return ok;
    }

    private (bool Ok, bool Refused) ReadOnce(int lba, int count, Layout layout, out byte[] data)
    {
        data = new byte[count * (SectorSize + C2Bytes(layout))];
        byte selection = layout switch
        {
            Layout.C2Bitmap294 => UserDataWithC2,
            Layout.C2Block296 => UserDataWithC2AndBlockError,
            _ => UserDataOnly
        };
        var r = _transport.ExecuteCommand(MmcCommandBuilder.BuildReadCdCdb(lba, count, expectedSectorType: 0, mainChannelSelectionBits: selection),
            data, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, Timeout);
        bool ok = r.IsSuccess && r.DataTransferLength >= (uint)data.Length;
        bool refused = !r.IsSuccess && layout != Layout.Plain && r.SenseInfo is { SenseKey: 0x05, Asc: 0x24 };
        return (ok, refused);
    }

    private static int C2Bytes(Layout layout) => layout switch
    {
        Layout.C2Bitmap294 => 294,
        Layout.C2Block296 => 296,
        _ => 0
    };
}
