using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CdBurner.Core.Abstractions;
using CdBurner.Core.Audio;
using CdBurner.Core.Burning;
using CdBurner.Hardware.Simulation;

namespace CdBurner.Hardware.Tests;

/// <summary>A rip must never remove or replace the files of an earlier one unless it was allowed to and has finished.</summary>
public sealed class RipKeepsExistingFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ignis_ripkeep_" + Guid.NewGuid().ToString("N"));

    public RipKeepsExistingFilesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static async Task<(VirtualDiscRecorder Recorder, VirtualBurnEngine Engine)> BurnAsync(string firstTitle)
    {
        var recorder = new VirtualDiscRecorder();
        recorder.InsertMedia(VirtualDiscMedium.CreateBlankCdR700());
        var engine = new VirtualBurnEngine(recorder);
        var album = new AudioCdCompilation { AlbumTitle = "Album", AlbumPerformer = "Band" };
        byte[] pcm = new byte[2352 * 40];
        new Random(7).NextBytes(pcm);
        album.AddTrack(new AudioCdTrackItem(1, string.Empty, firstTitle, "Band", CustomPcmStreamFactory: () => new MemoryStream(pcm)));
        album.AddTrack(new AudioCdTrackItem(2, string.Empty, firstTitle + " B", "Band", CustomPcmStreamFactory: () => new MemoryStream(pcm)));
        Assert.True((await new AudioCdBurnService(engine).BurnCompilationAsync(recorder, album)).Success);
        return (recorder, engine);
    }

    private static Dictionary<string, string> Snapshot(string dir) =>
        Directory.GetFileSystemEntries(dir).ToDictionary(p => Path.GetFileName(p), p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));

    [Theory]
    [InlineData(AudioRipMode.TrackByTrack)]
    [InlineData(AudioRipMode.ImageCue)]
    public async Task SecondRip_StopsBeforeReading_AndACancelledReplacementKeepsTheOldFiles(AudioRipMode mode)
    {
        var (recorder, engine) = await BurnAsync("One");
        using var _ = recorder;
        var ripper = new AudioCdRipperService();
        var first = await ripper.RipAudioCdAsync(recorder, engine, _dir, new AudioRipOptions { Mode = mode });
        Assert.True(first.Success, first.ErrorMessage);
        Assert.All(first.RippedFilePaths.Append(first.CueSheetPath!).Append(first.RipLogPath!), p =>
        {
            Assert.Equal(_dir, Path.GetDirectoryName(p));
            Assert.True(File.Exists(p), p);
        });
        Assert.All(first.TrackInfos, t => Assert.True(File.Exists(t.FilePath)));
        var before = Snapshot(_dir);

        var again = await ripper.RipAudioCdAsync(recorder, engine, _dir, new AudioRipOptions { Mode = mode });
        Assert.False(again.Success);
        Assert.Contains("already exists", again.ErrorMessage);
        Assert.Equal(before, Snapshot(_dir));

        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ripper.RipAudioCdAsync(
            recorder, engine, _dir, new AudioRipOptions { Mode = mode, OverwriteExisting = true },
            new CancelOnTrackTwo(cts), cts.Token));
        Assert.Equal(before, Snapshot(_dir));

        Assert.True((await ripper.RipAudioCdAsync(recorder, engine, _dir, new AudioRipOptions { Mode = mode, OverwriteExisting = true })).Success);
        Assert.Equal(before.Keys.Order(), Snapshot(_dir).Keys.Order());
    }

    [Fact]
    public async Task AnotherDiscInTheSameFolder_KeepsTheFirstDiscsCueSheetAndLog()
    {
        var ripper = new AudioCdRipperService();
        var (a, engineA) = await BurnAsync("One");
        using var _ = a;
        var first = await ripper.RipAudioCdAsync(a, engineA, _dir);
        var before = Snapshot(_dir);

        var (b, engineB) = await BurnAsync("Two");
        using var __ = b;
        var second = await ripper.RipAudioCdAsync(b, engineB, _dir);

        Assert.True(second.Success, second.ErrorMessage);
        Assert.NotEqual(first.CueSheetPath, second.CueSheetPath);
        Assert.NotEqual(first.RipLogPath, second.RipLogPath);
        var after = Snapshot(_dir);
        Assert.All(before, kv => Assert.Equal(kv.Value, after[kv.Key]));
        Assert.Contains("Two.wav", File.ReadAllText(second.CueSheetPath!));
    }

    [Fact]
    public async Task ATrackThatIsNotOnTheDisc_AndRepairOfAnImageRip_AreRefused()
    {
        var (recorder, engine) = await BurnAsync("One");
        using var _ = recorder;
        var ripper = new AudioCdRipperService();

        var missing = await ripper.RipAudioCdAsync(recorder, engine, _dir, new AudioRipOptions { TrackNumbersToRip = [2, 9] });
        Assert.False(missing.Success);
        Assert.Contains("no audio track 9", missing.ErrorMessage);

        var repair = await ripper.RipAudioCdAsync(
            recorder, engine, _dir, new AudioRipOptions { Mode = AudioRipMode.ImageCue, RepairFromRecoverySession = true });
        Assert.False(repair.Success);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }

    [Theory]
    [InlineData(AudioNamingTemplate.Default, @"Band\Album\02 - One B.flac")]
    [InlineData(AudioNamingTemplate.Flat, "02 - Band - One B.flac")]
    public async Task ARipSavedInAnotherFormat_StopsBeforeReading_WhenATrackIsAlreadyThere(string template, string existing)
    {
        var (recorder, engine) = await BurnAsync("One");
        using var _ = recorder;
        string library = Path.Combine(_dir, "library"), work = Path.Combine(_dir, "work");
        string taken = Path.Combine(library, existing);
        Directory.CreateDirectory(Path.GetDirectoryName(taken)!);
        File.WriteAllText(taken, "earlier rip");
        AudioRipOptions Options(bool overwrite) => new()
        {
            FindExistingOutput = (cdText, tracks) => AudioLibraryExporter.FindExistingDestination(
                new AudioExportOptions([new AudioExportTarget(AudioRipFormat.Flac)], library, template,
                    new AudioAlbumInfo(cdText?.AlbumPerformer ?? "", cdText?.AlbumTitle ?? "", null), null,
                    KeepWav: false, WriteFolderImage: false, Overwrite: overwrite, ApplyDeEmphasis: false), tracks, work)
        };

        var refused = await new AudioCdRipperService().RipAudioCdAsync(recorder, engine, work, Options(overwrite: false));

        Assert.False(refused.Success);
        Assert.Contains(taken, refused.ErrorMessage);
        Assert.Empty(Directory.Exists(work) ? Directory.GetFiles(work, "*", SearchOption.AllDirectories) : []);
        Assert.Equal("earlier rip", File.ReadAllText(taken));
        Assert.True((await new AudioCdRipperService().RipAudioCdAsync(recorder, engine, work, Options(overwrite: true))).Success);
    }

    [Fact]
    public async Task ImageExportThatFails_LeavesTheRipWhereItWas()
    {
        var (recorder, engine) = await BurnAsync("One");
        using var _ = recorder;
        string work = Path.Combine(_dir, "work");
        string library = Path.Combine(_dir, "library");
        var rip = await new AudioCdRipperService().RipAudioCdAsync(recorder, engine, work, new AudioRipOptions { Mode = AudioRipMode.ImageCue });
        var before = Snapshot(work);
        var options = new AudioExportOptions(
            [new AudioExportTarget(AudioRipFormat.Wav)], library, AudioNamingTemplate.Flat, new AudioAlbumInfo("Band", "Album", null), null,
            KeepWav: false, WriteFolderImage: false, Overwrite: true, ApplyDeEmphasis: false);

        // The CUE sheet cannot be written: its name is taken by a folder.
        Directory.CreateDirectory(Path.Combine(library, "Album.cue"));
        var exporter = new AudioLibraryExporter(null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => exporter.ExportImageCueAsync(rip, options));
        Assert.Equal(before, Snapshot(work));

        Directory.Delete(Path.Combine(library, "Album.cue"));
        var exported = await exporter.ExportImageCueAsync(rip, options);
        Assert.True(File.Exists(Path.Combine(library, "Album.wav")));
        Assert.Contains("Album.wav", File.ReadAllText(Assert.Single(exported.CueSheets)));
        Assert.False(File.Exists(rip.ImageFilePath));
    }

    [Fact]
    public void MusicBrainzId_CountsADataTrackBeforeTheAudio_ButNotOneAfterIt()
    {
        DiscTocTrack[] mixed = [new(1, 0, 20_000, false), new(2, 20_000, 15_000, true), new(3, 35_000, 10_000, true)];
        Assert.Equal(Expected(1, 3, 45_000, 0, 20_000, 35_000), DiscIdCalculator.Calculate(mixed)!.MusicBrainzId);

        DiscTocTrack[] enhanced = [new(1, 0, 20_000, true), new(2, 20_000, 15_000, true), new(3, 46_400, 10_000, false)];
        Assert.Equal(Expected(1, 2, 35_000, 0, 20_000), DiscIdCalculator.Calculate(enhanced)!.MusicBrainzId);

        // https://musicbrainz.org/doc/Disc_ID_Calculation: first, last, lead-out and 99 offsets, in upper-case hex.
        static string Expected(int first, int last, int leadOut, params int[] starts)
        {
            var text = new StringBuilder($"{first:X2}{last:X2}{leadOut + 150:X8}");
            for (int i = 0; i < 99; i++)
            {
                text.Append((i < starts.Length ? starts[i] + 150 : 0).ToString("X8", CultureInfo.InvariantCulture));
            }
            return Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(text.ToString())))
                .Replace('+', '.').Replace('/', '_').Replace('=', '-');
        }
    }

    private sealed class CancelOnTrackTwo(CancellationTokenSource cts) : IProgress<BurnProgressSnapshot>
    {
        public void Report(BurnProgressSnapshot value)
        {
            if (value.CurrentActionDescription == "RippingTrack02") cts.Cancel();
        }
    }
}
