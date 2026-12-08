using CdBurner.Core.Abstractions;
using CdBurner.Core.Audio;
using CdBurner.Core.Primitives;
using CdBurner.Hardware.NativeWriting;
using CdBurner.Hardware.Scsi;
using CdBurner.Hardware.Simulation;
using Xunit;

namespace CdBurner.Hardware.Tests;

public class C2ModeSupportTests
{
    private static VirtualMmcDrive BurnAudioDrive(SimulatedC2Mode mode, int sectors = 300, int marginalLba = 20)
    {
        var drive = new VirtualMmcDrive { C2Mode = mode, MarginalBadReads = 1 };
        byte[] pcm = new byte[sectors * OpticalConstants.RawSectorSize];
        new Random(9911).NextBytes(pcm);
        var request = new NativeSaoWriteRequest(
            [new SaoTrack(1, sectors, 150)],
            _ => new MemoryStream(pcm),
            null,
            null,
            TestWrite: false);
        var result = new NativeSaoAudioWriter(drive, sleep: _ => { }).Write(request);
        Assert.True(result.Success, result.Message);
        drive.MarginalLbas.Add(marginalLba);
        return drive;
    }

    [Theory]
    [InlineData(SimulatedC2Mode.Mode294)]
    [InlineData(SimulatedC2Mode.Mode296Header)]
    [InlineData(SimulatedC2Mode.Mode296PioneerFooter)]
    public async Task ProbeAndReadAudioWithC2_SupportsMode294AndBothMode296Layouts(SimulatedC2Mode mode)
    {
        const int sectors = 300;
        const int marginalLba = 20;
        using var drive = BurnAudioDrive(mode, sectors, marginalLba);

        Assert.True(PhysicalSectorReader.ProbeC2Support(drive, probeLba: 0));

        var firstPass = new Dictionary<int, int>();
        var firstResult = await PhysicalSectorReader.ReadAudioWithC2Async(
            drive,
            0,
            sectors,
            (lba, _, c2Bytes) =>
            {
                firstPass[lba] = c2Bytes;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(firstResult.Success, firstResult.ErrorMessage);
        Assert.Equal(sectors, firstPass.Count);
        Assert.Equal(1, firstPass[marginalLba]);
        Assert.All(firstPass.Where(kv => kv.Key != marginalLba), kv => Assert.Equal(0, kv.Value));

        // Second read after MarginalBadReads=1 must return clean data with 0 C2 flags.
        var secondPass = new Dictionary<int, int>();
        var secondResult = await PhysicalSectorReader.ReadAudioWithC2Async(
            drive,
            0,
            sectors,
            (lba, _, c2Bytes) =>
            {
                secondPass[lba] = c2Bytes;
                return ValueTask.CompletedTask;
            },
            CancellationToken.None);

        Assert.True(secondResult.Success, secondResult.ErrorMessage);
        Assert.Equal(0, secondPass[marginalLba]);
    }

    [Fact]
    public void ProbeC2Support_RejectsC2Pointers_ReturnsFalse()
    {
        using var drive = BurnAudioDrive(SimulatedC2Mode.Mode294);
        drive.RejectsC2Pointers = true;

        Assert.False(PhysicalSectorReader.ProbeC2Support(drive, probeLba: 0));
    }

    private static (VirtualMmcDrive Drive, byte[] Pcm) BurnDriveFailingMultiSector294Reads(int sectors, int marginalLba)
    {
        var drive = new VirtualMmcDrive { FailsMultiSector294C2Reads = true, MarginalBadReads = 1 };
        byte[] pcm = new byte[sectors * OpticalConstants.RawSectorSize];
        new Random(2026).NextBytes(pcm);
        var request = new NativeSaoWriteRequest(
            [new SaoTrack(1, sectors, 150)],
            _ => new MemoryStream(pcm),
            null,
            null,
            TestWrite: false);
        var result = new NativeSaoAudioWriter(drive, sleep: _ => { }).Write(request);
        Assert.True(result.Success, result.Message);
        drive.MarginalLbas.Add(marginalLba);
        return (drive, pcm);
    }

    [Fact]
    public void ProbeC2Mode_DriveFailingMultiSector294Reads_ChoosesThe296Layout()
    {
        using var drive = BurnDriveFailingMultiSector294Reads(sectors: 600, marginalLba: 400).Drive;

        // One-sector reads with the 294-byte layout work on this drive, so a one-sector probe picked a layout the
        // rip then could not use for its 16-sector reads. The probe now reads as many sectors as the rip does.
        Assert.Equal(PhysicalSectorReader.C2ErrorMode.Mode296, PhysicalSectorReader.ProbeC2Mode(drive, probeLba: 300));
        Assert.Equal(1, drive.FailedMultiSector294C2Reads);
    }

    [Fact]
    public async Task ReadAudioWithC2_294LayoutFailingOnBursts_SwitchesTo296OnceAndReadsEverySector()
    {
        const int sectors = 600;
        const int marginalLba = 400;
        var (drive, pcm) = BurnDriveFailingMultiSector294Reads(sectors, marginalLba);
        using var _ = drive;

        // A plain read first leaves sectors in the drive's cache, and a probe there passes with the 294-byte layout.
        byte[] plain = new byte[OpticalConstants.RawSectorSize];
        var warm = drive.ExecuteCommand(MmcCommandBuilder.BuildReadCdCdb(0, 1, 1, 0x10), plain, ScsiPassThroughNative.SCSI_IOCTL_DATA_IN, TimeSpan.FromSeconds(5));
        Assert.True(warm.IsSuccess);
        Assert.Equal(PhysicalSectorReader.C2ErrorMode.Mode294, PhysicalSectorReader.ProbeC2Mode(drive, probeLba: 0));
        Assert.Equal(0, drive.FailedMultiSector294C2Reads);

        PhysicalSectorReader.C2ErrorMode? detected = null;
        byte[] read = new byte[sectors * OpticalConstants.RawSectorSize];
        var flags = new Dictionary<int, int>();
        int commandsBefore = drive.ReadCdLog.Count;
        var result = await PhysicalSectorReader.ReadAudioWithC2CoreAsync(
            drive,
            0,
            sectors,
            (lba, data, c2) =>
            {
                data.Span.CopyTo(read.AsSpan(lba * OpticalConstants.RawSectorSize));
                flags[lba] = c2;
                return ValueTask.CompletedTask;
            },
            PhysicalSectorReader.C2ErrorMode.Mode294,
            mode => detected = mode,
            CancellationToken.None);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(sectors, flags.Count);
        Assert.Equal(PhysicalSectorReader.C2ErrorMode.Mode296, detected);
        Assert.Equal(1, drive.FailedMultiSector294C2Reads);
        // Every 16-sector chunk was answered once; the one refused burst was retried with the other layout, never
        // split into one-sector reads (which is what made the real rip crawl at about two sectors a second).
        Assert.Equal((sectors + 15) / 16, drive.ReadCdLog.Count - commandsBefore);
        Assert.DoesNotContain(drive.ReadCdLog.Skip(commandsBefore), entry => entry.Count == 1);
        Assert.Equal(1, flags[marginalLba]);
        Assert.All(flags.Where(kv => kv.Key != marginalLba), kv => Assert.Equal(0, kv.Value));
        for (int lba = 0; lba < sectors; lba++)
        {
            if (lba != marginalLba)
            {
                Assert.True(read.AsSpan(lba * OpticalConstants.RawSectorSize, OpticalConstants.RawSectorSize)
                    .SequenceEqual(pcm.AsSpan(lba * OpticalConstants.RawSectorSize, OpticalConstants.RawSectorSize)), $"LBA {lba}");
            }
        }
    }

    [Fact]
    public async Task SecureRead_DriveFailingMultiSector294Reads_CompletesWithCorrectAudio()
    {
        const int sectors = 600;
        const int marginalLba = 400;
        var (drive, pcm) = BurnDriveFailingMultiSector294Reads(sectors, marginalLba);
        using var _ = drive;
        using var recorder = new VirtualDiscRecorder();
        var reader = new TransportSecureReader(drive);

        Assert.True(reader.SupportsC2ErrorPointers(recorder, 300));

        byte[] read = new byte[sectors * OpticalConstants.RawSectorSize];
        int delivered = 0;
        var outcome = await SecureAudioReader.ReadRangeAsync(
            reader,
            recorder,
            0,
            sectors,
            audioEndLba: sectors,
            maxRereadRounds: 3,
            onSector: (lba, data) =>
            {
                data.Span.CopyTo(read.AsSpan(lba * OpticalConstants.RawSectorSize));
                delivered++;
                return ValueTask.CompletedTask;
            },
            onUnreadable: _ => ValueTask.FromResult(false));

        Assert.True(outcome.Completed);
        Assert.Equal(sectors, delivered);
        Assert.Equal(1, outcome.RecoveredSectors);
        Assert.Equal(0, outcome.SuspectSectors);
        Assert.Equal(1, drive.FailedMultiSector294C2Reads); // the probe's; the rip itself never uses the failing layout
        Assert.True(read.AsSpan().SequenceEqual(pcm));
    }

    /// <summary>The physical engine's C2 path, over a simulated drive: probe once, remember the layout, follow switches.</summary>
    private sealed class TransportSecureReader(VirtualMmcDrive drive) : ISecureAudioReader
    {
        private PhysicalSectorReader.C2ErrorMode? _mode;

        public bool SupportsC2ErrorPointers(IDiscRecorderBackend recorder, int probeLba)
        {
            var mode = PhysicalSectorReader.ProbeC2Mode(drive, probeLba);
            _mode = mode == PhysicalSectorReader.C2ErrorMode.None ? null : mode;
            return _mode != null;
        }

        public Task<RipOperationResult> ReadAudioSectorsWithC2Async(
            IDiscRecorderBackend recorder, int startLba, int sectorCount,
            Func<int, ReadOnlyMemory<byte>, int, ValueTask> sectorConsumer, CancellationToken cancellationToken)
            => PhysicalSectorReader.ReadAudioWithC2CoreAsync(drive, startLba, sectorCount, sectorConsumer, _mode, m => _mode = m, cancellationToken);

        public Task FlushReadCacheAsync(IDiscRecorderBackend recorder, int nearLba, int audioEndLba, CancellationToken cancellationToken)
        {
            PhysicalSectorReader.FlushReadCache(drive, nearLba, audioEndLba, cancellationToken);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void CountC2Bytes_DistinguishesHeaderAndPioneerFooter296Layouts()
    {
        // Standard MMC-6 header: 2-byte error summary/count in [0..1], 294-byte bitmap in [2..295].
        byte[] headerWithCount = new byte[296];
        headerWithCount[0] = 0x00;
        headerWithCount[1] = 0x03; // block error count = 3 (not bitwise OR)
        headerWithCount[2 + 10] = 0b0000_0111; // 3 bits in bitmap
        Assert.Equal(3, PhysicalSectorReader.CountC2Bytes(headerWithCount));

        // Standard MMC-6 header: bitwise OR in byte 0, bitmap at [2..295].
        byte[] headerWithOr = new byte[296];
        headerWithOr[0] = 0x80;
        headerWithOr[2 + 25] = 0x80;
        Assert.Equal(1, PhysicalSectorReader.CountC2Bytes(headerWithOr));

        // Pioneer footer: 294-byte bitmap in [0..293], bitwise OR in [294].
        byte[] pioneerFooter = new byte[296];
        pioneerFooter[25] = 0x80;
        pioneerFooter[294] = 0x80;
        Assert.Equal(1, PhysicalSectorReader.CountC2Bytes(pioneerFooter));

        // Clean 296-byte block: 0 errors regardless of layout.
        Assert.Equal(0, PhysicalSectorReader.CountC2Bytes(new byte[296]));
    }
}
