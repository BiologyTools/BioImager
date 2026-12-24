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
        private readonly Label summary = new() { AutoSize = true, MaximumSize = new Size(420, 0) };
        private CameraFrameSize? camera;
        private string? cameraError;
        private bool readingCamera = true;

        internal bool SaveAsZarr => outputFormat.SelectedIndex == 1;
        internal int LevelCount => (int)levels.Value;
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
            AddFullWidth(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(420, 0),
                Text = "The widest field of view is captured once. Narrower objectives scan the same area as tiles; their acquired pixels become the finer pyramid levels."
            });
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
            filenamePrefix.TextChanged += (_, _) => UpdateOptions();
            ((Button)AcceptButton!).Enabled = false;
            Shown += async (_, _) => await LoadCameraAsync();
            UpdateOptions();
        }

        private async Task LoadCameraAsync()
        {
            try
            {
                camera = await Task.Run(Microscope.ReadCameraFrameSize);
                if (IsDisposed || Disposing)
                    return;
                if (camera is not { } size)
                    return;
                int maximum = MaximumLevels();
                levels.Maximum = Math.Max(2, maximum);
                levels.Value = Math.Min(2, levels.Maximum);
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

        private int MaximumLevels() => camera == null ? 0 : Microscope.GetObjectivePyramidPlan().Count;

        private void UpdateOptions()
        {
            int maximum = MaximumLevels();
            if (camera != null)
                levels.Maximum = Math.Max(2, maximum);
            bool validName = Microscope.IsValidAcquisitionPrefix(FilenamePrefix);
            ((Button)AcceptButton!).Enabled = !readingCamera && maximum >= 2 && validName
                && !string.IsNullOrWhiteSpace(Destination);
            if (readingCamera)
                summary.Text = "Reading camera dimensions…";
            else if (camera is not { } size)
                summary.Text = cameraError is null ? "Camera dimensions are unavailable."
                    : $"Could not read the camera image size: {cameraError}";
            else if (maximum < 2)
                summary.Text = BioImager.Properties.Settings.Default.PycroManager
                    ? "Configure at least two objective presets in Micro-Manager and set their field sizes in Microscope Setup."
                    : "Configure field width and height for at least two objectives in Microscope Setup.";
            else if (!validName)
                summary.Text = "The image name contains invalid filename characters.";
            else
            {
                var plan = Microscope.GetObjectivePyramidPlan().Take(LevelCount).ToArray();
                decimal bytes = plan.Sum(level =>
                {
                    var raster = level.Grid.GetRasterSize(size.Width, size.Height,
                        level.FieldSize.X / size.Width, level.FieldSize.Y / size.Height);
                    return (decimal)raster.Width * raster.Height * size.BytesPerPixel;
                });
                summary.Text = $"Camera: {size.Width} × {size.Height}. "
                    + string.Join("; ", plan.Select((level, index) =>
                        $"{(index == 0 ? "Overview" : $"Level {index + 1}")}: {level.Name} {level.Grid.Columns}×{level.Grid.Rows}"))
                    + $". {plan.Sum(level => level.Grid.TileCount):N0} exposures. "
                    + $"Estimated pyramid pixels before compression: {CameraStorageEstimate.FormatBytes(bytes)}.";
            }
        }
    }
}
