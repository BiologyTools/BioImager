using PointD = AForge.PointD;
using RectangleD = AForge.RectangleD;

namespace BioImager
{
    internal sealed class CameraPyramidDialog : CameraSettingsDialog
    {
        private readonly ComboBox outputFormat = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 150,
            AccessibleName = "Pyramid output format"
        };
        private readonly NumericUpDown levels = new()
        {
            Minimum = 2,
            Maximum = 2,
            Value = 2,
            Width = 120,
            AccessibleName = "Total pyramid levels"
        };
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 320, AccessibleName = "Save folder" };
        private readonly TextBox filenamePrefix = new() { Width = 320, AccessibleName = "Image name prefix" };
        private readonly Button entireSlide = new() { AutoSize = true, Text = "Use Entire WSI", Visible = false, Enabled = false };
        private readonly Button selectedRoi = new() { AutoSize = true, Text = "Use Selected ROI", Enabled = false };
        private readonly Label areaDescription = new()
        {
            AutoSize = true,
            MaximumSize = new Size(420, 0),
            Text = "The current stage XY is the top-left corner. Each objective scans the same width and height at its own resolution."
        };
        private readonly Label summary = new() { AutoSize = true, MaximumSize = new Size(420, 0) };
        private readonly NumericUpDown scanWidth;
        private readonly NumericUpDown scanHeight;
        private IReadOnlyList<Objectives.Objective> objectives = [];
        private CameraFrameSize? camera;
        private RectangleD? simulatedBounds;
        private RectangleD? wholeSlideBounds;
        private PointD? scanOrigin;
        private PointD? presetSize;
        private string? cameraError;
        private bool readingCamera = true;

        internal bool SaveAsZarr => outputFormat.SelectedIndex == 1;
        internal IReadOnlyList<CameraObjectivePyramidLevel> Plan { get; private set; } = [];
        internal PointD? ScanOrigin => scanOrigin;
        internal string Destination => outputPath.Text;
        internal string FilenamePrefix => filenamePrefix.Text;

        internal CameraPyramidDialog(string destination, string prefix, bool zarr)
            : base("Take Pyramidal Image", "Capture")
        {
            outputPath.Text = destination;
            filenamePrefix.Text = prefix;
            outputFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
            outputFormat.SelectedIndex = zarr ? 1 : 0;

            AddRow("Output format", outputFormat);
            AddRow("Total levels", levels);
            scanWidth = AddNumber("Scan width (µm)", 0.001m, 0.001m, 100_000_000, decimals: 3);
            scanHeight = AddNumber("Scan height (µm)", 0.001m, 0.001m, 100_000_000, decimals: 3);
            scanWidth.AccessibleName = "Scan width in micrometers";
            scanHeight.AccessibleName = "Scan height in micrometers";
            scanWidth.Enabled = scanHeight.Enabled = false;
            var areaButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            areaButtons.Controls.AddRange([selectedRoi, entireSlide]);
            AddFullWidth(areaButtons);
            AddFullWidth(areaDescription);
            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += (_, _) => Browse();
            var folder = new FlowLayoutPanel
            {
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                WrapContents = false
            };
            folder.Controls.AddRange([outputPath, browse]);
            AddRow("Save folder", folder);
            AddRow("Image name", filenamePrefix);
            AddFullWidth(summary);

            outputFormat.SelectedIndexChanged += (_, _) => UpdateOptions();
            levels.ValueChanged += (_, _) => UpdateOptions();
            scanWidth.ValueChanged += ScanDimensionsChanged;
            scanHeight.ValueChanged += ScanDimensionsChanged;
            entireSlide.Click += (_, _) =>
            {
                if (wholeSlideBounds is { } bounds)
                    SetScanArea(bounds, "Entire WSI");
            };
            selectedRoi.Click += (_, _) => UseSelectedRoi();
            filenamePrefix.TextChanged += (_, _) => UpdateOptions();
            ((Button)AcceptButton!).Enabled = false;
            Shown += async (_, _) => await LoadCameraAsync();
            UpdateOptions();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (DialogResult == DialogResult.OK)
            {
                UpdateOptions();
                e.Cancel = !((Button)AcceptButton!).Enabled;
            }
            base.OnFormClosing(e);
        }

        private async Task LoadCameraAsync()
        {
            try
            {
                (camera, simulatedBounds, wholeSlideBounds) = await Task.Run(() =>
                    (Microscope.ReadCameraFrameSize(), Microscope.GetSimulatedPyramidScanBounds(),
                        Microscope.GetSimulatedPyramidScanBounds(new PointD(0, 0))));
                if (IsDisposed || Disposing)
                    return;
                if (camera == null)
                    return;
                if (simulatedBounds is { } bounds)
                {
                    scanOrigin = new PointD(bounds.X, bounds.Y);
                    DescribeScanOrigin(scanOrigin.Value);
                }
                entireSlide.Visible = wholeSlideBounds is { W: > 0, H: > 0 } slide
                    && double.IsFinite(slide.W) && double.IsFinite(slide.H);
                objectives = Microscope.GetObjectivePyramidObjectives();
                levels.Maximum = Math.Max(2, objectives.Count);
                if (objectives.Count >= 2)
                {
                    scanWidth.Value = DefaultDimension(scanWidth, objectives[0].ViewWidth);
                    scanHeight.Value = DefaultDimension(scanHeight, objectives[0].ViewHeight);
                    scanWidth.Enabled = scanHeight.Enabled = true;
                    entireSlide.Enabled = selectedRoi.Enabled = true;
                }
            }
            catch (Exception error)
            {
                if (IsDisposed || Disposing)
                    return;
                cameraError = error.Message;
            }
            finally
            {
                readingCamera = false;
                if (!IsDisposed && !Disposing)
                    UpdateOptions();
            }
        }

        private static decimal DefaultDimension(NumericUpDown control, double fieldSize) =>
            decimal.Round((decimal)Math.Clamp(fieldSize, (double)control.Minimum, (double)control.Maximum),
                control.DecimalPlaces, MidpointRounding.ToZero);

        private void DescribeScanOrigin(PointD origin, string area = "Scan", bool clipped = false) =>
            areaDescription.Text = $"{area} starts at stage X {origin.X:N3} µm, Y {origin.Y:N3} µm."
                + (clipped ? " The scan area was clipped to the simulated slide." : "");

        private void UseSelectedRoi()
        {
            try
            {
                if (App.viewer is not { IsDisposed: false } viewer)
                    throw new InvalidOperationException("Select one ROI in the image viewer, then reopen Take Pyramidal Image.");
                SetScanArea(viewer.GetSelectedRoiScanArea(), "ROI bounding box");
            }
            catch (InvalidOperationException error)
            {
                MessageBox.Show(this, error.Message, "Use Selected ROI", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void SetScanArea(RectangleD area, string name)
        {
            bool clipped = false;
            if (wholeSlideBounds is { } slide)
            {
                double x = Math.Max(area.X, slide.X);
                double y = Math.Max(area.Y, slide.Y);
                double availableWidth = slide.W - (x - slide.X);
                double availableHeight = slide.H - (y - slide.Y);
                double width = Math.Min(availableWidth, area.W - (x - area.X));
                double height = Math.Min(availableHeight, area.H - (y - area.Y));
                if (width <= 0 || height <= 0)
                    throw new InvalidOperationException("The selected ROI is outside the simulated slide.");

                clipped = x != area.X || y != area.Y || width != area.W || height != area.H;
                simulatedBounds = new RectangleD(x, y, availableWidth, availableHeight);
                area = new RectangleD(x, y, width, height);
            }

            scanOrigin = new PointD(area.X, area.Y);
            DescribeScanOrigin(scanOrigin.Value, name, clipped);
            scanWidth.Value = DefaultDimension(scanWidth, area.W);
            scanHeight.Value = DefaultDimension(scanHeight, area.H);
            presetSize = new PointD(area.W, area.H);
            UpdateOptions();
        }

        private void ScanDimensionsChanged(object? sender, EventArgs e)
        {
            presetSize = null;
            UpdateOptions();
        }

        private void Browse()
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Choose where to save the pyramidal image",
                UseDescriptionForTitle = true,
                InitialDirectory = Directory.Exists(Destination) ? Destination : ""
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                outputPath.Text = dialog.SelectedPath;
                UpdateOptions();
            }
        }

        private void UpdateOptions()
        {
            Plan = [];
            if (readingCamera)
                summary.Text = "Reading camera dimensions…";
            else if (cameraError != null)
                summary.Text = $"Could not prepare pyramid capture. {cameraError}";
            else if (camera is not { } size)
                summary.Text = "Camera dimensions are unavailable.";
            else if (objectives.Count < 2)
                summary.Text = BioImager.Properties.Settings.Default.PycroManager
                    ? "Configure at least two objective presets in Micro-Manager and set their field sizes in Microscope Setup."
                    : "Configure field width and height for at least two objectives in Microscope Setup.";
            else if (!Microscope.IsValidAcquisitionPrefix(FilenamePrefix))
                summary.Text = "The image name contains invalid filename characters.";
            else if (simulatedBounds is { } bounds && (bounds.W <= 0 || bounds.H <= 0))
                summary.Text = "The stage is outside the simulated slide. Move it onto the slide and reopen this window.";
            else
            {
                try
                {
                    var area = presetSize ?? new PointD((double)scanWidth.Value, (double)scanHeight.Value);
                    string slideExtent = "";
                    if (simulatedBounds is { } limit && (area.X > limit.W || area.Y > limit.H))
                    {
                        area = new PointD(Math.Min(area.X, limit.W), Math.Min(area.Y, limit.H));
                        slideExtent = $"Scan limited to {area.X:N3} × {area.Y:N3} µm by the slide edge. ";
                    }
                    var plan = Microscope.GetObjectivePyramidPlan(objectives.Take((int)levels.Value), area);
                    int exposures = plan.Sum(level => level.Grid.TileCount);
                    var rasters = plan.Select(level => level.GetRasterSize(size)).ToArray();
                    if (!SaveAsZarr && rasters.Distinct().Count() != rasters.Length)
                    {
                        summary.Text = slideExtent + "OME-TIFF requires different pixel dimensions at each level. Increase the scan area, reduce the level count, or choose OME-Zarr.";
                    }
                    else
                    {
                        decimal bytes = rasters.Sum(raster => (decimal)raster.Width * raster.Height * size.BytesPerPixel);
                        summary.Text = slideExtent + $"Camera: {size.Width} × {size.Height}. "
                            + string.Join("; ", plan.Select((level, index) =>
                                $"{(index == 0 ? "Overview" : $"Level {index + 1}")}: {level.Name} {level.Grid.Columns}×{level.Grid.Rows}"))
                            + $". {exposures:N0} exposures. "
                            + $"Estimated pyramid pixels before compression: {CameraStorageEstimate.FormatBytes(bytes)}.";
                        Plan = plan;
                    }
                }
                catch (Exception error) when (error is OverflowException or ArgumentOutOfRangeException)
                {
                    summary.Text = "The scan area is too large for the selected objectives. Reduce the width, height, or level count.";
                }
            }
            ((Button)AcceptButton!).Enabled = Plan.Count >= 2 && !string.IsNullOrWhiteSpace(Destination);
        }
    }
}
