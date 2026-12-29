using FlaUI.Core.AutomationElements;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using AForge;
using Point = AForge.Point;
using AForge.Imaging;
using BioLib;
namespace BioImager
{
    public partial class StageTool : Form
    {
        public MicroscopeSetup objectiveSetup = null;
        private readonly ToolStripMenuItem tiffCapture = new("Save as OME-TIFF");
        private readonly ToolStripMenuItem zarrCapture = new("Save as OME-Zarr");
        private readonly ToolStripMenuItem pyramidCapture = new("Build reduced levels (OME-TIFF)");
        private readonly ToolStripMenuItem takeObjectivePyramid = new("Take Pyramidal Image…");
        private readonly System.Windows.Forms.Button takePyramid = new()
        {
            Text = "Take Pyramid…",
            Name = "takePyramid",
            Location = new System.Drawing.Point(205, 222),
            Size = new System.Drawing.Size(122, 29),
            TabIndex = 168,
            UseVisualStyleBackColor = false
        };
        private readonly ToolStripMenuItem separateTiles = new("Save TIFF tiles separately") { CheckOnClick = true };
        private readonly ToolStripMenuItem reviewLastCapture = new("Review last capture…") { Enabled = false };
        private readonly ToolStripMenuItem reviewSavedTiffStack = new("Review camera OME-TIFF…");
        private readonly ToolStripMenuItem reviewSavedZarr = new("Review camera OME-Zarr…");
        private readonly ToolStripMenuItem stopAndSaveCapture = new("Stop and save time-lapse")
        {
            Enabled = false,
            ToolTipText = "Finish any time point in progress and save the time-lapse."
        };
        private readonly ToolStripMenuItem cancelCapture = new("Cancel acquisition")
        {
            Enabled = false,
            ToolTipText = "Discard this acquisition."
        };
        private CancellationTokenSource? captureCancellation;
        private CancellationTokenSource? captureStop;
        private Stopwatch? acquisitionClock;
        private CaptureRate? captureRate;
        private string? captureEstimate;
        private const long AutoOpenTiffStackBytes = 256L * 1024 * 1024;
        private bool updatingSlices;
        private bool choosingCaptureRecovery;

