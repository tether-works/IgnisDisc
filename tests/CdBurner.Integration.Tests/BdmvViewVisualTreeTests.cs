using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CdBurner.App.Mvvm;
using CdBurner.App.ViewModels;
using CdBurner.App.Views;
using CdBurner.Core.BluRayVideo;
using CdBurner.Core.DvdVideo;
using CdBurner.Core.Primitives;
using CdBurner.Core.Subtitles;
using CdBurner.Core.Tests;
using CdBurner.Hardware.Devices;
using CdBurner.Hardware.Simulation;
using Xunit;

namespace CdBurner.Integration.Tests;

/// <summary>
/// WPF visual-tree and UI-automation tests for the Blu-ray Video controls in <see cref="DvdVideoView"/>:
/// scene-selection toggle, live fit-to-disc readout for BD-R 25 GB / 50 GB, and the Burn Blu-ray Disc command flow.
/// </summary>
[Collection(WpfApplicationCollection.Name)]
public sealed class BdmvViewVisualTreeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "IgnisDisc_BdmvUiTree_" + Guid.NewGuid().ToString("N"));

    public BdmvViewVisualTreeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeFfmpeg : IExternalToolRunner
    {
        public Task<int> RunAsync(string executablePath, IReadOnlyList<string> arguments, string workingDirectory, Action<string>? onOutputLine, CancellationToken cancellationToken)
        {
            if (arguments.Contains("-encoders"))
            {
                onOutputLine?.Invoke(" V....D libx264              libx264 H.264 / AVC");
                onOutputLine?.Invoke(" A....D ac3                  ATSC A/52A (AC-3)");
                return Task.FromResult(0);
            }
            if (HdrToneMapping.IsProbe(arguments))
            {
                onOutputLine?.Invoke("  Duration: 02:30:00.00, start: 0.000000");
                onOutputLine?.Invoke("  Stream #0:0: Video: h264 (High), yuv420p(tv, bt709, progressive), 1920x1080, 23.98 fps");
                return Task.FromResult(1);
            }
            File.WriteAllBytes(arguments[^1], SyntheticTransportStream.Create(96));
            return Task.FromResult(0);
        }
    }

    private string MakeMovie(string name = "movie.mp4")
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[1024]);
        return path;
    }

    private string MakeFakeExe()
    {
        string path = Path.Combine(_dir, "ffmpeg.exe");
        File.WriteAllBytes(path, new byte[16]);
        return path;
    }

    [Fact]
    public void DvdVideoView_BluRayControls_ExposeSceneSelectionFitReadoutAndBurnButtonInVisualTree()
    {
        string movie = MakeMovie("feature.mkv");
        string fakeExe = MakeFakeExe();

        RunOnSta(() =>
        {
            EnsureAppResourcesLoaded();
            bool previousNotice = CompletionNotice.Enabled;
            CompletionNotice.Enabled = false;
            try
            {
                using var devices = new DiscDeviceManager(enablePhysicalEnumeration: false);
                var burnEngine = new VirtualBurnEngine();
                var drive = devices.GetRecorders().OfType<VirtualDiscRecorder>().First(r => r.UniqueId == "VDRV-01");
                var medium = VirtualDiscMedium.CreateBlankBluRay(DiscMediaType.BdR);
                drive.InsertMedia(medium);

                var vm = new DvdVideoViewModel(devices, burnEngine)
                {
                    BdmvToolRunner = new FakeFfmpeg(),
                    CustomFfmpegPath = fakeExe,
                    UseFfmpegWhenAvailable = false,
                    DurationProbe = (_, _) => Task.FromResult(9_000.0), // 2h 30m
                    VolumeLabel = "UI_TREE_BD",
                };

                var view = new DvdVideoView { DataContext = vm };
                Layout(view, 1280, 760);

                var modeCombo = FindByAutomationName<ComboBox>(view, "Authoring mode");
                modeCombo.SelectedItem = DvdVideoViewModel.BluRayModeName;
                Layout(view, 1280, 760);
                Assert.True(vm.IsBluRayMode);

                // 1. Create Top Menu and Fit-to-disc default ON (matching DVD-Video); toggling hides/disables scene-selection and fit readout.
                var createMenuCheck = FindByAutomationName<CheckBox>(view, "Create Blu-ray Top Menu");
                var scenesCheck = FindByAutomationName<CheckBox>(view, "Include scene-selection chapter pages");
                Assert.Equal(true, createMenuCheck.IsChecked);
                Assert.True(IsEffectivelyVisible(scenesCheck));
                Assert.True(scenesCheck.IsEnabled);

                createMenuCheck.IsChecked = false;
                Layout(view, 1280, 760);
                Assert.False(IsEffectivelyVisible(scenesCheck));
                Assert.False(scenesCheck.IsEnabled);

                createMenuCheck.IsChecked = true;
                Layout(view, 1280, 760);
                Assert.True(IsEffectivelyVisible(scenesCheck));
                Assert.True(scenesCheck.IsEnabled);
                Assert.True(scenesCheck.ActualWidth > 0);

                scenesCheck.IsChecked = true;
                Assert.True(vm.BdmvMenuScenes);
                Assert.True(vm.CreateBdmvOptions().MenuScenes);

                // 2. Fit-to-disc readout and BD-R 25 GB / BD-R DL 50 GB capacity selector.
                var fitCheck = FindByAutomationName<CheckBox>(view, "Fit Blu-ray video bitrate to disc");
                var capacityCombo = FindByAutomationName<ComboBox>(view, "Blu-ray disc capacity");
                var fitReadout = FindByAutomationName<TextBlock>(view, "Blu-ray fit-to-disc readout");
                Assert.Equal("BdmvFitSummary", AutomationProperties.GetAutomationId(fitReadout));
                Assert.Equal(true, fitCheck.IsChecked);
                Assert.True(IsEffectivelyVisible(fitReadout));

                fitCheck.IsChecked = false;
                Layout(view, 1280, 760);
                Assert.False(IsEffectivelyVisible(fitReadout));

                fitCheck.IsChecked = true;
                vm.SourceMediaFiles.Add(movie);
                PumpTask(vm.BdmvFitEstimateTask, TimeSpan.FromSeconds(15), "BdmvFitEstimateTask");
                Layout(view, 1280, 760);

                Assert.True(IsEffectivelyVisible(fitReadout));
                Assert.True(fitReadout.ActualWidth > 0);
                Assert.Contains("02:30:00", fitReadout.Text);
                Assert.Contains("kbps avg", fitReadout.Text);
                Assert.Contains("BD-R 25 GB", fitReadout.Text);

                capacityCombo.SelectedValue = true;
                Layout(view, 1280, 760);
                Assert.True(vm.BdmvDualLayer);
                Assert.Contains("BD-R DL 50 GB", fitReadout.Text);

                // Switch back to BD-R 25 GB so it matches the mounted single-layer BD-R medium.
                capacityCombo.SelectedValue = false;
                Layout(view, 1280, 760);

                // 3. Burn Blu-ray Disc button sits next to Build Blu-ray Video Image and runs DataBurnService + verify.
                var buildButton = FindByAutomationName<Button>(view, "Build Blu-ray Video image");
                var burnButton = FindByAutomationName<Button>(view, "Burn Blu-ray Disc");
                Assert.True(IsEffectivelyVisible(buildButton));
                Assert.True(IsEffectivelyVisible(burnButton));
                Assert.True(burnButton.ActualWidth > 0);
                Assert.Same(VisualTreeHelper.GetParent(buildButton), VisualTreeHelper.GetParent(burnButton));
                Assert.True(burnButton.IsEnabled);

                Assert.True(burnButton.Command.CanExecute("VDRV-01"));
                burnButton.Command.Execute("VDRV-01");
                var burnTask = vm.BurnBdmvDiscCommand.ExecutionTask;
                Assert.NotNull(burnTask);
                PumpTask(burnTask!, TimeSpan.FromSeconds(30), "BurnBdmvDisc");

                Assert.False(vm.IsBusy);
                Assert.True(medium.IsFinalized);
                Assert.True(medium.UsedSectors > 0);
                Assert.Contains("Blu-ray Video burn completed", vm.StatusMessage);
                Assert.Contains("not claimed", vm.StatusMessage);

                byte[] burned = new byte[(long)medium.UsedSectors * OpticalConstants.DataSectorSize];
                medium.ReadSectors(0, medium.UsedSectors, burned);
                var udf = new UdfTestWalker(burned);
                Assert.Equal(0x0250, udf.Revision);
                var validation = BdmvStructuralValidator.Validate(udf.Files.ToDictionary(kv => kv.Key.TrimStart('/'), kv => kv.Value), avchd: false);
                Assert.True(validation.Errors.Count == 0, string.Join(Environment.NewLine, validation.Errors));
            }
            finally
            {
                CompletionNotice.Enabled = previousNotice;
            }
        });
    }

    private static void PumpTask(Task task, TimeSpan timeout, string label)
    {
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        bool timedOut = false;
        var timer = new DispatcherTimer(timeout, DispatcherPriority.Normal, (_, _) =>
        {
            timedOut = true;
            frame.Continue = false;
        }, dispatcher);
        timer.Start();

        task.ContinueWith(_ => dispatcher.BeginInvoke(() => frame.Continue = false), TaskScheduler.Default);
        if (!task.IsCompleted)
        {
            Dispatcher.PushFrame(frame);
        }
        timer.Stop();

        if (timedOut && !task.IsCompleted)
        {
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s waiting for {label}.");
        }
        task.GetAwaiter().GetResult();
    }

    private static void EnsureAppResourcesLoaded()
    {
        if (Application.Current == null)
        {
            // Initialize Application on a non-pumped STA helper thread so Startup does not spawn MainWindow during tests.
            Exception? initError = null;
            var initThread = new Thread(() =>
            {
                try
                {
                    var app = new CdBurner.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    app.InitializeComponent();
                }
                catch (Exception ex)
                {
                    initError = ex;
                }
            });
            initThread.SetApartmentState(ApartmentState.STA);
            initThread.Start();
            Assert.True(initThread.Join(TimeSpan.FromSeconds(15)), "Timed out initializing Application resources.");
            if (initError != null)
            {
                throw new InvalidOperationException("Failed to initialize Application resources.", initError);
            }
        }
        else if (!Application.Current.Resources.Contains("DangerButtonStyle"))
        {
            var appResources = (ResourceDictionary)Application.LoadComponent(
                new Uri("/IgnisDisc;component/App.xaml", UriKind.Relative));
            Application.Current.Resources.MergedDictionaries.Add(appResources);
        }
    }

    private static void Layout(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
    }

    private static bool IsEffectivelyVisible(DependencyObject element)
    {
        DependencyObject? current = element;
        while (current != null)
        {
            if (current is UIElement ui && ui.Visibility != Visibility.Visible)
            {
                return false;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        return true;
    }

    private static T FindByAutomationName<T>(DependencyObject root, string name) where T : DependencyObject
        => Descendants<T>(root).First(e => string.Equals(AutomationProperties.GetName(e), name, StringComparison.Ordinal));

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (T deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext? previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The STA WPF visual-tree test did not finish within 60 seconds.");
        if (failure is not null)
        {
            throw new InvalidOperationException("WPF visual-tree test failed: " + failure, failure);
        }
    }
}
