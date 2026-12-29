#nullable enable

using System.Windows.Forms;

namespace BioImager;

public partial class TabsView
{
    private bool workspaceCloseApproved;
    private bool workspaceClosePending;
    private bool tabClosePending;
    private readonly HashSet<BioLib.BioImage> discardedOnExit = new();

    private void InitializeWorkspaceUi()
    {
        var saveChanges = new ToolStripMenuItem("Save changes…");
        saveChanges.Click += async (_, _) =>
        {
            var image = Viewer?.Images.Count > 0 ? Viewer.Images[Viewer.SelectedIndex] : null;
            if (image == null) return;
            App.tools?.FinishAnnotationGesture();
            await SaveChangesForCloseAsync(image);
        };
        var saveAnnotations = new ToolStripMenuItem("Save annotations…");
        saveAnnotations.Click += async (_, _) => await SaveWorkspaceAnnotationsAsync();
        var openAnnotations = new ToolStripMenuItem("Open annotations…");
        openAnnotations.Click += async (_, _) => await OpenWorkspaceAnnotationsAsync();
        var checkpoint = new ToolStripMenuItem("Save session now");
        checkpoint.Click += async (_, _) => await WorkspaceRecovery.CheckpointAsync(this);
        var restore = new ToolStripMenuItem("Restore previous session…");
        restore.Click += async (_, _) => await WorkspaceRecovery.OfferRestoreAsync(this);
        fileToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
        fileToolStripMenuItem.DropDownItems.Add(saveChanges);
        fileToolStripMenuItem.DropDownItems.Add(saveAnnotations);
        fileToolStripMenuItem.DropDownItems.Add(openAnnotations);
        fileToolStripMenuItem.DropDownItems.Add(checkpoint);
        fileToolStripMenuItem.DropDownItems.Add(restore);
        DocumentChanges.Changed += UpdateDirtyTitle;
        FormClosed += (_, _) => DocumentChanges.Changed -= UpdateDirtyTitle;
        WorkspaceRecovery.Initialize(this);
        Shown += async (_, _) => await WorkspaceRecovery.OfferRestoreAtStartupAsync(this);
    }

