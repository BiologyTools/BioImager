namespace BioImager
{
    internal sealed class CameraCaptureRecoveryDialog : Form
    {
        private readonly TextBox folderPath = new() { ReadOnly = true, Dock = DockStyle.Fill, AccessibleName = "Recovery search folder" };
        private readonly ListView captures = new()
        {
            View = View.Details, Dock = DockStyle.Fill, FullRowSelect = true, MultiSelect = false,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, HideSelection = false
        };
        private readonly Label status = new() { AutoSize = true, Dock = DockStyle.Fill, AccessibleName = "Recovery search status" };
        private readonly Button next = new() { AutoSize = true, Text = "Continue…", Enabled = false, DialogResult = DialogResult.OK };
        private CancellationTokenSource? activeSearch;
        private readonly bool mosaic;

        internal CameraSeriesRecovery.Candidate? SelectedCapture => captures.SelectedItems.Count == 1
            ? captures.SelectedItems[0].Tag as CameraSeriesRecovery.Candidate : null;
        internal string? SelectedStagingPath => SelectedCapture?.StagingPath;

        internal CameraCaptureRecoveryDialog(string folder, bool mosaic = false)
        {
            this.mosaic = mosaic;
            Text = mosaic ? "Recover Slide Scan" : "Recover Interrupted Acquisition";
            captures.AccessibleName = mosaic ? "Interrupted slide scans" : "Interrupted Z-stacks and time-lapses";
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(700, 390);
            MinimumSize = new Size(570, 285);
            ShowInTaskbar = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Padding = new Padding(12) };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var location = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoSize = true };
            location.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            location.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var browse = new Button { AutoSize = true, Text = "Browse…" };
            location.Controls.Add(folderPath, 0, 0);
            location.Controls.Add(browse, 1, 0);
            layout.Controls.Add(location, 0, 0);

            captures.Columns.Add("Capture", 300);
            captures.Columns.Add("Started", 176);
            captures.Columns.Add(mosaic ? "Fields" : "Completed", mosaic ? 112 : 210);
            captures.Resize += (_, _) => captures.Columns[0].Width = Math.Max(150,
                captures.ClientSize.Width - captures.Columns[1].Width - captures.Columns[2].Width - SystemInformation.VerticalScrollBarWidth);
            captures.SelectedIndexChanged += (_, _) => next.Enabled = activeSearch == null && SelectedStagingPath != null;
            captures.ItemActivate += (_, _) => next.PerformClick();
            layout.Controls.Add(captures, 0, 1);
            layout.Controls.Add(status, 0, 2);

            var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
            actions.Controls.AddRange([cancel, next]);
            layout.Controls.Add(actions, 0, 3);
            Controls.Add(layout);
            AcceptButton = next;
            CancelButton = cancel;

            browse.Click += async (_, _) =>
            {
                using var picker = new FolderBrowserDialog
                {
                    Description = mosaic ? "Select an imaging folder or an interrupted slide scan staging folder"
                        : "Select an imaging folder or an interrupted acquisition staging folder",
                    UseDescriptionForTitle = true, InitialDirectory = folderPath.Text, ShowNewFolderButton = false
                };
                if (picker.ShowDialog(this) == DialogResult.OK)
                    await LoadFolderAsync(picker.SelectedPath);
            };
            Shown += async (_, _) => await LoadFolderAsync(folder);
            FormClosed += (_, _) => activeSearch?.Cancel();
        }

        private async Task LoadFolderAsync(string folder)
        {
            activeSearch?.Cancel();
            using var search = new CancellationTokenSource();
            activeSearch = search;
            folderPath.Text = folder;
            captures.Items.Clear();
            next.Enabled = false;
            status.Text = mosaic ? "Looking for interrupted slide scans…" : "Looking for interrupted Z-stacks and time-lapses…";
            try
            {
                var candidates = await Task.Run(() => mosaic ? CameraMosaicRecovery.FindAsync(folder, search.Token)
                    : CameraSeriesRecovery.FindAsync(folder, search.Token), search.Token);
                if (IsDisposed || Disposing || search.IsCancellationRequested)
                    return;

                captures.Items.AddRange(candidates.Select(candidate => new ListViewItem([
                    candidate.Name, candidate.Started?.ToLocalTime().ToString("g") ?? "Unknown",
                    $"{candidate.Completed:N0} of {candidate.Planned:N0}" +
                        (candidate.SourceTimepoint is int timepoint ? $" slices at time point {timepoint:N0}"
                            : mosaic ? "" : candidate.Stack ? " slices" : " time points")
                ]) { Tag = candidate }).ToArray());
                status.Text = candidates.Length > 0 ? "" : mosaic ? "No interrupted slide scans with completed fields were found."
                    : "No interrupted acquisitions with completed slices or time points were found.";
                if (captures.Items.Count > 0)
                {
                    captures.Items[0].Selected = true;
                    captures.Items[0].Focused = true;
                    captures.Focus();
                }
            }
            catch (OperationCanceledException) when (search.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (CameraPixelChecksum.IsReadError(ex) || ex is ArgumentException)
            {
                if (!IsDisposed && !Disposing && !search.IsCancellationRequested)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not search for interrupted captures: {ex.Message}");
                    status.Text = "This folder could not be searched. Choose another folder.";
                }
            }
            finally
            {
                if (activeSearch == search)
                {
                    activeSearch = null;
                    if (!IsDisposed && !Disposing)
                        next.Enabled = SelectedStagingPath != null;
                }
            }
        }
    }
}
