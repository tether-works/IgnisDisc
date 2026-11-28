using System.Buffers.Binary;
using System.Globalization;
using CdBurner.Core.BluRayVideo;
using CdBurner.Core.DvdVideo;
using CdBurner.Core.Subtitles;
using Xunit;

namespace CdBurner.Core.Tests;

/// <summary>
/// Multi-page HDMV Interactive Graphics menus (Main Menu, Scene Selection pagination, Subtitles Off/On toggle in
/// GPR[1], chapter jump via GPR[0] and PlayPL_PM, buffer budgets, and independent structural validation).
/// </summary>
public sealed class BdmvMultiPageMenuTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "IgnisDisc_BdmvMenuTests_" + Guid.NewGuid().ToString("N"));

    public BdmvMultiPageMenuTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class ChapterFakeFfmpeg(
        int frames,
        IReadOnlyList<(double StartSec, double EndSec, string Title)> chapters,
        string? embeddedSupPath = null) : IExternalToolRunner
    {
        public Task<int> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            Action<string>? onOutputLine,
            CancellationToken cancellationToken)
        {
            if (arguments.Contains("-encoders"))
            {
                onOutputLine?.Invoke(" V....D libx264              libx264 H.264 / AVC");
                onOutputLine?.Invoke(" A....D ac3                  ATSC A/52A (AC-3)");
                onOutputLine?.Invoke(" A....D pcm_bluray           PCM signed 16|20|24-bit big-endian for Blu-ray media");
                return Task.FromResult(0);
            }
            if (HdrToneMapping.IsProbe(arguments))
            {
                double totalSec = frames / 24.0;
                var ts = TimeSpan.FromSeconds(totalSec);
                onOutputLine?.Invoke($"  Duration: {(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.{(ts.Milliseconds / 10):D2}, start: 0.000000");
                for (int i = 0; i < chapters.Count; i++)
                {
                    var ch = chapters[i];
                    onOutputLine?.Invoke(string.Create(CultureInfo.InvariantCulture, $"    Chapter #0:{i}: start {ch.StartSec:F6}, end {ch.EndSec:F6}"));
                    onOutputLine?.Invoke("    Metadata:");
                    onOutputLine?.Invoke($"      title           : {ch.Title}");
                }
                onOutputLine?.Invoke("  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709), 1920x1080, 23.98 fps");
                if (embeddedSupPath != null)
                {
                    onOutputLine?.Invoke("  Stream #0:2(eng): Subtitle: hdmv_pgs_subtitle");
                }
                return Task.FromResult(1);
            }
            if (arguments.Contains("sup") && embeddedSupPath != null)
            {
                File.Copy(embeddedSupPath, arguments[^1], overwrite: true);
                return Task.FromResult(0);
            }
            // Menu clip encodes a short stream; feature clip uses the requested frame count.
            int clipFrames = arguments.Contains("-loop") ? 48 : frames;
            File.WriteAllBytes(arguments[^1], SyntheticTransportStream.Create(clipFrames));
            return Task.FromResult(0);
        }
    }

    private string MakeMovie(string name = "feature.mkv")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[1024]);
        return path;
    }

    private string FakeFfmpegExe()
    {
        string path = Path.Combine(_dir, "ffmpeg.exe");
        File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    private string MakeSup(string name = "subs.sup")
    {
        var cues = new[] { new SrtCue(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Line one") };
        var sets = PgsSubtitleEncoder.Encode(cues, 1920, 1080, BdmvFrameRate.Fps23976);
        string path = Path.Combine(_dir, name);
        using var fs = File.Create(path);
        PgsSubtitleEncoder.WriteSup(sets, fs);
        return path;
    }

    private static Dictionary<string, byte[]> ReadTree(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

    // ----- HDMV 12-byte command encodings (cross-checked against libbluray mobj_parse.c / hdmv_insn.h) --------

    [Fact]
    public void HdmvCommands_MatchPrimarySpecBitLayout()
    {
        // MOVE GPR[0], 5: op_cnt=2 grp=SET(2) sub=SET(0) -> 0x50; imm1=0 imm2=1 -> 0x40; cmp=0; set=MOVE(1)
        Assert.Equal("504000010000000000000005", Convert.ToHexString(BdmvBinaryWriters.MoveCommand(0, 5)));
        Assert.Equal("504000010000000100000001", Convert.ToHexString(BdmvBinaryWriters.MoveCommand(1, 1)));

        // COMPARE EQ/NE GPR[1], 1: op_cnt=2 grp=CMP(1) sub=0 -> 0x48; imm1=0 imm2=1 -> 0x40; cmp=EQ(2)/NE(3)
        Assert.Equal("484002000000000100000001", Convert.ToHexString(BdmvBinaryWriters.CompareCommand(HdmvCompareOp.Equal, 1, 1)));
        Assert.Equal("484003000000000100000001", Convert.ToHexString(BdmvBinaryWriters.CompareCommand(HdmvCompareOp.NotEqual, 1, 1)));

        // PLAY_PL_PM 1, GPR[0]: op_cnt=2 grp=BRANCH(0) sub=PLAY(2) -> 0x42; imm1=1 imm2=0 opt=PLAY_PL_PM(2) -> 0x82
        Assert.Equal("428200000000000100000000", Convert.ToHexString(BdmvBinaryWriters.PlayPlaylistMarkCommand(1, 0)));
        // PLAY_PL_PM 1, imm 7: imm1=1 imm2=1 opt=2 -> 0xC2
        Assert.Equal("42C200000000000100000007", Convert.ToHexString(BdmvBinaryWriters.PlayPlaylistMarkCommand(1, 7, markIsImmediate: true)));

        // SET_BUTTON_PAGE btn=10, page=1, skipEffects=true: op_cnt=2 grp=SET(2) sub=SETSYS(1) -> 0x51; imm1=1 imm2=1 -> 0xC0; set=3
        Assert.Equal("51C000038000000AC0000001", Convert.ToHexString(BdmvBinaryWriters.SetButtonPageCommand(10, 1, skipEffects: true)));
        Assert.Equal("51C000038000000100000000", Convert.ToHexString(BdmvBinaryWriters.SetButtonPageCommand(1, null)));
        Assert.Equal("51C000030000000080000003", Convert.ToHexString(BdmvBinaryWriters.SetButtonPageCommand(null, 3)));

        // ENABLE_BUTTON 4 / DISABLE_BUTTON 3: op_cnt=1 grp=SET(2) sub=SETSYS(1) -> 0x31; imm1=1 -> 0x80; set=4/5
        Assert.Equal("318000040000000400000000", Convert.ToHexString(BdmvBinaryWriters.EnableButtonCommand(4)));
        Assert.Equal("318000050000000300000000", Convert.ToHexString(BdmvBinaryWriters.DisableButtonCommand(3)));

        Assert.Throws<ArgumentException>(() => BdmvBinaryWriters.SetButtonPageCommand(null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => BdmvBinaryWriters.MoveCommand(4096, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BdmvBinaryWriters.CompareCommand(HdmvCompareOp.Equal, -1, 0));
    }

    // ----- 48-chapter pagination (6 scene pages) end-to-end ----------------------------------------------------

    [Fact]
    public async Task MultiPageMenu_48ChaptersWithSubtitles_BuildsSixScenePagesAndPassesValidator()
    {
        // 48 chapters spaced 2 seconds apart -> 100 s clip (2400 frames at 24 fps).
        var chapters = Enumerable.Range(0, 48)
            .Select(i => (i * 2.0, (i + 1) * 2.0, i == 0 ? "Prologue" : $"Scene {i + 1}: Journey Part {i + 1}"))
            .ToList();

        var options = new BdmvAuthoringOptions
        {
            CustomFfmpegPath = FakeFfmpegExe(),
            VolumeLabel = "SCENES48_BD",
            CreateMenu = true,
            MenuScenes = true,
            MenuTitle = "EPIC ADVENTURE",
            UseSourceChapters = true,
            ChapterIntervalSeconds = 0,
        };
        options.Subtitles.Add(new BdmvSubtitleSpec(MakeSup(), "eng"));

        string root = Path.Combine(_dir, "bd48_sub");
        var service = new BdmvAuthoringService { ToolRunner = new ChapterFakeFfmpeg(frames: 24 * 100, chapters) };
        var result = await service.AuthorAsync([MakeMovie()], root, options);
        Assert.True(result.Success, result.ErrorMessage);

        var tree = ReadTree(root);
        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));

        Assert.Equal(48, validation.PlaylistMarkCounts["00001"]);

        // 8 IG pages: Page 0 (Main Off), Pages 1..6 (6 scene pages), Page 7 (Main On).
        Assert.True(validation.IgCompositions.TryGetValue("00000", out var ics));
        Assert.Equal(1920, ics!.VideoWidth);
        Assert.Equal(1080, ics.VideoHeight);
        Assert.Equal(8, ics.Pages.Count);
        Assert.InRange(ics.CodedDataBytes, 1, BdmvIgMenuEncoder.MaxCodedDataBufferBytes);
        Assert.InRange(ics.DecodedBitmapBytes, 1, BdmvIgMenuEncoder.MaxDecodedObjectBufferBytes);
        Assert.InRange(ics.IcsBodyBytes, 1, BdmvIgMenuEncoder.MaxIcsSegmentBodyBytes);

        // Page 0: Main Menu (Subtitles Off) + auto-action GPR[1] sync router.
        var page0 = ics.Pages[0];
        Assert.Equal(0, page0.PageId);
        Assert.Equal(BdmvIgMenuEncoder.SubtitleSyncRouterButtonId, page0.DefaultSelectedButtonId);
        Assert.Equal(4, page0.Bogs.Count); // PLAY, SCENES, SUBTITLES: OFF, ROUTER
        var playBtn = page0.Bogs.SelectMany(b => b.Buttons).Single(b => b.Id == BdmvIgMenuEncoder.PlayButtonId);
        Assert.Equal(["MOVE", "JUMP_TITLE"], playBtn.Commands.Select(c => c.Kind).ToArray());
        Assert.Equal(0u, playBtn.Commands[0].Dst);
        Assert.Equal(0u, playBtn.Commands[0].Src);

        var scenesBtn = page0.Bogs.SelectMany(b => b.Buttons).Single(b => b.Id == BdmvIgMenuEncoder.ScenesButtonId);
        var scenesCmd = Assert.Single(scenesBtn.Commands);
        Assert.Equal("SET_BUTTON_PAGE", scenesCmd.Kind);
        Assert.Equal(1u, scenesCmd.Src & 0xFFu);
        Assert.Equal((uint)BdmvIgMenuEncoder.FirstSceneButtonId, scenesCmd.Dst & 0xFFFFu);

        var subOffBtn = page0.Bogs.SelectMany(b => b.Buttons).Single(b => b.Id == BdmvIgMenuEncoder.SubtitlesButtonId);
        Assert.Equal(["MOVE", "SET_BUTTON_PAGE"], subOffBtn.Commands.Select(c => c.Kind).ToArray());
        Assert.Equal(1u, subOffBtn.Commands[0].Dst); // GPR[1]
        Assert.Equal(1u, subOffBtn.Commands[0].Src); // On
        Assert.Equal(7u, subOffBtn.Commands[1].Src & 0xFFu); // Page 7 (Main On)

        var routerBtn = page0.Bogs.SelectMany(b => b.Buttons).Single(b => b.Id == BdmvIgMenuEncoder.SubtitleSyncRouterButtonId);
        Assert.True(routerBtn.AutoAction);
        Assert.Equal(["CMP_EQ", "SET_BUTTON_PAGE", "SET_BUTTON_PAGE"], routerBtn.Commands.Select(c => c.Kind).ToArray());

        // Pages 1..6: 6 scene pages, 8 chapters each (marks 0..47), with Prev/Next/Main Menu.
        var seenMarks = new HashSet<uint>();
        for (int p = 1; p <= 6; p++)
        {
            var scenePage = ics.Pages[p];
            Assert.Equal((byte)p, scenePage.PageId);
            Assert.Equal(BdmvIgMenuEncoder.FirstSceneButtonId, scenePage.DefaultSelectedButtonId);

            var allBtns = scenePage.Bogs.SelectMany(b => b.Buttons).ToList();
            var chapterBtns = allBtns.Where(b => b.Id is >= BdmvIgMenuEncoder.FirstSceneButtonId and < BdmvIgMenuEncoder.FirstSceneButtonId + 8).ToList();
            Assert.Equal(8, chapterBtns.Count);
            foreach (var chBtn in chapterBtns)
            {
                Assert.Equal(["MOVE", "JUMP_TITLE"], chBtn.Commands.Select(c => c.Kind).ToArray());
                Assert.Equal(0u, chBtn.Commands[0].Dst); // GPR[0]
                Assert.Equal(1u, chBtn.Commands[1].Dst); // Title 1
                seenMarks.Add(chBtn.Commands[0].Src);
            }

            bool expectPrev = p > 1;
            bool expectNext = p < 6;
            Assert.Equal(expectPrev, allBtns.Any(b => b.Id == BdmvIgMenuEncoder.PrevPageButtonId));
            Assert.Equal(expectNext, allBtns.Any(b => b.Id == BdmvIgMenuEncoder.NextPageButtonId));
            var mainNav = allBtns.Single(b => b.Id == BdmvIgMenuEncoder.MainMenuButtonId);
            Assert.Equal(["CMP_EQ", "SET_BUTTON_PAGE", "SET_BUTTON_PAGE"], mainNav.Commands.Select(c => c.Kind).ToArray());
        }
        Assert.Equal(48, seenMarks.Count);
        Assert.Equal(0u, seenMarks.Min());
        Assert.Equal(47u, seenMarks.Max());

        // Page 7: Main Menu (Subtitles On) toggles GPR[1] back to 0 and returns to Page 0.
        var page7 = ics.Pages[7];
        Assert.Equal(7, page7.PageId);
        var subOnBtn = page7.Bogs.SelectMany(b => b.Buttons).Single(b => b.Id == BdmvIgMenuEncoder.SubtitlesButtonId);
        Assert.Equal(["MOVE", "SET_BUTTON_PAGE"], subOnBtn.Commands.Select(c => c.Kind).ToArray());
        Assert.Equal(1u, subOnBtn.Commands[0].Dst);
        Assert.Equal(0u, subOnBtn.Commands[0].Src);
        Assert.Equal(0u, subOnBtn.Commands[1].Src & 0xFFu);

        // MovieObject 1 applies GPR[1] subtitle state and executes PlayPL_PM(1, GPR[0]).
        Assert.Equal(2, validation.MovieObjectCommands.Count);
        var mobj1 = validation.MovieObjectCommands[1];
        Assert.Equal(["CMP_EQ", "SET_STREAM", "CMP_NE", "SET_STREAM", "PLAY_PL_PM", "JUMP_TITLE"], mobj1.Select(c => c.Kind).ToArray());
        Assert.Equal(1u, mobj1[4].Dst); // playlist 1
        Assert.Equal(0u, mobj1[4].Src); // GPR[0]
        Assert.False(mobj1[4].Imm2);    // register operand
    }

    [Fact]
    public async Task MultiPageMenu_48ChaptersWithoutSubtitles_ProducesSevenPagesAndNoSubtitleToggle()
    {
        var chapters = Enumerable.Range(0, 48)
            .Select(i => (i * 2.0, (i + 1) * 2.0, $"Chapter {i + 1}"))
            .ToList();

        var options = new BdmvAuthoringOptions
        {
            CustomFfmpegPath = FakeFfmpegExe(),
            VolumeLabel = "SCENES48_NOSUB",
            CreateMenu = true,
            MenuScenes = true,
            UseSourceChapters = true,
            ChapterIntervalSeconds = 0,
        };

        string root = Path.Combine(_dir, "bd48_nosub");
        var service = new BdmvAuthoringService { ToolRunner = new ChapterFakeFfmpeg(frames: 24 * 100, chapters) };
        var result = await service.AuthorAsync([MakeMovie()], root, options);
        Assert.True(result.Success, result.ErrorMessage);

        var validation = BdmvStructuralValidator.Validate(ReadTree(root), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));

        var ics = validation.IgCompositions["00000"];
        Assert.Equal(7, ics.Pages.Count); // Page 0 + 6 scene pages
        Assert.Equal(2, ics.Pages[0].Bogs.Count); // PLAY FILM + SCENES only
        Assert.Equal(BdmvIgMenuEncoder.PlayButtonId, ics.Pages[0].DefaultSelectedButtonId);

        var mobj1 = validation.MovieObjectCommands[1];
        Assert.Equal(["SET_STREAM", "PLAY_PL_PM", "JUMP_TITLE"], mobj1.Select(c => c.Kind).ToArray());
    }

    [Fact]
    public async Task MultiPageMenu_SingleChapter_OmitsScenesButtonAndScenePages()
    {
        var options = new BdmvAuthoringOptions
        {
            CustomFfmpegPath = FakeFfmpegExe(),
            VolumeLabel = "ONECHAP",
            CreateMenu = true,
            MenuScenes = true,
            ChapterIntervalSeconds = 0,
        };

        string root = Path.Combine(_dir, "bd_onechap");
        var service = new BdmvAuthoringService { ToolRunner = new ChapterFakeFfmpeg(frames: 24 * 6, []) };
        var result = await service.AuthorAsync([MakeMovie()], root, options);
        Assert.True(result.Success, result.ErrorMessage);

        var validation = BdmvStructuralValidator.Validate(ReadTree(root), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        var ics = validation.IgCompositions["00000"];
        Assert.Single(ics.Pages);
        Assert.Single(ics.Pages[0].Bogs); // PLAY FILM only
        Assert.DoesNotContain(ics.Pages[0].Bogs.SelectMany(b => b.Buttons), b => b.Id == BdmvIgMenuEncoder.ScenesButtonId);
    }

    [Theory]
    [InlineData(5, 1)]  // 4 in col 0 + 1 in col 1 (uneven 2-column grid)
    [InlineData(11, 2)] // 8 on page 1 + 3 on page 2 (partial 1-column page)
    public void MultiPageMenu_PartialPages_HaveClosedValidNeighborLinks(int chapterCount, int expectedScenePages)
    {
        var scenes = Enumerable.Range(0, chapterCount)
            .Select(i => new BdmvMenuScene(i, $"Chapter {i + 1}"))
            .ToList();

        var sets = BdmvIgMenuEncoder.BuildMultiPageMenuDisplaySets(
            BdmvVideoFormat.Hd1080p, BdmvFrameRate.Fps23976, scenes, hasSubtitles: true,
            pts90k: 90_000, dts90k: 81_000, out var budget);

        Assert.Single(sets);
        Assert.Equal(expectedScenePages, budget.ScenePageCount);
        Assert.Equal(expectedScenePages + 2, budget.PageCount);

        // Mux into a full clip and validate every neighbor link, BOG, and ODS dimension independently.
        var streams = new BdmvClipStreams(
            BdmvClipStreams.PrimaryVideoPid, BdmvClipStreams.PrimaryAudioPid, 3, BdmvAudioCodec.Ac3, "eng",
            Array.Empty<(ushort, string)>(), BdmvClipStreams.ProgramMapPid, BdmvVideoFormat.Hd1080p, BdmvFrameRate.Fps23976,
            BdmvClipStreams.PrimaryInteractiveGraphicsPid, "eng");
        using var tsIn = new MemoryStream(SyntheticTransportStream.Create(48));
        using var m2ts = new MemoryStream();
        var facts = BdavTsMuxer.Mux(tsIn, m2ts, streams, Array.Empty<IReadOnlyList<PgsDisplaySet>>(), BdmvFrameRate.Fps23976, sets);
        byte[] m2tsBytes = m2ts.ToArray();

        // Build minimal 1-title + menu tree for full structural validator pass.
        var movieStreams = streams with { InteractiveGraphicsPid = null };
        using var movieIn = new MemoryStream(SyntheticTransportStream.Create(24 * 30));
        using var movieOut = new MemoryStream();
        var movieFacts = BdavTsMuxer.Mux(movieIn, movieOut, movieStreams, Array.Empty<IReadOnlyList<PgsDisplaySet>>(), BdmvFrameRate.Fps23976);
        var marks = Enumerable.Range(0, chapterCount).Select(i => movieFacts.StartPts45k + i * 2L * BdmvBinaryWriters.Clock45k).ToList();

        var tree = BuildMinimalTree(
            m2tsBytes, streams, facts,
            movieOut.ToArray(), movieStreams, movieFacts,
            marks);

        var validation = BdmvStructuralValidator.Validate(tree, avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
    }

    [Fact]
    public async Task MultiPageMenu_720p_FitsEveryButtonInside1280x720()
    {
        var chapters = Enumerable.Range(0, 16)
            .Select(i => (i * 2.0, (i + 1) * 2.0, $"Part {i + 1}"))
            .ToList();

        var options = new BdmvAuthoringOptions
        {
            CustomFfmpegPath = FakeFfmpegExe(),
            VolumeLabel = "HD720_MENU",
            VideoFormat = BdmvVideoFormat.Hd720p,
            FrameRate = BdmvFrameRate.Fps23976,
            CreateMenu = true,
            MenuScenes = true,
            UseSourceChapters = true,
            ChapterIntervalSeconds = 0,
        };
        options.Subtitles.Add(new BdmvSubtitleSpec(MakeSup("sub720.sup"), "eng"));

        string root = Path.Combine(_dir, "bd720");
        var service = new BdmvAuthoringService { ToolRunner = new ChapterFakeFfmpeg(frames: 24 * 40, chapters) };
        var result = await service.AuthorAsync([MakeMovie("m720.mkv")], root, options);
        Assert.True(result.Success, result.ErrorMessage);

        var validation = BdmvStructuralValidator.Validate(ReadTree(root), avchd: false);
        Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
        var ics = validation.IgCompositions["00000"];
        Assert.Equal(1280, ics.VideoWidth);
        Assert.Equal(720, ics.VideoHeight);
        Assert.Equal(4, ics.Pages.Count); // Page 0 + 2 scene pages + Page 3 (Subtitles On)
    }

    [Fact]
    public void MultiPageMenu_EnforcesDecodedCodedAndIcsBudgets()
    {
        var scenes = Enumerable.Range(0, 16).Select(i => new BdmvMenuScene(i, $"Chapter {i + 1}")).ToList();

        // Real Blu-ray decoded object buffer overflow (200 chapters > 16 MiB) is caught upfront before rendering.
        var hugeScenes = Enumerable.Range(0, 200).Select(i => new BdmvMenuScene(i, $"Chapter {i + 1}")).ToList();
        var exHuge = Assert.Throws<InvalidDataException>(() =>
            BdmvIgMenuEncoder.BuildMultiPageMenuDisplaySets(BdmvVideoFormat.Hd1080p, BdmvFrameRate.Fps23976, hugeScenes, hasSubtitles: true, 90_000, 81_000));
        Assert.Contains("decoded bitmap budget", exHuge.Message, StringComparison.OrdinalIgnoreCase);

        // Tight coded-data budget limit triggers coded buffer refusal.
        var exCoded = Assert.Throws<InvalidDataException>(() =>
            BdmvIgMenuEncoder.BuildMultiPageMenuDisplaySets(
                BdmvVideoFormat.Hd1080p, BdmvFrameRate.Fps23976, scenes, hasSubtitles: false, 90_000, 81_000,
                new BdmvIgBudgetLimits(MaxCodedBytes: 4096)));
        Assert.Contains("coded data buffer budget", exCoded.Message, StringComparison.OrdinalIgnoreCase);

        // Tight ICS budget limit triggers ICS segment refusal.
        var exIcs = Assert.Throws<InvalidDataException>(() =>
            BdmvIgMenuEncoder.BuildMultiPageMenuDisplaySets(
                BdmvVideoFormat.Hd1080p, BdmvFrameRate.Fps23976, scenes, hasSubtitles: false, 90_000, 81_000,
                new BdmvIgBudgetLimits(MaxIcsBytes: 128)));
        Assert.Contains("composition segment", exIcs.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validator_RejectsBrokenNeighborLink_BadSetButtonPageTarget_AndInvalidPlayPlPm()
    {
        var chapters = Enumerable.Range(0, 10)
            .Select(i => (i * 2.0, (i + 1) * 2.0, $"Chapter {i + 1}"))
            .ToList();

        var options = new BdmvAuthoringOptions
        {
            CustomFfmpegPath = FakeFfmpegExe(),
            VolumeLabel = "NEG_TEST",
            CreateMenu = true,
            MenuScenes = true,
            UseSourceChapters = true,
            ChapterIntervalSeconds = 0,
        };
        string root = Path.Combine(_dir, "bd_neg");
        var service = new BdmvAuthoringService { ToolRunner = new ChapterFakeFfmpeg(frames: 24 * 30, chapters) };
        var result = await service.AuthorAsync([MakeMovie("neg.mkv")], root, options);
        Assert.True(result.Success, result.ErrorMessage);
        var cleanTree = ReadTree(root);
        Assert.Empty(BdmvStructuralValidator.Validate(cleanTree, avchd: false).Errors);

        // 1) Corrupt PlayPL_PM in MovieObject 1 to reference missing playlist 9.
        var badMobj = cleanTree.ToDictionary(kv => kv.Key, kv => (byte[])kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        byte[] mobj = badMobj["BDMV/MovieObject.bdmv"];
        int playPmIdx = mobj.AsSpan().IndexOf(new byte[] { 0x42, 0x82, 0x00, 0x00 });
        Assert.True(playPmIdx > 0);
        mobj[playPmIdx + 7] = 9;
        badMobj["BDMV/BACKUP/MovieObject.bdmv"] = (byte[])mobj.Clone();
        var mobjErrors = BdmvStructuralValidator.Validate(badMobj, avchd: false).Errors;
        Assert.Contains(mobjErrors, e => e.Contains("plays playlist (00009)", StringComparison.Ordinal));

        // 2) Corrupt SetButtonPage command inside 00000.m2ts ICS to point to missing page 99.
        var badPage = cleanTree.ToDictionary(kv => kv.Key, kv => (byte[])kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        byte[] m2ts = badPage["BDMV/STREAM/00000.m2ts"];
        byte[] targetCmd = BdmvBinaryWriters.SetButtonPageCommand(BdmvIgMenuEncoder.FirstSceneButtonId, 1, skipEffects: true);
        int cmdAt = m2ts.AsSpan().IndexOf(targetCmd);
        Assert.True(cmdAt > 0);
        m2ts[cmdAt + 11] = 99; // page_id = 99
        var pageErrors = BdmvStructuralValidator.Validate(badPage, avchd: false).Errors;
        Assert.Contains(pageErrors, e => e.Contains("missing page 99", StringComparison.Ordinal));

        // 3) Corrupt a chapter button's Move(GPR[0], 9) to mark 99 (out of range for 10-mark playlist 00001).
        var badMark = cleanTree.ToDictionary(kv => kv.Key, kv => (byte[])kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        byte[] m2tsMark = badMark["BDMV/STREAM/00000.m2ts"];
        byte[] moveMark9 = BdmvBinaryWriters.MoveCommand(0, 9);
        int moveAt = m2tsMark.AsSpan().IndexOf(moveMark9);
        Assert.True(moveAt > 0);
        m2tsMark[moveAt + 11] = 99;
        var markErrors = BdmvStructuralValidator.Validate(badMark, avchd: false).Errors;
        Assert.Contains(markErrors, e => e.Contains("selects mark 99", StringComparison.Ordinal));

        // 4) Corrupt Page 0 button 1's lower neighbor link (2 -> 777) inside the ICS segment.
        var badNeighbor = cleanTree.ToDictionary(kv => kv.Key, kv => (byte[])kv.Value.Clone(), StringComparer.OrdinalIgnoreCase);
        byte[] m2tsNeighbor = badNeighbor["BDMV/STREAM/00000.m2ts"];
        // Button 1 neighbor tuple on Page 0 (PLAY FILM + SCENES): upper=2, lower=2, left=1, right=1.
        byte[] neighborTuple = [0x00, 0x02, 0x00, 0x02, 0x00, 0x01, 0x00, 0x01];
        int neighborAt = m2tsNeighbor.AsSpan().IndexOf(neighborTuple);
        Assert.True(neighborAt > 0);
        m2tsNeighbor[neighborAt + 2] = 0x03;
        m2tsNeighbor[neighborAt + 3] = 0x09; // 777
        var neighborErrors = BdmvStructuralValidator.Validate(badNeighbor, avchd: false).Errors;
        Assert.Contains(neighborErrors, e => e.Contains("lower link 777", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateOptions_RejectsMenuScenesWithoutCreateMenu()
    {
        var opts = new BdmvAuthoringOptions { CreateMenu = false, MenuScenes = true };
        string? error = BdmvAuthoringService.ValidateOptions(opts);
        Assert.NotNull(error);
        Assert.Contains("CreateMenu", error, StringComparison.Ordinal);
    }

    private static Dictionary<string, byte[]> BuildMinimalTree(
        byte[] menuM2ts, BdmvClipStreams menuStreams, BdmvStreamFacts menuFacts,
        byte[] movieM2ts, BdmvClipStreams movieStreams, BdmvStreamFacts movieFacts,
        IReadOnlyList<long> movieMarks45k)
    {
        byte[] index = BdmvBinaryWriters.WriteIndex(BdmvDiscTarget.BluRay, menuStreams.VideoFormat, menuStreams.FrameRate, 1, hasTopMenu: true);
        byte[] mobj = BdmvBinaryWriters.WriteMovieObject(BdmvDiscTarget.BluRay,
        [
            [
                BdmvBinaryWriters.SetStreamCommand(audioStream: 1, igStream: 1),
                BdmvBinaryWriters.PlayPlaylistCommand(0),
                BdmvBinaryWriters.GotoCommand(1),
            ],
            [
                BdmvBinaryWriters.CompareCommand(HdmvCompareOp.Equal, 1, 1),
                BdmvBinaryWriters.SetStreamCommand(audioStream: 1, pgStream: 1, pgDisplay: true),
                BdmvBinaryWriters.CompareCommand(HdmvCompareOp.NotEqual, 1, 1),
                BdmvBinaryWriters.SetStreamCommand(audioStream: 1, pgStream: 1, pgDisplay: false),
                BdmvBinaryWriters.PlayPlaylistMarkCommand(1, 0),
                BdmvBinaryWriters.JumpTitleCommand(0),
            ],
        ]);
        byte[] clpi0 = BdmvBinaryWriters.WriteClipInfo(BdmvDiscTarget.BluRay, menuStreams, menuFacts);
        byte[] mpls0 = BdmvBinaryWriters.WritePlaylist(BdmvDiscTarget.BluRay, "00000", menuFacts.StartPts45k, menuFacts.EndPts45k, menuStreams, 0, stillMode: 2);
        byte[] clpi1 = BdmvBinaryWriters.WriteClipInfo(BdmvDiscTarget.BluRay, movieStreams, movieFacts);
        byte[] mpls1 = BdmvBinaryWriters.WritePlaylist(BdmvDiscTarget.BluRay, "00001", movieFacts.StartPts45k, movieFacts.EndPts45k, movieStreams, 0, movieMarks45k);
        byte[] id = BdmvBinaryWriters.WriteDiscId(BdmvDiscTarget.BluRay, "minimal");

        return new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["BDMV/index.bdmv"] = index,
            ["BDMV/BACKUP/index.bdmv"] = index,
            ["BDMV/MovieObject.bdmv"] = mobj,
            ["BDMV/BACKUP/MovieObject.bdmv"] = mobj,
            ["BDMV/CLIPINF/00000.clpi"] = clpi0,
            ["BDMV/BACKUP/CLIPINF/00000.clpi"] = clpi0,
            ["BDMV/PLAYLIST/00000.mpls"] = mpls0,
            ["BDMV/BACKUP/PLAYLIST/00000.mpls"] = mpls0,
            ["BDMV/STREAM/00000.m2ts"] = menuM2ts,
            ["BDMV/CLIPINF/00001.clpi"] = clpi1,
            ["BDMV/BACKUP/CLIPINF/00001.clpi"] = clpi1,
            ["BDMV/PLAYLIST/00001.mpls"] = mpls1,
            ["BDMV/BACKUP/PLAYLIST/00001.mpls"] = mpls1,
            ["BDMV/STREAM/00001.m2ts"] = movieM2ts,
            ["CERTIFICATE/id.bdmv"] = id,
            ["CERTIFICATE/BACKUP/id.bdmv"] = id,
        };
    }
}
