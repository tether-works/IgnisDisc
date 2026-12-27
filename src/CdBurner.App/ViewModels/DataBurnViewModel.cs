using CdBurner.App.Resources;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Input;
using CdBurner.App.Mvvm;
using CdBurner.Core.Abstractions;
using CdBurner.Core.Burning;
using CdBurner.Core.Compilation;
using CdBurner.Core.Iso;
using CdBurner.Core.Primitives;
using CdBurner.Core.Utilities;
using CdBurner.Hardware.Devices;
using CdBurner.Hardware.Scsi;
using CdBurner.Hardware.Simulation;
using CdBurner.Lithography.DiscArt;

namespace CdBurner.App.ViewModels;

/// <summary>
/// View model orchestrating Data Disc mastering, ISO/Joliet/UDF filesystem configuration,
/// virtual folder navigation, El Torito BIOS/UEFI boot options, capacity assessment, and burning.
/// </summary>
public class DataBurnViewModel : ObservableObject
{
    private readonly IDiscDeviceService _deviceService;
    private readonly IBurnEngineBackend _burnEngine;

    private string _volumeLabel = "DATA_DISC";
    private FileSystemPreset _selectedFileSystemPreset = FileSystemPreset.IsoJolietUdf;
    private bool _closeDisc = true;
    private bool _verifyAfterBurn = false;
    private bool _writeSha256Manifest = false;
    private bool _writeBlake3Manifest = false;
    private bool _ejectAfterBurn = false;
    private bool _bufferUnderrunFreeEnabled = true;
    private bool _isBootableEnabled = false;
    private string? _biosBootImagePath;
    private string? _uefiBootImagePath;
    private string _currentFolderPath = "/";
    private CompilationItemViewModel? _selectedItem;
    private CapacityAssessment _capacity = CompilationCapacityCalculator.AssessCapacity(0, DiscMediaType.CdR);
    private IDiscRecorderBackend? _selectedRecorder;
    private bool _isBusy;
    private string _statusMessage = "Ready";
    private double _burnProgress;
    private string? _lastExportedIsoPath;
    private bool _canNavigateUp;

    #region Properties

    /// <summary>
    /// Underlying optical drive discovery and enumeration service.
    /// </summary>
    public IDiscDeviceService DeviceService => _deviceService;

    /// <summary>
    /// Underlying optical burning backend engine.
    /// </summary>
    public IBurnEngineBackend BurnEngine => _burnEngine;

    /// <summary>
    /// In-memory virtual data disc compilation hierarchy.
    /// </summary>
    public DataCompilation Compilation { get; }

    /// <summary>
    /// Volume identifier label written to primary and supplementary descriptors.
    /// </summary>
    public string VolumeLabel
    {
        get => _volumeLabel;
        set
        {
            if (SetProperty(ref _volumeLabel, value))
            {
                Compilation.VolumeLabel = value;
            }
        }
    }

    /// <summary>
    /// Active filesystem preset profile governing ISO 9660, Joliet, and UDF emission.
    /// </summary>
    public FileSystemPreset SelectedFileSystemPreset
    {
        get => _selectedFileSystemPreset;
        set
        {
            if (SetProperty(ref _selectedFileSystemPreset, value))
            {
                RecalculateCapacity();
            }
        }
    }

    /// <summary>
    /// Whether to finalize and close the target disc medium upon burn completion.
    /// </summary>
    public bool CloseDisc
    {
        get => _closeDisc;
        set => SetProperty(ref _closeDisc, value);
    }

    /// <summary>
    /// Fill the empty part of a single-layer DVD or BD with <see cref="FillPicturePath"/> (<see cref="DiscFillPicture"/>):
    /// the files stay on the inner part and the whole disc is written and closed. Off by default.
    /// </summary>
    public bool FillWithPicture
    {
        get => _fillWithPicture;
        set => SetProperty(ref _fillWithPicture, value);
    }

    private bool _fillWithPicture;

    /// <summary>The PNG drawn on the empty part of the disc when <see cref="FillWithPicture"/> is on.</summary>
    public string? FillPicturePath
    {
        get => _fillPicturePath;
        set => SetProperty(ref _fillPicturePath, value);
    }

    private string? _fillPicturePath;

    /// <summary>
    /// Disc geometry for the picture fill; null uses the built-in single-layer preset for the disc in the drive
    /// (dvd-5-120mm or bd-r-sl-25gb), cut to the disc's size.
    /// </summary>
    public CdBurner.Lithography.Calibration.CalibrationParameters? FillDiscGeometry { get; set; }

    /// <summary>What the picture fill does to the burn (longer, closed disc), shown under the option.</summary>
    public string FillPictureNote => DiscFillPicture.ScreenNote;

    /// <summary>
    /// Whether to perform post-burn sector read verification.
    /// </summary>
    public bool VerifyAfterBurn
    {
        get => _verifyAfterBurn;
        set => SetProperty(ref _verifyAfterBurn, value);
    }

    /// <summary>
    /// Burn with IgnisDisc's own drive commands instead of the Windows writer. Off by default, chosen per burn, and on by
    /// itself while a disc the direct default covers is in the drive (<see cref="ApplyDirectDefaultForDisc"/>). Covers
    /// blank CD-R, CD-RW, DVD-R, DVD-RW, DVD+R (single and dual layer), DVD+RW, DVD-RAM, and single-layer BD-R and BD-RE so far; other discs are burned by the Windows writer as before. The speed comes from the
    /// drive's own list for the disc, and the disc is always read back afterwards.
    /// </summary>
    public bool UseDirectDriveCommands
    {
        get => _useDirectDriveCommands;
        set
        {
            _directDefault.UserChose();
            SetProperty(ref _useDirectDriveCommands, value);
        }
    }

    private bool _useDirectDriveCommands;
    private bool _streamingWrite;
    private bool _isOverwritableBdMedia;
    private bool _setDvdRomBookTypeWhenSupported;
    private readonly CdBurner.App.Mvvm.AutomaticChoice _directDefault = new();

