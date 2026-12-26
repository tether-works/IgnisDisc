using CdBurner.Core.Abstractions;
using CdBurner.Core.Audio;
using CdBurner.Core.Primitives;
using Xunit;

namespace CdBurner.Core.Tests;

public sealed class AudioGapDetectorTests
{
    private const int Track2Start = 20_000;
    private const int Track3Start = 40_000;

    private static readonly AudioDiscoveredTrack[] Tracks =
    [
        new(1, 0, Track2Start, 150, "1", "A"),
        new(2, Track2Start, Track3Start - Track2Start, 0, "2", "A"),
        new(3, Track3Start, 10_000, 0, "3", "A"),
    ];

    /// <summary>A disc with one pre-gap before track 2, read through a drive with one habit switched on.</summary>
    private sealed class FakeDrive : IAudioSubChannelSession
    {
        private int _previousLba = -1;

        /// <summary>A read further than this from the one before returns the earlier sector's frame.</summary>
        public int StaleAfterSeekOf { get; init; } = int.MaxValue;
        public int Track2Gap { get; init; } = 33;
        public int SkewSectors { get; init; }
        public bool BcdReadAsBinary { get; init; }
        public bool NoAbsoluteTime { get; init; }
        public int StaleFrames { get; private set; }

        public bool TryReadQSubChannel(int lba, out QSubChannelFrame frame)
        {
            int source = lba + SkewSectors;
            if (_previousLba >= 0 && Math.Abs(lba - _previousLba) > StaleAfterSeekOf)
            {
                source = _previousLba;
                StaleFrames++;
            }

            _previousLba = lba;
            int track = source >= Track3Start ? 3 : source >= Track2Start - Track2Gap ? 2 : 1;
            int index = source >= Track2Start - Track2Gap && source < Track2Start ? 0 : 1;
            MsfAddress abs = MsfAddress.FromLba(source);
            int Field(int value) => NoAbsoluteTime ? 0 : BcdReadAsBinary ? ((value / 10) << 4) | (value % 10) : value;
            frame = new QSubChannelFrame(1, (byte)(track == 1 ? 1 : 0), track, index, 0, 0, 0, Field(abs.Minutes), Field(abs.Seconds), Field(abs.Frames));
            return true;
        }

        public string? ReadMediaCatalogNumber() => null;
        public string? ReadTrackIsrc(int trackNumber) => null;
        public void Dispose() { }
    }

    private static void AssertGapFound(FakeDrive drive)
    {
        var map = AudioGapDetector.Detect(Tracks, drive);

        Assert.Null(map.Tracks[1].Index00Lba);
        Assert.Equal(Track2Start - drive.Track2Gap, map.Tracks[2].Index00Lba);
        Assert.Null(map.Tracks[3].Index00Lba);
        Assert.Equal([true, false, false], map.Tracks.OrderBy(t => t.Key).Select(t => t.Value.PreEmphasis));
    }

    [Theory]
    [InlineData(100, 33)]
    [InlineData(100, 600)]
    [InlineData(100, 2_500)]
    [InlineData(1_000, 600)]
    [InlineData(1_000, 5_000)]
    public void Detect_FrameLeftOverFromTheReadBeforeASeek_DoesNotMoveOrInventAGap(int staleAfterSeekOf, int gap)
    {
        var drive = new FakeDrive { StaleAfterSeekOf = staleAfterSeekOf, Track2Gap = gap };

        AssertGapFound(drive);
        Assert.True(drive.StaleFrames > 0);
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(0)]
    [InlineData(2)]
    public void Detect_DriveThatReturnsNeighbouringFrames_UsesTheSectorEachFrameNames(int skew) =>
        AssertGapFound(new FakeDrive { SkewSectors = skew });

    [Theory]
    [InlineData(int.MaxValue, 33)]
    [InlineData(100, 600)]
    [InlineData(1_000, 5_000)]
    public void Detect_BcdFieldsReadAsBinary_StillPlacesFrames(int staleAfterSeekOf, int gap) =>
        AssertGapFound(new FakeDrive { BcdReadAsBinary = true, StaleAfterSeekOf = staleAfterSeekOf, Track2Gap = gap });

    [Fact]
    public void Detect_DriveWithoutAbsoluteTime_FallsBackToTheRequestedSector() =>
        AssertGapFound(new FakeDrive { NoAbsoluteTime = true });
}
