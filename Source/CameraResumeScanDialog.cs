namespace BioImager
{
    internal sealed class CameraResumeScanDialog : CameraSettingsDialog
    {
        private readonly CameraMosaicReplay replay;
        private readonly CancellationTokenSource lifetime = new();
        private readonly ComboBox outputFormat = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 150,
            AccessibleName = "Resume output format"
        };
        private readonly Label estimatedStorage = Value("");
        private decimal peakBytes;
        private decimal? recoveryAnnotationBytes;
        private bool recoveryEstimateReady;
        private readonly Dictionary<bool, decimal?> outputAnnotationEstimates = [];
        private CancellationTokenSource? activeOutputEstimate;
        private bool activeOutputFormat;
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 326, AccessibleName = "Resume output path" };
        private readonly Label currentExposure = Value("Reading camera exposure…");
        private readonly CheckBox matchLastExposure = new() { AutoSize = true, Text = "Use the last saved field's exposure" };
        private readonly Label availableSpace = Value("Checking destination space…");
        private readonly Label outputStatus = Value("");
        private int destinationCheck;
        private bool destinationAvailable;
        private bool destinationExists;
        private ulong? availableBytes;
        private bool checkingExposure = true;

        internal string Destination { get; private set; }
        internal bool SaveAsZarr => outputFormat.SelectedIndex == 1;
        internal bool MatchLastExposure => matchLastExposure.Checked;

        internal CameraResumeScanDialog(CameraMosaicReplay replay, bool zarr) : base("Resume Slide Scan", "Resume")
        {
            this.replay = replay;
            outputFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
            outputFormat.SelectedIndex = zarr ? 1 : 0;
            var plan = replay.Plan;
            var grid = plan.Grid;
            var (column, row) = replay.FirstMissingField;
            double x = plan.OriginX + column * plan.FieldWidth;
            double y = plan.OriginY + row * plan.FieldHeight;
            double width = plan.AreaWidth ?? grid.Columns * plan.FieldWidth;
            double height = plan.AreaHeight ?? grid.Rows * plan.FieldHeight;
            Destination = SuggestedDestination(replay.SourcePath, zarr);
            outputPath.Text = Destination;
            ((Button)AcceptButton!).Enabled = false;

            var sourcePath = new TextBox { ReadOnly = true, Width = 420, Text = replay.SourcePath, AccessibleName = "Partial scan path" };
            AddRow("Source", sourcePath);
            AddRow("Fields", Value($"{replay.CapturedFields:N0} of {grid.TileCount:N0} captured · {grid.TileCount - replay.CapturedFields:N0} to acquire"));
            AddRow("Pixel integrity", Value(replay.HasPixelChecksums ? "Saved fields verified during resume" : "Checksums unavailable for this scan"));
            AddRow("Resume at", Value($"Row {row + 1:N0}, column {column + 1:N0} · X {x:G8}, Y {y:G8} µm"));
            AddRow("Objective", Value(plan.ObjectiveName));
            AddRow("Focus", Value($"{plan.Focus:G8} µm"));
            AddRow("Scan region", Value($"{width:G8} × {height:G8} µm from X {plan.OriginX:G8}, Y {plan.OriginY:G8} µm"));
            var exposures = replay.LastFieldExposureSeconds.Select(seconds => seconds.GetValueOrDefault() * 1000)
                .Where(milliseconds => milliseconds > 0 && double.IsFinite(milliseconds)).ToArray();
            string lastExposure = "Unavailable";
            if (exposures.Length > 0)
            {
                double minimum = exposures.Min();
                double maximum = exposures.Max();
                lastExposure = minimum == maximum ? $"{minimum:G6} ms" : $"{minimum:G6}–{maximum:G6} ms";
            }
            AddRow("Last field exposure", Value(lastExposure));
            currentExposure.AccessibleName = "Current camera exposure";
            AddRow("Current camera exposure", currentExposure);
            if (replay.LastFieldUniformExposureMilliseconds.HasValue)
                AddFullWidth(matchLastExposure);

            AddRow("Output format", outputFormat);
            var change = new Button { AutoSize = true, Text = "Browse…" };
            change.Click += async (_, _) => await BrowseAsync();
            var destination = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
            destination.Controls.AddRange([outputPath, change]);
            AddRow("Output", destination);

            AddRow("Estimated storage", estimatedStorage);
            RefreshStorageEstimate();
            AddRow("Available space", availableSpace);
            outputStatus.Visible = false;
            AddFullWidth(outputStatus);
            outputFormat.SelectedIndexChanged += async (_, _) =>
            {
                RefreshStorageEstimate();
                await Task.WhenAll(CheckDestinationAsync(SlideImager.GetOutputPaths(Destination, SaveAsZarr, 1)[0]),
                    EstimateOutputAnnotationsAsync());
            };
            Shown += async (_, _) =>
            {
                ActiveControl = outputPath;
                sourcePath.Select(sourcePath.TextLength, 0);
                sourcePath.ScrollToCaret();
                await Task.WhenAll(CheckDestinationAsync(Destination), ReadExposureAsync(), EstimateRecoveryAnnotationsAsync(),
                    EstimateOutputAnnotationsAsync());
            };
        }

        private async Task ReadExposureAsync()
        {
            double? milliseconds = await Task.Run(Microscope.TryReadCameraExposureMilliseconds);
            if (IsDisposed || Disposing)
                return;

            currentExposure.Text = milliseconds is double value ? $"{value:G6} ms" : "Unavailable";
            checkingExposure = false;
            UpdateResumeButton();
        }

        private void RefreshStorageEstimate()
        {
            bool outputEstimateReady = outputAnnotationEstimates.TryGetValue(SaveAsZarr, out decimal? outputAnnotationBytes);
            var estimate = replay.EstimateStorage(SaveAsZarr, recoveryAnnotationBytes.GetValueOrDefault(), outputAnnotationBytes.GetValueOrDefault());
            peakBytes = estimate.PeakBytes;
            string output = $"{CameraStorageEstimate.FormatBytes(estimate.OutputBytes)} output before compression";
            if (replay.Plan.Pyramidal)
                output += ", including the pyramid";
            if (peakBytes > estimate.OutputBytes)
                output += $"{Environment.NewLine}{CameraStorageEstimate.FormatBytes(peakBytes)} peak with temporary files";
            if (outputAnnotationBytes is > 0)
                output += $"{Environment.NewLine}{CameraStorageEstimate.FormatBytes(outputAnnotationBytes.Value)} for ROIs and labels in the output";
            else if (outputAnnotationBytes == null)
                output += Environment.NewLine + (outputEstimateReady ? "Output annotation size unavailable" : "Measuring output ROIs and labels…");
            if (recoveryAnnotationBytes is > 0)
                output += $"{Environment.NewLine}{CameraStorageEstimate.FormatBytes(recoveryAnnotationBytes.Value)} for the annotation recovery copy";
            else if (recoveryAnnotationBytes == null)
                output += Environment.NewLine + (recoveryEstimateReady ? "Annotation recovery size unavailable" : "Measuring annotation recovery copy…");
            estimatedStorage.Text = output;
            UpdateOutputStatus();
        }

        private async Task EstimateRecoveryAnnotationsAsync()
        {
            var token = lifetime.Token;
            var bytes = await EstimateAnnotationsAsync(() => replay.EstimateRecoveryAnnotationBytesAsync(token), token);
            if (IsDisposed || Disposing || token.IsCancellationRequested)
                return;
            recoveryAnnotationBytes = bytes;
            recoveryEstimateReady = true;
            RefreshStorageEstimate();
        }

        private async Task EstimateOutputAnnotationsAsync()
        {
            bool zarr = SaveAsZarr;
            if (activeOutputEstimate != null && activeOutputFormat == zarr)
                return;
            activeOutputEstimate?.Cancel();
            activeOutputEstimate = null;
            if (outputAnnotationEstimates.ContainsKey(zarr) || IsDisposed || Disposing)
                return;

            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            activeOutputEstimate = request;
            activeOutputFormat = zarr;
            var token = request.Token;
            var bytes = await EstimateAnnotationsAsync(() => replay.EstimateOutputAnnotationBytesAsync(zarr, token), token);
            if (IsDisposed || Disposing || token.IsCancellationRequested || activeOutputEstimate != request)
                return;
            activeOutputEstimate = null;
            outputAnnotationEstimates.Add(zarr, bytes);
            RefreshStorageEstimate();
        }

        private static async Task<decimal?> EstimateAnnotationsAsync(Func<Task<decimal>> estimate, CancellationToken token)
        {
            decimal? bytes = null;
            try
            {
                bytes = await Task.Run(estimate, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException or
                InvalidOperationException or System.Text.Json.JsonException or System.Xml.XmlException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not estimate the slide scan annotation storage. {ex.Message}");
            }
            return bytes;
        }

        private static string SuggestedDestination(string sourcePath, bool zarr)
        {
            sourcePath = Path.GetFullPath(Path.TrimEndingDirectorySeparator(sourcePath));
            string name = Path.GetFileName(sourcePath);
            int suffix = name.LastIndexOf(".ome.", StringComparison.OrdinalIgnoreCase);
            string stem = suffix >= 0 ? name[..suffix] : name;
            return Path.Combine(Path.GetDirectoryName(sourcePath)!, stem + "-resumed" + (zarr ? ".ome.zarr" : ".ome.tif"));
        }

        private async Task BrowseAsync()
        {
            using var output = new SaveFileDialog
            {
                Title = "Choose an output for the resumed scan",
                Filter = SaveAsZarr ? "OME-Zarr (*.ome.zarr)|*.ome.zarr" : "OME-TIFF (*.ome.tif)|*.ome.tif",
                FileName = Path.GetFileName(Destination),
                InitialDirectory = Path.GetDirectoryName(Destination),
                AddExtension = false,
                OverwritePrompt = false
            };
            if (output.ShowDialog(this) == DialogResult.OK)
                await CheckDestinationAsync(SlideImager.GetOutputPaths(output.FileName, SaveAsZarr, 1)[0]);
        }

        private async Task CheckDestinationAsync(string path)
        {
            int check = ++destinationCheck;
            path = Path.GetFullPath(path);
            Destination = path;
            outputPath.Text = Destination;
            outputPath.Select(outputPath.TextLength, 0);
            outputPath.ScrollToCaret();
            destinationAvailable = false;
            destinationExists = false;
            availableBytes = null;
            UpdateResumeButton();
            availableSpace.Text = "Checking destination space…";
            UpdateOutputStatus();
            var (exists, available) = await Task.Run(() =>
                (File.Exists(path) || Directory.Exists(path), CameraStorageEstimate.AvailableBytes(path)));
            if (IsDisposed || Disposing || check != destinationCheck)
                return;
            availableSpace.Text = available is ulong bytes ? CameraStorageEstimate.FormatBytes(bytes) : "Unavailable";
            destinationExists = exists;
            availableBytes = available;
            UpdateOutputStatus();
            destinationAvailable = !exists;
            UpdateResumeButton();
        }

        private void UpdateResumeButton() => ((Button)AcceptButton!).Enabled = destinationAvailable && !checkingExposure;

        private void UpdateOutputStatus()
        {
            outputStatus.Text = destinationExists ? "The output already exists. Choose a new path."
                : availableBytes is ulong free && peakBytes > free ? "Estimated peak storage exceeds available space." : "";
            outputStatus.Visible = outputStatus.Text.Length > 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                lifetime.Cancel();
                lifetime.Dispose();
            }
            base.Dispose(disposing);
        }

        private static Label Value(string text) => new()
        {
            Text = text,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            MaximumSize = new Size(420, 0),
            Margin = new Padding(3, 5, 3, 5)
        };
    }
}