    /// <summary>
    /// Opt-in: before burning DVD+R or DVD+R DL media, attempt to set its Book Type to DVD-ROM when supported.
    /// Unsupported drives report cleanly without failing the burn.
    /// </summary>
    public bool SetDvdRomBookTypeWhenSupported
    {
        get => _setDvdRomBookTypeWhenSupported;
        set => SetProperty(ref _setDvdRomBookTypeWhenSupported, value);
    }

    /// <summary>
    /// Overwritable BD-RE / DVD-RAM with direct drive commands: send WRITE (12) with the Streaming bit (0x80) to skip
    /// hardware defect-management read-after-write slowdown. Off by default.
    /// </summary>
    public bool StreamingWrite
    {
        get => _streamingWrite;
        set => SetProperty(ref _streamingWrite, value);
    }

    /// <summary>True while the selected recorder holds overwritable Blu-ray media (BD-RE).</summary>
    public bool IsOverwritableBdMedia
    {
        get => _isOverwritableBdMedia;
        private set => SetProperty(ref _isOverwritableBdMedia, value);
    }

    private static bool IsOverwritableBd(DiscMediaType mediaType) =>
        mediaType is DiscMediaType.BdRe or DiscMediaType.BdReDualLayer or DiscMediaType.BdxlReTripleLayer;

    /// <summary>
    /// Turns direct drive commands on while the disc in the drive is one proven with them (CD-R, CD-RW, DVD-R, DVD+R, DVD-RW, DVD+RW,
    /// <see cref="DirectWritingDefault.Prefers"/>) and <paramref name="enabled"/> (the setting) allows it, and back off
    /// for another disc, until the user sets the box.
    /// </summary>
    public void ApplyDirectDefaultForDisc(MediaStatusDto? status, bool enabled)
    {
        IsOverwritableBdMedia = status is { MediaPresent: true } s && IsOverwritableBd(s.MediaType);
        if (_directDefault.Decide(_useDirectDriveCommands, enabled && DirectWritingDefault.Prefers(status)) is bool value)
        {
            SetProperty(ref _useDirectDriveCommands, value, nameof(UseDirectDriveCommands));
        }
    }

    /// <summary>Folder for the command logs of direct burns; null for the default under %LOCALAPPDATA%.</summary>
    public string? DirectBurnLogDirectory { get; set; }

    /// <summary>Which writer burned the last disc made with <see cref="UseDirectDriveCommands"/>, and its log.</summary>
    public CdBurner.Hardware.NativeWriting.NativeDataBurnEngine? LastDirectBurnEngine { get; private set; }

    /// <summary>
    /// Whether to add a SHA256SUMS file to the disc root so anyone can check every file later with standard tools.
    /// </summary>
    public bool WriteSha256Manifest
    {
        get => _writeSha256Manifest;
        set => SetProperty(ref _writeSha256Manifest, value);
    }

    /// <summary>
    /// Whether to add a BLAKE3SUMS file to the disc root (checkable later with the official b3sum tool).
    /// </summary>
    public bool WriteBlake3Manifest
    {
        get => _writeBlake3Manifest;
        set => SetProperty(ref _writeBlake3Manifest, value);
    }

    /// <summary>
    /// Whether to eject the optical drive tray after burning completes.
    /// </summary>
    public bool EjectAfterBurn
    {
        get => _ejectAfterBurn;
        set => SetProperty(ref _ejectAfterBurn, value);
    }

    /// <summary>
    /// Whether buffer underrun protection (Burn-Free) is enabled.
    /// </summary>
    public bool BufferUnderrunFreeEnabled
    {
        get => _bufferUnderrunFreeEnabled;
        set => SetProperty(ref _bufferUnderrunFreeEnabled, value);
    }

    /// <summary>
    /// Enables or disables El Torito bootable disc authoring with BIOS and/or UEFI boot streams.
    /// </summary>
    public bool IsBootableEnabled
    {
        get => _isBootableEnabled;
        set
        {
            if (SetProperty(ref _isBootableEnabled, value))
            {
                RecalculateCapacity();
            }
        }
    }

    /// <summary>
    /// Path to x86 BIOS boot image file (e.g. "etfsboot.com").
    /// </summary>
    public string? BiosBootImagePath
    {
        get => _biosBootImagePath;
        set
        {
            if (SetProperty(ref _biosBootImagePath, value))
            {
                RecalculateCapacity();
            }
        }
    }

    /// <summary>
    /// Path to EFI/UEFI boot image file (e.g. "efisys.bin").
    /// </summary>
    public string? UefiBootImagePath
    {
        get => _uefiBootImagePath;
        set
        {
            if (SetProperty(ref _uefiBootImagePath, value))
            {
                RecalculateCapacity();
            }
        }
    }

    /// <summary>
    /// Optional stream factory for in-memory BIOS boot image testing without files on disk.
    /// </summary>
    public Func<Stream>? BiosBootImageStreamFactory { get; set; }

    /// <summary>
    /// Optional stream factory for in-memory UEFI boot image testing without files on disk.
    /// </summary>
    public Func<Stream>? UefiBootImageStreamFactory { get; set; }

    /// <summary>
    /// Current virtual directory path viewed in the explorer grid (e.g. "/", "/Documents").
    /// </summary>
    public string CurrentFolderPath
    {
        get => _currentFolderPath;
        set
        {
            if (SetProperty(ref _currentFolderPath, value))
            {
                RefreshCurrentItems();
            }
        }
    }

    /// <summary>
    /// Child files and subdirectories located within the current virtual directory.
    /// </summary>
    public ObservableCollection<CompilationItemViewModel> CurrentItems { get; } = new();

    /// <summary>
    /// Real-time assessment of compilation byte and sector requirements relative to media capacity.
    /// </summary>
    public CapacityAssessment Capacity
    {
        get => _capacity;
        private set
        {
            if (SetProperty(ref _capacity, value))
            {
                OnPropertyChanged(nameof(CapacityUsedMbText));
                OnPropertyChanged(nameof(CapacityStatusText));
                OnPropertyChanged(nameof(LayerSplit));
                OnPropertyChanged(nameof(LayerSplitText));
                OnPropertyChanged(nameof(TotalFilesCount));
                OnPropertyChanged(nameof(TotalBytes));
            }
        }
    }

