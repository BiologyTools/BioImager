using ZarrNET.Core;

namespace BioImager
{
    internal sealed class CameraCopyDialog : CameraSettingsDialog
    {
        private readonly CameraSeriesPreview series;
        private readonly CameraZarrPreview? conversionSource;
        private readonly bool zarr;
        private readonly CancellationTokenSource lifetime = new();
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 326, AccessibleName = "Copy path" };
        private readonly Label estimateLabel = Value("Calculating…");
        private readonly Label spaceLabel = Value("Checking…");
        private readonly Label statusLabel = Value("");
        private readonly CheckBox? compressionCheckBox;
        private decimal? estimatedBytes;
        private ulong? availableBytes;
        private string? destinationError;
        private bool estimateReady;
        private bool destinationReady;
        private int destinationCheck;

        internal string Destination { get; private set; }
        internal ZarrCompression Compression => compressionCheckBox?.Checked == true ? ZarrCompression.BloscLz4 : ZarrCompression.None;

        internal CameraCopyDialog(CameraSeriesPreview series) : this(series, convertZarr: false) { }

        internal static CameraCopyDialog ForZarrConversion(CameraZarrPreview series) => new(series, convertZarr: true);

        private CameraCopyDialog(CameraSeriesPreview series, bool convertZarr)
            : base(convertZarr ? GetZarrCopyTitle((CameraZarrPreview)series) : "Rebuild Pyramid", convertZarr ? "Save copy" : "Rebuild")
        {
            this.series = series;
            conversionSource = convertZarr ? (CameraZarrPreview)series : null;
            zarr = series is CameraZarrPreview;
            string input = Path.GetFullPath(Path.TrimEndingDirectorySeparator(series.SourcePath));
            string stem = Path.GetFileNameWithoutExtension(input);
            if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            string suffix = conversionSource?.CanRewriteV3 == true ? "portable" : convertZarr ? "v3" : "rebuilt";
            Destination = Path.Combine(Path.GetDirectoryName(input)!, $"{stem}-{suffix}.{Extension}");
            outputPath.Text = Destination;
            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += async (_, _) => await BrowseAsync();
            var output = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            output.Controls.AddRange([outputPath, browse]);
            AddRow("Output", output);
            if (convertZarr && (conversionSource?.CanRewriteV3 == true || CameraZarrConversion.SupportsCompression))
            {
                compressionCheckBox = new CheckBox { AutoSize = true, Text = "Blosc LZ4 (lossless)", AccessibleName = "Lossless compression",
                    Checked = conversionSource?.CanRewriteV3 == true };
                compressionCheckBox.CheckedChanged += (_, _) =>
                {
                    UpdateEstimateLabel();
                    UpdateStatus();
                };
                AddRow("Compression", compressionCheckBox);
            }
            AddRow("Estimated copy", estimateLabel);
            AddRow("Available space", spaceLabel);
            AddFullWidth(statusLabel);
            UpdateStatus();

            Shown += async (_, _) =>
            {
                ActiveControl = outputPath;
                await Task.WhenAll(EstimateAsync(), CheckDestinationAsync(Destination));
            };
        }

        private string Extension => zarr ? "ome.zarr" : "ome.tif";

        private static string GetZarrCopyTitle(CameraZarrPreview source) => source.CanRewriteV3 ? "Save Portable Zarr Copy" : "Save Zarr v3 Copy";

        private async Task BrowseAsync()
        {
            using var dialog = new SaveFileDialog
            {
                Title = conversionSource != null ? "Choose an output for the Zarr v3 copy" : "Choose an output for the rebuilt pyramid",
                Filter = zarr ? "OME-Zarr (*.ome.zarr)|*.ome.zarr" : "OME-TIFF (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
                DefaultExt = Extension,
                SupportMultiDottedExtensions = true,
                OverwritePrompt = false,
                InitialDirectory = Path.GetDirectoryName(Destination),
                FileName = Path.GetFileName(Destination)
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await CheckDestinationAsync(dialog.FileName);
        }

        private async Task EstimateAsync()
        {
            var token = lifetime.Token;
            decimal? result = null;
            try
            {
                result = conversionSource is { } source
                    ? await Task.Run(() => CameraZarrConversion.EstimateBytesAsync(source, token), token)
                    : await Task.Run(() => series.EstimatePyramidRebuildBytes(token), token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException
                or NotSupportedException or UnauthorizedAccessException or OverflowException
                or InvalidOperationException or System.Text.Json.JsonException)
            {
                System.Diagnostics.Trace.WriteLine($"Could not estimate camera copy storage. {ex.Message}");
            }
            if (IsDisposed || Disposing)
                return;
            estimatedBytes = result;
            estimateReady = true;
            UpdateEstimateLabel();
            UpdateStatus();
        }

        private void UpdateEstimateLabel()
        {
            if (!estimateReady)
                return;
            string basis = "before compression";
            if (conversionSource != null)
                basis = Compression == ZarrCompression.None ? "before filesystem overhead" : "uncompressed";
            else if (zarr)
                basis = "with reduced levels before compression";
            estimateLabel.Text = estimatedBytes is decimal bytes ? $"{CameraStorageEstimate.FormatBytes(bytes)} {basis}" : "Unavailable";
        }

        private async Task CheckDestinationAsync(string path)
        {
            int check = ++destinationCheck;
            Destination = path;
            outputPath.Text = path;
            outputPath.Select(outputPath.TextLength, 0);
            outputPath.ScrollToCaret();
            destinationReady = false;
            availableBytes = null;
            destinationError = null;
            spaceLabel.Text = "Checking…";
            UpdateStatus();

            var (free, error) = await Task.Run(() =>
            {
                try
                {
                    string destination = conversionSource is { } source ? CameraZarrConversion.GetDestination(source, path)
                        : series.GetPyramidRebuildDestination(path);
                    return (CameraStorageEstimate.AvailableBytes(Path.GetDirectoryName(destination)!), (string?)null);
                }
                catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or InvalidOperationException)
                {
                    return ((ulong?)null, ex.Message);
                }
            });
            if (IsDisposed || Disposing || check != destinationCheck)
                return;
            availableBytes = free;
            destinationError = error;
            destinationReady = true;
            spaceLabel.Text = free is ulong bytes ? CameraStorageEstimate.FormatBytes(bytes) : "Unavailable";
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            bool exceedsSpace = availableBytes is ulong free && estimatedBytes is decimal bytes && bytes > free;
            string spaceWarning = "The estimate exceeds available space. Actual size depends on compression.";
            if (conversionSource != null)
                spaceWarning = Compression == ZarrCompression.None ? "The estimated copy exceeds available space."
                    : "The uncompressed size exceeds available space. Actual size depends on compression.";
            statusLabel.Text = destinationError ?? (exceedsSpace ? spaceWarning : "");
            statusLabel.Visible = statusLabel.Text.Length > 0;
            ((Button)AcceptButton!).Enabled = estimateReady && destinationReady && destinationError == null;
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
