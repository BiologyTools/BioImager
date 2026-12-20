namespace BioImager
{
    internal sealed class CameraRecoveryDestinationDialog : CameraSettingsDialog
    {
        private readonly ComboBox outputFormat = new()
        {
            DropDownStyle = ComboBoxStyle.DropDownList, Width = 150, AccessibleName = "Recovery output format"
        };
        private readonly TextBox outputPath = new() { ReadOnly = true, Width = 326, AccessibleName = "Recovery path" };
        private readonly Label outputSize = new() { AutoSize = true };
        private readonly Label peakSize = new() { AutoSize = true };
        private readonly Label availableSize = new() { AutoSize = true };
        private readonly Label status = new() { AutoSize = true, MaximumSize = new(420, 0) };
        private CancellationTokenSource? active;

        internal string Destination => outputPath.Text;
        internal bool SaveAsZarr => outputFormat.SelectedIndex == 1;

        internal CameraRecoveryDestinationDialog(string stage, string destination, string extent,
            Func<string, CancellationToken, Task<CameraExportStorage>> estimate) : base($"Recover {extent}", "Recover")
        {
            outputPath.Text = destination;
            outputFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
            outputFormat.SelectedIndex = CameraSeriesRecovery.HasFormat(destination, zarr: true) ? 1 : 0;
            var recover = (Button)AcceptButton!;
            recover.Enabled = false;
            var browse = new Button { AutoSize = true, Text = "Browse…" };
            browse.Click += async (_, _) =>
            {
                using var save = new SaveFileDialog
                {
                    Title = "Choose recovery destination",
                    FileName = Path.GetFileName(Destination),
                    InitialDirectory = Path.GetDirectoryName(Destination),
                    Filter = SaveAsZarr ? "OME-Zarr folders (*.ome.zarr)|*.ome.zarr"
                        : "OME-TIFF images (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
                    DefaultExt = SaveAsZarr ? "ome.zarr" : "ome.tif",
                    OverwritePrompt = false,
                    SupportMultiDottedExtensions = true
                };
                if (save.ShowDialog(this) != DialogResult.OK)
                    return;
                outputPath.Text = save.FileName;
                await RefreshEstimateAsync();
            };
            var output = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
            output.Controls.AddRange([outputPath, browse]);
            AddRow("Format", outputFormat);
            AddRow("Output", output);
            AddRow("Estimated output", outputSize);
            AddRow("Estimated peak with temporary files", peakSize);
            AddRow("Available space", availableSize);
            AddFullWidth(status);
            outputFormat.SelectedIndexChanged += async (_, _) =>
            {
                outputPath.Text = CameraSeriesRecovery.WithDestinationFormat(Destination, SaveAsZarr);
                await RefreshEstimateAsync();
            };
            Shown += async (_, _) => await RefreshEstimateAsync();
            FormClosed += (_, _) => active?.Cancel();

            async Task RefreshEstimateAsync()
            {
                active?.Cancel();
                using var check = new CancellationTokenSource();
                active = check;
                var token = check.Token;
                string path = Destination;
                bool selectedZarr = SaveAsZarr;
                recover.Enabled = false;
                outputSize.Text = peakSize.Text = "Calculating…";
                availableSize.Text = "Checking…";
                status.Text = "";

                try
                {
                    ulong? free = await Task.Run(() =>
                    {
                        string validated = CameraSeriesRecovery.ValidateDestination(stage, path, out bool pathZarr);
                        if (pathZarr != selectedZarr)
                            throw new ArgumentException(selectedZarr ? "Choose an .ome.zarr filename." : "Choose an .ome.tif or .ome.tiff filename.");
                        return CameraStorageEstimate.AvailableBytes(Path.GetDirectoryName(validated)!);
                    }, token);
                    if (token.IsCancellationRequested)
                        return;
                    availableSize.Text = free is ulong available ? CameraStorageEstimate.FormatBytes(available) : "Unavailable";
                    try
                    {
                        var storage = await Task.Run(() => estimate(path, token), token);
                        if (token.IsCancellationRequested)
                            return;
                        outputSize.Text = CameraStorageEstimate.FormatBytes(storage.OutputBytes);
                        peakSize.Text = CameraStorageEstimate.FormatBytes(storage.PeakBytes);
                        if (storage.BeforeCompression)
                            outputSize.Text += " before compression";
                        status.Text = free is ulong capacity && storage.PeakBytes > capacity
                            ? "The estimated peak exceeds available space. Consider a different destination." : "";
                    }
                    catch (Exception ex) when (IsEstimateError(ex))
                    {
                        if (token.IsCancellationRequested)
                            return;
                        outputSize.Text = peakSize.Text = "Unavailable";
                        status.Text = $"Could not estimate storage. {ex.Message}";
                    }
                    recover.Enabled = true;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
                catch (Exception ex) when (IsEstimateError(ex))
                {
                    if (token.IsCancellationRequested)
                        return;
                    outputSize.Text = peakSize.Text = availableSize.Text = "Unavailable";
                    status.Text = ex.Message;
                }
                finally
                {
                    if (active == check)
                        active = null;
                }
            }
        }

        private static bool IsEstimateError(Exception ex) => CameraPixelChecksum.IsReadError(ex) ||
            ex is ArgumentException or System.Text.Json.JsonException or InvalidOperationException or OverflowException;
    }
}