    /// <summary>
    /// Currently highlighted file or folder item in the explorer view.
    /// </summary>
    public CompilationItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                RemoveSelectedItemCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// Currently selected optical recorder backend.
    /// </summary>
    public IDiscRecorderBackend? SelectedRecorder
    {
        get => _selectedRecorder;
        set
        {
            if (SetProperty(ref _selectedRecorder, value))
            {
                RecalculateCapacity();
            }
        }
    }

    /// <summary>
    /// Discovered optical recorder drives (physical and virtual).
    /// </summary>
    public ObservableCollection<IDiscRecorderBackend> AvailableRecorders { get; } = new();

    /// <summary>
    /// Indicates whether navigating up to parent directory is possible.
    /// </summary>
    public bool CanNavigateUp
    {
        get => _canNavigateUp;
        private set => SetProperty(ref _canNavigateUp, value);
    }

    /// <summary>
    /// Total count of all files contained recursively in this compilation.
    /// </summary>
    public int TotalFilesCount => Compilation.GetAllFiles().Count;

    /// <summary>
    /// Total combined payload size in bytes of all files in compilation.
    /// </summary>
    public long TotalBytes => Compilation.GetAllFiles().Sum(f => f.SizeBytes);

    /// <summary>
    /// Formatted megabytes consumed by the compilation.
    /// </summary>
    public string CapacityUsedMbText => $"{Capacity.TotalBytes / (1024.0 * 1024.0):F1} MB";

    /// <summary>
    /// Status description of capacity classification.
    /// </summary>
    /// <summary>
    /// Where the compilation lands on a multi-layer disc (DVD±R DL, BD DL, BDXL), or null for single-layer media.
    /// </summary>
    public LayerSplitPreview? LayerSplit =>
        LayerSplitPlanner.Project(Capacity.TotalSectors, Capacity.MediaType, Capacity.MediaMaxSectors);

    /// <summary>The layer split as one line for the footer; empty (and hidden) for single-layer media.</summary>
    public string LayerSplitText => LayerSplit?.Summary ?? string.Empty;

    public string CapacityStatusText => Capacity.Status switch
    {
        CapacityStatus.FitsComfortably => "Fits Comfortably",
        CapacityStatus.NearCapacityWarning => "Near Capacity (>95%)",
        CapacityStatus.OverburnRequired => "Overburn Required",
        CapacityStatus.ExceedsMediaCapacity => "Exceeds Capacity",
        _ => "Ready"
    };

