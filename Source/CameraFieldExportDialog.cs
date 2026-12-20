namespace BioImager
{
    internal sealed class CameraFieldExportDialog : CameraSettingsDialog
    {
        private readonly TextBox pathBox = new() { ReadOnly = true, Width = 326, AccessibleName = "Export destination" };
        private readonly Label pendingLabel = Value();
        private readonly Label estimateLabel = Value();
        private readonly Label spaceLabel = Value();
        private readonly Label statusLabel = Value();
        private readonly bool batch;
        private readonly bool resume;
        private readonly bool omeZarr;
        private readonly Func<string, CancellationToken, Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)>> estimate;
        private CancellationTokenSource? activeCheck;

        internal string Destination { get; private set; }

        internal CameraFieldExportDialog(string destination, bool batch, bool resume, bool omeZarr,
            Func<string, CancellationToken, Task<(int Fields, decimal? PixelBytes, ulong? AvailableBytes)>> estimate)
            : base(resume ? "Resume Field Batch" : batch ? "Export Mosaic Fields" : "Export Mosaic Field", resume ? "Resume" : "Export")
        {
            Destination = destination;
            this.batch = batch;
            this.resume = resume;
            this.omeZarr = omeZarr;
            this.estimate = estimate;
            pathBox.Text = destination;

            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += async (_, _) => await BrowseAsync();
            var pathRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            pathRow.Controls.AddRange([pathBox, browse]);
            AddRow("Destination", pathRow);
            if (batch)
                AddRow("Fields to write", pendingLabel);
            AddRow("Estimated image data", estimateLabel);
            AddRow("Available space", spaceLabel);
            AddFullWidth(statusLabel);
            ((Button)AcceptButton!).Enabled = false;
            Shown += async (_, _) => await CheckDestinationAsync(Destination);
        }

        private async Task BrowseAsync()
        {
            if (batch)
            {
                using var folder = new FolderBrowserDialog
                {
                    Description = resume ? "Choose the folder containing the saved batch CSV" : "Choose the folder for the exported fields",
                    InitialDirectory = Destination,
                    UseDescriptionForTitle = true,
                    ShowNewFolderButton = !resume
                };
                if (folder.ShowDialog(this) == DialogResult.OK)
                    await CheckDestinationAsync(folder.SelectedPath);
                return;
            }

            using var file = new SaveFileDialog
            {
                Title = "Choose a destination for the field",
                Filter = omeZarr ? "OME-Zarr (*.ome.zarr)|*.ome.zarr" : "OME-TIFF (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
                DefaultExt = omeZarr ? "ome.zarr" : "ome.tif",
                SupportMultiDottedExtensions = true,
                OverwritePrompt = false,
                InitialDirectory = Path.GetDirectoryName(Destination),
                FileName = Path.GetFileName(Destination)
            };
            if (file.ShowDialog(this) != DialogResult.OK)
                return;
            string path = file.FileName;
            if (omeZarr && !path.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                path += ".ome.zarr";
            else if (!omeZarr && path.EndsWith(".zarr", StringComparison.OrdinalIgnoreCase))
                path += ".ome.tif";
            await CheckDestinationAsync(path);
        }

        private async Task CheckDestinationAsync(string destination)
        {
            activeCheck?.Cancel();
            using var check = new CancellationTokenSource();
            activeCheck = check;
            Destination = destination;
            pathBox.Text = destination;
            pathBox.Select(pathBox.TextLength, 0);
            pathBox.ScrollToCaret();
            pendingLabel.Text = "Checking…";
            estimateLabel.Text = "Calculating…";
            spaceLabel.Text = "Checking…";
            statusLabel.Visible = false;
            ((Button)AcceptButton!).Enabled = false;

            try
            {
                var (fields, estimated, available) = await Task.Run(() => estimate(destination, check.Token), check.Token);
                if (activeCheck != check || IsDisposed || Disposing)
                    return;
                pendingLabel.Text = fields.ToString("N0");
                estimateLabel.Text = estimated is decimal bytes ? $"{CameraStorageEstimate.FormatBytes(bytes)} before compression" : "Unavailable";
                spaceLabel.Text = available is ulong free ? CameraStorageEstimate.FormatBytes(free) : "Unavailable";
                if (estimated is decimal needed && available is ulong remaining && needed > remaining)
                {
                    statusLabel.Text = "The estimate exceeds available space. Actual size depends on compression.";
                    statusLabel.Visible = true;
                }
                ((Button)AcceptButton!).Enabled = true;
            }
            catch (OperationCanceledException) when (check.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                NotSupportedException or InvalidOperationException or UnauthorizedAccessException)
            {
                if (activeCheck != check || IsDisposed || Disposing)
                    return;
                pendingLabel.Text = "";
                estimateLabel.Text = "Unavailable";
                spaceLabel.Text = "Unavailable";
                statusLabel.Text = ex.Message;
                statusLabel.Visible = true;
            }
            finally
            {
                if (activeCheck == check)
                    activeCheck = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                activeCheck?.Cancel();
            base.Dispose(disposing);
        }

        private static Label Value() => new()
        {
            AutoSize = true, Anchor = AnchorStyles.Left, MaximumSize = new Size(420, 0), Margin = new Padding(3, 5, 3, 5)
        };
    }
}
