using System.Collections.ObjectModel;
using System.IO;
using CdBurner.App.Mvvm;
using CdBurner.Core.Abstractions;
using CdBurner.Core.BluRayVideo;
using CdBurner.Core.Burning;
using CdBurner.Core.Compilation;
using CdBurner.Core.DvdVideo;
using CdBurner.Core.Primitives;
using CdBurner.Core.Subtitles;
using CdBurner.Core.Utilities;
using CdBurner.Hardware.Scsi;
using CdBurner.Hardware.Simulation;

namespace CdBurner.App.ViewModels;

/// <summary>A value paired with the label shown in a ComboBox of the Blu-ray Video mode.</summary>
public sealed record BdmvChoice<T>(T Value, string Label);

/// <summary>
/// The "Blu-ray Video (BDMV)" mode of the DVD-Video screen: the same movie list is encoded as H.264 and AC-3 or LPCM,
/// muxed to a BDMV (or AVCHD) tree, packed on a UDF 2.50 image, and optionally burned and verified on disc.
/// </summary>
public partial class DvdVideoViewModel
{
    /// <summary>Name of the DVD-Video mode.</summary>
    public const string DvdVideoModeName = "DVD-Video";

    /// <summary>Name of the Blu-ray Video mode.</summary>
    public const string BluRayModeName = "Blu-ray Video (BDMV)";

    /// <summary>Single-layer BD-R (25 GB) capacity in bytes.</summary>
    public const long Bdr25CapacityBytes = BdmvAuthoringService.BdrSingleLayerBytes;

    /// <summary>Dual-layer BD-R DL (50 GB) capacity in bytes.</summary>
    public const long Bdr50CapacityBytes = (long)OpticalConstants.BdR50Sectors * OpticalConstants.DataSectorSize;

    /// <summary>Single-layer DVD-5 capacity in bytes for AVCHD.</summary>
    public const long AvchdDvd5CapacityBytes = BdmvAuthoringService.Dvd5Bytes;

    /// <summary>Dual-layer DVD+R DL capacity in bytes for AVCHD.</summary>
    public const long AvchdDvd9CapacityBytes = (long)OpticalConstants.DvdPlusR9Sectors * OpticalConstants.DataSectorSize;

    /// <summary>Said wherever the mode reports a result: what was checked, and what was not.</summary>
    public const string BdmvVerificationNote =
        "Checked against the Blu-ray file-format rules only. This has not been played on a Blu-ray player, so player compatibility is not claimed.";

    private string _selectedAuthoringMode = DvdVideoModeName;
    private BdmvDiscTarget _bdmvTarget = BdmvDiscTarget.BluRay;
    private bool _bdmvDualLayer;
    private BdmvVideoFormat _bdmvVideoFormat = BdmvVideoFormat.Hd1080p;
    private BdmvAudioCodec _bdmvAudioCodec = BdmvAudioCodec.Ac3;
    private int _bdmvAudioChannels = 2;
    private int _bdmvVideoBitrateKbps = 15000;
    private bool _bdmvFitToDisc = true;
    private bool _bdmvUseSourceChapters = true;
    private bool _bdmvImportEmbeddedSubtitles = true;
    private bool _bdmvCreateMenu = true;
    private bool _bdmvMenuScenes;
    private string _bdmvMenuTitle = string.Empty;
    private string _bdmvMenuSubtitle = string.Empty;
    private string _bdmvMenuBackgroundPath = string.Empty;

    private readonly Dictionary<string, double> _bdmvProbedSeconds = new(StringComparer.OrdinalIgnoreCase);
    private int _bdmvProbeGeneration;
    private BdmvBitratePlan? _bdmvFitPlan;
    private TimeSpan? _bdmvTotalDuration;
    private string _bdmvFitSummaryText = string.Empty;
    private CapacityStatus _bdmvFitStatus = CapacityStatus.FitsComfortably;
    private bool _isBdmvTooLongForDisc;

    /// <summary>The modes of this screen.</summary>
    public IReadOnlyList<string> AuthoringModes { get; } = [DvdVideoModeName, BluRayModeName];