    /// <summary>
    /// Indicates whether a long-running burning or mastering task is actively executing.
    /// </summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
            {
                CancelBurnCommand?.RaiseCanExecuteChanged();
                ExportIsoCommand?.RaiseCanExecuteChanged();
                StartDataBurnCommand?.RaiseCanExecuteChanged();
                ImportPreviousSessionCommand?.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>
    /// User-facing status line.
    /// </summary>
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>
    /// Active burning or image building progress percentage (0.0 to 100.0).
    /// </summary>
    public double BurnProgress
    {
        get => _burnProgress;
        set => SetProperty(ref _burnProgress, value);
    }

    /// <summary>
    /// Absolute path of the most recently exported ISO file.
    /// </summary>
    public string? LastExportedIsoPath
    {
        get => _lastExportedIsoPath;
        private set => SetProperty(ref _lastExportedIsoPath, value);
    }

    /// <summary>
    /// Currently selected write speed for burning operations.
    /// </summary>
    public WriteSpeedDescriptor? SelectedWriteSpeed
    {
        get => _selectedWriteSpeed;
        set => SetProperty(ref _selectedWriteSpeed, value);
    }

    private WriteSpeedDescriptor? _selectedWriteSpeed;
    private CancellationTokenSource? _activeBurnCts;

    #endregion

    #region Commands

    public RelayCommand AddFilesCommand { get; }
    public RelayCommand AddFolderCommand { get; }
    public RelayCommand CreateVirtualFolderCommand { get; }
    public RelayCommand RemoveSelectedItemCommand { get; }
    public RelayCommand NavigateUpFolderCommand { get; }
    public RelayCommand BrowseBiosBootImageCommand { get; }
    public RelayCommand BrowseUefiBootImageCommand { get; }
    public RelayCommand BrowseFillPictureCommand { get; }
    public AsyncRelayCommand ImportPreviousSessionCommand { get; }
    public AsyncRelayCommand ExportIsoCommand { get; }
    public AsyncRelayCommand StartDataBurnCommand { get; }
    public RelayCommand CancelBurnCommand { get; }

    /// <summary>Live burn telemetry recorder and SVG/JSON plot exporter.</summary>
    public BurnTelemetryMonitor Telemetry { get; } = new();

    #endregion

    public DataBurnViewModel(
        IDiscDeviceService? deviceService = null,
        IBurnEngineBackend? burnEngine = null)
    {
        _deviceService = deviceService ?? new DiscDeviceManager(enablePhysicalEnumeration: false);
        _burnEngine = burnEngine ?? new VirtualBurnEngine();

        Compilation = new DataCompilation(_volumeLabel);

        // Initialize Commands
        AddFilesCommand = new RelayCommand(ExecuteAddFiles);
        AddFolderCommand = new RelayCommand(ExecuteAddFolder);
        CreateVirtualFolderCommand = new RelayCommand(ExecuteCreateVirtualFolder);
        RemoveSelectedItemCommand = new RelayCommand(ExecuteRemoveSelectedItem, _ => SelectedItem != null);
        NavigateUpFolderCommand = new RelayCommand(_ => NavigateUp(), _ => CanNavigateUp);
        BrowseBiosBootImageCommand = new RelayCommand(ExecuteBrowseBiosBootImage);
        BrowseUefiBootImageCommand = new RelayCommand(ExecuteBrowseUefiBootImage);
        BrowseFillPictureCommand = new RelayCommand(ExecuteBrowseFillPicture);
        ImportPreviousSessionCommand = new AsyncRelayCommand(async param => await ImportPreviousSessionAsync(param), _ => !IsBusy);
        ExportIsoCommand = new AsyncRelayCommand(async param =>
        {
            string? path = param as string;
            if (string.IsNullOrWhiteSpace(path) && System.Windows.Application.Current?.MainWindow?.IsLoaded == true)
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Export Compilation as ISO Image",
                    Filter = "ISO Disc Images (*.iso)|*.iso|All Files (*.*)|*.*",
                    FileName = $"{(string.IsNullOrWhiteSpace(VolumeLabel) ? "DATA_DISC" : VolumeLabel)}.iso"
                };
                if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    return;
                }
                path = dlg.FileName;
            }
            await ExportIsoAsync(path);
        }, _ => !IsBusy);
        StartDataBurnCommand = new AsyncRelayCommand(async param => await StartDataBurnAsync(param), _ => !IsBusy);
        CancelBurnCommand = new RelayCommand(_ => CancelActiveBurn(), _ => IsBusy);

        RefreshDrives();
        RefreshCurrentItems();
        RecalculateCapacity();
    }

    #region Explorer & Tree Operations

    /// <summary>
    /// Adds one or more physical files to the active virtual directory.
    /// </summary>
    public void AddFiles(IEnumerable<string> filePaths, string? virtualDir = null)
    {
        ArgumentNullException.ThrowIfNull(filePaths);

        AddPaths(filePaths.Where(File.Exists), virtualDir);
    }

    /// <summary>
    /// Adds files and folders from disk to the active virtual directory. A different file with a name that is already
    /// taken is added under a numbered name; those and anything that could not be read are named in the status line.
    /// </summary>
    public void AddPaths(IEnumerable<string> paths, string? virtualDir = null)
    {
        ArgumentNullException.ThrowIfNull(paths);

        var target = Compilation.GetOrAddDirectory(virtualDir ?? CurrentFolderPath);
        var renamed = new List<(string Path, string? NewName)>();
        var unreadable = new List<string>();
        foreach (var path in paths)
        {
            // Each item is built apart and moved in when complete, so a folder that fails leaves nothing half-added.
            var staged = CompilationDirectory.CreateRoot();
            try
            {
                if (Directory.Exists(path))
                {
                    var folder = new DirectoryInfo(path);
                    string name = folder.Parent == null ? folder.Name.TrimEnd(Path.DirectorySeparatorChar, ':') : folder.Name;
                    var child = staged.AddDirectory(string.IsNullOrWhiteSpace(name) ? "Files" : name);
                    child.LastWriteTimeUtc = folder.LastWriteTimeUtc;
                    CompilationFolderImporter.Import(child, folder.FullName, strict: false, unreadable: unreadable);
                }
                else if (File.Exists(path))
                {
                    var file = new FileInfo(path);
                    staged.AddFile(new CompilationFile(file.Name, path, file.Length,
                        lastWriteTimeUtc: file.LastWriteTimeUtc, attributes: file.Attributes));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(path);
                continue;
            }

            renamed.AddRange(target.MergeFrom(staged, DuplicateFilePolicy.RenameWithNumberSuffix));
        }

        RefreshCurrentItems();
        RecalculateCapacity();

        var notes = new List<string>();
        if (unreadable.Count > 0)
        {
            notes.Add($"{unreadable.Count} item(s) could not be read and were left out: {NameSome(unreadable)}.");
        }
        if (renamed.Count > 0)
        {
            notes.Add($"{renamed.Count} item(s) had a name that was already taken and were added under a new one: {NameSome(renamed.Select(r => r.NewName!).ToList())}.");
        }
        if (notes.Count > 0)
        {
            StatusMessage = string.Join(" ", notes);
        }
    }

    private static string NameSome(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");

    /// <summary>
    /// Adds a single physical file to the active virtual directory.
    /// </summary>
    public void AddFile(string filePath, string? virtualDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        AddFiles(new[] { filePath }, virtualDir);
    }

    /// <summary>
    /// Adds an in-memory byte array file to the compilation.
    /// </summary>
    public void AddFile(string fileName, byte[] content, string? virtualDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(content);

        string targetPath = virtualDir ?? CurrentFolderPath;
        var dir = Compilation.GetOrAddDirectory(targetPath);
        dir.AddFile(fileName, content);

        RefreshCurrentItems();
        RecalculateCapacity();
    }

    /// <summary>
    /// Adds an in-memory stream factory file to the compilation.
    /// </summary>
    public void AddFile(string fileName, Func<Stream> streamFactory, long sizeBytes, string? virtualDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(streamFactory);

        string targetPath = virtualDir ?? CurrentFolderPath;
        var dir = Compilation.GetOrAddDirectory(targetPath);
        dir.AddFile(fileName, streamFactory, sizeBytes);

        RefreshCurrentItems();
        RecalculateCapacity();
    }

    /// <summary>
    /// Adds a physical folder from disk and imports all its child files and subdirectories.
    /// </summary>
    public void AddFolder(string folderPath, string? virtualDir = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        if (!Directory.Exists(folderPath))
        {
            throw new DirectoryNotFoundException($"Directory not found: {folderPath}");
        }

        AddPaths([folderPath], virtualDir);
    }

    /// <summary>
    /// Creates a virtual subdirectory in the current folder.
    /// </summary>
    public CompilationDirectory CreateVirtualFolder(string? folderName = null, string? virtualDir = null)
    {
        string name = string.IsNullOrWhiteSpace(folderName) ? "New Folder" : folderName.Trim();
        string targetPath = virtualDir ?? CurrentFolderPath;
        var parentDir = Compilation.GetOrAddDirectory(targetPath);

        // Deduplicate name if needed
        string effectiveName = name;
        int counter = 1;
        while (parentDir.Children.OfType<CompilationDirectory>().Any(d => string.Equals(d.Name, effectiveName, StringComparison.OrdinalIgnoreCase)))
        {
            effectiveName = $"{name} ({counter++})";
        }

        var newDir = parentDir.AddDirectory(effectiveName);

        RefreshCurrentItems();
        RecalculateCapacity();
        return newDir;
    }

    /// <summary>
    /// Removes a file or directory item from the compilation.
    /// </summary>
    public bool RemoveItem(CompilationItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);

        string targetPath = CurrentFolderPath;
        var dir = Compilation.GetOrAddDirectory(targetPath);

        bool removed = false;
        if (item.Node != null)
        {
            removed = dir.RemoveChild(item.Node);
        }
        else
        {
            removed = dir.RemoveChild(item.Name);
        }

        if (removed)
        {
            RefreshCurrentItems();
            RecalculateCapacity();
        }

        return removed;
    }

    /// <summary>
    /// Navigates the current folder view into the specified directory path.
    /// </summary>
    public void NavigateToFolder(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            CurrentFolderPath = "/";
            return;
        }

        CurrentFolderPath = virtualPath;
    }

    /// <summary>
    /// Navigates up one folder level toward the root.
    /// </summary>
    public void NavigateUp()
    {
        if (CurrentFolderPath == "/" || string.IsNullOrEmpty(CurrentFolderPath))
        {
            return;
        }

        string normalized = CurrentFolderPath.TrimEnd('/');
        int lastSlash = normalized.LastIndexOf('/');
        if (lastSlash <= 0)
        {
            CurrentFolderPath = "/";
        }
        else
        {
            CurrentFolderPath = normalized[..lastSlash];
        }
    }

    /// <summary>
    /// Reloads the <see cref="CurrentItems"/> collection for the directory at <see cref="CurrentFolderPath"/>.
    /// </summary>
    public void RefreshCurrentItems()
    {
        CurrentItems.Clear();
        var dir = Compilation.GetOrAddDirectory(CurrentFolderPath);

        var dirs = dir.Children.OfType<CompilationDirectory>().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var subDir in dirs)
        {
            CurrentItems.Add(new CompilationItemViewModel(
                name: subDir.Name,
                virtualPath: subDir.VirtualPath,
                isDirectory: true,
                sizeBytes: 0,
                sourcePath: null,
                node: subDir));
        }

        var files = dir.Children.OfType<CompilationFile>().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            CurrentItems.Add(new CompilationItemViewModel(
                name: file.Name,
                virtualPath: file.VirtualPath,
                isDirectory: false,
                sizeBytes: file.SizeBytes,
                sourcePath: file.SourceFilePath,
                node: file));
        }

        CanNavigateUp = CurrentFolderPath != "/" && !string.IsNullOrEmpty(CurrentFolderPath);
        NavigateUpFolderCommand.RaiseCanExecuteChanged();
    }

    /// <summary>
    /// Recalculates capacity metrics based on compilation contents, boot configuration, and filesystem preset.
    /// </summary>
    public void RecalculateCapacity()
    {
        bool includeIso = SelectedFileSystemPreset != FileSystemPreset.UdfOnly201;
        bool includeJoliet = SelectedFileSystemPreset == FileSystemPreset.IsoJolietUdf;
        bool hasLargeFile = Compilation.Root.GetAllFilesRecursive().Any(f => f.SizeBytes > uint.MaxValue);
        // When leaving a multi-session disc open under the default ISO+Joliet+UDF preset, omit UDF 1.02 unless a >= 4 GiB
        // file requires it: otherwise Windows mounts Session 1's UDF anchor at LBA 256 and hides later Joliet sessions.
        bool includeUdf = (SelectedFileSystemPreset == FileSystemPreset.IsoJolietUdf && (CloseDisc || hasLargeFile))
                       || SelectedFileSystemPreset == FileSystemPreset.UdfOnly201
                       || SelectedFileSystemPreset == FileSystemPreset.DvdVideoBridge;

        var mediaType = DiscMediaType.CdR;
        int reportedSectors = 0;
        bool isOverwritableBd = false;
        if (SelectedRecorder != null)
        {
            var st = SelectedRecorder.QueryMediaStatus();
            if (st.MediaPresent && st.MediaType != DiscMediaType.NoMedia && st.MediaType != DiscMediaType.Unknown)
            {
                mediaType = st.MediaType;
                isOverwritableBd = IsOverwritableBd(st.MediaType);
                // A blank disc's own reported size beats the planning table (BD-RE spare area, BDXL, short media).
                if (st.IsBlank && st.TotalSectors > 0)
                {
                    reportedSectors = st.TotalSectors;
                }
            }
        }
        IsOverwritableBdMedia = isOverwritableBd;

        Capacity = Compilation.CalculateCapacity(
            mediaType: mediaType,
            includeIso9660: includeIso,
            includeJoliet: includeJoliet,
            includeUdf: includeUdf,
            isBootable: IsBootableEnabled,
            mediaMaxSectors: reportedSectors);
    }

    #endregion

    #region Export & Burn Operations

    /// <summary>
    /// Builds and exports the current compilation as a standard or bootable ISO disc image file.
    /// </summary>
    public async Task<string> ExportIsoAsync(string? outputPath = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            outputPath = Path.Combine(Path.GetTempPath(), $"{VolumeLabel}_{DateTime.Now:yyyyMMddHHmmss}.iso");
        }

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _activeBurnCts?.Dispose();
        _activeBurnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var linkedToken = _activeBurnCts.Token;

        IsBusy = true;
        StatusMessage = Strings.StatusDataBurnCompilingOpticalDiscImage;
        try
        {
            var buildOptions = CreateIsoBuildOptions();
            await IsoUdfImageBuilder.BuildToFileAsync(Compilation.Root, outputPath, buildOptions, null, linkedToken);
            LastExportedIsoPath = outputPath;
            StatusMessage = $"ISO image exported successfully: {Path.GetFileName(outputPath)}";
            return outputPath;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = Strings.StatusDataBurnIsoExportCancelled;
            return string.Empty;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error exporting ISO: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"ExportIsoAsync error: {ex}");
            return string.Empty;
        }
        finally
        {
            IsBusy = false;
            _activeBurnCts?.Dispose();
            _activeBurnCts = null;
        }
    }

    /// <summary>
    /// Burns the current compilation to the target optical recorder drive.
    /// </summary>
    public async Task<DataBurnResult> StartDataBurnAsync(object? parameter = null, CancellationToken cancellationToken = default)
    {
        IDiscRecorderBackend? targetRecorder = null;
        bool replaceAllowed = false; // true only after the user saw the "will replace files" warning and clicked Burn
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
                $"Burn Data Disc ({VolumeLabel})",
                UseDirectDriveCommands ? new CdBurner.Hardware.NativeWriting.NativeDataBurnEngine(_burnEngine) : null);

            if (confirmed == null)
            {
                StatusMessage = Strings.StatusDataBurnDataDiscBurnCancelledByUser;
                return DataBurnResult.Failed(StatusMessage);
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
            return DataBurnResult.Failed("No optical recorder selected or available.");
        }

        // Auto-insert simulated blank media if virtual drive has empty tray
        if (targetRecorder is VirtualDiscRecorder vRec)
        {
            var mediaStatus = vRec.QueryMediaStatus();
            if (!mediaStatus.MediaPresent || (!mediaStatus.IsBlank && !mediaStatus.IsAppendable && !mediaStatus.IsRewritable))
            {
                long bytes = Capacity.TotalBytes;
                if (bytes > 700 * 1024 * 1024 || FillWithPicture) // a picture fills DVD and BD only
                {
                    vRec.InsertMedia(VirtualDiscMedium.CreateBlankDvdR47());
                }
                else
                {
                    vRec.InsertMedia(VirtualDiscMedium.CreateBlankCdR700());
                }
            }
        }

        _activeBurnCts?.Dispose();
        _activeBurnCts = cancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        var activeToken = _activeBurnCts.Token;

        IsBusy = true;
        CancelBurnCommand.RaiseCanExecuteChanged();
        StatusMessage = $"Burning data compilation to {targetRecorder.VolumePath} ({targetRecorder.ProductId})...";
        BurnProgress = 0;
        Telemetry.BeginSession($"Data Disc ({VolumeLabel})", targetRecorder.VolumePath, targetRecorder.QueryMediaStatus().MediaType.GetDisplayName());

        try
        {
            var buildOptions = CreateIsoBuildOptions();
            var burnOptions = new DataBurnOptions
            {
                VolumeLabel = VolumeLabel,
                CloseDisc = CloseDisc,
                VerifyAfterBurn = VerifyAfterBurn || UseDirectDriveCommands, // a direct burn is always read back
                EjectAfterBurn = EjectAfterBurn,
                Speed = SelectedWriteSpeed,
                OverwriteExistingData = replaceAllowed,
                StreamingWrite = StreamingWrite && UseDirectDriveCommands,
                RequestedBookType = SetDvdRomBookTypeWhenSupported ? DvdBookType.DvdRom : null,
                RequireBookType = false
            };

            var directEngine = UseDirectDriveCommands
                ? new CdBurner.Hardware.NativeWriting.NativeDataBurnEngine(_burnEngine, DirectBurnLogDirectory)
                : null;
            LastDirectBurnEngine = directEngine;
            var burnService = new DataBurnService(directEngine ?? _burnEngine, new BookTypeService(new VendorBookTypeController()));
            var progressHandler = new ClosableProgress<BurnProgressSnapshot>(snap =>
            {
                if (!_isBusy) return;
                Telemetry.RecordSnapshot(snap);
                if (snap.TotalLba > 0)
                {
                    BurnProgress = Math.Clamp((double)snap.CurrentLba / snap.TotalLba * 100.0, 0, 100);
                }
                else
                {
                    BurnProgress = Math.Clamp(snap.BufferLevelPercent, 0, 100);
                }

                if (!string.IsNullOrEmpty(snap.CurrentActionDescription))
                {
                    StatusMessage = $"{snap.CurrentActionDescription} ({BurnProgress:F0}%)";
                }
            });

            DataBurnResult result;
            if (FillWithPicture)
            {
                if (PrepareFill(targetRecorder) is not { } fill)
                {
                    return DataBurnResult.Failed(StatusMessage);
                }

                StatusMessage = "Drawing the picture on the rest of the disc (the whole disc is written and closed)...";
                var drawProgress = new ClosableProgress<CdBurner.Lithography.DiscJobProgress>(p =>
                {
                    if (_isBusy && p.Fraction is { } f) StatusMessage = $"{p.Message} ({f * 100:F0}%)";
                });
                try
                {
                    (result, _) = await DiscFillPicture.BurnAsync(burnService, targetRecorder, Compilation.Root, buildOptions, burnOptions,
                        FillPicturePath!, fill.Medium, fill.Disc, drawProgress, progressHandler, null, activeToken);
                }
                catch (ArgumentException ex)
                {
                    drawProgress.Close();
                    StatusMessage = $"Nothing was written: {ex.Message}";
                    return DataBurnResult.Failed(StatusMessage);
                }

                drawProgress.Close();
            }
            else
            {
                result = await burnService.BurnCompilationAsync(targetRecorder, Compilation.Root, burnOptions, buildOptions, progressHandler, activeToken);
            }
            progressHandler.Close(); // a late progress report must not overwrite the final status line
            if (result.Success)
            {
                BurnProgress = 100.0;
                StatusMessage = $"Data burn completed successfully ({result.SectorsWritten:N0} sectors written to {targetRecorder.VolumePath})."
                    + (directEngine?.LastSummary is { } how ? " " + how : "");
                if (!string.IsNullOrWhiteSpace(result.BookTypeNote))
                {
                    StatusMessage += " " + result.BookTypeNote;
                }
                if (result.Warning != null)
                {
                    StatusMessage += " " + result.Warning;
                }
                if (!string.IsNullOrWhiteSpace(result.VerificationNote))
                {
                    StatusMessage += " " + result.VerificationNote; // e.g. which checksum lists matched, as the CLI prints
                }
            }
            else
            {
                StatusMessage = $"Burn failed: {result.ErrorMessage}";
            }
            CompletionNotice.Show(result.Success ? "Data disc finished" : "Data burn failed", StatusMessage, result.Success);
            return result;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = Strings.StatusDataBurnDataDiscBurnCancelled;
            return DataBurnResult.Cancelled(StatusMessage);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"StartDataBurnAsync error: {ex}");
            return DataBurnResult.Failed(ex.Message, ex);
        }
        finally
        {
            Telemetry.EndSession();
            _activeBurnCts?.Dispose();
            _activeBurnCts = null;
            IsBusy = false;
            CancelBurnCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>
    /// Checks a picture-fill burn before anything is drawn: a picture chosen, the disc closed, a blank single-layer DVD or
    /// BD. Returns the picture family and the disc geometry (built-in preset, cut to
    /// the disc's size), or null with the reason in <see cref="StatusMessage"/>.
    /// </summary>
    private (DiscArtMedium Medium, CdBurner.Lithography.Calibration.CalibrationParameters Disc)? PrepareFill(IDiscRecorderBackend recorder)
    {
        if (string.IsNullOrWhiteSpace(FillPicturePath) || !File.Exists(FillPicturePath))
        {
            StatusMessage = "Choose the PNG picture for the empty part of the disc, or turn off the picture fill.";
            return null;
        }

        // Files imported from an earlier session are refused by the layout planner before anything is drawn.
        MediaStatusDto status = recorder.QueryMediaStatus();
        if (DiscFillPicture.Refusal(status, CloseDisc, appendSession: false) is { } refusal)
        {
            StatusMessage = refusal;
            return null;
        }

        DiscArtMedium medium = DiscFillPicture.MediumFor(status.MediaType)!.Value;
        long discSectors = status.IsBlank && status.FreeSectors > 0 ? status.FreeSectors : status.TotalSectors;
        try
        {
            return (medium, DiscFillPicture.FitToDisc(FillDiscGeometry ?? DiscFillPicture.PresetDisc(medium), discSectors));
        }
        catch (ArgumentException ex)
        {
            StatusMessage = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Cancels any actively executing data disc burn operation.
    /// </summary>
    public void CancelActiveBurn()
    {
        if (_activeBurnCts != null && !_activeBurnCts.IsCancellationRequested)
        {
            StatusMessage = Strings.StatusDataBurnCancellingDataDiscBurn;
            try
            {
                _activeBurnCts.Cancel();
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Imports previous session directory hierarchy from the selected recorder.
    /// </summary>
    public async Task<bool> ImportPreviousSessionAsync(object? parameter = null, CancellationToken cancellationToken = default)
    {
        IDiscRecorderBackend? targetRecorder = null;
        if (parameter is IDiscRecorderBackend rec) targetRecorder = rec;
        else if (parameter is string driveId)
        {
            targetRecorder = AvailableRecorders.FirstOrDefault(r => string.Equals(r.UniqueId, driveId, StringComparison.OrdinalIgnoreCase));
        }
        targetRecorder ??= SelectedRecorder;

        if (targetRecorder == null) return false;

        IsBusy = true;
        StatusMessage = $"Importing previous session from {targetRecorder.UniqueId}...";
        try
        {
            var importedDir = await MultiSessionManager.ImportFromRecorderAsync(targetRecorder, _burnEngine, null, cancellationToken);
            if (importedDir != null)
            {
                // A file added before the import is the newer one, so it stays and replaces the copy on the disc.
                var replaced = Compilation.Root.MergeFrom(importedDir, DuplicateFilePolicy.Skip);

                RefreshCurrentItems();
                RecalculateCapacity();
                StatusMessage = replaced.Count == 0
                    ? Strings.StatusDataBurnPreviousSessionImportedSuccessfully
                    : $"{Strings.StatusDataBurnPreviousSessionImportedSuccessfully} Your version was kept for {replaced.Count} item(s) that are also on the disc: {NameSome(replaced.Select(r => r.Path).ToList())}.";
                return true;
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = Strings.StatusDataBurnSessionImportCancelled;
            return false;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error importing session: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"ImportPreviousSessionAsync error: {ex}");
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Constructs <see cref="IsoBuildOptions"/> reflecting currently configured presets, volume label, and boot parameters.
    /// </summary>
    public IsoBuildOptions CreateIsoBuildOptions()
    {
        bool includeIso = SelectedFileSystemPreset != FileSystemPreset.UdfOnly201;
        bool includeJoliet = SelectedFileSystemPreset == FileSystemPreset.IsoJolietUdf;
        bool hasLargeFile = Compilation.Root.GetAllFilesRecursive().Any(f => f.SizeBytes > uint.MaxValue);
        // When leaving a multi-session disc open under the default ISO+Joliet+UDF preset, omit UDF 1.02 unless a >= 4 GiB
        // file requires it: otherwise Windows mounts Session 1's UDF anchor at LBA 256 and hides later Joliet sessions.
        bool includeUdf = (SelectedFileSystemPreset == FileSystemPreset.IsoJolietUdf && (CloseDisc || hasLargeFile))
                       || SelectedFileSystemPreset == FileSystemPreset.UdfOnly201
                       || SelectedFileSystemPreset == FileSystemPreset.DvdVideoBridge;
        ushort udfRev = SelectedFileSystemPreset == FileSystemPreset.UdfOnly201 ? (ushort)0x0201 : (ushort)0x0102;

        ElToritoBootConfiguration? bootConfig = null;
        if (IsBootableEnabled)
        {
            bootConfig = BuildBootConfiguration();
        }

        return new IsoBuildOptions(
            VolumeLabel: string.IsNullOrWhiteSpace(VolumeLabel) ? "DATA_DISC" : VolumeLabel,
            IncludeIso9660: includeIso,
            IncludeJoliet: includeJoliet,
            IncludeUdf: includeUdf,
            UdfRevision: udfRev,
            BootConfiguration: bootConfig,
            WriteSha256Manifest: WriteSha256Manifest,
            WriteBlake3Manifest: WriteBlake3Manifest);
    }

    private ElToritoBootConfiguration? BuildBootConfiguration()
    {
        BootCatalogEntrySpec? biosEntry = null;
        if (BiosBootImageStreamFactory != null)
        {
            biosEntry = new BootCatalogEntrySpec(
                Platform: BootPlatformId.X86Bios,
                Emulation: BootEmulationType.NoEmulation,
                LoadSegment: 0,
                SectorCount: 4,
                BootImageStreamFactory: BiosBootImageStreamFactory,
                Name: "boot_bios.img");
        }
        else if (!string.IsNullOrWhiteSpace(BiosBootImagePath) && File.Exists(BiosBootImagePath))
        {
            var fi = new FileInfo(BiosBootImagePath);
            ushort sectors = ElToritoCatalogBuilder.ComputeSectorCount(BootPlatformId.X86Bios, fi.Length);
            biosEntry = new BootCatalogEntrySpec(
                Platform: BootPlatformId.X86Bios,
                Emulation: BootEmulationType.NoEmulation,
                LoadSegment: 0,
                SectorCount: sectors,
                BootImageStreamFactory: () => new FileStream(BiosBootImagePath, FileMode.Open, FileAccess.Read, FileShare.Read),
                Name: Path.GetFileName(BiosBootImagePath));
        }

        BootCatalogEntrySpec? uefiEntry = null;
        if (UefiBootImageStreamFactory != null)
        {
            uefiEntry = new BootCatalogEntrySpec(
                Platform: BootPlatformId.Efi,
                Emulation: BootEmulationType.NoEmulation,
                LoadSegment: 0,
                SectorCount: 64,
                BootImageStreamFactory: UefiBootImageStreamFactory,
                Name: "efisys.bin");
        }
        else if (!string.IsNullOrWhiteSpace(UefiBootImagePath) && File.Exists(UefiBootImagePath))
        {
            var fi = new FileInfo(UefiBootImagePath);
            ushort sectors = ElToritoCatalogBuilder.ComputeSectorCount(BootPlatformId.Efi, fi.Length);
            uefiEntry = new BootCatalogEntrySpec(
                Platform: BootPlatformId.Efi,
                Emulation: BootEmulationType.NoEmulation,
                LoadSegment: 0,
                SectorCount: sectors,
                BootImageStreamFactory: () => new FileStream(UefiBootImagePath, FileMode.Open, FileAccess.Read, FileShare.Read),
                Name: Path.GetFileName(UefiBootImagePath));
        }

        string devId = !string.IsNullOrWhiteSpace(VolumeLabel) ? VolumeLabel : "CDBURNER";

        if (biosEntry != null && uefiEntry != null)
        {
            return new ElToritoBootConfiguration(
                DefaultEntry: biosEntry,
                AdditionalSectionEntries: new[] { uefiEntry },
                DeveloperId: devId);
        }

        if (biosEntry != null)
        {
            return new ElToritoBootConfiguration(
                DefaultEntry: biosEntry,
                DeveloperId: devId);
        }

        if (uefiEntry != null)
        {
            return new ElToritoBootConfiguration(
                DefaultEntry: uefiEntry,
                DeveloperId: devId);
        }

        return null;
    }

    #endregion

    #region Helpers

    private void RefreshDrives()
    {
        var recorders = _deviceService.GetRecorders();
        AvailableRecorders.Clear();
        foreach (var r in recorders)
        {
            AvailableRecorders.Add(r);
        }

        SelectedRecorder = AvailableRecorders.FirstOrDefault(r => !r.IsVirtual)
                           ?? AvailableRecorders.FirstOrDefault(r => string.Equals(r.UniqueId, "VDRV-01", StringComparison.OrdinalIgnoreCase))
                           ?? AvailableRecorders.FirstOrDefault();
    }

    private void ExecuteAddFiles(object? parameter)
    {
        if (parameter is IEnumerable<string> paths)
        {
            AddFiles(paths);
            return;
        }

        if (parameter is string singlePath && !string.IsNullOrWhiteSpace(singlePath))
        {
            if (Directory.Exists(singlePath))
            {
                AddFolder(singlePath);
            }
            else
            {
                AddFile(singlePath);
            }
            return;
        }

        // Interactive open file dialog
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add Files to Data Compilation",
            Multiselect = true,
            Filter = "All Files (*.*)|*.*"
        };

        if (dialog.ShowDialog() == true)
        {
            AddFiles(dialog.FileNames);
        }
    }

    private void ExecuteAddFolder(object? parameter)
    {
        if (parameter is string folderPath && !string.IsNullOrWhiteSpace(folderPath))
        {
            AddFolder(folderPath);
            return;
        }

        // Interactive folder dialog
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select Folder to Add to Data Compilation",
            Multiselect = false
        };

        if (dialog.ShowDialog() == true && !string.IsNullOrEmpty(dialog.FolderName))
        {
            AddFolder(dialog.FolderName);
        }
    }

    private void ExecuteCreateVirtualFolder(object? parameter)
    {
        string? name = parameter as string;
        CreateVirtualFolder(name);
    }

    private void ExecuteRemoveSelectedItem(object? parameter)
    {
        var item = parameter as CompilationItemViewModel ?? SelectedItem;
        if (item != null)
        {
            RemoveItem(item);
        }
    }

    private void ExecuteBrowseBiosBootImage(object? parameter)
    {
        if (parameter is string path && !string.IsNullOrWhiteSpace(path))
        {
            BiosBootImagePath = path;
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select x86 BIOS El Torito Boot Image",
            Filter = "Boot Images (*.com;*.bin;*.img;*.ima)|*.com;*.bin;*.img;*.ima|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            BiosBootImagePath = dlg.FileName;
        }
    }

    private void ExecuteBrowseFillPicture(object? parameter)
    {
        if (parameter is string path && !string.IsNullOrWhiteSpace(path))
        {
            FillPicturePath = path;
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select the picture for the empty part of the disc",
            Filter = "PNG pictures (*.png)|*.png"
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            FillPicturePath = dlg.FileName;
            FillWithPicture = true;
        }
    }

    private void ExecuteBrowseUefiBootImage(object? parameter)
    {
        if (parameter is string path && !string.IsNullOrWhiteSpace(path))
        {
            UefiBootImagePath = path;
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select EFI/UEFI El Torito Boot Image",
            Filter = "UEFI Boot Images (*.bin;*.img;*.efi)|*.bin;*.img;*.efi|All Files (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            UefiBootImagePath = dlg.FileName;
        }
    }

    #endregion
}
