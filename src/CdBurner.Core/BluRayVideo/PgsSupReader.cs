using System.Buffers.Binary;

namespace CdBurner.Core.BluRayVideo;

/// <summary>
/// Reads Blu-ray Presentation Graphic Stream (<c>.sup</c>) subtitle files into <see cref="PgsDisplaySet"/> lists for
/// direct passthrough into <see cref="BdavTsMuxer"/> without re-rendering bitmap subtitles as text.
/// </summary>
public static class PgsSupReader
{
    /// <summary>Header size of each segment in a <c>.sup</c> file: <c>"PG"</c> + PTS + DTS + type + size.</summary>
    public const int SegmentHeaderBytes = 13;

    /// <summary>Reads a <c>.sup</c> file from disk and shifts all timestamps by <paramref name="timeOffset90k"/>.</summary>
    public static IReadOnlyList<PgsDisplaySet> ReadFile(string path, long timeOffset90k = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        return Read(stream, timeOffset90k);
    }

    /// <summary>Reads <c>.sup</c> segments from <paramref name="input"/> and shifts all timestamps by <paramref name="timeOffset90k"/>.</summary>
    public static IReadOnlyList<PgsDisplaySet> Read(Stream input, long timeOffset90k = 0)
    {
        ArgumentNullException.ThrowIfNull(input);
        var sets = new List<PgsDisplaySet>();
        var current = new List<PgsSegment>();
        byte[] header = new byte[SegmentHeaderBytes];

        while (true)
        {
            int headRead = ReadFully(input, header);
            if (headRead == 0)
            {
                break;
            }
            if (headRead < SegmentHeaderBytes || header[0] != (byte)'P' || header[1] != (byte)'G')
            {
                throw new InvalidDataException("Invalid .sup file: expected 'PG' segment header.");
            }

            long pts = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(2, 4)) + timeOffset90k;
            uint rawDts = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(6, 4));
            // In .sup files, non-PCS segments often store DTS=0; when DTS is present on PCS it shifts with PTS,
            // and if DTS==0 on a PCS at the very start we keep it <= PTS.
            long dts = rawDts > 0
                ? rawDts + timeOffset90k
                : (header[10] == PgsSubtitleEncoder.CompositionSegment ? pts : 0);
            byte type = header[10];
            int size = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(11, 2));

            byte[] body = new byte[size];
            if (size > 0 && ReadFully(input, body) < size)
            {
                throw new InvalidDataException("Unexpected end of .sup file inside segment payload.");
            }

            current.Add(new PgsSegment(type, pts, dts, body));
            if (type == PgsSubtitleEncoder.EndSegment)
            {
                long setPts = current[0].Pts90k;
                sets.Add(new PgsDisplaySet(setPts, current.ToList()));
                current.Clear();
            }
        }

        if (current.Count > 0)
        {
            sets.Add(new PgsDisplaySet(current[0].Pts90k, current));
        }
        return sets;
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0)
            {
                break;
            }
            total += n;
        }
        return total;
    }
}
