namespace BioImager
{
    internal abstract class CameraSeriesSetupDialog : CameraSettingsDialog
    {
        private readonly ComboBox outputFormat = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 150,
            AccessibleName = "Output format"
        };
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 326, AccessibleName = "Save folder" };
        private readonly TextBox filenamePrefix = new() { Width = 326, AccessibleName = "Filename prefix" };
        private readonly Label filenameError = new()
        {
            AutoSize = true,
            Text = "The filename prefix contains invalid characters.",
            Visible = false
        };
        private readonly CheckBox pyramid = new() { AutoSize = true, Text = "Save image pyramid" };
        private readonly CheckBox openAfterSaving = new() { AutoSize = true, Text = "Open image after saving", Checked = true };
        private readonly CameraExposureInput exposure = new();
        private readonly Label storage = new()
        {
            AutoSize = true,
            MaximumSize = new Size(380, 0),
            Margin = new Padding(3, 10, 3, 6)
        };
        private readonly string frameUnit;
        private CameraFrameSize? camera;
        private ulong? available;
        private bool readingCamera = true;
        private bool readingDestination;
        private int destinationCheck;

        internal bool SaveAsZarr => outputFormat.SelectedIndex == 1;
        internal bool SavePyramid => pyramid.Checked;
        internal bool OpenAfterSaving => openAfterSaving.Checked;
        internal string Destination => outputPath.Text;
        internal string FilenamePrefix => filenamePrefix.Text;
        internal double? RequestedExposureMilliseconds => exposure.RequestedMilliseconds;

        protected abstract int FrameCount { get; }
        protected virtual string? ScheduleSummary => null;
        protected virtual string? FocusSummary => null;
        private bool CanUpdate => !IsDisposed && !Disposing && Visible;

        protected CameraSeriesSetupDialog(string title, string destination, string prefix, bool zarr, bool pyramidal, string frameUnit)
            : base(title, "Start")
        {
            this.frameUnit = frameUnit;
            outputPath.Text = destination;
            filenamePrefix.Text = prefix;
            outputFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
            outputFormat.SelectedIndex = zarr ? 1 : 0;
            pyramid.Checked = pyramidal;
        }

        protected void AddAcquisitionSettings()
        {
            AddRow("Output format", outputFormat);
            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += async (_, _) => await BrowseAsync();
            var output = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
            output.Controls.AddRange([outputPath, browse]);
            AddRow("Save folder", output);
            AddRow("Filename prefix", filenamePrefix);
            AddFullWidth(filenameError);
            filenamePrefix.TextChanged += (_, _) => UpdateStartButton();
            AddFullWidth(pyramid);
            AddRow("Exposure (ms)", exposure);
            AddFullWidth(openAfterSaving);
        }

        protected void AddStorageEstimate()
        {
            AddFullWidth(storage);
            outputFormat.SelectedIndexChanged += (_, _) => RefreshEstimate();
            pyramid.CheckedChanged += (_, _) => RefreshEstimate();
            UpdateStartButton();
            Shown += async (_, _) => await LoadCameraSettingsAsync();
            Shown += async (_, _) => await CheckDestinationAsync(Destination);
            RefreshEstimate();
        }

        private async Task LoadCameraSettingsAsync()
        {
            camera = await Task.Run(Microscope.ReadCameraFrameSize);
            if (!CanUpdate)
                return;

            RefreshEstimate();
            double? milliseconds = await Task.Run(Microscope.TryReadCameraExposureMilliseconds);
            if (!CanUpdate)
                return;

            exposure.SetCurrentExposure(milliseconds);
            readingCamera = false;
            RefreshEstimate();
            UpdateStartButton();
        }

        private async Task BrowseAsync()
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "Choose the save folder for this acquisition",
                UseDescriptionForTitle = true,
                InitialDirectory = Destination
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await CheckDestinationAsync(dialog.SelectedPath);
        }

        private async Task CheckDestinationAsync(string destination)
        {
            int check = ++destinationCheck;
            outputPath.Text = destination;
            available = null;
            readingDestination = !string.IsNullOrWhiteSpace(destination);
            UpdateStartButton();
            RefreshEstimate();
            if (!readingDestination)
                return;

            ulong? bytes = await Task.Run(() => CameraStorageEstimate.AvailableBytes(destination));
            if (!CanUpdate || check != destinationCheck)
                return;

            available = bytes;
            readingDestination = false;
            RefreshEstimate();
        }

        private void UpdateStartButton()
        {
            bool validPrefix = Microscope.IsValidAcquisitionPrefix(FilenamePrefix);
            filenameError.Visible = !validPrefix;
            ((Button)AcceptButton!).Enabled = validPrefix && !readingCamera && !string.IsNullOrWhiteSpace(Destination);
        }

        protected void RefreshEstimate()
        {
            var lines = new List<string>();
            if (ScheduleSummary is { } schedule)
                lines.Add(schedule);
            if (FocusSummary is { } focus)
                lines.Add(focus);
            try
            {
                int frames = FrameCount;
                lines.Add($"{frames:N0} {frameUnit}");
                if (camera is { } size)
                {
                    decimal imageBytes = CameraStorageEstimate.ForSeries(size, frames, SaveAsZarr, SavePyramid);
                    lines.Add($"Estimated pixel storage before compression   {CameraStorageEstimate.FormatBytes(imageBytes)}");
                    if (available is ulong free && imageBytes > free)
                        lines.Add("The uncompressed estimate exceeds the available space.");
                }
                else
                {
                    lines.Add(readingCamera ? "Reading camera dimensions…" : "Camera size unavailable");
                }
            }
            catch (ArgumentException ex)
            {
                lines.Add(ex.Message);
            }
            catch (OverflowException)
            {
                lines.Add("The frame count exceeds the supported range.");
            }
            lines.Add(string.IsNullOrWhiteSpace(Destination) ? "Choose a save folder to check available space."
                : available is ulong bytes
                ? $"Available at destination   {CameraStorageEstimate.FormatBytes(bytes)}"
                : readingDestination ? "Checking destination space…" : "Destination space unavailable");
            storage.Text = string.Join(Environment.NewLine, lines);
        }

        protected static string FormatFocusBounds((double UpperLimit, double LowerLimit, double Step) bounds) =>
            $"Focus limits {bounds.UpperLimit:G} to {bounds.LowerLimit:G} µm   ·   Z step {bounds.Step:G} µm";
    }
}