    private void UpdateDirtyTitle(BioLib.BioImage image)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            BeginInvoke((System.Action)(() => UpdateDirtyTitle(image)));
            return;
        }
        foreach (TabPage page in tabControl.TabPages)
        {
            if (page.Controls.OfType<ImageView>().FirstOrDefault() is not { } viewer ||
                !viewer.Images.Contains(image)) continue;
            UpdateTabDirtyTitle(page, viewer);
        }
    }

    internal void UpdateZarrStageTabTitle(ImageView viewer)
    {
        if (viewer.StageZarrStorePath != null && viewer.Parent is TabPage page)
            UpdateTabDirtyTitle(page, viewer);
    }

    private void UpdateTabDirtyTitle(TabPage page, ImageView viewer)
    {
        string title = viewer.StageZarrStorePath is { } path ? Path.GetFileName(path) :
            ReferenceEquals(page, captureViewerTab) ? "Viewer" :
            viewer.Images.Count == 1 ? Path.GetFileName(viewer.Images[0].Filename) : page.Text.TrimEnd('*');
        page.Text = title + (viewer.HasUnsavedZarrCaptures || viewer.Images.Any(DocumentChanges.IsDirty) ? "*" : "");
    }

    private async Task SaveWorkspaceAnnotationsAsync()
    {
        var image = Viewer?.Images.Count > 0 ? Viewer.Images[Viewer.SelectedIndex] : null;
        if (image == null) return;
        App.tools?.FinishAnnotationGesture();
        using var dialog = new SaveFileDialog
        {
            Title = "Save annotations",
            Filter = "BioImager annotations (*.bgannotations)|*.bgannotations",
            DefaultExt = "bgannotations",
            AddExtension = true,
            FileName = Path.GetFileName(image.Filename) + ".bgannotations"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var revision = DocumentChanges.Current(image);
            var archive = AnnotationArchive.Capture(image, image.SourceFile);
            await Task.Run(() => AnnotationArchive.Write(dialog.FileName, archive));
            DocumentChanges.MarkSaved(image, revision, DocumentChange.Annotations);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Save annotations", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal async Task<bool> PrepareCloseDocumentsAsync(IEnumerable<BioLib.BioImage> images, bool forExit = false)
    {
        App.tools?.FinishAnnotationGesture();
        if (forExit) discardedOnExit.Clear();
        var closing = images.ToHashSet();
        if (!await PrepareCloseZarrCapturesAsync(closing, forExit))
        {
            discardedOnExit.Clear();
            return false;
        }
        foreach (var image in closing)
        {
            while (DocumentChanges.IsDirty(image))
            {
                if (IsDisposed || Disposing) { discardedOnExit.Clear(); return false; }
                var answer = MessageBox.Show(this,
                    $"Save changes to {image.Filename} before closing?\n\nYes: Save    No: Discard    Cancel: Keep open",
                    "Unsaved image changes", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1);
                if (answer == DialogResult.Cancel) { discardedOnExit.Clear(); return false; }
                if (answer == DialogResult.No)
                {
                    if (forExit) discardedOnExit.Add(image);
                    break;
                }
                if (!await SaveChangesForCloseAsync(image))
                {
                    discardedOnExit.Clear();
                    return false;
                }
            }
        }
        return true;
    }

    private async Task<bool> SaveChangesForCloseAsync(BioLib.BioImage image)
    {
        bool pixels = DocumentChanges.PixelsDirty(image);
        string stem = Path.GetFileName(image.Filename);
        if (stem.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase)) stem = stem[..^8];
        else stem = Path.GetFileNameWithoutExtension(stem);
        if (string.IsNullOrWhiteSpace(stem)) stem = "image";
        using var dialog = new SaveFileDialog
        {
            Title = pixels ? "Save changed image as OME-TIFF" : "Save changed annotations",
            Filter = pixels ? "OME-TIFF (*.ome.tif)|*.ome.tif" :
                "BioImager annotations (*.bgannotations)|*.bgannotations",
            DefaultExt = pixels ? "ome.tif" : "bgannotations",
            AddExtension = true,
            FileName = stem + (pixels ? ".ome.tif" : ".bgannotations")
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return false;
        var revision = DocumentChanges.Current(image);
        try
        {
            if (pixels)
                await Task.Run(() => BioLib.BioImage.SaveOME(image, dialog.FileName));
            else
            {
                var archive = AnnotationArchive.Capture(image, image.SourceFile);
                await Task.Run(() => AnnotationArchive.Write(dialog.FileName, archive));
            }
            DocumentChanges.MarkSaved(image, revision,
                pixels ? DocumentChange.All : DocumentChange.Annotations);
            return true;
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Save changes", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private async Task OpenWorkspaceAnnotationsAsync()
    {
        var image = Viewer?.Images.Count > 0 ? Viewer.Images[Viewer.SelectedIndex] : null;
        if (image == null) return;
        using var dialog = new OpenFileDialog
        {
            Title = "Open annotations",
            Filter = "BioImager annotations (*.bgannotations)|*.bgannotations|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var archive = await Task.Run(() => AnnotationArchive.Read(dialog.FileName));
            App.tools?.FinishAnnotationGesture();
            using (AnnotationHistory.Begin(image, "open annotations")) archive.Apply(image);
            ImageView.RefreshAnnotationHistory(image);
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Open annotations", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal IEnumerable<(ImageView Viewer, bool SelectedTab)> WorkspaceViewers()
    {
        foreach (TabPage page in tabControl.TabPages)
            if (page.Controls.Count > 0 && page.Controls[0] is ImageView viewer && viewer.Images.Count > 0)
                yield return (viewer, ReferenceEquals(page, tabControl.SelectedTab));
    }

    internal void SelectWorkspaceViewer(ImageView viewer)
    {
        foreach (TabPage page in tabControl.TabPages)
            if (page.Controls.Count > 0 && ReferenceEquals(page.Controls[0], viewer))
            {
                tabControl.SelectedTab = page;
                return;
            }
    }
}
