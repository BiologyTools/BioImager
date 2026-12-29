using System.Windows.Forms;
using BioLib;

namespace BioImager;

public partial class TabsView
{
    private ToolStripMenuItem? historyMenu;
    private ToolStripMenuItem? undoMenuItem;
    private ToolStripMenuItem? redoMenuItem;

    private void InitializeHistoryUi()
    {
        historyMenu = new ToolStripMenuItem("Edit");
        undoMenuItem = new ToolStripMenuItem("Undo", null, (_, _) => ApplyHistory(redo: false))
        {
            ShortcutKeyDisplayString = "Ctrl+Z"
        };
        redoMenuItem = new ToolStripMenuItem("Redo", null, (_, _) => ApplyHistory(redo: true))
        {
            ShortcutKeyDisplayString = "Ctrl+Shift+Z / Ctrl+Y"
        };
        historyMenu.DropDownItems.AddRange(new ToolStripItem[] { undoMenuItem, redoMenuItem });
        historyMenu.DropDownOpening += (_, _) => UpdateHistoryMenu();
        menuStrip.Items.Insert(1, historyMenu);
        UpdateHistoryMenu();
    }

    private void UpdateHistoryMenu()
    {
        var image = ImageView.SelectedImage;
        var history = image is null ? null : AnnotationHistory.For(image);
        if (undoMenuItem is not null)
        {
            undoMenuItem.Text = history?.UndoDescription is { } name ? $"Undo {name}" : "Undo";
            undoMenuItem.Enabled = history?.CanUndo == true;
        }
        if (redoMenuItem is not null)
        {
            redoMenuItem.Text = history?.RedoDescription is { } name ? $"Redo {name}" : "Redo";
            redoMenuItem.Enabled = history?.CanRedo == true;
        }
    }

    private void ApplyHistory(bool redo)
    {
        App.tools?.FinishAnnotationGesture();
        BioImage? image = ImageView.SelectedImage;
        if (image is null)
            return;
        var history = AnnotationHistory.For(image);
        try
        {
            if (redo ? history.Redo() : history.Undo())
                ImageView.RefreshAnnotationHistory(image);
        }
        catch (System.Exception error)
        {
            ImageCommandHistory.ReportError(error);
        }
        UpdateHistoryMenu();
    }

    internal bool HandleHistoryShortcut(Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.Z))
            ApplyHistory(redo: false);
        else if (keyData == (Keys.Control | Keys.Shift | Keys.Z) || keyData == (Keys.Control | Keys.Y))
            ApplyHistory(redo: true);
        else
            return false;
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // Text editors retain their own undo stack while they have focus.
        if (msg.Msg == 0x0100 && (HandleZarrSaveShortcut(keyData) ||
            (ActiveControl is not TextBoxBase && ActiveControl is not ComboBox && HandleHistoryShortcut(keyData))))
            return true;
        return base.ProcessCmdKey(ref msg, keyData);
    }
}
