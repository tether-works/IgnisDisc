using System.IO;
using CdBurner.Core.Primitives;
using CdBurner.App.ViewModels;
using CdBurner.Core.Compilation;
using CdBurner.Core.Iso;
using CdBurner.Hardware.Devices;
using CdBurner.Hardware.Simulation;
using Xunit;

namespace CdBurner.Integration.Tests;

/// <summary>
/// The "Direct drive commands" switch on the Data Disc and Disc Image screens: off by default, writes a blank CD
/// directly and reads it back when on, and leaves a DVD to the Windows writer with a note saying so.
/// </summary>
public sealed class DirectDataBurnViewModelTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "CdBurner_Tests_" + Guid.NewGuid().ToString("N"));
    private readonly DiscDeviceManager _deviceManager = new(enablePhysicalEnumeration: false);
    private readonly VirtualBurnEngine _burnEngine = new();

    public DirectDataBurnViewModelTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        _deviceManager.Dispose();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private VirtualDiscMedium Insert(VirtualDiscMedium medium)
    {
        _deviceManager.GetRecorders().OfType<VirtualDiscRecorder>().First(r => r.UniqueId == "VDRV-01").InsertMedia(medium);
        return medium;
    }

    private DataBurnViewModel DataScreen()
    {
        var vm = new DataBurnViewModel(_deviceManager, _burnEngine) { VolumeLabel = "DIRECT", DirectBurnLogDirectory = Path.Combine(_tempDir, "logs") };
        byte[] payload = new byte[3_000_000];
        new Random(5).NextBytes(payload);
        vm.AddFile("payload.bin", payload);
        return vm;
    }

    private string FileOnDisk(string relative, string text, DateTime? modified = null)
    {
        string path = Path.Combine(_tempDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (modified is { } m) File.SetLastWriteTimeUtc(path, m);
        return path;
    }

    private static string TextOf(CompilationNode? node)
    {
        using var reader = new StreamReader(Assert.IsType<CompilationFile>(node).OpenRead());
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task ImportingASession_KeepsEveryOldFile_AndTheNewerCopyOfASharedOne()
    {
        Insert(VirtualDiscMedium.CreateBlankCdR700());
        var first = new DataBurnViewModel(_deviceManager, _burnEngine) { CloseDisc = false };
        first.AddFile("a.txt", "old a"u8.ToArray());
        first.AddFile("b.txt", "old b"u8.ToArray());
        first.AddFile("1.txt", "old photo"u8.ToArray(), "/Photos");
        first.AddFile("other.txt", "other"u8.ToArray(), "/Docs");
        Assert.True((await first.StartDataBurnAsync("VDRV-01")).Success);

        var vm = new DataBurnViewModel(_deviceManager, _burnEngine);
        vm.AddFile("b.txt", "new b"u8.ToArray());
        vm.AddFile("2.txt", "new photo"u8.ToArray(), "/Photos");
        Assert.True(await vm.ImportPreviousSessionAsync("VDRV-01"), vm.StatusMessage);

        var root = vm.Compilation.Root;
        Assert.Equal("old a", TextOf(root.FindByVirtualPath("/a.txt")));
        Assert.Equal("new b", TextOf(root.FindByVirtualPath("/b.txt")));
        Assert.Equal("old photo", TextOf(root.FindByVirtualPath("/Photos/1.txt")));
        Assert.Equal("new photo", TextOf(root.FindByVirtualPath("/Photos/2.txt")));
        Assert.Equal("other", TextOf(root.FindByVirtualPath("/Docs/other.txt")));
        Assert.Contains("/b.txt", vm.StatusMessage);
    }

    [Fact]
    public void AddedFiles_KeepTheirDates_AndADifferentFileWithTheSameNameIsKeptToo()
    {
        var taken = new DateTime(2015, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        string a = FileOnDisk(@"CardA\IMG_0001.jpg", "first", taken), b = FileOnDisk(@"CardB\IMG_0001.jpg", "second");
        var vm = new DataBurnViewModel(_deviceManager, _burnEngine);

        vm.AddPaths([a, b]);
        vm.AddFiles([a]); // the same file again is not a second copy

        Assert.Equal(["IMG_0001 (2).jpg", "IMG_0001.jpg"], vm.Compilation.Root.Children.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal(taken, vm.Compilation.Root.FindByVirtualPath("/IMG_0001.jpg")!.LastWriteTimeUtc);
        Assert.Equal("first", TextOf(vm.Compilation.Root.FindByVirtualPath("/IMG_0001.jpg")));
        Assert.Equal("second", TextOf(vm.Compilation.Root.FindByVirtualPath("/IMG_0001 (2).jpg")));
        Assert.Contains("IMG_0001 (2).jpg", vm.StatusMessage);
    }

    [Fact]
    public void WhileAJobRuns_OtherJobsCannotBeStarted()
    {
        var data = new DataBurnViewModel(_deviceManager, _burnEngine);
        Assert.True(data.ExportIsoCommand.CanExecute(null));
        data.IsBusy = true;
        Assert.False(data.ExportIsoCommand.CanExecute(null));
        Assert.False(data.StartDataBurnCommand.CanExecute(null));
        Assert.False(data.ImportPreviousSessionCommand.CanExecute(null));
        Assert.True(data.CancelBurnCommand.CanExecute(null));

        var dvd = new DvdVideoViewModel(_deviceManager, _burnEngine) { IsBusy = true };
        Assert.False(dvd.BuildDvdIsoCommand.CanExecute(null));
        Assert.False(dvd.StartDvdBurnCommand.CanExecute(null));
    }

    [Fact]
    public void DirectDriveCommands_AreOffByDefault()
    {
        Assert.False(new DataBurnViewModel(_deviceManager, _burnEngine).UseDirectDriveCommands);
        Assert.False(new ImageStudioViewModel(_deviceManager, _burnEngine).UseDirectDriveCommands);
        Assert.False(new ArchiveViewModel(_deviceManager, _burnEngine).UseDirectDriveCommands);
    }

    [Fact]
    public async Task DataScreen_WithDirectDriveCommands_WritesTheCdDirectlyAndReadsItBack()
    {
        var medium = Insert(VirtualDiscMedium.CreateBlankCdR700());
        var vm = DataScreen();
        vm.UseDirectDriveCommands = true;
        Assert.False(vm.VerifyAfterBurn);

        var result = await vm.StartDataBurnAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Verified); // read back although "Verify After Burn" is off
        Assert.Contains("Written with direct drive commands", vm.StatusMessage);
        Assert.Null(vm.LastDirectBurnEngine!.LastFallbackReason);
        Assert.True(File.Exists(vm.LastDirectBurnEngine.LastLogPath));
        Assert.True(medium.IsFinalized);
    }

    [Fact]
    public async Task DataScreen_WithADvdMinusR_WritesItDirectlyAndReadsItBack()
    {
        var medium = Insert(VirtualDiscMedium.CreateBlankDvdR47());
        var vm = DataScreen();
        vm.UseDirectDriveCommands = true;

        var result = await vm.StartDataBurnAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Verified);
        Assert.Contains("Written with direct drive commands", vm.StatusMessage);
        Assert.True(vm.LastDirectBurnEngine!.LastResult!.IsDvd);
        Assert.True(medium.IsFinalized);
    }

    [Fact]
    public async Task DataScreen_WithADualLayerBdR_WritesDirectly()
    {
        Insert(new VirtualDiscMedium(DiscMediaType.BdRDualLayer, OpticalConstants.BdR50Sectors, isBlank: true));
        var vm = DataScreen();
        vm.UseDirectDriveCommands = true;

        var result = await vm.StartDataBurnAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.DoesNotContain("Written with Windows' writer", vm.StatusMessage);
        Assert.Null(vm.LastDirectBurnEngine!.LastFallbackReason);
        Assert.NotNull(vm.LastDirectBurnEngine.LastLogPath);
    }

    [Fact]
    public async Task DataScreen_WithoutDirectDriveCommands_IsUnchanged()
    {
        Insert(VirtualDiscMedium.CreateBlankCdR700());
        var vm = DataScreen();

        var result = await vm.StartDataBurnAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Null(vm.LastDirectBurnEngine);
        Assert.DoesNotContain("drive commands", vm.StatusMessage);
        Assert.False(Directory.Exists(Path.Combine(_tempDir, "logs")));
    }

    [Fact]
    public async Task ImageScreen_WithDirectDriveCommands_WritesTheIsoDirectlyAndChecksIt()
    {
        var medium = Insert(VirtualDiscMedium.CreateBlankCdRw700());
        var root = CompilationDirectory.CreateRoot();
        byte[] payload = new byte[2_000_000];
        new Random(9).NextBytes(payload);
        root.AddFile("payload.bin", payload);
        string iso = Path.Combine(_tempDir, "direct.iso");
        await using (var fs = new FileStream(iso, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await IsoUdfImageBuilder.BuildAsync(root, fs, new IsoBuildOptions(VolumeLabel: "DIRECT_ISO"));
        }

        var vm = new ImageStudioViewModel(_deviceManager, _burnEngine)
        {
            SourceImagePath = iso,
            UseDirectDriveCommands = true,
            DirectBurnLogDirectory = Path.Combine(_tempDir, "logs")
        };

        var result = await vm.BurnImageToDiscAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(vm.IsChecksumMatch, vm.VerificationStatusText); // checked although "Verify" is off
        Assert.Contains("Written with direct drive commands", vm.StatusMessage);
        Assert.True(medium.IsFinalized);
    }
}
