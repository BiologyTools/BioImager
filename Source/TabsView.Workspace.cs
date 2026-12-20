#nullable enable

using System.Windows.Forms;

namespace BioImager;

public partial class TabsView
{
    private bool workspaceCloseApproved;
    private bool workspaceClosePending;

    private void InitializeWorkspaceUi()
    {
        var saveAnnotations = new ToolStripMenuItem("Save annotations…");
        saveAnnotations.Click += async (_, _) => await SaveWorkspaceAnnotationsAsync();
        var openAnnotations = new ToolStripMenuItem("Open annotations…");
        openAnnotations.Click += async (_, _) => await OpenWorkspaceAnnotationsAsync();
        var checkpoint = new ToolStripMenuItem("Save session now");
        checkpoint.Click += async (_, _) => await WorkspaceRecovery.CheckpointAsync(this);
        var restore = new ToolStripMenuItem("Restore previous session…");
        restore.Click += async (_, _) => await WorkspaceRecovery.OfferRestoreAsync(this);
        fileToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
        fileToolStripMenuItem.DropDownItems.Add(saveAnnotations);
        fileToolStripMenuItem.DropDownItems.Add(openAnnotations);
        fileToolStripMenuItem.DropDownItems.Add(checkpoint);
        fileToolStripMenuItem.DropDownItems.Add(restore);
        WorkspaceRecovery.Initialize(this);
        Shown += async (_, _) => await WorkspaceRecovery.OfferRestoreAtStartupAsync(this);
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
            var archive = AnnotationArchive.Capture(image, image.SourceFile);
            await Task.Run(() => AnnotationArchive.Write(dialog.FileName, archive));
        }
        catch (Exception error)
        {
            MessageBox.Show(this, error.Message, "Save annotations", MessageBoxButtons.OK, MessageBoxIcon.Error);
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