        public StageTool()
        {
            InitializeComponent();
            takePyramid.BackColor = takeImageBut.BackColor;
            takePyramid.ForeColor = takeImageBut.ForeColor;
            panel2.Controls.Add(takePyramid);
            takePyramid.Click += async (_, _) => await TakePyramidAsync();
            Microscope.Initialize();
            RefreshLastCaptureDisplay();
            //panel.Controls.Add(App.stageView);
            this.Show();
            objectiveSetup = App.setup;
            objBox.Items.AddRange(Microscope.Objectives.List.ToArray());
            folderBox.Text = ImagingFolder;
            Properties.Settings.Default.PropertyChanged += ImagingFolderChanged;
            Disposed += (_, _) => Properties.Settings.Default.PropertyChanged -= ImagingFolderChanged;
            nameBox.Text = Properties.Settings.Default.ImageName;
            var acquisitionMenu = new ToolStripMenuItem("Acquisition");
            var exposure = new ToolStripMenuItem("Camera Exposure…");
            var timeLapse = new ToolStripMenuItem("Take Time-Lapse…");
            var recoverCapture = new ToolStripMenuItem("Recover interrupted acquisition…");
            var zStack = new ToolStripMenuItem("Take Z-Stack…");
            var revealLastCapture = new ToolStripMenuItem("Show last capture in File Explorer") { Enabled = false };
            acquisitionMenu.DropDownItems.AddRange([exposure, timeLapse, zStack, takeObjectivePyramid, new ToolStripSeparator(),
                tiffCapture, zarrCapture, pyramidCapture, separateTiles,
                new ToolStripSeparator(), recoverCapture, reviewLastCapture, revealLastCapture, reviewSavedTiffStack, reviewSavedZarr,
                new ToolStripSeparator(), stopAndSaveCapture, cancelCapture]);
            acquisitionMenu.DropDownOpening += (_, _) =>
            {
                bool directCameraReady = panel2.Enabled && Microscope.HasDirectCamera && !Microscope.IsCameraAcquiring;
                tiffCapture.Enabled = zarrCapture.Enabled = pyramidCapture.Enabled = directCameraReady;
                exposure.Enabled = timeLapse.Enabled = zStack.Enabled = takeObjectivePyramid.Enabled = directCameraReady;
                separateTiles.Enabled = panel2.Enabled && !zarrCapture.Checked;
                reviewLastCapture.Enabled = revealLastCapture.Enabled = panel2.Enabled
                    && GetReviewableSavedCapture() != null;
                reviewSavedTiffStack.Enabled = reviewSavedZarr.Enabled = panel2.Enabled;
                recoverCapture.Enabled = panel2.Enabled && !Microscope.IsCameraAcquiring && !choosingCaptureRecovery;
            };
            exposure.Click += (_, _) => EditExposure();
            timeLapse.Click += async (_, _) => await TakeTimeLapseAsync();
            recoverCapture.Click += async (_, _) =>
            {
                if (choosingCaptureRecovery)
                    return;
                choosingCaptureRecovery = true;
                try { await RecoverCaptureAsync(); }
                finally { choosingCaptureRecovery = false; }
            };
            zStack.Click += async (_, _) => await TakeZStackAsync();
            takeObjectivePyramid.Click += async (_, _) => await TakePyramidAsync();
            reviewLastCapture.Click += async (_, _) =>
            {
                if (GetReviewableSavedCapture() is { } path)
                    await CameraSeriesPreviewForm.ShowAsync(this, path);
            };
            revealLastCapture.Click += async (_, _) => await ShowLastCaptureInExplorerAsync();
            reviewSavedTiffStack.Click += async (_, _) =>
            {
                using var open = new OpenFileDialog
                {
                    Title = "Review camera OME-TIFF",
                    Filter = "OME-TIFF images (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
                    InitialDirectory = Directory.Exists(ImagingFolder) ? ImagingFolder : ""
                };
                if (open.ShowDialog(this) == DialogResult.OK)
                    await CameraSeriesPreviewForm.ShowAsync(this, open.FileName);
            };
            reviewSavedZarr.Click += async (_, _) =>
            {
                using var open = new FolderBrowserDialog
                {
                    Description = "Select the saved OME-Zarr folder",
                    UseDescriptionForTitle = true,
                    InitialDirectory = Directory.Exists(ImagingFolder) ? ImagingFolder : "",
                    ShowNewFolderButton = false
                };
                if (open.ShowDialog(this) == DialogResult.OK)
                    await CameraSeriesPreviewForm.ShowAsync(this, open.SelectedPath);
            };
            var (omeZarr, pyramidal) = GetShortcutFormat();
            SetCaptureFormat(omeZarr, pyramidal);
            tiffCapture.Click += (_, _) => SetCaptureFormat(false, pyramidCapture.Checked);
            zarrCapture.Click += (_, _) => SetCaptureFormat(true, pyramidCapture.Checked);
            pyramidCapture.Click += (_, _) => SetCaptureFormat(zarrCapture.Checked, !pyramidCapture.Checked);
            cancelCapture.Click += (_, _) =>
            {
                cancelCapture.Enabled = false;
                stopAndSaveCapture.Enabled = false;
                ShowAcquisitionStatus("Canceling…");
                captureCancellation?.Cancel();
            };
            stopAndSaveCapture.Click += (_, _) =>
            {
                stopAndSaveCapture.Enabled = false;
                ShowAcquisitionStatus("Stopping and saving…");
                captureStop?.Cancel();
            };
            menuStrip.Items.Add(acquisitionMenu);
            dockBox.Checked = Properties.Settings.Default.DockMicro;
            int currentObjective;
            try { currentObjective = Microscope.Objectives.GetPosition(); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not read the initial objective position: {error.Message}");
                currentObjective = -1;
            }
            if ((uint)currentObjective >= (uint)Microscope.Objectives.List.Count)
                currentObjective = Microscope.Objectives.List.FindIndex(objective =>
                    double.IsFinite(objective.ViewWidth) && objective.ViewWidth > 0 &&
                    double.IsFinite(objective.ViewHeight) && objective.ViewHeight > 0);
            if (currentObjective < 0 && objBox.Items.Count > 0)
                currentObjective = 0;
            if (currentObjective >= 0)
                objBox.SelectedIndex = currentObjective;
            Microscope.viewSize = new PointD((double)moveXBox.Value, (double)moveYBox.Value);
            App.viewer?.UpdateView(false);
            UpdateSlices();

            timer.Start();
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ImagingFolder
        {
            get => Properties.Settings.Default.ImagingPath;
            set => Microscope.RememberImagingFolder(value);
        }

        private void ImagingFolderChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Properties.Settings.ImagingPath))
                UpdateIfOpen(() => folderBox.Text = ImagingFolder);
        }

        private void UpdateIfOpen(MethodInvoker update)
        {
            if (!IsHandleCreated || IsDisposed || Disposing)
                return;

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke((MethodInvoker)(() => UpdateIfOpen(update)));
                }
                catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed || Disposing)
                {
                    // The preferences outlive the window's handle.
                }
            }
            else
                update();
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ImageName
        {
            get
            {
                return nameBox.Text;
            }
            set
            {
                nameBox.Text = value;
                Properties.Settings.Default.ImageName = nameBox.Text;
                Properties.Settings.Default.Save();
            }
        }
        private void hideToolStripMenuItem_Click(object sender, EventArgs e)
        {
            panel2.Hide();
            //panel.Width = Width;
        }

        private void toolStripMenuItem1_Click(object sender, EventArgs e)
        {
            panel2.Show();
            //panel.Width -= panel2.Width;
        }
        private void hideToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            panel2.Hide();
            //panel.Width = Width;
        }

        private void showToolStripMenuItem_Click(object sender, EventArgs e)
        {
            panel2.Show();
            //panel.Width -= panel2.Width;
        }
        private void upBut_Click(object sender, EventArgs e)
        {
            Microscope.MoveUp((double)moveYBox.Value);
            App.viewer.UpdateOverlay();
        }

        private void rightBut_Click(object sender, EventArgs e)
        {
            Microscope.MoveRight((double)moveXBox.Value);
            App.viewer.UpdateOverlay();
        }

        private void downBut_Click(object sender, EventArgs e)
        {
            Microscope.MoveDown((double)moveYBox.Value);
            App.viewer.UpdateOverlay();
        }

        private void leftBut_Click(object sender, EventArgs e)
        {
            Microscope.MoveLeft((double)moveXBox.Value);
            App.viewer.UpdateOverlay();
        }

        private void objToolStripMenuItem_Click(object sender, EventArgs e)
        {
            App.setup.Show();
        }

        private void imagerToolStripMenuItem_Click(object sender, EventArgs e)
        {
            App.imager.Show();
        }

        private void objBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (objBox.SelectedIndex < 0)
                return;
            var objective = Microscope.Objectives.List[objBox.SelectedIndex];
            if (double.IsFinite(objective.ViewWidth) && objective.ViewWidth > 0 &&
                objective.ViewWidth <= (double)moveXBox.Maximum)
                moveXBox.Value = (decimal)objective.ViewWidth;
            if (double.IsFinite(objective.ViewHeight) && objective.ViewHeight > 0 &&
                objective.ViewHeight <= (double)moveYBox.Maximum)
                moveYBox.Value = (decimal)objective.ViewHeight;
        }
        private void setObjBut_Click(object sender, EventArgs e)
        {
            if (objBox.SelectedIndex < 0)
                return;
            try
            {
                Microscope.Objectives.SetPosition(objBox.SelectedIndex);
            }
            catch (InvalidOperationException error)
            {
                MessageBox.Show(this, error.Message, "Set Objective", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void topMostBox_CheckedChanged(object sender, EventArgs e)
        {
            TopMost = topMostBox.Checked;
        }

        private async void takeImageBut_Click(object sender, EventArgs e)
        {
            bool newTab = openCaptureInNewTabBox.Checked;
            await RunAcquisitionAsync(async cancellationToken =>
            {
                if (zarrCapture.Checked)
                {
                    string? path = await Microscope.TakeImageZarrAsync(ImagingFolder, pyramidCapture.Checked, cancellationToken);
                    await OpenCapturedImageAsync(path, 0, true, newTab: newTab);
                }
                else
                {
                    var image = Microscope.TakeImage(true, true, ImagingFolder, pyramidCapture.Checked, newTab: newTab);
                    if (image != null)
                        RecordSavedCapture(image.SourceFile);
                }
            });
        }

        private async Task TakePyramidAsync()
        {
            if (!Microscope.HasDirectCamera)
            {
                MessageBox.Show(this, "A direct camera is required for a pyramidal image.",
                    "Take Pyramidal Image", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var dialog = new CameraPyramidDialog(ImagingFolder, nameBox.Text, zarrCapture.Checked);
            if (!dialog.Confirm(this))
                return;

            string destination = dialog.Destination;
            string prefix = dialog.FilenamePrefix;
            bool zarr = dialog.SaveAsZarr;
            var plan = dialog.Plan;
            int totalFields = plan.Sum(level => level.Grid.TileCount);
            await RunAcquisitionAsync(async cancellationToken =>
            {
                var progress = CaptureProgress(totalFields, "fields", cancellationToken);
                string? path = await Microscope.TakeObjectivePyramidAsync(destination, prefix, zarr, plan,
                    progress, cancellationToken, CaptureFinalizationProgress(cancellationToken), dialog.ScanOrigin);
                await OpenCapturedImageAsync(path, 0, zarr);
            }, cancellable: true, saveAsZarr: zarr);
        }

        private async void stackBut_Click(object sender, EventArgs e) => await TakeZStackAsync();

        internal static void TakeImageShortcut(Form? owner)
        {
            using var captureTarget = TabsView.PinStageCaptureViewer();
            var (omeZarr, pyramidal) = GetShortcutFormat();
            if (omeZarr && Microscope.HasDirectCamera)
            {
                if (Microscope.TakeImageZarrSynchronously(pyramidal: pyramidal) is { } path)
                {
                    RecordSavedCapture(path);
                    PresentSavedShortcut(owner, path, singleImage: true);
                }
            }
            else if (Microscope.TakeImage(true, true, null, pyramidal) is { } image)
            {
                RecordSavedCapture(image.SourceFile);
            }
        }

        internal static void TakeZStackShortcut(Form? owner)
        {
            using var captureTarget = TabsView.PinStageCaptureViewer();
            var (omeZarr, pyramidal) = GetShortcutFormat();
            try
            {
                var saved = Microscope.SaveImageStackSynchronously(Microscope.UpperLimit, Microscope.LowerLimit,
                    Microscope.fInterVal, pyramidal: pyramidal, omeZarr: omeZarr);
                if (saved is { } stack)
                {
                    RecordSavedCapture(stack.Path);
                    PresentSavedShortcut(owner, stack.Path, stack.UncompressedBytes);
                }
            }
            catch (CameraStackInterruptedException ex) when (owner != null)
            {
                RecordSavedCapture(ex.FilePath, DescribeSavedExtent(ex.CapturedSlices, ex.PlannedSlices, "slices"));
                PresentSavedShortcut(owner, ex.FilePath, ex.UncompressedBytes, ex);
            }
        }

        private static (bool OmeZarr, bool Pyramidal) GetShortcutFormat()
        {
            var settings = Properties.Settings.Default;
            return (settings.CaptureAsOmeZarr, settings.CapturePyramidal);
        }

        private void SetCaptureFormat(bool omeZarr, bool pyramidal)
        {
            tiffCapture.Checked = !omeZarr;
            zarrCapture.Checked = omeZarr;
            pyramidCapture.Checked = pyramidal;
            pyramidCapture.Text = omeZarr ? "Build reduced levels (OME-Zarr)" : "Build reduced levels (OME-TIFF)";

            var settings = Properties.Settings.Default;
            if (settings.CaptureAsOmeZarr == omeZarr && settings.CapturePyramidal == pyramidal)
                return;
            settings.CaptureAsOmeZarr = omeZarr;
            settings.CapturePyramidal = pyramidal;
            settings.Save();
        }

        private static void PresentSavedShortcut(Form? owner, string path, long? uncompressedBytes = null,
            CameraStackInterruptedException? interruption = null, bool singleImage = false)
        {
            bool omeZarr = path.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase);
            if (omeZarr && (singleImage || TabsView.StageCaptureViewer != null) && interruption == null &&
                App.tabsView is { IsHandleCreated: true, IsDisposed: false, Disposing: false } tabs)
            {
                if (tabs.InvokeRequired)
                    tabs.BeginInvoke((MethodInvoker)(() => PresentSavedShortcut(tabs, path, uncompressedBytes, singleImage: singleImage)));
                else
                    _ = OpenSavedCaptureInViewerAsync(tabs, path, 0, true);
                return;
            }
            if (owner is { IsHandleCreated: true, IsDisposed: false, Disposing: false } && owner.InvokeRequired)
            {
                owner.BeginInvoke((MethodInvoker)(() => PresentSavedShortcut(owner, path, uncompressedBytes, interruption, singleImage)));
                return;
            }

            if (interruption != null && owner is { IsDisposed: false, Disposing: false })
                MessageBox.Show(owner, $"{interruption.Message}{Environment.NewLine}{Environment.NewLine}{path}",
                    "Z-stack interrupted", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            if (!omeZarr && uncompressedBytes is <= AutoOpenTiffStackBytes)
                Microscope.OpenSavedTiffStack(path);
            else if (owner is { IsHandleCreated: true, IsDisposed: false, Disposing: false })
                _ = CameraSeriesPreviewForm.ShowAsync(owner, path);
        }

        private async Task TakeZStackAsync()
        {
            if (!Microscope.HasDirectCamera)
            {
                MessageBox.Show(this, "Capturing a stack requires Python Microscope, Micro-Manager or a simulated camera.",
                    "Z-stack Acquisition", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            double upper = (double)upperLimBox.Value;
            double lower = (double)lowerLimBox.Value;
            double interval = (double)fIntervalBox.Value;
            int planeCount;
            try
            {
                planeCount = Microscope.GetStackPlaneCount(upper, lower, interval);
            }
            catch (Exception ex) when (ex is ArgumentException or OverflowException)
            {
                MessageBox.Show(this, ex.Message, "Z-stack Acquisition", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            using var dialog = new CameraZStackDialog(ImagingFolder, nameBox.Text, zarrCapture.Checked, pyramidCapture.Checked,
                planeCount, (upper, lower, interval));
            if (!dialog.Confirm(this))
                return;

            Microscope.UpperLimit = upper;
            Microscope.LowerLimit = lower;
            Microscope.fInterVal = interval;
            bool zarr = dialog.SaveAsZarr;
            bool pyramidal = dialog.SavePyramid;
            string destination = dialog.Destination;
            string filenamePrefix = dialog.FilenamePrefix;
            double? exposureMilliseconds = dialog.RequestedExposureMilliseconds;
            bool openAfterSaving = dialog.OpenAfterSaving;
            using var finish = new CancellationTokenSource();
            await RunAcquisitionAsync(async cancellationToken =>
            {
                var progress = CaptureProgress(planeCount, "slices", cancellationToken);
                var finalization = CaptureFinalizationProgress(cancellationToken);
                (string Path, long UncompressedBytes, int CapturedSlices)? saved;
                try
                {
                    saved = await Microscope.TakeImageStackAsync(upper, lower, interval, finish.Token,
                        zarr, destination, pyramidal, progress, cancellationToken, finalization, exposureMilliseconds, filenamePrefix,
                        exposureFeedback.Report);
                }
                catch (CameraStackInterruptedException ex)
                {
                    saved = (ex.FilePath, ex.UncompressedBytes, ex.CapturedSlices);
                    RecordSavedCapture(ex.FilePath, DescribeSavedExtent(ex.CapturedSlices, planeCount, "slices"));
                    stopAndSaveCapture.Enabled = false;
                    cancelCapture.Enabled = false;
                    MessageBox.Show(this, $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.FilePath}",
                        "Z-stack interrupted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                stopAndSaveCapture.Enabled = false;
                if (saved is not { } stack)
                    return;
                await PresentCapturedSeriesAsync(stack.Path, stack.UncompressedBytes, stack.CapturedSlices - 1, zarr, openAfterSaving,
                    DescribeSavedExtent(stack.CapturedSlices, planeCount, "slices"));
            }, cancellable: true, finish: finish, stopLabel: "Stop and save Z-stack",
                stopTip: "Finish any exposure in progress and save the captured slices.", saveAsZarr: zarr);
        }

        private void EditExposure()
        {
            try
            {
                double current = Microscope.GetCameraExposureMilliseconds();
                if (!double.IsFinite(current) || current < 0 || current >= (double)decimal.MaxValue)
                    throw new IOException("The camera did not report a valid exposure.");
                using var dialog = new CameraSettingsDialog("Camera Exposure", "Apply");
                var milliseconds = dialog.AddNumber("Exposure (ms)", (decimal)current, 0.000001m, decimal.MaxValue,
                    decimals: 6, step: 0.1m);
                if (!dialog.Confirm(this))
                    return;
                double requested = (double)milliseconds.Value;
                double applied = Microscope.SetCameraExposureMilliseconds(requested);
                if (CameraExposureFeedback.DescribeAdjustment(requested, applied) is { } adjustment)
                    MessageBox.Show(this, adjustment, "Camera Exposure",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Camera Exposure", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task TakeTimeLapseAsync()
        {
            var bounds = (UpperLimit: (double)upperLimBox.Value, LowerLimit: (double)lowerLimBox.Value,
                Step: (double)fIntervalBox.Value);
            using var dialog = new CameraTimeLapseDialog(ImagingFolder, nameBox.Text, zarrCapture.Checked, pyramidCapture.Checked, bounds);
            if (!dialog.Confirm(this))
                return;

            int count = dialog.Timepoints;
            var captureInterval = dialog.Interval;
            string destination = dialog.Destination;
            string filenamePrefix = dialog.FilenamePrefix;
            bool zarr = dialog.SaveAsZarr;
            bool pyramidal = dialog.SavePyramid;
            bool captureStack = dialog.UseZStack;
            double? exposureMilliseconds = dialog.RequestedExposureMilliseconds;
            bool openAfterSaving = dialog.OpenAfterSaving;
            using var finish = new CancellationTokenSource();
            await RunAcquisitionAsync(async cancellationToken =>
            {
                int planes = captureStack ? Microscope.GetStackPlaneCount(bounds.UpperLimit, bounds.LowerLimit, bounds.Step) : 1;
                var progress = CaptureProgress(checked(count * planes), "frames", cancellationToken, estimateRemaining: false);
                var finalization = CaptureFinalizationProgress(cancellationToken);
                var countdown = new Progress<(int Timepoint, TimeSpan Remaining)>(status =>
                {
                    if (!CanReportAcquisition(cancellationToken) || finish.IsCancellationRequested || !stopAndSaveCapture.Enabled)
                        return;
                    string message = status.Remaining == TimeSpan.Zero
                        ? $"Capturing time point {status.Timepoint:N0}"
                        : $"Time point {status.Timepoint:N0} in {FormatDuration(status.Remaining, roundUp: true)}";
                    ShowAcquisitionStatus(message, acquisitionProgressBar.Value);
                });
                (string Path, long UncompressedBytes, int CapturedTimePoints)? saved;
                try
                {
                    saved = await Microscope.TakeTimeLapseAsync(count, captureInterval, finish.Token,
                        zarr, destination, pyramidal, captureStack ? bounds : null,
                        progress, cancellationToken, finalization, countdown, exposureMilliseconds, filenamePrefix, exposureFeedback.Report);
                }
                catch (CameraTimeLapseInterruptedException ex)
                {
                    stopAndSaveCapture.Enabled = false;
                    cancelCapture.Enabled = false;
                    string details = ex.Message;
                    saved = null;
                    if (ex.SavedTimeLapsePath is string path)
                    {
                        RecordSavedCapture(path, DescribeSavedExtent(ex.CompletedTimePoints, count, "time points"));
                        saved = (path, ex.UncompressedBytes, ex.CompletedTimePoints);
                        details += $"{Environment.NewLine}{Environment.NewLine}{path}";
                    }
                    if (ex.PendingStackStagingPath is string stage)
                        details += $"{Environment.NewLine}{Environment.NewLine}{stage}{Environment.NewLine}"
                            + "Open Acquisition → Recover interrupted acquisition to save the completed slices as a separate stack.";
                    MessageBox.Show(this, details, "Time-lapse interrupted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                if (saved is not { } acquisition)
                    return;
                await PresentCapturedSeriesAsync(acquisition.Path, acquisition.UncompressedBytes, planes - 1, zarr, openAfterSaving,
                    DescribeSavedExtent(acquisition.CapturedTimePoints, count, "time points"));
            }, cancellable: true, finish: finish, saveAsZarr: zarr);
        }

        private static string? DescribeSavedExtent(int saved, int planned, string unit) =>
            saved < planned ? $"Saved {saved:N0} of {planned:N0} {unit}" : null;

        private async Task PresentCapturedSeriesAsync(string path, long uncompressedBytes, int z, bool zarr, bool openAfterSaving,
            string? extent)
        {
            stopAndSaveCapture.Enabled = false;
            cancelCapture.Enabled = false;
            RecordSavedCapture(path, extent);
            if (!openAfterSaving)
                return;

            if (zarr)
                await OpenCapturedImageAsync(path, z, true);
            else if (uncompressedBytes <= AutoOpenTiffStackBytes)
                await OpenCapturedImageAsync(path, 0, false, tileTiff: false);
            else
                await CameraSeriesPreviewForm.ShowAsync(this, path);
        }

        private async Task RecoverCaptureAsync()
        {
            using var picker = new CameraCaptureRecoveryDialog(ImagingFolder);
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedCapture is not { } candidate)
                return;

            CameraSeriesRecovery recovery;
            try
            {
                recovery = candidate.SourceTimepoint is int timepoint
                    ? await CameraSeriesRecovery.OpenPendingStackAsync(candidate.StagingPath, timepoint, CancellationToken.None)
                    : await CameraSeriesRecovery.OpenAsync(candidate.StagingPath, CancellationToken.None);
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException or System.Text.Json.JsonException)
            {
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, ex.Message, "Recover acquisition", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (IsDisposed || Disposing || !panel2.Enabled || Microscope.IsCameraAcquiring)
                return;

            string unit = recovery.IsStack ? "slices" : "time points";
            string extent = $"{candidate.Completed:N0} of {candidate.Planned:N0} {unit}";
            if (candidate.SourceTimepoint is int sourceTime)
                extent += $" from time point {sourceTime:N0}";
            string destination = Path.Combine(Path.GetDirectoryName(recovery.StagingPath)!, recovery.RecoveredFileName);
            while (!IsDisposed && !Disposing)
            {
                using var save = new CameraRecoveryDestinationDialog(recovery.StagingPath, destination, extent,
                    recovery.EstimateStorageAsync);
                if (!save.Confirm(this) || IsDisposed || Disposing)
                    return;
                destination = save.Destination;
                bool chooseAnother = false;
                await RunAcquisitionAsync(async cancellationToken =>
                {
                    var progress = CaptureFinalizationProgress(cancellationToken);
                    try
                    {
                        await Task.Run(() => recovery.SaveAsync(destination, progress, cancellationToken), cancellationToken);
                    }
                    catch (CameraSeriesRecovery.InsufficientSpaceException ex)
                    {
                        if (IsDisposed || Disposing)
                            return;
                        cancelCapture.Enabled = false;
                        MessageBox.Show(this, ex.Message, "Recover acquisition", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        chooseAnother = true;
                        return;
                    }
                    RecordSavedCapture(destination, recovery.Describe());
                    cancelCapture.Enabled = false;
                    await CameraSeriesPreviewForm.ShowAsync(this, destination);
                }, cancellable: true, saveAsZarr: save.SaveAsZarr, recovering: true);
                if (!chooseAnother)
                    return;
            }
        }

        private async Task ShowLastCaptureInExplorerAsync()
        {
            if (GetReviewableSavedCapture() is not { } path)
                return;

            try
            {
                await Task.Run(() => Win32.SelectInExplorer(path));
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing)
                    MessageBox.Show(this, $"{path}{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                        "Show in File Explorer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static string? GetReviewableSavedCapture()
        {
            string path = Properties.Settings.Default.LastCameraCapturePath;
            return !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path))
                ? path : null;
        }

        private static void RecordSavedCapture(string path, string? extent = null)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return;

            string savedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var settings = Properties.Settings.Default;
            lock (settings)
            {
                bool sameCapture = string.Equals(settings.LastCameraCapturePath, savedPath, StringComparison.Ordinal);
                if (sameCapture && (extent == null || extent == settings.LastCameraCaptureExtent))
                    return;

                settings.LastCameraCapturePath = savedPath;
                settings.LastCameraCaptureExtent = extent ?? string.Empty;
                try
                {
                    settings.Save();
                }
                catch (Exception ex) when (ex is ConfigurationErrorsException or IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not remember the last camera capture: {ex.Message}");
                }
            }
            if (App.stage is { } stage)
                stage.UpdateIfOpen(stage.RefreshLastCaptureDisplay);
        }

        private void RefreshLastCaptureDisplay()
        {
            var settings = Properties.Settings.Default;
            (string path, string extent) saved;
            lock (settings)
                saved = (settings.LastCameraCapturePath, settings.LastCameraCaptureExtent);
            if (string.IsNullOrWhiteSpace(saved.path))
                return;

            string name = Path.GetFileName(saved.path);
            string? folder = Path.GetDirectoryName(saved.path);
            savedCaptureName.Text = $"Saved {name}";
            savedCaptureFolder.Text = folder;
            savedCaptureFolder.Visible = true;
            savedCaptureExtent.Text = saved.extent;
            savedCaptureExtent.Visible = !string.IsNullOrEmpty(saved.extent);
            savedCaptureToolTip.SetToolTip(savedCaptureName, name);
            savedCaptureToolTip.SetToolTip(savedCaptureFolder, folder);
        }

        private bool CanReportAcquisition(CancellationToken cancellationToken) =>
            !IsDisposed && !Disposing && captureCancellation?.Token == cancellationToken &&
            !cancellationToken.IsCancellationRequested && cancelCapture.Enabled;

        private void ShowAcquisitionStatus(string message, int? percent = null, string? estimate = null)
        {
            acquisitionStatus.Text = message;
            acquisitionProgressBar.Style = percent.HasValue ? ProgressBarStyle.Blocks : ProgressBarStyle.Marquee;
            if (percent is int value)
                acquisitionProgressBar.Value = value;
            captureEstimate = estimate;
            UpdateAcquisitionTiming();
            Text = $"Stage Tool ({message})";
        }

        private void UpdateAcquisitionTiming()
        {
            if (acquisitionClock is { } clock)
            {
                string elapsed = $"Elapsed {FormatDuration(clock.Elapsed)}";
                acquisitionTiming.Text = captureEstimate is { } estimate ? $"{elapsed} · {estimate}" : elapsed;
            }
        }

        private static string FormatDuration(TimeSpan time, bool roundUp = false)
        {
            long seconds = time.Ticks / TimeSpan.TicksPerSecond;
            if (roundUp && time.Ticks % TimeSpan.TicksPerSecond != 0)
                seconds++;
            return $"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}";
        }

        private sealed class CaptureRate
        {
            private int previousCount;
            private TimeSpan previousTime;
            private double? secondsPerItem;

            internal TimeSpan? Estimate(int count, int total, TimeSpan elapsed)
            {
                int captured = count - previousCount;
                if (previousCount > 0 && captured > 0 && elapsed > previousTime)
                {
                    double sample = (elapsed - previousTime).TotalSeconds / captured;
                    // Weight recent fields more heavily so the estimate adapts to changes in capture speed.
                    double weight = 1 - Math.Pow(0.9, captured);
                    secondsPerItem = secondsPerItem is double rate ? rate + (sample - rate) * weight : sample;
                }
                previousCount = count;
                previousTime = elapsed;
                double? remaining = secondsPerItem * (total - count);
                return remaining is > 0 && remaining < TimeSpan.MaxValue.TotalSeconds
                    ? TimeSpan.FromSeconds(remaining.Value) : null;
            }
        }

        private IProgress<int> CaptureProgress(int total, string units, CancellationToken cancellationToken,
            bool estimateRemaining = true)
        {
            const string estimating = "Estimating capture time left…";
            var clock = acquisitionClock!;
            int previousCount = 0;
            ShowAcquisitionStatus($"0/{total:N0} {units} captured (0%)", 0, estimateRemaining ? estimating : null);
            IProgress<(int Written, TimeSpan Elapsed)> updates = new Progress<(int Written, TimeSpan Elapsed)>(status =>
            {
                if (!CanReportAcquisition(cancellationToken) || captureStop?.IsCancellationRequested == true ||
                    status.Written <= previousCount)
                    return;
                int written = Math.Min(status.Written, total);
                previousCount = written;
                int percent = (int)(100L * written / total);
                string message = $"{written:N0}/{total:N0} {units} captured ({percent}%)";
                if (written == total)
                {
                    stopAndSaveCapture.Enabled = false;
                    ShowAcquisitionStatus(message + " · Saving", percent);
                    return;
                }

                string? estimate = null;
                if (estimateRemaining)
                {
                    var remaining = (captureRate ??= new()).Estimate(written, total, status.Elapsed);
                    estimate = remaining is TimeSpan time ? $"Est. {FormatDuration(time, roundUp: true)} left to capture" : estimating;
                }
                ShowAcquisitionStatus(message, percent, estimate);
            });
            TimeSpan lastUpdate = TimeSpan.Zero;
            return new CameraWriteProgress.Reporter<int>(written =>
            {
                TimeSpan elapsed = clock.Elapsed;
                if (written == 1 || written >= total || elapsed - lastUpdate >= TimeSpan.FromMilliseconds(150))
                {
                    lastUpdate = elapsed;
                    updates.Report((written, elapsed));
                }
            });
        }

        private IProgress<(string Message, long Completed, long? Total)> CaptureFinalizationProgress(
            CancellationToken cancellationToken) =>
            new Progress<(string Message, long Completed, long? Total)>(status =>
            {
                if (!CanReportAcquisition(cancellationToken))
                    return;
                stopAndSaveCapture.Enabled = false;
                captureRate = null;
                int? percent = status.Total is long total && total > 0
                    ? (int)Math.Clamp(status.Completed * 100.0 / total, 0, 100) : null;
                string message = percent is int value ? $"{value}% · {status.Message}" : status.Message;
                ShowAcquisitionStatus(message, percent);
            });

        private async Task RunAcquisitionAsync(Func<CancellationToken, Task> acquire, bool cancellable = false,
            CancellationTokenSource? finish = null, string stopLabel = "Stop and save time-lapse",
            string stopTip = "Finish any time point in progress and save the time-lapse.", bool? saveAsZarr = null, bool recovering = false)
        {
            using var captureTarget = TabsView.PinStageCaptureViewer();
            bool zarr = saveAsZarr ?? zarrCapture.Checked;
            using var cancellation = zarr || cancellable ? new CancellationTokenSource() : null;
            string title = Text;
            exposureFeedback.Clear();
            captureCancellation = cancellation;
            captureStop = finish;
            acquisitionClock = Stopwatch.StartNew();
            captureRate = null;
            savedCapturePanel.Visible = false;
            acquisitionPanel.Visible = true;
            ShowAcquisitionStatus(recovering ? "Preparing recovery…" : "Preparing acquisition…");
            if (recovering)
            {
                cancelCapture.Text = "Cancel recovery";
                cancelCapture.ToolTipText = "Cancel writing the recovered copy.";
            }
            cancelCapture.Enabled = cancellation != null;
            stopAndSaveCapture.Text = stopLabel;
            stopAndSaveCapture.ToolTipText = stopTip;
            stopAndSaveCapture.Enabled = finish != null;
            panel2.Enabled = false;
            UseWaitCursor = true;
            try
            {
                if (cancellation != null)
                    await Task.Yield();
                await acquire(cancellation?.Token ?? CancellationToken.None);
            }
            catch (OperationCanceledException) when (cancellation?.IsCancellationRequested == true)
            {
            }
            catch (Exception ex) when (ex is CameraTimeLapseSaveException or CameraStackSaveException)
            {
                cancelCapture.Enabled = false;
                stopAndSaveCapture.Enabled = false;
                string path = ex is CameraStackSaveException stack ? stack.StagingPath : ((CameraTimeLapseSaveException)ex).StagingPath;
                MessageBox.Show(this, $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{path}{Environment.NewLine}{Environment.NewLine}"
                    + "Open Acquisition → Recover interrupted acquisition… to save the completed capture.",
                    "Camera acquisition save failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (CameraSlideScanInterruptedException ex)
            {
                RecordSavedCapture(ex.FilePath, DescribeSavedExtent(ex.CapturedTiles, ex.PlannedTiles, "fields"));
                cancelCapture.Enabled = false;
                stopAndSaveCapture.Enabled = false;
                MessageBox.Show(this, $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.FilePath}",
                    "Slide scan interrupted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                await CameraSeriesPreviewForm.ShowAsync(this, ex.FilePath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, recovering ? "Recover acquisition" : "Camera Acquisition", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                captureCancellation = null;
                captureStop = null;
                acquisitionClock = null;
                captureRate = null;
                acquisitionPanel.Visible = false;
                savedCapturePanel.Visible = true;
                cancelCapture.Enabled = false;
                if (recovering)
                {
                    cancelCapture.Text = "Cancel acquisition";
                    cancelCapture.ToolTipText = "Discard this acquisition.";
                }
                stopAndSaveCapture.Enabled = false;
                Text = title;
                UseWaitCursor = false;
                panel2.Enabled = true;
            }
        }

        private async Task OpenCapturedImageAsync(string? path, int z, bool zarr, bool tileTiff = true, bool newTab = false)
        {
            cancelCapture.Enabled = false;
            if (path == null)
                return;
            if (acquisitionClock != null)
                ShowAcquisitionStatus("Opening saved capture…");
            RecordSavedCapture(path);
            await OpenSavedCaptureInViewerAsync(this, path, z, zarr, tileTiff, newTab);
        }

        private static async Task OpenSavedCaptureInViewerAsync(Form owner, string path, int z, bool zarr,
            bool tileTiff = true, bool newTab = false)
        {
            try
            {
                var image = zarr
                    ? await BioImage.OpenURL(OmeZarrUriResolver.Resolve(path), new ZCT(z, 0, 0), 0, 0, 256, 256)
                    : await BioImage.OpenFile(path, 0, false, false, tileTiff, 0, 0, 256, 256);
                if (image == null)
                    throw new IOException("The reader did not return an image.");
                if (App.tabsView is { IsDisposed: false, Disposing: false } tabs)
                    tabs.AddCapturedImage(image, newTab);
                else if (owner.IsDisposed || owner.Disposing)
                    image.Dispose();
                else
                    Images.AddImage(image);
            }
            catch (Exception ex)
            {
                if (!owner.IsDisposed && !owner.Disposing)
                    MessageBox.Show(owner, $"Saved to {path}{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                        "Acquisition Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        /// If the dockBox checkbox is checked, then we set the window location based on the imaging app
        /// location
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        private void timer_Tick(object sender, EventArgs e)
        {
            UpdateAcquisitionTiming();
            if (dockBox.Checked)
            {
                if (!Properties.Settings.Default.PycroManager && !Properties.Settings.Default.PMicroscope)
                {
                    //We set window location based on imaging app location.
                    Win32.Rect r = new Win32.Rect();
                    Win32.GetWindowRect(Imager.apph, ref r);
                    Point pp = new Point(r.Right - Width, r.Bottom - Height - App.imager.Height - 30);
                    this.Location = new System.Drawing.Point((int)pp.X, (int)pp.Y);
                }
                string s = Win32.GetActiveWindowTitle();
                if (s != null)
                    if (s.Contains(Properties.Settings.Default.AppName))
                    {
                        if (dockBox.Checked)
                            Show();
                        else
                        {
                            if (!s.Contains("Imager"))
                            {
                                if (dockBox.Checked)
                                    Hide();
                            }
                        }
                    }
            }

        }

        /// If the checkbox is checked, set the value of the "DockMicro" setting to true
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void dockBox_CheckedChanged(object sender, EventArgs e)
        {
            Properties.Settings.Default.DockMicro = dockBox.Checked;
#if DEBUG
            this.Location = new System.Drawing.Point(0, 0);
#endif
        }

        /// This function sets the upper limit of the focus range to the current focus position
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs e
        private void setUpperBut_Click(object sender, EventArgs e)
        {
            upperLimBox.Value = (decimal)Microscope.Focus.GetFocus(true);
        }

        /// This function sets the lower limit of the focus range to the current focus position
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        private void setLowerBut_Click(object sender, EventArgs e)
        {
            lowerLimBox.Value = (decimal)Microscope.Focus.GetFocus(true);
        }

        /// When the user changes the value of the fIntervalBox, the value of the fIntervalBox is
        /// assigned to the fInterVal variable in the Microscope class
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs e
        private void fIntervalBox_ValueChanged(object sender, EventArgs e)
        {
            Microscope.fInterVal = (double)fIntervalBox.Value;
            UpdateSlices();
        }
        /// The function UpdateSlices() updates the number of slices in the sliceBox.Value based on the
        /// upperLimBox.Value, lowerLimBox.Value, and fIntervalBox.Value
        private void UpdateSlices()
        {
            if (updatingSlices)
                return;
            updatingSlices = true;
            try
            {
                if (upperLimBox.Value < lowerLimBox.Value || fIntervalBox.Value <= 0)
                    return;
                int slices = Microscope.GetStackPlaneCount((double)upperLimBox.Value,
                    (double)lowerLimBox.Value, (double)fIntervalBox.Value);
                sliceBox.Value = Math.Clamp(slices, sliceBox.Minimum, sliceBox.Maximum);
            }
            finally
            {
                updatingSlices = false;
            }
        }
        /// When the user changes the number of slices, the function changes the interval between slices
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        private void sliceBox_ValueChanged(object sender, EventArgs e)
        {
            decimal span = upperLimBox.Value - lowerLimBox.Value;
            if (updatingSlices || span <= 0)
                return;
            decimal interval = sliceBox.Value == 1
                ? span + 1
                : span / (sliceBox.Value - 1);
            fIntervalBox.Value = Math.Clamp(interval, fIntervalBox.Minimum, fIntervalBox.Maximum);
            UpdateSlices();
        }

        /// When the value of the upper limit box is changed, the upper limit of the microscope is set
        /// to the value of the upper limit box
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        private void upperLimBox_ValueChanged(object sender, EventArgs e)
        {
            Microscope.UpperLimit = (double)upperLimBox.Value;
            UpdateSlices();
        }

        /// When the value of the lower limit box is changed, the lower limit of the microscope is set
        /// to the value of the lower limit box.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        private void lowerLimBox_ValueChanged(object sender, EventArgs e)
        {
            Microscope.LowerLimit = (double)lowerLimBox.Value;
            UpdateSlices();
        }

        /// When the text in the textbox changes, the text is saved to the settings file
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void nameBox_TextChanged(object sender, EventArgs e)
        {
            Properties.Settings.Default.ImageName = nameBox.Text;
            Properties.Settings.Default.Save();
        }

        /// The user clicks the "Tiles" button, which opens a dialog box to get the number of tiles in
        /// the X and Y directions. The dialog box returns the number of tiles in the X and Y
        /// directions. The microscope takes the tiles
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        /// 
        /// @return The dialog result.
        private async void tilesBut_Click(object sender, EventArgs e)
        {
            using var dialog = new ImageTiles();
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            int columns = dialog.SizeX;
            int rows = dialog.SizeY;
            bool zarr = zarrCapture.Checked;
            bool mosaic = zarr || (Microscope.HasDirectCamera && !separateTiles.Checked);
            using var finish = mosaic ? new CancellationTokenSource() : null;
            await RunAcquisitionAsync(async cancellationToken =>
            {
                if (mosaic)
                {
                    var progress = CaptureProgress(checked(columns * rows), "fields", cancellationToken);
                    var finalization = zarr ? null : new Progress<CameraTiffMosaicProgress>(status =>
                    {
                        if (CanReportAcquisition(cancellationToken))
                            ShowAcquisitionStatus(status.StatusText, status.Percent);
                    });
                    var result = await Microscope.TakeTileMosaicAsync(columns, rows, ImagingFolder, zarr,
                        pyramidCapture.Checked, progress, cancellationToken, finalization, finish!.Token);
                    if (result is { } saved)
                    {
                        cancelCapture.Enabled = false;
                        stopAndSaveCapture.Enabled = false;
                        if (DescribeSavedExtent(saved.CapturedTiles, saved.PlannedTiles, "fields") is { } extent)
                        {
                            RecordSavedCapture(saved.Path, extent);
                            await CameraSeriesPreviewForm.ShowAsync(this, saved.Path);
                        }
                        else
                            await OpenCapturedImageAsync(saved.Path, 0, zarr);
                    }
                }
                else
                {
                    var tile = Microscope.TakeTiles(columns, rows).LastOrDefault();
                    if (tile != null)
                        RecordSavedCapture(tile.SourceFile);
                }
            }, cancellable: mosaic, finish: finish, stopLabel: "Stop and save tile scan",
                stopTip: "Finish the field in progress and save the captured fields.");
        }

        /// The user clicks a button, a dialog box opens, the user selects a folder, the folder path is
        /// saved in a text box, the folder path is saved in a class, and the folder path is saved in the
        /// application settings
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        private void setFolderBut_Click(object sender, EventArgs e)
        {
            if (Microscope.ChooseImagingFolder(this) is { } folder)
                Microscope.SetFolder(folder);
        }

        /// When the value of the moveXBox changes, the viewSize of the microscope is changed to the
        /// value of the moveXBox
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void moveXBox_ValueChanged(object sender, EventArgs e)
        {
            Microscope.viewSize = new PointD((double)moveXBox.Value, (double)moveYBox.Value);
            if (App.viewer != null)
                App.viewer.UpdateView();
        }

        /// When the user changes the value of the moveYBox, the viewSize of the microscope is changed
        /// to the new value
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs e
        private void moveYBox_ValueChanged(object sender, EventArgs e)
        {
            Microscope.viewSize = new PointD((double)moveXBox.Value, (double)moveYBox.Value);
            if (App.viewer != null)
                App.viewer.UpdateView();
        }

        private void goUpperBut_Click(object sender, EventArgs e)
        {
            Microscope.SetFocus((double)upperLimBox.Value);
        }

        private void goLowerBut_Click(object sender, EventArgs e)
        {
            Microscope.SetFocus((double)lowerLimBox.Value);
        }

        private void viewBut_Click(object sender, EventArgs e)
        {
            if (!Automation.Properties.ContainsKey("LiveView"))
            {
                MessageBox.Show("'LiveView' GUI Property not set. Go to automation tab and create a property corresponding to the live view GUI element.");
                return;
            }
            System.Drawing.Rectangle re = Automation.Properties["LiveView"].GetBounds();
            Microscope.SetFocus((double)upperLimBox.Value);
            long max = long.MinValue;
            double ud = (double)upperLimBox.Value;
            for (double i = 0; i < (double)upperLimBox.Value; i += (double)focusInterval.Value)
            {
                Microscope.SetFocus((double)i);
                System.Drawing.Graphics g;
                System.Drawing.Bitmap b = new System.Drawing.Bitmap((int)re.Width, (int)re.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                g = System.Drawing.Graphics.FromImage(b);
                g.CopyFromScreen(new System.Drawing.Point((int)re.X, (int)re.Y), new System.Drawing.Point(0, 0), new System.Drawing.Size(re.Width, re.Height));
                Clipboard.SetImage(b);
                System.Drawing.Imaging.BitmapData d = b.LockBits(new System.Drawing.Rectangle(0, 0, b.Width, b.Height), System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                AForge.Bitmap bf = new AForge.Bitmap("", new UnmanagedImage(d.Scan0, b.Width, b.Height, b.Width * 4, PixelFormat.Format32bppArgb), new ZCT(), 0);
                long dd = BioImage.CalculateFocusQuality(bf);
                if (max < dd)
                {
                    max = dd;
                    ud = (double)i;
                }
                b.UnlockBits(d);
                g.Dispose();
                b.Dispose();
            }
            Microscope.SetFocus(ud);
        }
    }
}