    /// <summary>The chosen mode: <see cref="DvdVideoModeName"/> or <see cref="BluRayModeName"/>.</summary>
    public string SelectedAuthoringMode
    {
        get => _selectedAuthoringMode;
        set
        {
            string mode = value == BluRayModeName ? BluRayModeName : DvdVideoModeName;
            if (SetProperty(ref _selectedAuthoringMode, mode))
            {
                OnPropertyChanged(nameof(IsBluRayMode));
                OnPropertyChanged(nameof(IsDvdMode));
                OnPropertyChanged(nameof(BdmvSourceSummary));
                BuildBdmvImageCommand?.RaiseCanExecuteChanged();
                BurnBdmvDiscCommand?.RaiseCanExecuteChanged();
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>True while the Blu-ray Video mode is chosen.</summary>
    public bool IsBluRayMode => _selectedAuthoringMode == BluRayModeName;

    /// <summary>True while the DVD-Video mode is chosen (the DVD options are shown only then).</summary>
    public bool IsDvdMode => !IsBluRayMode;

    /// <summary>Disc types the mode can author for.</summary>
    public IReadOnlyList<BdmvChoice<BdmvDiscTarget>> AvailableBdmvTargets { get; } =
    [
        new(BdmvDiscTarget.BluRay, "Blu-ray disc (BD-R / BD-RE)"),
        new(BdmvDiscTarget.Avchd, "AVCHD on DVD (DVD-R / DVD+R DL)"),
    ];

    /// <summary>Disc capacities available for the selected <see cref="BdmvTarget"/>.</summary>
    public IReadOnlyList<BdmvChoice<bool>> AvailableBdmvCapacities => _bdmvTarget == BdmvDiscTarget.Avchd
        ? [
            new(false, "DVD-5 4.7 GB (Single-layer)"),
            new(true, "DVD+R DL 8.5 GB (Dual-layer)"),
        ]
        : [
            new(false, "BD-R 25 GB (Single-layer)"),
            new(true, "BD-R DL 50 GB (Dual-layer)"),
        ];

    /// <summary>Picture formats.</summary>
    public IReadOnlyList<BdmvChoice<BdmvVideoFormat>> AvailableBdmvVideoFormats { get; } =
    [
        new(BdmvVideoFormat.Hd1080p, "1080p 23.976"),
        new(BdmvVideoFormat.Hd1080i, "1080i 25"),
        new(BdmvVideoFormat.Hd720p, "720p 23.976"),
    ];

    /// <summary>Audio encodings.</summary>
    public IReadOnlyList<BdmvChoice<BdmvAudioCodec>> AvailableBdmvAudioCodecs { get; } =
    [
        new(BdmvAudioCodec.Ac3, "Dolby Digital (AC-3)"),
        new(BdmvAudioCodec.Lpcm, "LPCM stereo"),
    ];

    /// <summary>Audio channel layouts supported for Blu-ray Video.</summary>
    public IReadOnlyList<BdmvChoice<int>> AvailableBdmvAudioChannels { get; } =
    [
        new(2, "Stereo (2.0)"),
        new(6, "Surround 5.1 (AC-3 640 kbit/s)"),
    ];

    /// <summary>Disc type of the tree to author.</summary>
    public BdmvDiscTarget BdmvTarget
    {
        get => _bdmvTarget;
        set
        {
            if (SetProperty(ref _bdmvTarget, value))
            {
                if (value == BdmvDiscTarget.Avchd && _bdmvVideoFormat == BdmvVideoFormat.Hd1080p)
                {
                    // AVCHD on DVD is normally interlaced HD; the user can still choose another format.
                    BdmvVideoFormat = BdmvVideoFormat.Hd1080i;
                }
                OnPropertyChanged(nameof(AvailableBdmvCapacities));
                OnPropertyChanged(nameof(BdmvDualLayer));
                OnPropertyChanged(nameof(BdmvDiscCapacityBytes));
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>Whether to target a dual-layer disc (BD-R DL 50 GB or DVD+R DL 8.5 GB) instead of single-layer.</summary>
    public bool BdmvDualLayer
    {
        get => _bdmvDualLayer;
        set
        {
            if (SetProperty(ref _bdmvDualLayer, value))
            {
                OnPropertyChanged(nameof(BdmvDiscCapacityBytes));
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>Target disc capacity in bytes for the selected <see cref="BdmvTarget"/> and <see cref="BdmvDualLayer"/>.</summary>
    public long BdmvDiscCapacityBytes => _bdmvTarget == BdmvDiscTarget.Avchd
        ? (_bdmvDualLayer ? AvchdDvd9CapacityBytes : AvchdDvd5CapacityBytes)
        : (_bdmvDualLayer ? Bdr50CapacityBytes : Bdr25CapacityBytes);

    /// <summary>Picture format.</summary>
    public BdmvVideoFormat BdmvVideoFormat
    {
        get => _bdmvVideoFormat;
        set => SetProperty(ref _bdmvVideoFormat, value);
    }

    /// <summary>Audio encoding.</summary>
    public BdmvAudioCodec BdmvAudioCodec
    {
        get => _bdmvAudioCodec;
        set
        {
            if (SetProperty(ref _bdmvAudioCodec, value))
            {
                OnPropertyChanged(nameof(CanSelectBdmvSurround));
                if (value == BdmvAudioCodec.Lpcm && _bdmvAudioChannels != 2)
                {
                    BdmvAudioChannels = 2;
                }
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>Audio channel count (2 for stereo or LPCM, 6 for 5.1 AC-3).</summary>
    public int BdmvAudioChannels
    {
        get => _bdmvAudioChannels;
        set
        {
            int normalized = _bdmvAudioCodec == BdmvAudioCodec.Lpcm ? 2 : (value == 6 ? 6 : 2);
            if (SetProperty(ref _bdmvAudioChannels, normalized))
            {
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>True when AC-3 is selected and 5.1 surround channels can be chosen.</summary>
    public bool CanSelectBdmvSurround => _bdmvAudioCodec == BdmvAudioCodec.Ac3;

    /// <summary>Average video bitrate in kbit/s (used when <see cref="BdmvFitToDisc"/> is off).</summary>
    public int BdmvVideoBitrateKbps
    {
        get => _bdmvVideoBitrateKbps;
        set => SetProperty(ref _bdmvVideoBitrateKbps, Math.Clamp(value, 1000, 35000));
    }

    /// <summary>Plan average and peak H.264 video bitrates automatically to fit the disc capacity.</summary>
    public bool BdmvFitToDisc
    {
        get => _bdmvFitToDisc;
        set
        {
            if (SetProperty(ref _bdmvFitToDisc, value))
            {
                OnPropertyChanged(nameof(IsManualBdmvBitrateEnabled));
                RefreshBdmvFitPlan();
                BurnBdmvDiscCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>True when manual bitrate entry is active.</summary>
    public bool IsManualBdmvBitrateEnabled => !_bdmvFitToDisc;

    /// <summary>Finishes once Blu-ray movie durations have been read and the live fit readout has been updated.</summary>
    public Task BdmvFitEstimateTask { get; private set; } = Task.CompletedTask;

    /// <summary>Latest planned bitrate and fill estimate when <see cref="BdmvFitToDisc"/> is enabled and durations are known.</summary>
    public BdmvBitratePlan? BdmvFitPlan
    {
        get => _bdmvFitPlan;
        private set => SetProperty(ref _bdmvFitPlan, value);
    }

    /// <summary>Total running time of the movies in <see cref="SourceMediaFiles"/> when probed for Blu-ray fit-to-disc.</summary>
    public TimeSpan? BdmvTotalDuration
    {
        get => _bdmvTotalDuration;
        private set => SetProperty(ref _bdmvTotalDuration, value);
    }

    /// <summary>Live duration, planned bitrate, and estimated disc fill readout when <see cref="BdmvFitToDisc"/> is enabled.</summary>
    public string BdmvFitSummaryText
    {
        get => _bdmvFitSummaryText;
        private set => SetProperty(ref _bdmvFitSummaryText, value);
    }

    /// <summary>Status color for <see cref="BdmvFitSummaryText"/>.</summary>
    public CapacityStatus BdmvFitStatus
    {
        get => _bdmvFitStatus;
        private set => SetProperty(ref _bdmvFitStatus, value);
    }

    /// <summary>True when <see cref="BdmvFitToDisc"/> is enabled and the estimated output exceeds the selected disc capacity.</summary>
    public bool IsBdmvTooLongForDisc
    {
        get => _isBdmvTooLongForDisc;
        private set
        {
            if (SetProperty(ref _isBdmvTooLongForDisc, value))
            {
                BurnBdmvDiscCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>Import chapter timestamps from the source movie container instead of fixed intervals.</summary>
    public bool BdmvUseSourceChapters
    {
        get => _bdmvUseSourceChapters;
        set => SetProperty(ref _bdmvUseSourceChapters, value);
    }

    /// <summary>Automatically pass through embedded PGS subtitle streams discovered in source containers.</summary>
    public bool BdmvImportEmbeddedSubtitles
    {
        get => _bdmvImportEmbeddedSubtitles;
        set => SetProperty(ref _bdmvImportEmbeddedSubtitles, value);
    }

    /// <summary>Create an HDMV Interactive Graphics Top Menu clip (<c>00000</c>).</summary>
    public bool BdmvCreateMenu
    {
        get => _bdmvCreateMenu;
        set
        {
            if (SetProperty(ref _bdmvCreateMenu, value))
            {
                RefreshBdmvFitPlan();
            }
        }
    }

    /// <summary>Include paginated Scene Selection chapter pages and a Subtitles Off/On toggle when <see cref="BdmvCreateMenu"/> is true.</summary>
    public bool BdmvMenuScenes
    {
        get => _bdmvMenuScenes;
        set => SetProperty(ref _bdmvMenuScenes, value);
    }

    /// <summary>Custom title text on the Top Menu backdrop (blank uses a cleaned movie title).</summary>
    public string BdmvMenuTitle
    {
        get => _bdmvMenuTitle;
        set => SetProperty(ref _bdmvMenuTitle, value ?? string.Empty);
    }

    /// <summary>Optional subtitle line beneath <see cref="BdmvMenuTitle"/> on the Top Menu backdrop.</summary>
    public string BdmvMenuSubtitle
    {
        get => _bdmvMenuSubtitle;
        set => SetProperty(ref _bdmvMenuSubtitle, value ?? string.Empty);
    }

    /// <summary>Optional custom background image (PNG/JPG) for the Top Menu backdrop.</summary>
    public string BdmvMenuBackgroundPath
    {
        get => _bdmvMenuBackgroundPath;
        set => SetProperty(ref _bdmvMenuBackgroundPath, value ?? string.Empty);
    }

    /// <summary>Subtitle files (.srt or .sup) turned into PGS tracks, in order.</summary>
    public ObservableCollection<string> BdmvSubtitleFiles { get; } = new();

    /// <summary>One line about the movies chosen for the Blu-ray Video mode.</summary>
    public string BdmvSourceSummary => SourceMediaFiles.Count == 0
        ? "No movies chosen yet. Add movie files; each becomes one title."
        : $"{SourceMediaFiles.Count} movie(s) will become {SourceMediaFiles.Count} title(s).";

    /// <summary>Replaces FFmpeg in tests.</summary>
    public IExternalToolRunner? BdmvToolRunner { get; set; }

    /// <summary>Replaces speech recognition in tests.</summary>
    public CdBurner.Core.DvdVideo.DvdSubtitleSourceResolver.SubtitleGenerator? BdmvSubtitleGenerator { get; set; }

    /// <summary>Asks for a .srt or .sup file and adds it as a subtitle track.</summary>
    public RelayCommand AddBdmvSubtitleCommand { get; private set; } = null!;

    /// <summary>Removes the subtitle track given as parameter.</summary>
    public RelayCommand RemoveBdmvSubtitleCommand { get; private set; } = null!;

    /// <summary>Chooses a custom background image for the Top Menu.</summary>
    public RelayCommand BrowseBdmvMenuBackgroundCommand { get; private set; } = null!;

    /// <summary>Clears the custom Top Menu background image path.</summary>
    public RelayCommand ClearBdmvMenuBackgroundCommand { get; private set; } = null!;

    /// <summary>Authors the movies and builds the UDF 2.50 image (asks for the file name when no path is given).</summary>
    public AsyncRelayCommand BuildBdmvImageCommand { get; private set; } = null!;

    /// <summary>Authors the movies, builds a UDF 2.50 image, burns it to the target drive, and verifies the disc.</summary>
    public AsyncRelayCommand BurnBdmvDiscCommand { get; private set; } = null!;

    private void InitializeBdmvMode()
    {
        SourceMediaFiles.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(BdmvSourceSummary));
            BuildBdmvImageCommand?.RaiseCanExecuteChanged();
            BurnBdmvDiscCommand?.RaiseCanExecuteChanged();
            RefreshBdmvFitPlan();
        };
        BdmvSubtitleFiles.CollectionChanged += (_, _) =>
        {
            RemoveBdmvSubtitleCommand?.RaiseCanExecuteChanged();
            RefreshBdmvFitPlan();
        };
        AddBdmvSubtitleCommand = new RelayCommand(_ => PickBdmvSubtitle(), _ => !IsBusy);
        RemoveBdmvSubtitleCommand = new RelayCommand(p => { if (p is string s) BdmvSubtitleFiles.Remove(s); }, _ => !IsBusy);
        BrowseBdmvMenuBackgroundCommand = new RelayCommand(_ => PickBdmvMenuBackground(), _ => !IsBusy);
        ClearBdmvMenuBackgroundCommand = new RelayCommand(_ => BdmvMenuBackgroundPath = string.Empty, _ => !IsBusy);
        BuildBdmvImageCommand = new AsyncRelayCommand(async param =>
        {
            string? path = param as string;
            if (string.IsNullOrWhiteSpace(path) && System.Windows.Application.Current?.MainWindow?.IsLoaded == true)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Build Blu-ray Video Image",
                    Filter = "UDF 2.50 disc image (*.iso)|*.iso|All Files (*.*)|*.*",
                    FileName = $"{(string.IsNullOrWhiteSpace(VolumeLabel) ? "BDMV_DISC" : VolumeLabel)}.iso"
                };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    return;
                }
                path = dlg.FileName;
            }
            await BuildBdmvImageAsync(path);
        }, _ => IsBluRayMode && !IsBusy && SourceMediaFiles.Count > 0);
        BurnBdmvDiscCommand = new AsyncRelayCommand(
            async param => await BurnBdmvDiscAsync(param),
            _ => IsBluRayMode && !IsBusy && SourceMediaFiles.Count > 0 && !(BdmvFitToDisc && IsBdmvTooLongForDisc));
    }

    private void PickBdmvSubtitle()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a subtitle file for the Blu-ray Video",
            Filter = "Subtitle files (*.srt;*.sup)|*.srt;*.sup|SubRip subtitles (*.srt)|*.srt|Blu-ray PGS subtitles (*.sup)|*.sup|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            AddBdmvSubtitleFile(dlg.FileName);
        }
    }

    private void PickBdmvMenuBackground()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a Top Menu background image",
            Filter = "Image files (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            BdmvMenuBackgroundPath = dlg.FileName;
        }
    }

    /// <summary>Adds a .srt or .sup file as a subtitle track (up to <see cref="BdmvAuthoringService.MaxSubtitleTracks"/>); false when it is not usable.</summary>
    public bool AddBdmvSubtitleFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusMessage = "The subtitle file was not found.";
            return false;
        }
        string full = Path.GetFullPath(path);
        if (BdmvSubtitleFiles.Count >= BdmvAuthoringService.MaxSubtitleTracks)
        {
            StatusMessage = $"At most {BdmvAuthoringService.MaxSubtitleTracks} subtitle tracks fit a Blu-ray Video title.";
            return false;
        }
        if (!BdmvSubtitleFiles.Contains(full, StringComparer.OrdinalIgnoreCase))
        {
            BdmvSubtitleFiles.Add(full);
        }
        return true;
    }

    /// <summary>
    /// Recomputes the live duration, planned video bitrate, and estimated disc fill readout for Blu-ray fit-to-disc
    /// from already-probed durations, then kicks off a background duration probe if any movie still needs probing.
    /// </summary>
    public void RefreshBdmvFitPlan()
    {
        if (!IsBluRayMode || !BdmvFitToDisc)
        {
            BdmvFitPlan = null;
            BdmvTotalDuration = null;
            BdmvFitStatus = CapacityStatus.FitsComfortably;
            IsBdmvTooLongForDisc = false;
            BdmvFitSummaryText = string.Empty;
            return;
        }

        if (SourceMediaFiles.Count == 0)
        {
            BdmvFitPlan = null;
            BdmvTotalDuration = null;
            BdmvFitStatus = CapacityStatus.FitsComfortably;
            IsBdmvTooLongForDisc = false;
            BdmvFitSummaryText = "Add movies to estimate duration, planned video bitrate, and disc fill.";
            return;
        }

        var movies = SourceMediaFiles.ToList();
        var missing = new List<string>();
        double totalSeconds = 0;
        bool unreadable = false;

        foreach (string movie in movies)
        {
            if (_bdmvProbedSeconds.TryGetValue(movie, out double sec))
            {
                if (sec <= 0)
                {
                    unreadable = true;
                }
                else
                {
                    totalSeconds += sec;
                }
            }
            else
            {
                missing.Add(movie);
            }
        }

        if (missing.Count > 0)
        {
            BdmvFitPlan = null;
            BdmvTotalDuration = null;
            BdmvFitStatus = CapacityStatus.FitsComfortably;
            IsBdmvTooLongForDisc = false;

            bool canProbe = DurationProbe != null || BdmvToolRunner != null || (UseFfmpegWhenAvailable && IsFfmpegAvailable);
            if (canProbe)
            {
                BdmvFitSummaryText = "Reading movie durations to calculate planned bitrate and disc fill...";
                StartReadingBdmvDurations(missing);
            }
            else
            {
                BdmvFitSummaryText = "Duration unavailable (FFmpeg not installed); bitrate will be planned during authoring.";
            }
            return;
        }

        if (unreadable || totalSeconds <= 0)
        {
            BdmvFitPlan = null;
            BdmvTotalDuration = null;
            BdmvFitStatus = CapacityStatus.FitsComfortably;
            IsBdmvTooLongForDisc = false;
            BdmvFitSummaryText = "Could not read movie duration; bitrate will be planned during authoring.";
            return;
        }

        TimeSpan duration = TimeSpan.FromSeconds(totalSeconds);
        BdmvAuthoringOptions options = CreateBdmvOptions();
        BdmvBitratePlan plan = BdmvDiscFit.Plan(duration, options);
        long capacity = BdmvAuthoringService.CapacityFor(options);
        double fillPct = capacity > 0 ? Math.Min(999.9, plan.EstimatedTotalBytes * 100.0 / capacity) : 0.0;
        bool exceeds = plan.EstimatedTotalBytes > capacity;
        bool near = !exceeds && plan.EstimatedTotalBytes > capacity * 0.95;

        BdmvTotalDuration = duration;
        BdmvFitPlan = plan;
        IsBdmvTooLongForDisc = exceeds;
        BdmvFitStatus = exceeds
            ? CapacityStatus.ExceedsMediaCapacity
            : (near ? CapacityStatus.NearCapacityWarning : CapacityStatus.FitsComfortably);

        string durationText = $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}";
        string targetLabel = BdmvTarget == BdmvDiscTarget.Avchd
            ? (BdmvDualLayer ? "DVD+R DL 8.5 GB" : "DVD-5 4.7 GB")
            : (BdmvDualLayer ? "BD-R DL 50 GB" : "BD-R 25 GB");
        string suffix = exceeds
            ? (BdmvTarget == BdmvDiscTarget.BluRay && !BdmvDualLayer
                ? " — exceeds BD-R 25 GB; switch to BD-R DL 50 GB or remove movies."
                : " — exceeds disc capacity; remove movies.")
            : string.Empty;

        BdmvFitSummaryText =
            $"Duration: {durationText}  |  Planned video: {plan.VideoBitrateKbps:N0} kbps avg / {plan.MaxVideoBitrateKbps:N0} kbps peak  |  " +
            $"Estimated fill: {plan.EstimatedTotalBytes / 1_000_000_000.0:F2} GB / {capacity / 1_000_000_000.0:F2} GB ({fillPct:F0}% of {targetLabel}){suffix}";
    }

    private void StartReadingBdmvDurations(List<string> missingMovies)
    {
        int generation = ++_bdmvProbeGeneration;
        BdmvFitEstimateTask = ReadBdmvDurationsAsync(generation, missingMovies);
    }

    private async Task ReadBdmvDurationsAsync(int generation, List<string> movies)
    {
        var found = new List<(string Movie, double Seconds)>(movies.Count);
        foreach (string movie in movies)
        {
            double seconds;
            try
            {
                seconds = await ProbeBdmvDurationSecondsAsync(movie, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Blu-ray duration probe failed for '{movie}': {ex.Message}");
                seconds = 0;
            }
            found.Add((movie, seconds));
        }

        foreach (var (movie, seconds) in found)
        {
            _bdmvProbedSeconds[movie] = seconds;
        }

        if (generation == _bdmvProbeGeneration && !IsBusy)
        {
            RefreshBdmvFitPlan();
        }
    }

    private async Task<double> ProbeBdmvDurationSecondsAsync(string movie, CancellationToken cancellationToken)
    {
        if (DurationProbe != null)
        {
            return await DurationProbe(movie, cancellationToken);
        }

        IExternalToolRunner? runner = BdmvToolRunner;
        string? ffmpeg = null;
        if (runner != null)
        {
            FfmpegLocator.IsFfmpegAvailable(out ffmpeg, string.IsNullOrWhiteSpace(CustomFfmpegPath) ? null : CustomFfmpegPath);
            if (string.IsNullOrEmpty(ffmpeg))
            {
                ffmpeg = string.IsNullOrWhiteSpace(CustomFfmpegPath) ? "ffmpeg" : CustomFfmpegPath;
            }
        }
        else if (UseFfmpegWhenAvailable)
        {
            FfmpegLocator.IsFfmpegAvailable(out ffmpeg, string.IsNullOrWhiteSpace(CustomFfmpegPath) ? null : CustomFfmpegPath);
            if (!string.IsNullOrEmpty(ffmpeg))
            {
                runner = new ProcessToolRunner();
            }
        }

        if (runner == null || string.IsNullOrEmpty(ffmpeg))
        {
            return 0;
        }

        BdmvSourceInfo info = await BdmvSourceProbe.ProbeAsync(runner, ffmpeg, movie, Path.GetTempPath(), cancellationToken);
        return info.Duration?.TotalSeconds ?? 0;
    }

    /// <summary>The authoring settings the screen currently stands for.</summary>
    public BdmvAuthoringOptions CreateBdmvOptions()
    {
        var options = new BdmvAuthoringOptions
        {
            Target = BdmvTarget,
            VolumeLabel = string.IsNullOrWhiteSpace(VolumeLabel) ? "BDMV_DISC" : VolumeLabel.Trim(),
            VideoFormat = BdmvVideoFormat,
            FrameRate = BdmvVideoFormat == BdmvVideoFormat.Hd1080i ? BdmvFrameRate.Fps25 : BdmvFrameRate.Fps23976,
            AudioCodec = BdmvAudioCodec,
            AudioChannels = BdmvAudioCodec == BdmvAudioCodec.Lpcm ? 2 : BdmvAudioChannels,
            VideoBitrateKbps = BdmvVideoBitrateKbps,
            MaxVideoBitrateKbps = Math.Max(BdmvVideoBitrateKbps, 25000),
            ChapterIntervalSeconds = ChapterIntervalMinutes * 60,
            UseSourceChapters = BdmvUseSourceChapters,
            FitToDisc = BdmvFitToDisc,
            ImportEmbeddedSubtitles = BdmvImportEmbeddedSubtitles,
            CreateMenu = BdmvCreateMenu,
            MenuScenes = BdmvCreateMenu && BdmvMenuScenes,
            MenuTitle = string.IsNullOrWhiteSpace(BdmvMenuTitle) ? null : BdmvMenuTitle.Trim(),
            MenuSubtitle = string.IsNullOrWhiteSpace(BdmvMenuSubtitle) ? null : BdmvMenuSubtitle.Trim(),
            MenuBackgroundImagePath = string.IsNullOrWhiteSpace(BdmvMenuBackgroundPath) ? null : BdmvMenuBackgroundPath.Trim(),
            CustomFfmpegPath = string.IsNullOrWhiteSpace(CustomFfmpegPath) ? null : CustomFfmpegPath,
            CapacityBytes = BdmvDiscCapacityBytes,
        };
        if (options.VolumeLabel.Length > 32)
        {
            options.VolumeLabel = options.VolumeLabel[..32];
        }
        foreach (string srt in BdmvSubtitleFiles)
        {
            options.Subtitles.Add(new BdmvSubtitleSpec(srt, "eng"));
        }
        if (GenerateSubtitles && options.Subtitles.Count < BdmvAuthoringService.MaxSubtitleTracks)
        {
            string language = SubtitleLanguage?.Length == 3 ? SubtitleLanguage.ToLowerInvariant() : "eng";
            options.Subtitles.Add(new BdmvSubtitleSpec(null, language, GenerateWithWhisper: true));
        }
        return options;
    }

    /// <summary>
    /// Authors the chosen movies as a Blu-ray Video (or AVCHD) tree in a temporary folder and packs it on a UDF 2.50
    /// image at <paramref name="outputPath"/>. Returns the image path, or an empty string when it failed (the status
    /// line says why).
    /// </summary>
    public async Task<string> BuildBdmvImageAsync(string? outputPath = null, CancellationToken cancellationToken = default)
    {
        if (SourceMediaFiles.Count == 0)
        {
            StatusMessage = "Add at least one movie file first.";
            return string.Empty;
        }
        var options = CreateBdmvOptions();
        string? problem = BdmvAuthoringService.ValidateOptions(options);
        if (problem != null)
        {
            StatusMessage = problem;
            return string.Empty;
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = Path.Combine(Path.GetTempPath(), $"{options.VolumeLabel}_{DateTime.Now:yyyyMMddHHmmss}.iso");
        }
        outputPath = Path.GetFullPath(outputPath);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeCts = cts;
        IsBusy = true;
        BurnProgress = 0;
        string staging = Path.Combine(Path.GetTempPath(), "IgnisDisc_BdmvUi_" + Guid.NewGuid().ToString("N"));
        try
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var service = new BdmvAuthoringService
            {
                ToolRunner = BdmvToolRunner ?? new ProcessToolRunner(),
                SubtitleGenerator = BdmvSubtitleGenerator,
            };
            var progress = new Progress<(double Percent, string Status)>(p =>
            {
                BurnProgress = p.Percent * 0.9;
                StatusMessage = p.Status;
            });
            var result = await service.AuthorAsync(SourceMediaFiles.ToList(), staging, options, progress, cts.Token);
            if (!result.Success)
            {
                StatusMessage = $"Blu-ray Video authoring failed: {result.ErrorMessage}";
                return string.Empty;
            }

            StatusMessage = "Packing the Blu-ray Video files on a UDF 2.50 image...";
            await BdmvAuthoringService.BuildImageAsync(staging, outputPath, options, null, cts.Token);
            BurnProgress = 100;
            LastBuiltIsoPath = outputPath;
            StatusMessage = $"Blu-ray Video image built: {Path.GetFileName(outputPath)}. {BdmvVerificationNote}";
            return outputPath;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Blu-ray Video image build cancelled.";
            return string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            StatusMessage = $"Error building the Blu-ray Video image: {ex.Message}";
            return string.Empty;
        }
        finally
        {
            _activeCts = null;
            IsBusy = false;
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Authors the chosen movies as BDMV/AVCHD, packs a temporary UDF 2.50 ISO, burns it to the target drive via
    /// <see cref="DataBurnService"/> (through <see cref="CdBurner.App.Views.BurnTargetDialog"/> in interactive sessions),
    /// and verifies the written sectors.
    /// </summary>
    public async Task<DataBurnResult> BurnBdmvDiscAsync(object? parameter = null, CancellationToken cancellationToken = default)
    {
        if (SourceMediaFiles.Count == 0)
        {
            StatusMessage = "Add at least one movie file first.";
            return DataBurnResult.Failed(StatusMessage);
        }

        await BdmvFitEstimateTask;
        var options = CreateBdmvOptions();
        string? problem = BdmvAuthoringService.ValidateOptions(options);
        if (problem != null)
        {
            StatusMessage = problem;
            return DataBurnResult.Failed(problem);
        }

        if (BdmvFitToDisc && IsBdmvTooLongForDisc)
        {
            StatusMessage = BdmvFitSummaryText;
            return DataBurnResult.Failed(StatusMessage);
        }

        IDiscRecorderBackend? targetRecorder = null;
        bool replaceAllowed = false;
        if (parameter is IDiscRecorderBackend rec)
        {
            targetRecorder = rec;
        }
        else if (parameter is string driveId && !string.IsNullOrWhiteSpace(driveId))
        {
            targetRecorder = AvailableRecorders.FirstOrDefault(r => string.Equals(r.UniqueId, driveId, StringComparison.OrdinalIgnoreCase))
                             ?? DeviceService.GetRecorders().FirstOrDefault(r => string.Equals(r.UniqueId, driveId, StringComparison.OrdinalIgnoreCase));
        }
        else if (CdBurner.App.Views.BurnTargetDialog.IsInteractiveSession)
        {
            var confirmed = CdBurner.App.Views.BurnTargetDialog.ConfirmRecorderSelection(
                _deviceService,
                AvailableRecorders,
                SelectedRecorder,
                $"Burn Blu-ray Disc ({options.VolumeLabel})",
                UseDirectDriveCommands ? new CdBurner.Hardware.NativeWriting.NativeDataBurnEngine(_burnEngine) : null);

            if (confirmed == null)
            {
                StatusMessage = "Blu-ray disc burn cancelled by user.";
                return DataBurnResult.Cancelled(StatusMessage);
            }

            SelectedRecorder = confirmed;
            targetRecorder = confirmed;
            replaceAllowed = true;
        }

        targetRecorder ??= SelectedRecorder;
        if (targetRecorder == null)
        {
            RefreshDrives();
            targetRecorder = SelectedRecorder;
        }

        if (targetRecorder == null)
        {
            StatusMessage = "No optical recorder selected or available.";
            return DataBurnResult.Failed(StatusMessage);
        }

        if (targetRecorder is VirtualDiscRecorder vRec)
        {
            var mediaStatus = vRec.QueryMediaStatus();
            if (!mediaStatus.MediaPresent || (!mediaStatus.IsBlank && !mediaStatus.IsAppendable && !mediaStatus.IsRewritable))
            {
                vRec.InsertMedia(BdmvTarget == BdmvDiscTarget.Avchd
                    ? (BdmvDualLayer ? VirtualDiscMedium.CreateBlankDvdPlusRDL85() : VirtualDiscMedium.CreateBlankDvdR47())
                    : VirtualDiscMedium.CreateBlankBluRay(BdmvDualLayer ? DiscMediaType.BdRDualLayer : DiscMediaType.BdR));
            }
        }

        MediaStatusDto preStatus = targetRecorder.QueryMediaStatus();
        if (preStatus.MediaPresent && BdmvTarget == BdmvDiscTarget.BluRay &&
            preStatus.MediaType != DiscMediaType.Unknown && !preStatus.MediaType.IsBluRay())
        {
            StatusMessage = "Insert a blank Blu-ray disc (BD-R or BD-RE), or switch Disc type to AVCHD on DVD.";
            return DataBurnResult.Failed(StatusMessage);
        }

        if (preStatus.MediaPresent && BdmvFitToDisc && BdmvFitPlan is { } fitPlan)
        {
            int room = preStatus.IsRewritable && !preStatus.IsBlank
                ? Math.Max(preStatus.FreeSectors, preStatus.TotalSectors)
                : preStatus.FreeSectors;
            int neededSectors = OpticalConstants.BytesToSectors(fitPlan.EstimatedTotalBytes, OpticalConstants.DataSectorSize);
            if (room > 0 && neededSectors > room)
            {
                StatusMessage = $"This disc holds {CompilationItemViewModel.FormatBytes(room * 2048L)}, but this Blu-ray compilation needs about {CompilationItemViewModel.FormatBytes(fitPlan.EstimatedTotalBytes)}.";
                return DataBurnResult.Failed(StatusMessage);
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeCts = cts;
        IsBusy = true;
        BurnProgress = 0;

        string staging = Path.Combine(Path.GetTempPath(), "IgnisDisc_BdmvBurn_" + Guid.NewGuid().ToString("N"));
        string tempIsoPath = Path.Combine(Path.GetTempPath(), $"IgnisDisc_BdmvBurn_{Guid.NewGuid():N}.iso");
        try
        {
            Telemetry.BeginSession($"Blu-ray Video ({options.VolumeLabel})", targetRecorder.VolumePath, preStatus.MediaType.GetDisplayName());

            var service = new BdmvAuthoringService
            {
                ToolRunner = BdmvToolRunner ?? new ProcessToolRunner(),
                SubtitleGenerator = BdmvSubtitleGenerator,
            };
            var authorProgress = new Progress<(double Percent, string Status)>(p =>
            {
                BurnProgress = Math.Clamp(p.Percent * 0.45, 0, 45);
                StatusMessage = p.Status;
            });

            var authResult = await service.AuthorAsync(SourceMediaFiles.ToList(), staging, options, authorProgress, cts.Token);
            if (!authResult.Success)
            {
                StatusMessage = $"Blu-ray Video authoring failed: {authResult.ErrorMessage}";
                return DataBurnResult.Failed(authResult.ErrorMessage ?? "Blu-ray Video authoring failed.");
            }

            StatusMessage = "Packing the Blu-ray Video files on a UDF 2.50 image...";
            BurnProgress = 45;
            await BdmvAuthoringService.BuildImageAsync(staging, tempIsoPath, options, null, cts.Token);
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }

            StatusMessage = $"Burning Blu-ray disc to {targetRecorder.VolumePath} ({targetRecorder.ProductId})...";
            BurnProgress = 50;

            var burnOptions = new DataBurnOptions
            {
                VolumeLabel = options.VolumeLabel,
                CloseDisc = true,
                VerifyAfterBurn = true,
                EjectAfterBurn = EjectAfterBurn,
                Speed = SelectedWriteSpeed,
                OverwriteExistingData = replaceAllowed,
            };

            var directEngine = UseDirectDriveCommands
                ? new CdBurner.Hardware.NativeWriting.NativeDataBurnEngine(_burnEngine, DirectBurnLogDirectory)
                : null;
            LastDirectBurnEngine = directEngine;
            var burnService = new DataBurnService(directEngine ?? _burnEngine, new BookTypeService(new VendorBookTypeController()));
            var progressHandler = new ClosableProgress<BurnProgressSnapshot>(snap =>
            {
                Telemetry.RecordSnapshot(snap);
                double pct = snap.TotalLba > 0
                    ? Math.Clamp((double)snap.CurrentLba / snap.TotalLba * 100.0, 0, 100)
                    : Math.Clamp(snap.BufferLevelPercent, 0, 100);
                BurnProgress = 50.0 + pct * 0.5;
                if (!string.IsNullOrEmpty(snap.CurrentActionDescription))
                {
                    StatusMessage = $"{snap.CurrentActionDescription} ({pct:F0}%)";
                }
            });

            DataBurnResult result = await burnService.BurnIsoFileAsync(targetRecorder, tempIsoPath, burnOptions, progressHandler, cts.Token);
            progressHandler.Close();

            if (result.Success)
            {
                BurnProgress = 100.0;
                StatusMessage = $"Blu-ray Video burn completed ({result.SectorsWritten:N0} sectors written to {targetRecorder.VolumePath})."
                    + (directEngine?.LastSummary is { } how ? " " + how : "")
                    + (string.IsNullOrWhiteSpace(result.VerificationNote) ? "" : " " + result.VerificationNote)
                    + $" {BdmvVerificationNote}";
            }
            else
            {
                StatusMessage = $"Blu-ray burn failed: {result.ErrorMessage}";
            }

            CompletionNotice.Show(result.Success ? "Blu-ray Video disc finished" : "Blu-ray Video burn failed", StatusMessage, result.Success);
            return result;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Blu-ray Video burn cancelled.";
            return DataBurnResult.Cancelled(StatusMessage);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            StatusMessage = $"Error burning Blu-ray disc: {ex.Message}";
            return DataBurnResult.Failed(ex.Message, ex);
        }
        finally
        {
            Telemetry.EndSession();
            _activeCts = null;
            IsBusy = false;
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { if (File.Exists(tempIsoPath)) File.Delete(tempIsoPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
