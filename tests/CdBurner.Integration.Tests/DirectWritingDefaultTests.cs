using System.IO;
using CdBurner.App.Mvvm;
using CdBurner.App.ViewModels;
using CdBurner.Core.Abstractions;
using CdBurner.Core.Burning;
using CdBurner.Core.Compilation;
using CdBurner.Core.Iso;
using CdBurner.Core.Persistence;
using CdBurner.Core.Primitives;
using CdBurner.Hardware.Devices;
using CdBurner.Hardware.NativeWriting;
using CdBurner.Hardware.Simulation;
using Xunit;

namespace CdBurner.Integration.Tests;

/// <summary>
/// Direct drive commands by default for the discs proven with them (CD-R, CD-RW, DVD-R, DVD+R, DVD-RW, DVD+RW): the one rule
/// (<see cref="DirectWritingDefault"/>), the burn screens ticking the box by themselves until the user sets it, the
/// Settings switch and its old name in saved files, and the Windows writer taking over, with the reason, whenever the
/// direct writer stops before writing.
/// </summary>
public sealed class DirectWritingDefaultTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "IgnisDisc_DirectDefault_" + Guid.NewGuid().ToString("N"));
    private readonly DiscDeviceManager _deviceManager = new(enablePhysicalEnumeration: false);
    private readonly VirtualBurnEngine _burnEngine = new();

    public DirectWritingDefaultTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _deviceManager.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static MediaStatusDto Disc(DiscMediaType type, bool loading = false) =>
        new() { MediaType = type, MediaPresent = true, IsLoading = loading };

    [Theory]
    [InlineData(DiscMediaType.CdR, true)]
    [InlineData(DiscMediaType.CdRw, true)]
    [InlineData(DiscMediaType.DvdMinusRw, true)]
    [InlineData(DiscMediaType.DvdMinusR, true)]
    [InlineData(DiscMediaType.DvdPlusR, true)]
    [InlineData(DiscMediaType.DvdPlusRw, true)]
    [InlineData(DiscMediaType.DvdPlusRDualLayer, false)]
    [InlineData(DiscMediaType.DvdMinusRDualLayer, false)]
    [InlineData(DiscMediaType.DvdRam, false)]
    [InlineData(DiscMediaType.BdR, false)]
    [InlineData(DiscMediaType.BdRe, false)]
    [InlineData(DiscMediaType.CdRom, false)]
    public void OnlyProvenDiscsPreferDirectWriting(DiscMediaType media, bool expected)
    {
        Assert.Equal(expected, DirectWritingDefault.Covers(media));
        Assert.Equal(expected, DirectWritingDefault.Prefers(Disc(media)));
        Assert.False(DirectWritingDefault.Prefers(Disc(media, loading: true)));
    }

    [Fact]
    public void NoDiscPrefersNothing()
    {
        Assert.False(DirectWritingDefault.Prefers(new MediaStatusDto { MediaType = DiscMediaType.NoMedia }));
        Assert.False(DirectWritingDefault.Prefers(null));
    }

    [Fact]
    public void TheNoteNamesTheDisc()
    {
        Assert.StartsWith("CD-R:", DirectWritingDefault.NoteFor(DiscMediaType.CdR));
        Assert.StartsWith("CD-RW:", DirectWritingDefault.NoteFor(DiscMediaType.CdRw));
        Assert.StartsWith("DVD-RW:", DirectWritingDefault.NoteFor(DiscMediaType.DvdMinusRw));
        Assert.StartsWith("DVD+R:", DirectWritingDefault.NoteFor(DiscMediaType.DvdPlusR));
    }

    [Fact]
    public void AutomaticChoice_TurnsOnAndOff_UntilTheUserChooses()
    {
        var choice = new AutomaticChoice();
        Assert.True(choice.Decide(current: false, wanted: true));
        Assert.False(choice.Decide(current: true, wanted: false));   // it turned it on, so it turns it off
        Assert.Null(choice.Decide(current: false, wanted: false));   // nothing to change

        var userOn = new AutomaticChoice();
        userOn.UserChose();
        Assert.Null(userOn.Decide(current: true, wanted: false));    // the user's tick stays

        var neverAuto = new AutomaticChoice();
        Assert.Null(neverAuto.Decide(current: true, wanted: false)); // on before the app touched it: left alone
    }

    [Fact]
    public void DataScreen_TicksForACdROrDvdRw_UnticksForAnotherDisc_AndTheUsersChoiceStands()
    {
        var vm = new DataBurnViewModel(_deviceManager, _burnEngine);
        Assert.False(vm.UseDirectDriveCommands);

        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdR), enabled: true);
        Assert.True(vm.UseDirectDriveCommands);
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdPlusRDualLayer), enabled: true);
        Assert.False(vm.UseDirectDriveCommands);
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdMinusRw), enabled: true);
        Assert.True(vm.UseDirectDriveCommands);

        // The Settings switch off: a covered disc leaves the box alone, and one ticked automatically is unticked.
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdRw), enabled: false);
        Assert.False(vm.UseDirectDriveCommands);
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdRw), enabled: true);
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdRw), enabled: false);
        Assert.False(vm.UseDirectDriveCommands);

        vm.UseDirectDriveCommands = false; // the user's own choice
        vm.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdR), enabled: true);
        Assert.False(vm.UseDirectDriveCommands);
    }

    [Fact]
    public void ImageAndArchiveScreens_TickForCoveredDiscs_DvdVideoOnlyForADvdRw()
    {
        var image = new ImageStudioViewModel(_deviceManager, _burnEngine);
        var archive = new ArchiveViewModel(_deviceManager, _burnEngine);
        var video = new DvdVideoViewModel(_deviceManager, _burnEngine);

        image.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdR), true);
        archive.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdRw), true);
        video.ApplyDirectDefaultForDisc(Disc(DiscMediaType.CdR), true);
        Assert.True(image.UseDirectDriveCommands);
        Assert.True(archive.UseDirectDriveCommands);
        Assert.False(video.UseDirectDriveCommands); // the DVD-Video screen keeps its own rule

        video.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdMinusRw), true);
        Assert.True(video.UseDirectDriveCommands);

        image.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdPlusR), true);
        archive.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdMinusR), true);
        video.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdPlusR), true);
        Assert.True(image.UseDirectDriveCommands);
        Assert.True(archive.UseDirectDriveCommands);
        Assert.False(video.UseDirectDriveCommands); // single-layer movies on a DVD+R: still the Windows writer

        image.ApplyDirectDefaultForDisc(Disc(DiscMediaType.BdRe), true);
        archive.ApplyDirectDefaultForDisc(Disc(DiscMediaType.DvdPlusRDualLayer), true);
        Assert.False(image.UseDirectDriveCommands);
        Assert.False(archive.UseDirectDriveCommands);
    }

    [Fact]
    public void SettingsSavedUnderTheOldName_KeepTheUsersOff_AndAreSavedUnderTheNewName()
    {
        string file = Path.Combine(_dir, "settings.json");
        File.WriteAllText(file, "{ \"settingsVersion\": 3, \"directWritingForDvdRw\": false }");

        var service = new AppSettingsService(file);
        service.Load();
        Assert.False(service.Settings.DirectWritingByDefault);

        service.Save();
        string saved = File.ReadAllText(file);
        Assert.Contains("\"directWritingByDefault\": false", saved);
        Assert.DoesNotContain("directWritingForDvdRw", saved);

        var again = new AppSettingsService(file);
        again.Load();
        Assert.False(again.Settings.DirectWritingByDefault);
        Assert.True(new AppSettings().DirectWritingByDefault); // a new install has it on
    }

    [Fact]
    public async Task QuickErasedDvdRw_LeftOpen_GoesToTheWindowsWriter_WithTheReason()
    {
        using var recorder = new VirtualDiscRecorder("RW-Q", @"Q:\");
        recorder.InsertMedia(VirtualDiscMedium.CreateBlankDvdRw47());
        // After a quick erase the drive lists incremental writing but does not offer it (GP60NB50, Ritek DVD-RW).
        var direct = new NativeDataBurnEngine(new VirtualBurnEngine(), Path.Combine(_dir, "logs"))
        {
            ConfigureVirtualDrive = d => d.OffersIncremental = false
        };
        var root = CompilationDirectory.CreateRoot();
        root.AddFile("A.DAT", new byte[40_000]);

        var result = await new DataBurnService(direct).BurnCompilationAsync(recorder, root,
            new DataBurnOptions { CloseDisc = false }, new IsoBuildOptions(VolumeLabel: "QUICK", IncludeUdf: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(direct.LastFallbackReason);
        Assert.StartsWith("Written with Windows' writer:", direct.LastFallbackReason);
        Assert.Contains("erase --full", direct.LastFallbackReason);
        Assert.Equal(DataBurnService.NotLeftOpenMessage, result.Warning); // and the disc came out overwrite-only
        Assert.True(recorder.CurrentMedium!.InRestrictedOverwriteMode);
    }

    [Fact]
    public async Task CdR_InADriveWithoutTrackAtOnce_GoesToTheWindowsWriter_WithTheReason()
    {
        // Direct data writing records CDs Track-at-Once. A drive that does not offer it stops before writing; now that
        // CD-R is direct by default, the Windows writer then burns the disc instead of the burn failing.
        using var recorder = new VirtualDiscRecorder("CDR-T", @"T:\");
        recorder.InsertMedia(VirtualDiscMedium.CreateBlankCdR700());
        var direct = new NativeDataBurnEngine(new VirtualBurnEngine(), Path.Combine(_dir, "logs-tao"))
        {
            ConfigureVirtualDrive = d => d.OffersTrackAtOnce = false
        };
        var root = CompilationDirectory.CreateRoot();
        root.AddFile("B.DAT", new byte[60_000]);

        var result = await new DataBurnService(direct).BurnCompilationAsync(recorder, root,
            new DataBurnOptions(), new IsoBuildOptions(VolumeLabel: "NOTAO", IncludeUdf: false));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(direct.LastFallbackReason);
        Assert.StartsWith("Written with Windows' writer:", direct.LastFallbackReason);
        Assert.Contains("Track-at-Once", direct.LastFallbackReason);
        Assert.False(recorder.CurrentMedium!.IsBlank);
    }
}
