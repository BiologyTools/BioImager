using AForge;
using NetVips;
using System;
using System.Collections.Generic;
using System.Configuration;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using BioLib;
namespace BioImager
{
    public partial class SlideImager : Form
    {
        /// Convert a point in the stage coordinate system to a point in the image coordinate system
        /// 
        /// @param PointD 
        /// 
        /// @return A PointF object.
        public static PointD ToImageSpace(PointD p, PointD stage, double physX, double physY)
        {
            PointD pp = new PointD();
            pp.X = (float)((p.X - stage.X) / physX);
            pp.Y = (float)((p.Y - stage.Y) / physY);
            return pp;
        }
        public class BaseLevel
        {
            public double Focus { get; set; }
            public int Objective { get; set; }
            public BaseLevel(double focus, int objective)
            {
                Focus = focus;
                Objective = objective;
            }
            public override string ToString()
            {
                return $"Focus {Focus:G} µm · Objective {Objective}";
            }
        }
        public class Level
        {
            public List<Level> Levels = new List<Level>();
            public Level Parent { get; set; } = null;
            public Point3D Location { get; set; }
            public List<BioImage> BioImages { get; set; } = new List<BioImage>();
            public int Objective { get; set; }
            public double Focus { get; set; }
            public NetVips.Image VipsImage { get; set; }
            public PixelFormat PixelFormat { get; set; }
            public double PhysicalX { get; set; }
            public double PhysicalY { get; set; }
            public AForge.Bitmap Image { get; set; } = null;
            public double Width { get; set; }
            public double Height { get; set; }
            public int Index {  get; set; }
            public double WidthPx { get { return Width / PhysicalX; } }
            public double HeightPx { get { return Height / PhysicalY; } }
            public List<Channel> Channels = new List<Channel>();
            public Enums.ForeignTiffCompression Compression { get; set; }
            public int CompressionLevel { get; set; }
            public void Init(double w, double h, PixelFormat pf, int index)
            {
                RectangleD r = Microscope.GetObjectiveViewRectangle();
                int wi = (int)(w / r.W);
                int hi = (int)(h / r.H);
                double xx = 2 * index;
                if(index==0)
                    Image = new AForge.Bitmap((int)(w / PhysicalX), (int)(h / PhysicalY), pf);
                else
                    Image = new AForge.Bitmap((int)(w / PhysicalX / xx), (int)(h / PhysicalY / xx), pf);
                int bands = BioImage.GetBands(pf);
                if (Image.BitsPerPixel > 8)
                    VipsImage = NetVips.Image.NewFromMemory(Image.Data, (ulong)Image.Length, Image.Width, Image.Height, bands, Enums.BandFormat.Ushort);
                else
                    VipsImage = NetVips.Image.NewFromMemory(Image.Data, (ulong)Image.Length, Image.Width, Image.Height, bands, Enums.BandFormat.Uchar);
            }
            public Level(double w, double h, PixelFormat pf, int levels, Enums.ForeignTiffCompression comp, double physX, double physY)
            {
                PhysicalX = physX; PhysicalY = physY;
                Compression = comp;
                for (int i = 0; i < levels; i++)
                {
                    Levels.Add(new Level(w, h, pf));
                    Levels[i].Parent = this;
                }
            }
            public Level(double w, double h, PixelFormat pf)
            {
                Width = w; Height = h; PixelFormat = pf;
            }
            public void SaveLevel(string file)
            {
                string met = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>" +
                "<OME xmlns=\"http://www.openmicroscopy.org/Schemas/OME/2016-06\" " +
                "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" " +
                "xsi:schemaLocation=\"http://www.openmicroscopy.org/Schemas/OME/2016-06 http://www.openmicroscopy.org/Schemas/OME/2016-06/ome.xsd\">";
                int c = Parent.Image.RGBChannelsCount;
                string endian = Parent.Image.LittleEndian.ToString().ToLower();
                int ib = 0;
                met +=
                "<Image ID=\"Image:" + ib + "\">" +
                "<Pixels BigEndian=\"" + endian + "\" DimensionOrder= \"XYCZT\" ID= \"Pixels:0\" Interleaved=\"true\" " +
                "PhysicalSizeX=\"" + PhysicalX + "\" PhysicalSizeXUnit=\"µm\" PhysicalSizeY=\"" + PhysicalY + "\" PhysicalSizeYUnit=\"µm\" SignificantBits=\"" + Parent.Image.BitsPerPixel + "\" " +
                "SizeC = \"" + c + "\" SizeT = \"" + 1 + "\" SizeX =\"" + Parent.Image.Width +
                "\" SizeY= \"" + Parent.Image.Height + "\" SizeZ=\"" + 1;
                if (Parent.Image.BitsPerPixel > 8) met += "\" Type= \"uint16\">";
                else met += "\" Type= \"uint8\">";
                int i = 0;
                foreach (Channel ch in Channels)
                {
                    met += "<Channel ID=\"Channel:" + ib + ":" + i + "\" SamplesPerPixel=\"1\"></Channel>";
                    i++;
                }
                met += "</Pixels></Image></OME>";
                A:
                try
                {
                    using var mutated = Parent.VipsImage.Mutate(mutable =>
                    {
                        // Set the ImageDescription tag
                        mutable.Set(GValue.GStrType, "image-description", met);
                        mutable.Set(GValue.GIntType, "page-height", Parent.Image.Height);
                    });
                    if (Parent.Image.BitsPerPixel > 8)
                        mutated.Tiffsave(file, Compression, 1, Enums.ForeignTiffPredictor.None, true, (int)512, (int)512, true, false, 16,
                        Enums.ForeignTiffResunit.Cm, 1000 * PhysicalX, 1000 * PhysicalY, true, null, Enums.RegionShrink.Nearest,
                        CompressionLevel, true, Enums.ForeignDzDepth.Onetile, true, false, null, null, (int)Parent.Image.Height);
                    else
                        mutated.Tiffsave(file, Compression, 1, Enums.ForeignTiffPredictor.None, true, (int)512, (int)512, true, false, 8,
                        Enums.ForeignTiffResunit.Cm, 1000 * PhysicalX, 1000 * PhysicalY, true, null, Enums.RegionShrink.Nearest,
                        CompressionLevel, true, Enums.ForeignDzDepth.Onetile, true, false, null, null, (int)Parent.Image.Height);
                }
                catch (Exception e)
                {
                    Console.WriteLine(e.ToString());
                    goto A;
                }
                

            }
            public void SaveLevels(string file)
            {
                string met = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>" +
                "<OME xmlns=\"http://www.openmicroscopy.org/Schemas/OME/2016-06\" " +
                "xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" " +
                "xsi:schemaLocation=\"http://www.openmicroscopy.org/Schemas/OME/2016-06 http://www.openmicroscopy.org/Schemas/OME/2016-06/ome.xsd\">";
                int c = Image.RGBChannelsCount;
                string endian = Image.LittleEndian.ToString().ToLower();
                int ib = 0;
                foreach (Level l in Levels)
                {
                    met +=
                    "<Image ID=\"Image:" + ib + "\">" +
                    "<Pixels BigEndian=\"" + endian + "\" DimensionOrder= \"XYCZT\" ID= \"Pixels:0\" Interleaved=\"true\" " +
                    "PhysicalSizeX=\"" + PhysicalX + "\" PhysicalSizeXUnit=\"µm\" PhysicalSizeY=\"" + PhysicalY + "\" PhysicalSizeYUnit=\"µm\" SignificantBits=\"" + Image.BitsPerPixel + "\" " +
                    "SizeC = \"" + c + "\" SizeT = \"" + 1 + "\" SizeX =\"" + Image.Width +
                    "\" SizeY= \"" + Image.Height + "\" SizeZ=\"" + 1;
                    if (Image.BitsPerPixel > 8) met += "\" Type= \"uint16\">";
                    else met += "\" Type= \"uint8\">";
                    int i = 0;
                    foreach (Channel ch in l.Channels)
                    {
                        met += "<Channel ID=\"Channel:" + ib + ":" + i + "\" SamplesPerPixel=\"1\"></Channel>";
                        i++;
                    }
                    met += "</Pixels></Image>";
                    ib++;
                }
                met += "</OME>";
                int li = 0;
                foreach (Level l in Levels)
                {
                    string fs = file.Replace(".ome.tif", "");
                    NetVips.Image im = NetVips.Image.NewFromFile(fs + "-" + li + "ome.tif");
                    using var mutated = im.Mutate(mutable =>
                    {
                        // Set the ImageDescription tag
                        mutable.Set(GValue.GStrType, "image-description", met);
                        mutable.Set(GValue.GIntType, "page-height", l.Height * l.PhysicalY);
                    });
                    if (l.Image.BitsPerPixel > 8)
                        mutated.Tiffsave(file, Compression, 1, Enums.ForeignTiffPredictor.None, true, (int)l.WidthPx, (int)l.HeightPx, true, false, 16,
                        Enums.ForeignTiffResunit.Cm, 1000 * l.PhysicalX, 1000 * l.PhysicalY, true, null, Enums.RegionShrink.Nearest,
                        CompressionLevel, true, Enums.ForeignDzDepth.One, true, false, null, null, (int)l.HeightPx);
                    else
                        mutated.Tiffsave(file, Compression, 1, Enums.ForeignTiffPredictor.None, true, (int)l.WidthPx, (int)l.HeightPx, true, false, 8,
                        Enums.ForeignTiffResunit.Cm, 1000 * l.PhysicalX, 1000 * l.PhysicalY, true, null, Enums.RegionShrink.Nearest,
                        CompressionLevel, true, Enums.ForeignDzDepth.One, true, false, null, null, (int)l.HeightPx);
                    li++;
                }
            }
            public void ImageLevel(int level)
            {
                Level l = Levels[level];
                if (l.Image == null)
                    Init(l.Width, l.Height, l.PixelFormat, l.Index);
                Microscope.SetPosition(new Point3D(l.Location.X, l.Location.Y, l.Focus));
                Microscope.Objectives.SetPosition(l.Objective);
                RectangleD r = Microscope.GetObjectiveViewRectangle();
                int w = (int)Math.Ceiling(l.Width / r.W);
                int h = (int)Math.Ceiling(l.Height / r.H);
                bool leftright = false;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        Point3D pd = Microscope.GetPosition();
                        l.ImageTile(new PointD(pd.X, pd.Y));
                        if (leftright)
                            Microscope.MoveFieldLeft();
                        else
                            Microscope.MoveFieldRight();
                    }
                    Point3D p = Microscope.GetPosition();
                    l.ImageTile(new PointD(p.X, p.Y));
                    leftright = !leftright;
                    Microscope.MoveFieldDown();
                }
            }
            private void ImageTile(PointD loc)
            {
            A:
                BioImage b = Microscope.TakeImage(false, false, false);
                if (b == null)
                    goto A;
                PhysicalX = b.PhysicalSizeX;
                PhysicalY = b.PhysicalSizeY;
                Channels = b.Channels;
                PointD pd = ToImageSpace(loc, new PointD(Location.X, Location.Y), b.PhysicalSizeX, b.PhysicalSizeY);
                int bands = BioImage.GetBands(PixelFormat);
                NetVips.Image im;
                if (b.bitsPerPixel > 8)
                    im = NetVips.Image.NewFromMemory(b.Buffers[0].Data, (ulong)b.Buffers[0].Length, b.Buffers[0].Width, b.Buffers[0].Height, bands, Enums.BandFormat.Ushort);
                else
                    im = NetVips.Image.NewFromMemory(b.Buffers[0].Data, (ulong)b.Buffers[0].Length, b.Buffers[0].Width, b.Buffers[0].Height, bands, Enums.BandFormat.Uchar);
                Parent.VipsImage = Parent.VipsImage.Insert(im, (int)pd.X, (int)pd.Y);
                im.Dispose();
                b.Dispose();
            }
        }
        private CancellationTokenSource? activeScan;
        private CancellationTokenSource? activeScanStop;
        private bool updatingScanSettings;
        private bool zarrOutput;
        private bool checkingSetupInputs;
        private bool preparingResume;
        private CameraFrameSize? estimateCamera;
        private ulong? destinationFree;
        internal bool CanResumeScan => activeScan == null && !preparingResume && !IsDisposed && !Disposing;
        internal event EventHandler? ResumeStateChanged;

        public SlideImager()
        {
            InitializeComponent();
            RestoreLastScanPath();
            var resumeMenu = new ContextMenuStrip();
            var resumeLast = new ToolStripMenuItem("Resume last saved scan…");
            resumeLast.Click += async (_, _) =>
            {
                if (GetAvailableLastScan() is { Partial: true } scan)
                    await ConfirmResumeScanAsync(scan.Path, scan.Zarr);
            };
            resumeMenu.Items.Add(resumeLast);
            resumeMenu.Items.Add(new ToolStripSeparator());
            resumeMenu.Items.Add("Resume OME-TIFF…", null, async (_, _) => await ChooseResumeScanAsync(zarr: false));
            resumeMenu.Items.Add("Resume OME-Zarr…", null, async (_, _) => await ChooseResumeScanAsync(zarr: true));
            resumeMenu.Items.Add(new ToolStripSeparator());
            resumeMenu.Items.Add("Recover interrupted scan…", null, async (_, _) => await RecoverMosaicAsync());
            resumeMenu.Opening += (_, _) => resumeLast.Enabled = CanResumeScan && GetAvailableLastScan() is { Partial: true };
            resumeBut.ContextMenuStrip = resumeMenu;
            resumeBut.Click += (_, _) => resumeMenu.Show(resumeBut, new System.Drawing.Point(0, resumeBut.Height));
            Disposed += (_, _) => resumeMenu.Dispose();
            objBox.Items.AddRange(Microscope.Objectives.List.ToArray());
            foreach (var coordinate in new[] { xBox, yBox, wBox, hBox })
                coordinate.ValueChanged += (_, _) => RefreshStorageEstimate();
            pyramidBox.CheckedChanged += (_, _) => RefreshStorageEstimate();
            VisibleChanged += async (_, _) =>
            {
                if (Visible)
                    await ReadSetupInputsAsync();
            };
            Activated += (_, _) => UpdateLastScanActions();
            Shown += (_, _) =>
            {
                try
                {
                    int objectiveIndex = Microscope.Objectives.GetPosition();
                    objBox.SelectedIndex = objectiveIndex >= 0 && objectiveIndex < objBox.Items.Count ? objectiveIndex : -1;
                    SetFocusFromStage();
                }
                catch (Exception ex)
                {
                    toolStripStatusLabel.Text = ex.Message;
                }
            };
        }

        private void setToStageBut_Click(object sender, EventArgs e)
        {
            Point3D position = Microscope.GetPosition();
            xBox.Value = (decimal)position.X;
            yBox.Value = (decimal)position.Y;
        }

        private void setSizeBut_Click(object sender, EventArgs e)
        {
            Point3D position = Microscope.GetPosition();
            decimal endX = (decimal)position.X;
            decimal endY = (decimal)position.Y;
            wBox.Value = Math.Abs(endX - xBox.Value);
            hBox.Value = Math.Abs(endY - yBox.Value);
            xBox.Value = Math.Min(xBox.Value, endX);
            yBox.Value = Math.Min(yBox.Value, endY);
        }

        private RectangleD ScanArea => new((double)xBox.Value, (double)yBox.Value, (double)wBox.Value, (double)hBox.Value);

        private BaseLevel[] GetScans() => listBox.Items.Count == 0
            ? [new BaseLevel((double)focBox.Value, objBox.SelectedIndex)]
            : listBox.Items.Cast<BaseLevel>().ToArray();

        private async void chooseOutputBut_Click(object sender, EventArgs e)
        {
            if (saveFileDialog.ShowDialog(this) != DialogResult.OK)
                return;
            try
            {
                bool zarr = saveFileDialog.FilterIndex == 2;
                destinationBox.Text = GetOutputPaths(saveFileDialog.FileName, zarr, 1)[0];
                zarrOutput = zarr;
                await ReadSetupInputsAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Slide Imager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async Task ReadSetupInputsAsync()
        {
            if (checkingSetupInputs || !CanResumeScan)
                return;
            bool readExposure = exposureInput.RequestedMilliseconds == null;
            string? destination = destinationBox.TextLength == 0 ? null : Path.GetDirectoryName(destinationBox.Text);
            if (!readExposure && destination == null)
                return;

            checkingSetupInputs = true;
            if (readExposure)
                exposureInput.ShowReading();
            estimateCamera = null;
            destinationFree = null;
            UpdateOutputButtons();
            RefreshStorageEstimate();
            try
            {
                var (camera, free, milliseconds) = await Task.Run(() =>
                {
                    var size = destination == null ? null : Microscope.ReadCameraFrameSize();
                    ulong? available = destination == null ? null : CameraStorageEstimate.AvailableBytes(destination);
                    double? exposure = readExposure ? Microscope.TryReadCameraExposureMilliseconds() : null;
                    return (size, available, exposure);
                });
                estimateCamera = camera;
                destinationFree = free;
                if (readExposure && !IsDisposed && !Disposing)
                    exposureInput.SetCurrentExposure(milliseconds);
            }
            finally
            {
                checkingSetupInputs = false;
                if (!IsDisposed)
                {
                    UpdateOutputButtons();
                    RefreshStorageEstimate();
                }
            }
        }

        private void UpdateOutputButtons()
        {
            bool outputAvailable = CanResumeScan && !checkingSetupInputs;
            chooseOutputBut.Enabled = outputAvailable;
            startBut.Enabled = outputAvailable && destinationBox.TextLength > 0;
            resumeBut.Enabled = CanResumeScan;
            ResumeStateChanged?.Invoke(this, EventArgs.Empty);
        }

        private void RefreshStorageEstimate()
        {
            if (destinationBox.TextLength == 0)
            {
                storageLabel.Text = "Choose an output path to estimate storage.";
                return;
            }
            if (checkingSetupInputs)
            {
                storageLabel.Text = "Reading camera dimensions and available space…";
                return;
            }

            var lines = new List<string>();
            try
            {
                var area = ScanArea;
                var plans = GetScans().Select(scan => Microscope.GetSlideScanPlan(area, scan.Objective)).ToArray();
                long fields = plans.Sum(plan => (long)plan.Grid.TileCount);
                lines.Add($"{plans.Length:N0} {(plans.Length == 1 ? "scan" : "scans")} · {fields:N0} camera fields · {(zarrOutput ? "OME-Zarr" : "OME-TIFF")}");
                if (estimateCamera is { } camera)
                {
                    var (output, peak) = CameraStorageEstimate.ForSlideScans(camera, plans, zarrOutput, pyramidBox.Checked);
                    lines.Add($"Before compression   {CameraStorageEstimate.FormatBytes(output)} output · {CameraStorageEstimate.FormatBytes(peak)} peak with temporary files");
                    lines.Add(destinationFree is ulong free
                        ? $"{CameraStorageEstimate.FormatBytes(free)} free at destination{(peak > free ? " · Estimate exceeds available space" : "")}"
                        : "Destination space unavailable");
                }
                else
                {
                    lines.Add("Camera dimensions unavailable");
                    if (destinationFree is ulong free)
                        lines.Add($"{CameraStorageEstimate.FormatBytes(free)} free at destination");
                }
            }
            catch (OverflowException)
            {
                lines.Add("The scan dimensions exceed the supported range.");
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                lines.Add(ex.Message);
            }
            storageLabel.Text = string.Join(Environment.NewLine, lines);
        }

        private async void startBut_Click(object sender, EventArgs e)
        {
            if (!startBut.Enabled)
                return;
            try
            {
                if (!Microscope.HasDirectCamera)
                    throw new NotSupportedException("Slide imaging requires Python Microscope, Micro-Manager or a simulated camera.");
                var area = ScanArea;
                var scans = GetScans();
                int[] counts = scans.Select(scan => Microscope.GetSlideScanPlan(area, scan.Objective).Grid.TileCount).ToArray();
                string[] paths = GetOutputPaths(destinationBox.Text, zarrOutput, scans.Length);
                bool pyramidal = pyramidBox.Checked;
                double? exposureMilliseconds = exposureInput.RequestedMilliseconds;
                await RunScansAsync(paths, counts, zarrOutput, (i, progress, discard, finalization, finish) =>
                    Microscope.TakeSlideAsync(paths[i], area, scans[i].Objective, scans[i].Focus, pyramidal,
                        progress, discard, finalization, finish, exposureMilliseconds, exposureFeedback.Report));
            }
            catch (Exception ex)
            {
                ShowScanError(ex);
            }
        }

        private async Task ChooseResumeScanAsync(bool zarr)
        {
            if (!CanResumeScan)
                return;
            if (ChoosePartialScan(zarr) is { } sourcePath)
                await ConfirmResumeScanAsync(sourcePath, zarr);
        }

        private async Task RecoverMosaicAsync()
        {
            if (!CanResumeScan || Microscope.IsCameraAcquiring)
                return;
            string folder = Path.GetDirectoryName(destinationBox.Text)
                ?? Path.GetDirectoryName(Properties.Settings.Default.LastSlideScanPath)
                ?? Properties.Settings.Default.ImagingPath;
            using var picker = new CameraCaptureRecoveryDialog(folder, mosaic: true);
            if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedStagingPath is not { } stage)
                return;

            using var cancellation = new CancellationTokenSource();
            activeScan = cancellation;
            SetScanning(true);
            stopAndSaveBut.Enabled = false;
            try
            {
                var recovery = await CameraMosaicRecovery.OpenAsync(stage, cancellation.Token);
                string extent = $"{recovery.Fields.Count:N0} of {recovery.Capture.Plan.Grid.TileCount:N0} fields";
                string destination = Path.Combine(Path.GetDirectoryName(recovery.StagingPath)!, recovery.RecoveredFileName);
                using var save = new CameraRecoveryDestinationDialog(recovery.StagingPath, destination, extent, recovery.EstimateStorageAsync);
                if (IsDisposed || Disposing || !save.Confirm(this) || IsDisposed || Disposing)
                    return;

                toolStripProgressBar.Style = ProgressBarStyle.Marquee;
                var progress = new Progress<(string Message, long Completed, long? Total)>(update =>
                {
                    if (activeScan != cancellation || IsDisposed || Disposing)
                        return;
                    toolStripStatusLabel.Text = update.Message;
                    toolStripProgressBar.Style = update.Total is > 0 ? ProgressBarStyle.Blocks : ProgressBarStyle.Marquee;
                    if (update.Total is > 0)
                        toolStripProgressBar.Value = (int)Math.Clamp(100d * update.Completed / update.Total.Value, 0, 100);
                });
                await Task.Run(() => recovery.SaveAsync(save.Destination, progress, cancellation.Token), cancellation.Token);
                bool partial = recovery.Fields.Count < recovery.Capture.Plan.Grid.TileCount;
                RecordSavedScan(save.Destination, partial);
                cancelBut.Enabled = false;
                toolStripStatusLabel.Text = $"Recovered {recovery.Fields.Count:N0} fields";
                await CameraSeriesPreviewForm.ShowAsync(this, save.Destination);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                toolStripStatusLabel.Text = "Recovery canceled";
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException or
                System.Text.Json.JsonException or InvalidOperationException or OverflowException)
            {
                if (!IsDisposed && !Disposing)
                    ShowScanError(ex);
            }
            finally
            {
                activeScan = null;
                if (!IsDisposed && !Disposing)
                {
                    toolStripProgressBar.Style = ProgressBarStyle.Blocks;
                    SetScanning(false);
                }
            }
        }

        internal async Task ConfirmResumeScanAsync(string sourcePath, bool zarr, Form? owner = null)
        {
            if (!CanResumeScan)
                return;
            preparingResume = true;
            UpdateOutputButtons();
            try
            {
                var source = await CameraSeriesPreview.OpenAsync(sourcePath);
                if (IsDisposed || Disposing || owner is { IsDisposed: true } or { Disposing: true })
                    return;
                var replay = new CameraMosaicReplay(source);
                using var preview = new CameraResumeScanDialog(replay, zarr);
                if (!preview.Confirm(owner ?? this) || IsDisposed || Disposing)
                    return;
                if (owner != null)
                {
                    Show();
                    Activate();
                }
                await ResumeScanAsync(replay, preview.Destination, preview.SaveAsZarr, preview.MatchLastExposure);
            }
            catch (Exception ex)
            {
                if (!IsDisposed && !Disposing && owner is not ({ IsDisposed: true } or { Disposing: true }))
                    ShowScanError(ex, owner);
            }
            finally
            {
                preparingResume = false;
                if (!IsDisposed && !Disposing)
                    UpdateOutputButtons();
            }
        }

        private Task ResumeScanAsync(CameraMosaicReplay replay, string path, bool zarr, bool matchLastExposure) =>
            RunScansAsync([path], [replay.Plan.Grid.TileCount], zarr, (_, progress, discard, finalization, finish) =>
                Microscope.ResumeSlideScanAsync(replay, path, progress, discard, finalization, finish, matchLastExposure,
                    exposureFeedback.Report), replay.CapturedFields);

        private string? ChoosePartialScan(bool zarr)
        {
            if (zarr)
            {
                using var folder = new FolderBrowserDialog
                {
                    Description = "Choose the partial OME-Zarr scan",
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = false
                };
                return folder.ShowDialog(this) == DialogResult.OK ? folder.SelectedPath : null;
            }
            using var file = new OpenFileDialog
            {
                Title = "Choose the partial OME-TIFF scan",
                Filter = "OME-TIFF (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff"
            };
            return file.ShowDialog(this) == DialogResult.OK ? file.FileName : null;
        }

        private delegate Task<(string Path, int CapturedTiles, int PlannedTiles)?> AcquireScan(int index, IProgress<int> progress,
            CancellationToken discard, IProgress<CameraTiffMosaicProgress>? finalization, CancellationToken finish);

        private async Task RunScansAsync(string[] paths, int[] counts, bool zarr, AcquireScan acquire, int copiedFields = 0)
        {
            int saved = 0;
            using var cancellation = new CancellationTokenSource();
            using var stopAndSave = new CancellationTokenSource();
            try
            {
                foreach (string path in paths)
                {
                    if (File.Exists(path) || Directory.Exists(path))
                        throw new IOException($"The output already exists: {path}");
                }

                activeScan = cancellation;
                activeScanStop = stopAndSave;
                exposureFeedback.Clear();
                SetScanning(true);
                for (int i = 0; i < paths.Length; i++)
                {
                    int scanNumber = i + 1;
                    int tiles = counts[i];
                    toolStripStatusLabel.Text = copiedFields > 0 ? "Reading acquired fields" : $"Scan {scanNumber}/{paths.Length} • 0/{tiles} tiles";
                    toolStripProgressBar.Style = ProgressBarStyle.Blocks;
                    toolStripProgressBar.Value = 0;
                    await Task.Yield();
                    bool CanReportProgress() => activeScan == cancellation && !cancellation.IsCancellationRequested && saved < scanNumber;
                    var progress = new Progress<int>(written =>
                    {
                        if (!CanReportProgress())
                            return;
                        if (written == tiles && scanNumber == paths.Length)
                            stopAndSaveBut.Enabled = false;
                        if (stopAndSave.IsCancellationRequested)
                            return;
                        toolStripStatusLabel.Text = copiedFields > 0 && written <= copiedFields
                            ? $"Copied {written} of {copiedFields} acquired fields"
                            : written == tiles ? $"Scan {scanNumber}/{paths.Length} • Finalizing"
                            : $"Scan {scanNumber}/{paths.Length} • {written}/{tiles} tiles";
                        toolStripProgressBar.Value = (int)(100L * written / tiles);
                    });
                    var finalization = zarr ? null : new Progress<CameraTiffMosaicProgress>(status =>
                    {
                        if (!CanReportProgress())
                            return;
                        toolStripProgressBar.Style = status.Percent.HasValue ? ProgressBarStyle.Blocks : ProgressBarStyle.Marquee;
                        if (status.Percent is int percent)
                            toolStripProgressBar.Value = percent;
                        toolStripStatusLabel.Text = $"Scan {scanNumber}/{paths.Length} • {status.StatusText}";
                    });
                    var result = await acquire(i, progress, cancellation.Token, finalization, stopAndSave.Token);
                    if (result is { } mosaic)
                    {
                        bool partial = mosaic.CapturedTiles < mosaic.PlannedTiles;
                        RecordSavedScan(mosaic.Path, partial);
                        saved++;
                        if (partial)
                        {
                            ShowPartialScan(mosaic.CapturedTiles, mosaic.PlannedTiles);
                            return;
                        }
                    }
                    if (stopAndSave.IsCancellationRequested && saved < paths.Length)
                    {
                        toolStripProgressBar.Style = ProgressBarStyle.Blocks;
                        toolStripProgressBar.Value = saved == 0 ? 0 : 100;
                        toolStripStatusLabel.Text = saved == 0 ? (copiedFields > 0 ? "Stopped before capturing another field" : "Stopped before capturing a field")
                            : $"Scan queue stopped • {saved} {(saved == 1 ? "scan" : "scans")} saved";
                        return;
                    }
                }
                toolStripProgressBar.Style = ProgressBarStyle.Blocks;
                toolStripProgressBar.Value = 100;
                toolStripStatusLabel.Text = paths.Length == 1
                    ? $"Saved {Path.GetFileName(paths[0])}"
                    : $"Saved {paths.Length} scans";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                toolStripStatusLabel.Text = saved == 0 ? "Scan canceled" : $"Scan canceled • {saved} saved";
            }
            catch (CameraSlideScanInterruptedException ex)
            {
                RecordSavedScan(ex.FilePath, ex.CapturedTiles < ex.PlannedTiles);
                saved++;
                cancelBut.Enabled = false;
                stopAndSaveBut.Enabled = false;
                ShowPartialScan(ex.CapturedTiles, ex.PlannedTiles);
                MessageBox.Show(this, $"{ex.Message}{Environment.NewLine}{Environment.NewLine}{ex.FilePath}",
                    "Slide scan interrupted", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch (Exception ex)
            {
                toolStripStatusLabel.Text = saved == 0 ? "Scan failed" : $"Scan failed • {saved} saved";
                MessageBox.Show(this, ex.Message, "Slide Imager", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                if (activeScan == cancellation)
                {
                    activeScan = null;
                    activeScanStop = null;
                    toolStripProgressBar.Style = ProgressBarStyle.Blocks;
                    if (saved > 0)
                    {
                        destinationBox.Clear();
                        RefreshStorageEstimate();
                    }
                    SetScanning(false);
                }
            }
        }

        private void ShowScanError(Exception ex, Form? owner = null)
        {
            toolStripStatusLabel.Text = "Scan failed";
            MessageBox.Show(owner ?? this, ex.Message, "Slide Imager", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        internal static string[] GetOutputPaths(string path, bool zarr, int scanCount)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scanCount);
            string extension = zarr ? ".ome.zarr" : ".ome.tif";
            string[] recognizedExtensions = [".ome.tiff", ".ome.tif", ".ome.zarr", ".tiff", ".tif", ".zarr"];
            string? oldExtension = recognizedExtensions.FirstOrDefault(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
            string stem = oldExtension == null ? path : path[..^oldExtension.Length];
            if (string.IsNullOrWhiteSpace(Path.GetFileName(stem)))
                throw new ArgumentException("Enter a name for the slide scan.");
            if (scanCount == 1)
                return [stem + extension];
            return Enumerable.Range(1, scanCount).Select(i => $"{stem}-{i:D2}{extension}").ToArray();
        }

        private void SetScanning(bool scanning)
        {
            foreach (Control control in Controls)
            {
                if (control != cancelBut && control != stopAndSaveBut && control != statusStrip && control != storageLabel
                    && control != lastSavedScanLabel && control != lastSavedScanPath && control != exposureFeedback)
                    control.Enabled = !scanning;
            }
            cancelBut.Enabled = scanning;
            stopAndSaveBut.Enabled = scanning;
            UpdateLastScanActions();
            UpdateOutputButtons();
        }

        private void RecordSavedScan(string path, bool partial)
        {
            RememberSavedScan(path, partial);
            if (IsDisposed || Disposing)
                return;
            if (InvokeRequired)
                Invoke(RestoreLastScanPath);
            else
                RestoreLastScanPath();
        }

        private static void RememberSavedScan(string path, bool partial)
        {
            if (!File.Exists(path) && !Directory.Exists(path))
                return;

            string savedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var settings = Properties.Settings.Default;
            lock (settings)
            {
                if (settings.LastSlideScanPath == savedPath && settings.LastSlideScanPartial == partial)
                    return;
                settings.LastSlideScanPath = savedPath;
                settings.LastSlideScanPartial = partial;
                try
                {
                    settings.Save();
                }
                catch (Exception ex) when (ex is ConfigurationErrorsException or IOException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not remember the last slide scan: {ex.Message}");
                }
            }
        }

        private void RestoreLastScanPath() =>
            lastSavedScanPath.Text = Properties.Settings.Default.LastSlideScanPath;

        private static (string Path, bool Partial, bool Zarr)? GetAvailableLastScan()
        {
            var settings = Properties.Settings.Default;
            (string path, bool partial) saved;
            lock (settings)
                saved = (settings.LastSlideScanPath, settings.LastSlideScanPartial);
            if (string.IsNullOrWhiteSpace(saved.path) || !Path.IsPathFullyQualified(saved.path))
                return null;

            if (Directory.Exists(saved.path))
                return (saved.path, saved.partial, true);
            return File.Exists(saved.path) ? (saved.path, saved.partial, false) : null;
        }

        private void UpdateLastScanActions() =>
            reviewBut.Enabled = revealScanBut.Enabled = activeScan == null && GetAvailableLastScan() != null;

        private async void reviewBut_Click(object sender, EventArgs e)
        {
            if (activeScan == null && GetAvailableLastScan() is { } scan)
                await CameraSeriesPreviewForm.ShowAsync(this, scan.Path);
        }

        private async void revealScanBut_Click(object sender, EventArgs e)
        {
            if (activeScan != null || GetAvailableLastScan() is not { } scan)
                return;
            string path = scan.Path;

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
            finally
            {
                if (!IsDisposed && !Disposing)
                    UpdateLastScanActions();
            }
        }

        private void cancelBut_Click(object sender, EventArgs e)
        {
            if (activeScan == null)
                return;
            cancelBut.Enabled = false;
            stopAndSaveBut.Enabled = false;
            toolStripStatusLabel.Text = "Canceling scan";
            activeScan.Cancel();
        }

        private void stopAndSaveBut_Click(object sender, EventArgs e)
        {
            if (activeScanStop == null || activeScanStop.IsCancellationRequested)
                return;
            stopAndSaveBut.Enabled = false;
            toolStripStatusLabel.Text = "Stopping and saving";
            activeScanStop.Cancel();
        }

        private void ShowPartialScan(int capturedTiles, int plannedTiles)
        {
            toolStripProgressBar.Style = ProgressBarStyle.Blocks;
            toolStripProgressBar.Value = (int)(100L * capturedTiles / plannedTiles);
            toolStripStatusLabel.Text = $"Partial scan saved • {capturedTiles}/{plannedTiles} fields";
        }

        private void addBut_Click(object sender, EventArgs e)
        {
            if (objBox.SelectedIndex < 0)
                return;
            var scan = new BaseLevel((double)focBox.Value, objBox.SelectedIndex);
            listBox.SelectedIndex = listBox.Items.Add(scan);
            RefreshStorageEstimate();
        }

        private void SlideImager_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (activeScan != null)
                cancelBut_Click(sender, EventArgs.Empty);
            if (e.CloseReason != CloseReason.UserClosing)
                return;
            e.Cancel = true;
            if (activeScan == null)
                Hide();
        }

        private void focBut_Click(object sender, EventArgs e)
        {
            SetFocusFromStage();
        }

        private void SetFocusFromStage()
        {
            focBox.Value = (decimal)Microscope.Focus.GetFocus(true);
        }

        private void listBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (listBox.SelectedItem is not BaseLevel scan)
                return;
            updatingScanSettings = true;
            try
            {
                focBox.Value = (decimal)scan.Focus;
                objBox.SelectedIndex = scan.Objective;
            }
            finally
            {
                updatingScanSettings = false;
            }
        }

        private void objBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (!updatingScanSettings && listBox.SelectedItem is BaseLevel scan)
            {
                scan.Objective = objBox.SelectedIndex;
                listBox.Refresh();
            }
            if (!updatingScanSettings)
                RefreshStorageEstimate();
        }

        private void focBox_ValueChanged(object sender, EventArgs e)
        {
            if (!updatingScanSettings && listBox.SelectedItem is BaseLevel scan)
            {
                scan.Focus = (double)focBox.Value;
                listBox.Refresh();
            }
        }

        private void remBut_Click(object sender, EventArgs e)
        {
            if (listBox.SelectedIndex >= 0)
            {
                listBox.Items.RemoveAt(listBox.SelectedIndex);
                RefreshStorageEstimate();
            }
        }
    }
}
