namespace BioImager
{
    internal sealed partial class CameraSeriesPreviewForm
    {
        private readonly CheckBox showNotes = new() { AutoSize = true, Text = "ROI notes", Margin = new Padding(3, 7, 3, 0) };
        private readonly TextBox planeNotes = new()
        {
            Multiline = true, ReadOnly = true, BackColor = SystemColors.Window, ScrollBars = ScrollBars.Vertical,
            Dock = DockStyle.Fill, AccessibleName = "ROI notes for the current plane"
        };
        private readonly LinkLabel clearMaskNotes = new()
        {
            Text = "Show all notes for this plane", Dock = DockStyle.Top, Height = 22, Padding = new Padding(3), Visible = false
        };
        private Panel? notesPanel;
        private CancellationTokenSource? activeNotes;
        private CameraReviewNotes? notes;
        private (int Z, int C, int T)? notesPlane;
        private CameraReviewLabelOverlay.LabelHit[] selectedMasks = [];

        private Control CreatePreviewPane()
        {
            if (showNotes.Parent == null)
                return viewport;
            var pane = new Panel { Dock = DockStyle.Fill };
            notesPanel = new Panel { Dock = DockStyle.Bottom, Height = 128, Visible = false };
            notesPanel.Controls.Add(planeNotes);
            notesPanel.Controls.Add(clearMaskNotes);
            clearMaskNotes.LinkClicked += (_, _) => ClearMaskSelection();
            pane.Controls.Add(viewport);
            pane.Controls.Add(notesPanel);
            pane.Resize += (_, _) => notesPanel.Height = Math.Clamp(pane.ClientSize.Height / 3, 48, 150);
            return pane;
        }

        private async Task TogglePlaneNotesAsync()
        {
            notesPanel!.Visible = showNotes.Checked;
            if (!showNotes.Checked)
            {
                ClearMaskSelection();
                return;
            }
            UpdatePlaneNotes(refresh: true);
            if (notes != null)
                return;
            if (activeNotes != null)
                return;

            planeNotes.Text = "Loading ROI notes…";
            using var loading = new CancellationTokenSource();
            activeNotes = loading;
            try
            {
                var loaded = await Task.Run(() => CameraReviewNotes.LoadAsync(series, loading.Token), loading.Token);
                if (IsDisposed || Disposing || loading.IsCancellationRequested)
                    return;
                notes = loaded;
                UpdatePlaneNotes(refresh: true);
            }
            catch (OperationCanceledException) when (loading.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (CameraReviewLabelOverlay.IsLabelReadError(ex))
            {
                System.Diagnostics.Trace.WriteLine($"Could not load camera ROI notes: {ex.Message}");
                if (!IsDisposed && !Disposing && !loading.IsCancellationRequested)
                    planeNotes.Text = "Could not read the saved ROI notes.";
            }
            finally
            {
                activeNotes = null;
            }
        }

        private bool TryInspectMaskNotes(Point location)
        {
            if (showNotes.Parent == null || !showLabels.Checked || displayedLabels is not { } labels || DisplayedPixelAt(location) is not { } pixel)
                return false;
            var hits = labels.At(pixel);
            if (hits.Length == 0)
            {
                ClearMaskSelection();
                return false;
            }
            selectedMasks = hits;
            if (showNotes.Checked)
                UpdatePlaneNotes(refresh: true);
            else
                showNotes.Checked = true;
            return true;
        }

        private void ClearMaskSelection()
        {
            if (selectedMasks.Length == 0)
                return;
            selectedMasks = [];
            UpdatePlaneNotes(refresh: true);
        }

        private void UpdatePlaneNotes(bool refresh = false)
        {
            if (channel.SelectedIndex < 0)
                return;
            var current = (Z: (int)z.Value - 1, C: channel.SelectedIndex, T: (int)time.Value - 1);
            if (notesPlane != current)
            {
                selectedMasks = [];
                notesPlane = current;
            }
            else if (!refresh)
                return;

            clearMaskNotes.Visible = showNotes.Checked && selectedMasks.Length > 0;
            if (!showNotes.Checked || notes == null)
                return;

            planeNotes.Text = selectedMasks.Length > 0 ? notes.DescribeMasks(current.Z, current.C, current.T, selectedMasks)
                : notes.DescribePlane(current.Z, current.C, current.T) ?? "No ROI notes for this plane.";
        }
    }
}
