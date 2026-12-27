using System.IO;
using System.Text.Json;
using CdBurner.App.ViewModels;
using CdBurner.Cli;
using CdBurner.Core.BluRayVideo;
using CdBurner.Core.Compilation;
using CdBurner.Core.Primitives;
using CdBurner.Core.Subtitles;
using CdBurner.Core.Tests;
using CdBurner.Hardware.Devices;
using CdBurner.Hardware.Simulation;
using Xunit;

namespace CdBurner.Integration.Tests;

/// <summary>
/// The <c>author-bdmv</c> command and the "Blu-ray Video (BDMV)" mode of the DVD-Video screen. FFmpeg is replaced by a
/// runner that writes a hand-built transport stream, so the tests need no encoder and no disc drive; the authored files
/// are read back with <see cref="BdmvStructuralValidator"/>.
/// </summary>
public sealed class BdmvCliAndViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "IgnisDisc_BdmvInt_" + Guid.NewGuid().ToString("N"));
    private readonly DiscDeviceManager _devices = new(enablePhysicalEnumeration: false);

    public BdmvCliAndViewModelTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _devices.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeFfmpeg : IExternalToolRunner
    {
        public List<IReadOnlyList<string>> Calls { get; } = new();

        public Task<int> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, Action<string>? onOutputLine, CancellationToken cancellationToken)
        {
            Calls.Add(arguments.ToList());
            if (arguments.Contains("-encoders"))
            {
                onOutputLine?.Invoke(" V....D libx264              libx264 H.264 / AVC");
                onOutputLine?.Invoke(" A....D ac3                  ATSC A/52A (AC-3)");
                onOutputLine?.Invoke(" A....D pcm_bluray           PCM for Blu-ray");
                return Task.FromResult(0);
            }
            if (CdBurner.Core.DvdVideo.HdrToneMapping.IsProbe(arguments))
            {
                onOutputLine?.Invoke("  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709, progressive), 1920x1080, 25 fps");
                return Task.FromResult(1); // FFmpeg exits 1 when given no output
            }
            File.WriteAllBytes(arguments[^1], SyntheticTransportStream.Create(96));
            return Task.FromResult(0);
        }
    }

    private sealed class NoEncoders : IExternalToolRunner
    {
        public Task<int> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, Action<string>? onOutputLine, CancellationToken cancellationToken) =>
            Task.FromResult(0);
    }

    private string Movie(string name = "movie.mp4")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[2048]);
        return path;
    }

    private string FakeExe()
    {
        string path = Path.Combine(_dir, "ffmpeg.exe");
        File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    private static Dictionary<string, byte[]> ReadTree(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    private async Task<(int Exit, string Out, string Err)> RunCliAsync(params string[] args)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        int exit = await CliCommandRunner.RunAsync(args, stdout, stderr, _devices, new VirtualBurnEngine());
        return (exit, stdout.ToString(), stderr.ToString());
    }

    // ----- command line -----------------------------------------------------------------------------------------

    [Fact]
    public async Task AuthorBdmv_Folder_WritesAValidTreeAndReportsStructuralVerificationOnly()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        string srt = Path.Combine(_dir, "movie.srt");
        File.WriteAllText(srt, "1\n00:00:01,500 --> 00:00:02,500\nHello\n");
        string outDir = Path.Combine(_dir, "bd");

        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", outDir, "--ffmpeg", FakeExe(),
            "--subtitle-track", $"eng:{srt}", "--chapters", "none", "--json");

        Assert.True(exit == 0, stderr + stdout);
        using var json = JsonDocument.Parse(stdout);
        var root = json.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("folder", root.GetProperty("outputKind").GetString());
        Assert.Equal("bluray", root.GetProperty("target").GetString());
        Assert.Equal("structural", root.GetProperty("verification").GetString());
        Assert.False(root.GetProperty("playerTested").GetBoolean());
        Assert.Equal(1, root.GetProperty("clips")[0].GetProperty("subtitles").GetInt32());

        var validation = BdmvStructuralValidator.Validate(ReadTree(outDir), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        Assert.Contains(validation.Scans["00000"].Segments, s => s.Type == 0x15);
    }

    [Fact]
    public async Task AuthorBdmv_Iso_WritesAUdf250ImageThatHoldsTheTree()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        string iso = Path.Combine(_dir, "movie.iso");

        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", iso, "--ffmpeg", FakeExe(), "--label", "MY_BD");

        Assert.True(exit == 0, stderr + stdout);
        Assert.Contains("not tested on a player", stdout);
        var udf = new UdfTestWalker(File.ReadAllBytes(iso));
        Assert.Equal(0x0250, udf.Revision);
        Assert.Contains("/BDMV/index.bdmv", udf.Files.Keys);
        Assert.Contains("/BDMV/STREAM/00000.m2ts", udf.Files.Keys);
        Assert.Contains("/CERTIFICATE/id.bdmv", udf.Files.Keys);
        var fromImage = BdmvStructuralValidator.Validate(udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value), avchd: false);
        Assert.True(fromImage.Errors.Count == 0, string.Join(Environment.NewLine, fromImage.Errors));
    }

    [Fact]
    public async Task AuthorBdmv_Avchd_UsesTheAvchdNames()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        string outDir = Path.Combine(_dir, "avchd");
        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", outDir, "--ffmpeg", FakeExe(), "--target", "avchd", "--json");
        Assert.True(exit == 0, stderr + stdout);
        Assert.True(File.Exists(Path.Combine(outDir, "BDMV", "STREAM", "00000.MTS")));
        Assert.True(File.Exists(Path.Combine(outDir, "BDMV", "PLAYLIST", "00000.MPL")));
        Assert.Equal("avchd", JsonDocument.Parse(stdout).RootElement.GetProperty("target").GetString());
    }

    [Fact]
    public async Task AuthorBdmv_RefusesToOverwriteWithoutTheFlag_AndRejectsBadValues()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        string outDir = Path.Combine(_dir, "twice");
        string movie = Movie();
        Assert.Equal(0, (await RunCliAsync("author-bdmv", "--input", movie, "--output", outDir, "--ffmpeg", FakeExe())).Exit);

        var again = await RunCliAsync("author-bdmv", "--input", movie, "--output", outDir, "--ffmpeg", FakeExe());
        Assert.NotEqual(0, again.Exit);
        Assert.Contains("--overwrite", again.Err);
        Assert.Equal(0, (await RunCliAsync("author-bdmv", "--input", movie, "--output", outDir, "--ffmpeg", FakeExe(), "--overwrite")).Exit);

        // A replacement that fails leaves the disc that was there, and an input inside it is refused.
        string stream = Path.Combine(outDir, "BDMV", "STREAM", "00000.m2ts");
        CliCommandRunner.BdmvToolRunnerOverride.Value = new NoEncoders();
        Assert.NotEqual(0, (await RunCliAsync("author-bdmv", "--input", movie, "--output", outDir, "--ffmpeg", FakeExe(), "--overwrite")).Exit);
        Assert.True(File.Exists(stream));
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        var inside = await RunCliAsync("author-bdmv", "--input", stream, "--output", outDir, "--ffmpeg", FakeExe(), "--overwrite");
        Assert.NotEqual(0, inside.Exit);
        Assert.Contains("overlap", inside.Err);
        Assert.True(File.Exists(stream));
        Assert.Equal(["BDMV", "CERTIFICATE"], Directory.GetFileSystemEntries(outDir).Select(Path.GetFileName).Order());

        var badRate = await RunCliAsync("author-bdmv", "--input", movie, "--output", Path.Combine(_dir, "x"), "--video-format", "1080p", "--frame-rate", "25");
        Assert.NotEqual(0, badRate.Exit);
        Assert.Contains("frame rate", badRate.Err);

        var badTarget = await RunCliAsync("author-bdmv", "--input", movie, "--output", Path.Combine(_dir, "y"), "--target", "hddvd");
        Assert.NotEqual(0, badTarget.Exit);
        Assert.Contains("--target", badTarget.Err);

        var missing = await RunCliAsync("author-bdmv", "--output", Path.Combine(_dir, "z"));
        Assert.NotEqual(0, missing.Exit);
        Assert.Contains("--input", missing.Err);

        var unknown = await RunCliAsync("author-bdmv", "--input", movie, "--output", Path.Combine(_dir, "w"), "--no-such-option", "1");
        Assert.NotEqual(0, unknown.Exit);
    }

    [Fact]
    public async Task AuthorBdmv_MenuFitAndSourceChapters_WritesMenuAndMovieClips()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        string bgPng = Path.Combine(_dir, "bg.png");
        // Valid 1x1 PNG pixel so BdmvIgMenuEncoder loads and scales a custom backdrop without needing OS font/bitmap tools in test setup.
        File.WriteAllBytes(bgPng, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYGAAAAAEAAH2FzhVAAAAAElFTkSuQmCC"));
        string outDir = Path.Combine(_dir, "bd_menu");

        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", outDir, "--ffmpeg", FakeExe(),
            "--menu", "on", "--menu-title", "TEST FILM", "--menu-subtitle", "EXTENDED",
            "--menu-background", bgPng, "--fit-to-disc", "--chapters", "source", "--json");

        Assert.True(exit == 0, stderr + stdout);
        using var json = JsonDocument.Parse(stdout);
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        var tree = ReadTree(outDir);
        Assert.Contains("BDMV/STREAM/00000.m2ts", tree.Keys);
        Assert.Contains("BDMV/STREAM/00001.m2ts", tree.Keys);
        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
    }

    [Fact]
    public async Task AuthorBdmv_ImportSubtitlesFlag_ExtractsEmbeddedPgs()
    {
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Hello PGS") };
        var encoded = PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976);
        string sup = Path.Combine(_dir, "embedded.sup");
        using (var fs = File.Create(sup))
        {
            PgsSubtitleEncoder.WriteSup(encoded, fs);
        }

        CliCommandRunner.BdmvToolRunnerOverride.Value = new EmbeddedSubFakeFfmpeg(sup);
        string outDir = Path.Combine(_dir, "bd_emb_cli");
        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", outDir, "--ffmpeg", FakeExe(),
            "--import-subtitles", "--menu", "on", "--json");

        Assert.True(exit == 0, stderr + stdout);
        using var json = JsonDocument.Parse(stdout);
        var root = json.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("hasMenu").GetBoolean());
        Assert.Equal(1, root.GetProperty("clips")[1].GetProperty("subtitles").GetInt32());
    }

    [Fact]
    public async Task AuthorBdmv_MenuScenesFlag_BuildsMultiPageSceneMenuEndToEnd()
    {
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Scene Sub") };
        var encoded = PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976);
        string sup = Path.Combine(_dir, "scenes_sub.sup");
        using (var fs = File.Create(sup))
        {
            PgsSubtitleEncoder.WriteSup(encoded, fs);
        }

        CliCommandRunner.BdmvToolRunnerOverride.Value = new MultiChapterFakeFfmpeg(sup, chapterCount: 10);
        string outDir = Path.Combine(_dir, "bd_menu_scenes");

        var (exit, stdout, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", outDir, "--ffmpeg", FakeExe(),
            "--chapters", "source", "--import-subtitles", "--menu-scenes", "--json");

        Assert.True(exit == 0, stderr + stdout);
        using var json = JsonDocument.Parse(stdout);
        var root = json.RootElement;
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.True(root.GetProperty("hasMenu").GetBoolean());
        Assert.True(root.GetProperty("hasMenuScenes").GetBoolean());

        var validation = BdmvStructuralValidator.Validate(ReadTree(outDir), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        var ics = validation.IgCompositions["00000"];
        Assert.Equal(4, ics.Pages.Count); // Page 0 (Main Off) + Pages 1..2 (10 chapters) + Page 3 (Main On)
        Assert.Contains(validation.MovieObjectCommands[1], c => c.Kind == "PLAY_PL_PM");
    }

    [Fact]
    public async Task AuthorBdmv_MenuScenesCombinedWithMenuOff_IsRefused()
    {
        CliCommandRunner.BdmvToolRunnerOverride.Value = new FakeFfmpeg();
        var (exit, _, stderr) = await RunCliAsync(
            "author-bdmv", "--input", Movie(), "--output", Path.Combine(_dir, "bd_bad_scenes"),
            "--ffmpeg", FakeExe(), "--menu", "off", "--menu-scenes");

        Assert.NotEqual(0, exit);
        Assert.Contains("--menu-scenes", stderr);
        Assert.Contains("--menu off", stderr);
    }

    private sealed class MultiChapterFakeFfmpeg(string supPath, int chapterCount) : IExternalToolRunner
    {
        public Task<int> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, Action<string>? onOutputLine, CancellationToken cancellationToken)
        {
            if (arguments.Contains("-encoders"))
            {
                onOutputLine?.Invoke(" V....D libx264              libx264 H.264 / AVC");
                onOutputLine?.Invoke(" A....D ac3                  ATSC A/52A (AC-3)");
                return Task.FromResult(0);
            }
            if (CdBurner.Core.DvdVideo.HdrToneMapping.IsProbe(arguments))
            {
                onOutputLine?.Invoke("  Duration: 00:00:30.00, start: 0.000000");
                for (int i = 0; i < chapterCount; i++)
                {
                    onOutputLine?.Invoke($"    Chapter #0:{i}: start {i * 2}.000000, end {(i + 1) * 2}.000000");
                    onOutputLine?.Invoke("    Metadata:");
                    onOutputLine?.Invoke($"      title           : Scene {i + 1}");
                }
                onOutputLine?.Invoke("  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709), 1920x1080, 23.98 fps");
                onOutputLine?.Invoke("  Stream #0:4(eng): Subtitle: hdmv_pgs_subtitle");
                return Task.FromResult(1);
            }
            if (arguments.Contains("sup"))
            {
                File.Copy(supPath, arguments[^1], overwrite: true);
                return Task.FromResult(0);
            }
            int frames = arguments.Contains("-loop") ? 48 : 24 * 30;
            File.WriteAllBytes(arguments[^1], SyntheticTransportStream.Create(frames));
            return Task.FromResult(0);
        }
    }

    private sealed class EmbeddedSubFakeFfmpeg(string supPath) : IExternalToolRunner
    {
        public Task<int> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, Action<string>? onOutputLine, CancellationToken cancellationToken)
        {
            if (arguments.Contains("-encoders"))
            {
                onOutputLine?.Invoke(" V....D libx264              libx264 H.264 / AVC");
                onOutputLine?.Invoke(" A....D ac3                  ATSC A/52A (AC-3)");
                return Task.FromResult(0);
            }
            if (CdBurner.Core.DvdVideo.HdrToneMapping.IsProbe(arguments))
            {
                onOutputLine?.Invoke("  Duration: 00:00:10.00, start: 0.000000");
                onOutputLine?.Invoke("  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709), 1920x1080, 23.98 fps");
                onOutputLine?.Invoke("  Stream #0:4(eng): Subtitle: hdmv_pgs_subtitle");
                return Task.FromResult(1);
            }
            if (arguments.Contains("sup"))
            {
                File.Copy(supPath, arguments[^1], overwrite: true);
                return Task.FromResult(0);
            }
            File.WriteAllBytes(arguments[^1], SyntheticTransportStream.Create(96));
            return Task.FromResult(0);
        }
    }

    [Fact]
    public async Task AuthorBdmv_HelpListsTheCommandAndStatesTheLimit()
    {
        var (exit, stdout, _) = await RunCliAsync("author-bdmv", "--help");
        Assert.Equal(0, exit);
        Assert.Contains("author-bdmv", stdout);
        Assert.Contains("not been tested on a Blu-ray player", stdout);
    }

    // ----- screen mode ------------------------------------------------------------------------------------------

    [Fact]
    public async Task BluRayMode_BuildsAUdf250ImageFromTheMovieList()
    {
        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = new FakeFfmpeg(),
            CustomFfmpegPath = FakeExe(),
        };
        Assert.True(vm.IsDvdMode);
        Assert.Equal(new[] { "DVD-Video", "Blu-ray Video (BDMV)" }, vm.AuthoringModes);
        Assert.False(vm.BuildBdmvImageCommand.CanExecute(null));   // not in Blu-ray mode, and no movie yet

        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        Assert.True(vm.IsBluRayMode);
        Assert.False(vm.IsDvdMode);
        Assert.True(vm.BdmvCreateMenu); // matches DVD-Video's AutoCreatePlayMenu = true default
        Assert.True(vm.BdmvFitToDisc);  // matches DVD-Video's FitToDisc = true default
        Assert.False(vm.BuildBdmvImageCommand.CanExecute(null));   // still no movie

        vm.VolumeLabel = "UI_BD";
        vm.SourceMediaFiles.Add(Movie());
        Assert.True(vm.BuildBdmvImageCommand.CanExecute(null));
        Assert.Contains("1 title", vm.BdmvSourceSummary);

        string iso = Path.Combine(_dir, "ui.iso");
        string built = await vm.BuildBdmvImageAsync(iso);

        Assert.Equal(iso, built);
        Assert.Equal(iso, vm.LastBuiltIsoPath);
        Assert.Contains("not claimed", vm.StatusMessage);
        Assert.False(vm.IsBusy);
        Assert.Equal(100, vm.BurnProgress);
        var udf = new UdfTestWalker(File.ReadAllBytes(iso));
        Assert.Equal(0x0250, udf.Revision);
        var tree = udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value);
        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
    }

    [Fact]
    public async Task BluRayMode_UsesTheChosenFormatSubtitlesAndSpeechRecognition()
    {
        string srt = Path.Combine(_dir, "chosen.srt");
        File.WriteAllText(srt, "1\n00:00:01,500 --> 00:00:02,500\nChosen\n");
        string made = Path.Combine(_dir, "made.srt");
        File.WriteAllText(made, "1\n00:00:03,000 --> 00:00:03,900\nMade\n");
        var runner = new FakeFfmpeg();
        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = runner,
            CustomFfmpegPath = FakeExe(),
            BdmvSubtitleGenerator = (movie, progress, ct) =>
                Task.FromResult(new SubtitleGenerationResult(true, made, 1, TimeSpan.Zero, null, false, "test", null)),
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.BdmvCreateMenu = false;
        vm.BdmvTarget = BdmvDiscTarget.Avchd;
        Assert.Equal(BdmvVideoFormat.Hd1080i, vm.BdmvVideoFormat);   // AVCHD defaults to interlaced HD
        vm.BdmvAudioCodec = BdmvAudioCodec.Lpcm;
        vm.GenerateSubtitles = true;
        Assert.True(vm.AddBdmvSubtitleFile(srt));
        Assert.False(vm.AddBdmvSubtitleFile(Path.Combine(_dir, "missing.srt")));
        Assert.Single(vm.BdmvSubtitleFiles);
        vm.SourceMediaFiles.Add(Movie());

        var options = vm.CreateBdmvOptions();
        Assert.Equal(BdmvDiscTarget.Avchd, options.Target);
        Assert.Equal(BdmvFrameRate.Fps25, options.FrameRate);
        Assert.Equal(2, options.Subtitles.Count);
        Assert.True(options.Subtitles[1].GenerateWithWhisper);

        string built = await vm.BuildBdmvImageAsync(Path.Combine(_dir, "avchd.iso"));
        Assert.NotEqual(string.Empty, built);
        var args = string.Join(' ', runner.Calls.Single(c => c.Contains("-c:v")));
        Assert.Contains("pcm_bluray", args);
        var udf = new UdfTestWalker(File.ReadAllBytes(built));
        Assert.Contains("/BDMV/STREAM/00000.MTS", udf.Files.Keys);
        var validation = BdmvStructuralValidator.Validate(udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value), avchd: true);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        Assert.Equal(2, validation.Scans["00000"].Segments.Count(s => s.Type == 0x15));   // chosen + generated subtitle pictures
    }

    [Fact]
    public async Task BluRayMode_FailureLeavesAClearStatusAndNoImage()
    {
        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine()) { BdmvToolRunner = new FakeFfmpeg(), CustomFfmpegPath = FakeExe() };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;

        Assert.Equal(string.Empty, await vm.BuildBdmvImageAsync(Path.Combine(_dir, "none.iso")));
        Assert.Contains("Add at least one movie", vm.StatusMessage);

        vm.SourceMediaFiles.Add(Path.Combine(_dir, "gone.mp4"));
        string iso = Path.Combine(_dir, "gone.iso");
        Assert.Equal(string.Empty, await vm.BuildBdmvImageAsync(iso));
        Assert.Contains("not found", vm.StatusMessage);
        Assert.False(File.Exists(iso));
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task BluRayMode_ExposesChannelsFitChaptersEmbeddedSubsAndMenuOptions()
    {
        string bgPng = Path.Combine(_dir, "ui_bg.png");
        File.WriteAllBytes(bgPng, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYGAAAAAEAAH2FzhVAAAAAElFTkSuQmCC"));
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "UI SUP") };
        string sup = Path.Combine(_dir, "ui.sup");
        using (var fs = File.Create(sup))
        {
            PgsSubtitleEncoder.WriteSup(PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976), fs);
        }

        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = new FakeFfmpeg(),
            CustomFfmpegPath = FakeExe(),
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.BdmvAudioChannels = 6;
        Assert.Equal(6, vm.BdmvAudioChannels);
        Assert.True(vm.CanSelectBdmvSurround);

        vm.BdmvAudioCodec = BdmvAudioCodec.Lpcm;
        Assert.Equal(2, vm.BdmvAudioChannels);
        Assert.False(vm.CanSelectBdmvSurround);

        vm.BdmvAudioCodec = BdmvAudioCodec.Ac3;
        vm.BdmvAudioChannels = 6;
        vm.BdmvFitToDisc = true;
        Assert.False(vm.IsManualBdmvBitrateEnabled);
        vm.BdmvUseSourceChapters = true;
        vm.BdmvImportEmbeddedSubtitles = true;
        vm.BdmvCreateMenu = true;
        vm.BdmvMenuTitle = "MY TITLE";
        vm.BdmvMenuSubtitle = "EXTENDED";
        vm.BdmvMenuBackgroundPath = bgPng;
        Assert.True(vm.AddBdmvSubtitleFile(sup));
        vm.SourceMediaFiles.Add(Movie());

        var opts = vm.CreateBdmvOptions();
        Assert.Equal(6, opts.AudioChannels);
        Assert.True(opts.FitToDisc);
        Assert.True(opts.UseSourceChapters);
        Assert.True(opts.ImportEmbeddedSubtitles);
        Assert.True(opts.CreateMenu);
        Assert.Equal("MY TITLE", opts.MenuTitle);
        Assert.Equal("EXTENDED", opts.MenuSubtitle);
        Assert.Equal(bgPng, opts.MenuBackgroundImagePath);

        string iso = Path.Combine(_dir, "ui_full.iso");
        string built = await vm.BuildBdmvImageAsync(iso);
        Assert.Equal(iso, built);
        var udf = new UdfTestWalker(File.ReadAllBytes(iso));
        Assert.Contains("/BDMV/STREAM/00000.m2ts", udf.Files.Keys);
        Assert.Contains("/BDMV/STREAM/00001.m2ts", udf.Files.Keys);
        var tree = udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value);
        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
    }

    [Fact]
    public async Task BluRayMode_SceneSelectionToggle_BuildsMultiPageSceneMenuIntoUdfImage()
    {
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Scene Sub") };
        string sup = Path.Combine(_dir, "vm_scenes.sup");
        using (var fs = File.Create(sup))
        {
            PgsSubtitleEncoder.WriteSup(PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976), fs);
        }

        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = new MultiChapterFakeFfmpeg(sup, chapterCount: 10),
            CustomFfmpegPath = FakeExe(),
            UseFfmpegWhenAvailable = false,
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.BdmvCreateMenu = false;
        vm.BdmvMenuScenes = true;
        Assert.False(vm.CreateBdmvOptions().MenuScenes); // requires Top Menu

        vm.BdmvCreateMenu = true;
        vm.BdmvUseSourceChapters = true;
        vm.BdmvImportEmbeddedSubtitles = true;
        vm.SourceMediaFiles.Add(Movie("scene_movie.mkv"));
        Assert.True(vm.CreateBdmvOptions().MenuScenes);

        string iso = Path.Combine(_dir, "ui_scenes.iso");
        string built = await vm.BuildBdmvImageAsync(iso);
        Assert.Equal(iso, built);

        var udf = new UdfTestWalker(File.ReadAllBytes(iso));
        Assert.Equal(0x0250, udf.Revision);
        var tree = udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value);
        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        Assert.Equal(4, validation.IgCompositions["00000"].Pages.Count);
        Assert.Contains(validation.MovieObjectCommands[1], c => c.Kind == "PLAY_PL_PM");
    }

    [Fact]
    public async Task BluRayMode_FitToDisc_UpdatesDurationBitrateAndFillForSingleAndDualLayerBdr()
    {
        var movie = Movie("epic.mkv");
        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            UseFfmpegWhenAvailable = false,
            DurationProbe = (path, _) => Task.FromResult(path.EndsWith("long.mkv", StringComparison.OrdinalIgnoreCase) ? 72_000.0 : 10_800.0),
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.BdmvCreateMenu = true;
        vm.BdmvFitToDisc = true;
        vm.SourceMediaFiles.Add(movie);
        await vm.BdmvFitEstimateTask;

        Assert.Equal(TimeSpan.FromHours(3), vm.BdmvTotalDuration);
        var plan25 = vm.BdmvFitPlan;
        Assert.NotNull(plan25);
        var expected25 = BdmvDiscFit.Plan(TimeSpan.FromHours(3), vm.CreateBdmvOptions());
        Assert.Equal(expected25, plan25);
        Assert.Equal(DvdVideoViewModel.Bdr25CapacityBytes, vm.BdmvDiscCapacityBytes);
        Assert.Equal(CapacityStatus.FitsComfortably, vm.BdmvFitStatus);
        Assert.Contains("03:00:00", vm.BdmvFitSummaryText);
        Assert.Contains($"{plan25!.VideoBitrateKbps:N0} kbps avg", vm.BdmvFitSummaryText);
        Assert.Contains("BD-R 25 GB", vm.BdmvFitSummaryText);

        vm.BdmvDualLayer = true;
        Assert.Equal(DvdVideoViewModel.Bdr50CapacityBytes, vm.BdmvDiscCapacityBytes);
        var plan50 = vm.BdmvFitPlan;
        Assert.NotNull(plan50);
        Assert.True(plan50!.VideoBitrateKbps > plan25.VideoBitrateKbps);
        Assert.Contains("BD-R DL 50 GB", vm.BdmvFitSummaryText);

        // 20 hours exceeds BD-R 25 GB even at minimum bitrate, blocking burn until switched to 50 GB DL.
        vm.BdmvDualLayer = false;
        vm.SourceMediaFiles.Clear();
        vm.SourceMediaFiles.Add(Movie("long.mkv"));
        await vm.BdmvFitEstimateTask;

        Assert.True(vm.IsBdmvTooLongForDisc);
        Assert.Equal(CapacityStatus.ExceedsMediaCapacity, vm.BdmvFitStatus);
        Assert.Contains("exceeds BD-R 25 GB", vm.BdmvFitSummaryText);
        Assert.False(vm.BurnBdmvDiscCommand.CanExecute(null));

        vm.BdmvDualLayer = true;
        Assert.False(vm.IsBdmvTooLongForDisc);
        Assert.Equal(CapacityStatus.FitsComfortably, vm.BdmvFitStatus);
        Assert.True(vm.BurnBdmvDiscCommand.CanExecute(null));
    }

    [Fact]
    public async Task BluRayMode_FitToDisc_ReadsDurationFromBdmvToolRunnerWhenDurationProbeIsUnset()
    {
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line") };
        string sup = Path.Combine(_dir, "probe_dur.sup");
        using (var fs = File.Create(sup))
        {
            PgsSubtitleEncoder.WriteSup(PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976), fs);
        }

        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = new MultiChapterFakeFfmpeg(sup, chapterCount: 2),
            CustomFfmpegPath = FakeExe(),
            UseFfmpegWhenAvailable = false,
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.BdmvFitToDisc = true;
        vm.SourceMediaFiles.Add(Movie("probed.mkv"));
        await vm.BdmvFitEstimateTask;

        Assert.Equal(TimeSpan.FromSeconds(30), vm.BdmvTotalDuration);
        Assert.NotNull(vm.BdmvFitPlan);
        Assert.Contains("00:00:30", vm.BdmvFitSummaryText);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BluRayMode_BurnBdmvDisc_WritesUdf250IsoAndVerifiesOnVirtualBdr(bool useDirectDriveCommands)
    {
        var drive = _devices.GetRecorders().OfType<VirtualDiscRecorder>().First(r => r.UniqueId == "VDRV-01");
        var medium = VirtualDiscMedium.CreateBlankBluRay(DiscMediaType.BdR);
        drive.InsertMedia(medium);

        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = new FakeFfmpeg(),
            CustomFfmpegPath = FakeExe(),
            UseFfmpegWhenAvailable = false,
            UseDirectDriveCommands = useDirectDriveCommands,
            DirectBurnLogDirectory = Path.Combine(_dir, "bd_logs_" + useDirectDriveCommands),
            VolumeLabel = "BD_BURN_TEST",
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.SourceMediaFiles.Add(Movie("feature.mp4"));

        Assert.True(vm.BurnBdmvDiscCommand.CanExecute(null));
        var result = await vm.BurnBdmvDiscAsync("VDRV-01");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.Verified);
        Assert.True(result.SectorsWritten > 0);
        Assert.True(medium.IsFinalized);
        Assert.False(vm.IsBusy);
        Assert.Equal(100.0, vm.BurnProgress);
        Assert.Contains("not claimed", vm.StatusMessage);

        if (useDirectDriveCommands)
        {
            Assert.NotNull(vm.LastDirectBurnEngine);
            Assert.Null(vm.LastDirectBurnEngine!.LastFallbackReason);
            Assert.True(File.Exists(vm.LastDirectBurnEngine.LastLogPath));
            Assert.Contains("Written with direct drive commands", vm.StatusMessage);
        }
        else
        {
            Assert.Null(vm.LastDirectBurnEngine);
        }

        byte[] discBytes = new byte[(long)medium.UsedSectors * OpticalConstants.DataSectorSize];
        medium.ReadSectors(0, medium.UsedSectors, discBytes);
        var udf = new UdfTestWalker(discBytes);
        Assert.Equal(0x0250, udf.Revision);
        Assert.Contains("/BDMV/index.bdmv", udf.Files.Keys);
        Assert.Contains("/BDMV/STREAM/00000.m2ts", udf.Files.Keys);
        Assert.Contains("/BDMV/STREAM/00001.m2ts", udf.Files.Keys);
        Assert.Contains("/CERTIFICATE/id.bdmv", udf.Files.Keys);
        var validation = BdmvStructuralValidator.Validate(udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        Assert.True(validation.IgCompositions.ContainsKey("00000"));
    }

    [Fact]
    public async Task BluRayMode_BurnBdmvDisc_RefusesNonBluRayDiscBeforeAuthoring()
    {
        var drive = _devices.GetRecorders().OfType<VirtualDiscRecorder>().First(r => r.UniqueId == "VDRV-01");
        drive.InsertMedia(VirtualDiscMedium.CreateBlankCdR700());
        var runner = new FakeFfmpeg();

        var vm = new DvdVideoViewModel(_devices, new VirtualBurnEngine())
        {
            BdmvToolRunner = runner,
            CustomFfmpegPath = FakeExe(),
            UseFfmpegWhenAvailable = false,
        };
        vm.SelectedAuthoringMode = DvdVideoViewModel.BluRayModeName;
        vm.SourceMediaFiles.Add(Movie("feature.mp4"));
        await vm.BdmvFitEstimateTask;
        runner.Calls.Clear();

        var result = await vm.BurnBdmvDiscAsync("VDRV-01");

        Assert.False(result.Success);
        Assert.Contains("Blu-ray", result.ErrorMessage);
        Assert.Empty(runner.Calls); // refused before running FFmpeg
    }
}
