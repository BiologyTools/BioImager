namespace BioImager
{
    internal sealed class CameraImageExportDialog : CameraSettingsDialog
    {
        private readonly CameraSeriesPreview series;
        private readonly CancellationTokenSource lifetime = new();
        private readonly ComboBox outputFormat = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "Export format"
        };
        private readonly CheckBox buildPyramid = new() { AutoSize = true, Text = "Build pyramid" };
        private readonly CheckBox preserveLevels = new() { AutoSize = true, Text = "Preserve existing pyramid levels" };
        private readonly NumericUpDown firstTimePoint = new() { Minimum = 1, Width = 70, AccessibleName = "First time point" };
        private readonly NumericUpDown lastTimePoint = new() { Minimum = 1, Width = 70, AccessibleName = "Last time point" };
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 326, AccessibleName = "Export path" };
        private readonly Label estimateLabel = Value("Calculating…");
        private readonly Label availableLabel = Value("Checking…");
        private readonly Label statusLabel = Value("");
        private CameraExportStorageEstimates? estimates;
        private readonly Dictionary<AnnotationOptions, decimal?> annotationEstimates = [];
        private CancellationTokenSource? activeImageEstimate;
        private CancellationTokenSource? activeAnnotationEstimate;
        private AnnotationOptions activeAnnotationOptions;
        private int imageEstimateRequest;
        private bool pyramidRequested;
        private bool estimateReady;
        private bool destinationReady;
        private string? destinationError;
        private ulong? availableBytes;
        private int destinationCheck;

        private readonly record struct AnnotationOptions(bool Zarr, bool Pyramidal, bool Preserve, CameraExportTimeRange? Range);

        internal string Destination { get; private set; }
        internal bool Pyramidal => buildPyramid.Enabled && buildPyramid.Checked;
        internal bool PreservePyramid => Pyramidal && series.CanPreserveExportPyramid && (PreserveOnly || preserveLevels.Checked);
        internal CameraExportTimeRange? TimeRange => series.SizeT > 1 && !series.IsMosaicScan
            ? new((int)firstTimePoint.Value - 1, (int)(lastTimePoint.Value - firstTimePoint.Value + 1), series.SizeT)
            : null;
        private bool SaveAsZarr => outputFormat.SelectedIndex == 1;
        private bool PreserveOnly => series.CanPreserveExportPyramid
            && ((SaveAsZarr && series is CameraTiffPreview) || !series.CanBuildExportPyramid(SaveAsZarr));
        private AnnotationOptions SelectedOptions => new(SaveAsZarr, Pyramidal, PreservePyramid, TimeRange);
        private CameraExportStorage? SelectedEstimate
        {
            get
            {
                var options = SelectedOptions;
                var layout = options.Pyramidal ? estimates?.Pyramid : estimates?.Flat;
                var image = options.Preserve ? options.Zarr ? estimates?.PreservedZarr : estimates?.PreservedTiff
                    : options.Zarr ? layout?.Zarr : layout?.Tiff;
                return image is { } pixels && annotationEstimates.GetValueOrDefault(options) is decimal bytes
                    ? series.WithExportAnnotationBytes(pixels, bytes, options.Zarr, options.Pyramidal) : image;
            }
        }

        internal CameraImageExportDialog(CameraSeriesPreview series, string title) : base(title, "Export")
        {
            this.series = series;
            outputFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
            outputFormat.SelectedIndex = series is CameraZarrPreview ? 0 : 1;
            pyramidRequested = series.ReducedLevels > 0;
            string input = Path.GetFullPath(Path.TrimEndingDirectorySeparator(series.SourcePath));
            string stem = Path.GetFileNameWithoutExtension(input);
            if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            Destination = SlideImager.GetOutputPaths(Path.Combine(Path.GetDirectoryName(input)!, $"{stem}-copy"), SaveAsZarr, 1)[0];
            outputPath.Text = Destination;

            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += async (_, _) => await BrowseAsync();
            var output = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
            output.Controls.AddRange([outputPath, browse]);
            AddRow("Format", outputFormat);
            AddRow("Output", output);
            if (series.SizeT > 1 && !series.IsMosaicScan)
            {
                firstTimePoint.Maximum = lastTimePoint.Maximum = series.SizeT;
                lastTimePoint.Value = series.SizeT;
                var timePoints = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
                timePoints.Controls.AddRange([firstTimePoint, Value("through"), lastTimePoint, Value($"of {series.SizeT}")]);
                AddRow("Time points", timePoints);
                firstTimePoint.ValueChanged += async (_, _) =>
                {
                    if (lastTimePoint.Value < firstTimePoint.Value)
                        lastTimePoint.Value = firstTimePoint.Value;
                    await RefreshRangeEstimateAsync();
                };
                lastTimePoint.ValueChanged += async (_, _) =>
                {
                    if (firstTimePoint.Value > lastTimePoint.Value)
                        firstTimePoint.Value = lastTimePoint.Value;
                    await RefreshRangeEstimateAsync();
                };
            }
            AddFullWidth(buildPyramid);
            AddFullWidth(preserveLevels);
            UpdatePyramidOption();
            AddRow("Estimated storage", estimateLabel);
            AddRow("Available space", availableLabel);
            AddFullWidth(statusLabel);
            UpdateStatus();
            outputFormat.SelectedIndexChanged += async (_, _) =>
            {
                UpdatePyramidOption();
                UpdateEstimateLabel();
                await Task.WhenAll(CheckDestinationAsync(Destination), EstimateAnnotationsAsync());
            };
            buildPyramid.CheckedChanged += async (_, _) =>
            {
                if (!buildPyramid.Enabled)
                    return;
                pyramidRequested = buildPyramid.Checked;
                preserveLevels.Enabled = Pyramidal;
                UpdateEstimateLabel();
                UpdateStatus();
                await EstimateAnnotationsAsync();
            };
            preserveLevels.CheckedChanged += async (_, _) =>
            {
                UpdateEstimateLabel();
                UpdateStatus();
                await EstimateAnnotationsAsync();
            };
            Shown += async (_, _) =>
            {
                ActiveControl = outputFormat;
                await Task.WhenAll(EstimateAsync(), CheckDestinationAsync(Destination), EstimateAnnotationsAsync());
            };
        }

        private void UpdatePyramidOption()
        {
            buildPyramid.Text = PreserveOnly ? "Preserve pyramid" : series.CanPreserveExportPyramid ? "Include pyramid" : "Build pyramid";
            buildPyramid.Enabled = series.CanPreserveExportPyramid || series.CanBuildExportPyramid(SaveAsZarr);
            buildPyramid.Checked = buildPyramid.Enabled && pyramidRequested;
            preserveLevels.Visible = series.CanPreserveExportPyramid && !PreserveOnly;
            preserveLevels.Enabled = Pyramidal;
        }

        private async Task BrowseAsync()
        {
            using var dialog = new SaveFileDialog
            {
                Title = "Choose an export destination",
                Filter = SaveAsZarr ? "OME-Zarr (*.ome.zarr)|*.ome.zarr" : "OME-TIFF (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
                FileName = Path.GetFileName(Destination),
                InitialDirectory = Path.GetDirectoryName(Destination),
                AddExtension = false,
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await CheckDestinationAsync(dialog.FileName);
        }

        private async Task EstimateAsync()
        {
            activeImageEstimate?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            activeImageEstimate = request;
            int version = ++imageEstimateRequest;
            var token = request.Token;
            var range = TimeRange;
            estimateReady = false;
            estimates = null;
            UpdateEstimateLabel();
            UpdateStatus();
            CameraExportStorageEstimates? result = null;
            try
            {
                result = await Task.Run(() => series.EstimateTimeRangeExportStorageAsync(range, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (activeImageEstimate == request)
                    activeImageEstimate = null;
                return;
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex)
                || ex is ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not estimate image export storage. {ex.Message}");
            }
            if (IsDisposed || Disposing || version != imageEstimateRequest)
                return;
            activeImageEstimate = null;
            estimates = result;
            estimateReady = true;
            UpdateEstimateLabel();
            UpdateStatus();
        }

        private async Task EstimateAnnotationsAsync()
        {
            var options = SelectedOptions;
            if (activeAnnotationEstimate != null && activeAnnotationOptions == options)
                return;
            activeAnnotationEstimate?.Cancel();
            activeAnnotationEstimate = null;
            if (annotationEstimates.ContainsKey(options) || IsDisposed || Disposing)
                return;

            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            activeAnnotationEstimate = request;
            activeAnnotationOptions = options;
            var token = request.Token;
            decimal? bytes = null;
            try
            {
                bytes = await Task.Run(() => series.EstimateTimeRangeExportAnnotationBytesAsync(options.Zarr, options.Pyramidal,
                    options.Preserve, options.Range, token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                if (activeAnnotationEstimate == request)
                    activeAnnotationEstimate = null;
                return;
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException or
                InvalidOperationException or System.Text.Json.JsonException or System.Xml.XmlException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not estimate image export annotation storage. {ex.Message}");
            }
            if (IsDisposed || Disposing || activeAnnotationEstimate != request)
                return;
            activeAnnotationEstimate = null;
            annotationEstimates.Add(options, bytes);
            UpdateEstimateLabel();
            UpdateStatus();
        }

        private async Task CheckDestinationAsync(string path)
        {
            int check = ++destinationCheck;
            destinationReady = false;
            destinationError = null;
            availableBytes = null;
            availableLabel.Text = "Checking…";
            try
            {
                path = SlideImager.GetOutputPaths(path, SaveAsZarr, 1)[0];
            }
            catch (ArgumentException ex)
            {
                destinationError = ex.Message;
            }

            Destination = path;
            outputPath.Text = path;
            outputPath.Select(outputPath.TextLength, 0);
            outputPath.ScrollToCaret();
            UpdateStatus();
            if (destinationError != null)
            {
                availableLabel.Text = "Unavailable";
                return;
            }

            var (free, error) = await Task.Run(() =>
            {
                try
                {
                    var destination = series.GetExportDestination(path);
                    return (CameraStorageEstimate.AvailableBytes(Path.GetDirectoryName(destination.Path)!), (string?)null);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidOperationException
                    or UnauthorizedAccessException)
                {
                    return ((ulong?)null, ex.Message);
                }
            });
            if (IsDisposed || Disposing || check != destinationCheck)
                return;
            destinationReady = true;
            destinationError = error;
            availableBytes = free;
            availableLabel.Text = free is ulong bytes ? CameraStorageEstimate.FormatBytes(bytes) : "Unavailable";
            UpdateStatus();
        }

        private async Task RefreshRangeEstimateAsync() => await Task.WhenAll(EstimateAsync(), EstimateAnnotationsAsync());

        private void UpdateEstimateLabel()
        {
            if (SelectedEstimate is not { } estimate)
            {
                estimateLabel.Text = estimateReady ? "Unavailable" : "Calculating…";
                return;
            }
            string output = $"{CameraStorageEstimate.FormatBytes(estimate.OutputBytes)} output before compression";
            string text = estimate.PeakBytes > estimate.OutputBytes
                ? $"{output}{Environment.NewLine}{CameraStorageEstimate.FormatBytes(estimate.PeakBytes)} peak with temporary files"
                : output;
            if (!annotationEstimates.TryGetValue(SelectedOptions, out decimal? bytes))
                text += $"{Environment.NewLine}Measuring ROIs and labels…";
            else if (bytes is > 0)
                text += $"{Environment.NewLine}Includes {CameraStorageEstimate.FormatBytes(bytes.Value)} for ROIs and labels";
            else if (bytes == null)
                text += $"{Environment.NewLine}ROI and label size unavailable";
            estimateLabel.Text = text;
        }

        private void UpdateStatus()
        {
            statusLabel.Text = destinationError ?? (availableBytes is ulong free && SelectedEstimate is { } estimate && estimate.PeakBytes > free
                ? "The peak estimate exceeds available space. Actual usage depends on compression." : "");
            statusLabel.Visible = statusLabel.Text.Length > 0;
            ((Button)AcceptButton!).Enabled = estimateReady && destinationReady && destinationError == null;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                lifetime.Cancel();
                activeImageEstimate?.Cancel();
                activeAnnotationEstimate?.Cancel();
                lifetime.Dispose();
            }
            base.Dispose(disposing);
        }

        private static Label Value(string text) => new()
        {
            Text = text, AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new Size(420, 0)
        };
    }
}
