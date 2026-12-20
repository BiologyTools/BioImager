using System.Diagnostics;
using System.Threading;
using System.Windows.Forms;
using BioLib;

namespace BioImager;

public partial class TabsView
{
    private static readonly SemaphoreSlim fijiCommandGate = new(1, 1);

    private async Task<bool> RunFijiMenuCommandAsync(string commandName, BioImage source)
    {
        App.tools?.FinishAnnotationGesture();
        TabPage? sourceTab = FindFijiTab(source);
        string escaped = commandName.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string macro = $"run(\"{escaped}\");";
        bool headless = BioConsole.headless;
        bool onTab = BioConsole.onTab;
        bool useBioformats = BioConsole.useBioformats;
        bool newTab = BioConsole.newTab;
        BioImage? result = null;
        try
        {
            await fijiCommandGate.WaitAsync();
            try
            {
                if (source.isPyramidal)
                {
                    var scope = MessageBox.Show(this,
                        "Run this Fiji command on every pyramid level?\nChoose No for the current level only.",
                        "Fiji command scope", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                    if (scope == DialogResult.Cancel)
                        return false;
                    result = scope == DialogResult.Yes
                        ? await Task.Run(() => BioLib.ImageJ.RunOnAllPyramidLevels(source, macro, headless,
                            onTab, useBioformats, newTab))
                        : await Task.Run(() => BioLib.ImageJ.RunOnPyramidalImage(source, macro,
                            Math.Clamp(source.Level, 0, source.Resolutions.Count - 1), headless,
                            onTab, useBioformats, newTab));
                }
                else
                {
                    // This path runs Fiji through IKVM in this process. Fiji.RunOnImage
                    // can choose an external executable on Windows, so use the explicit runner.
                    result = await Task.Run(() => Fiji.RunOnImageInProcess(source, macro, headless,
                        useBioformats, newTab, registerWithImages: false));
                }
            }
            finally { fijiCommandGate.Release(); }

            if (result == null)
                throw new InvalidOperationException("Fiji completed without returning an image.");
            if (ReferenceEquals(result, source))
            {
                var viewer = sourceTab?.Controls.OfType<ImageView>().FirstOrDefault();
                viewer?.UpdateImages();
                viewer?.UpdateView();
            }
            else
            {
                result.Rename(UniqueFijiResultName(result));
                AddTab(result);
                TabPage? resultTab = FindFijiTab(result);
                if (resultTab == null)
                    throw new InvalidOperationException("Fiji returned an image, but it could not be displayed.");
                if (!Images.images.Contains(result))
                    Images.images.Add(result);
                if (sourceTab != null && tabControl.TabPages.Contains(sourceTab))
                    AnnotationHistory.RecordCommand(source, result,
                        new FijiResultEdit(this, sourceTab, resultTab, result, commandName));
            }
            return true;
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
            if (result != null && !ReferenceEquals(result, source) && !HasTab(result))
                result.Dispose();
            if (!IsDisposed)
                MessageBox.Show(this, $"Could not run '{commandName}':\n\n{error.GetBaseException().Message}",
                    "Fiji command", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private string UniqueFijiResultName(BioImage result)
    {
        string file = Path.GetFileName(result.Filename);
        if (string.IsNullOrWhiteSpace(file))
            file = "Fiji-result.tif";
        string extension = file.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase)
            ? ".ome.tif" : Path.GetExtension(file);
        string stem = file[..(file.Length - extension.Length)];
        string candidate = file;
        int suffix = 2;
        while (HasTab(candidate) || Images.images.Any(image =>
            string.Equals(image.Filename, candidate, StringComparison.OrdinalIgnoreCase)))
            candidate = $"{stem}-{suffix++}{extension}";
        return candidate;
    }

    private TabPage? FindFijiTab(BioImage image) => tabControl.TabPages.Cast<TabPage>()
        .FirstOrDefault(page => page.Controls.OfType<ImageView>()
            .Any(view => view.Images.Contains(image)));

    private sealed class FijiResultEdit(TabsView tabs, TabPage sourceTab, TabPage resultTab,
        BioImage result, string description) : AnnotationHistory.IEdit
    {
        private bool attached = true;
        public string Description => description;
        public IReadOnlyList<BioImage> Images => [result];

        public bool Undo()
        {
            if (!attached || !tabs.tabControl.TabPages.Contains(sourceTab) ||
                !tabs.tabControl.TabPages.Contains(resultTab))
                return false;
            tabs.tabControl.TabPages.Remove(resultTab);
            BioLib.Images.images.Remove(result);
            attached = false;
            tabs.tabControl.SelectedTab = sourceTab;
            return true;
        }

        public bool Redo()
        {
            if (attached || resultTab.IsDisposed || !tabs.tabControl.TabPages.Contains(sourceTab))
                return false;
            tabs.tabControl.TabPages.Add(resultTab);
            if (!BioLib.Images.images.Contains(result))
                BioLib.Images.images.Add(result);
            attached = true;
            tabs.tabControl.SelectedTab = resultTab;
            return true;
        }

        public void Dispose()
        {
            if (attached)
                return;
            resultTab.Dispose();
            result.Dispose();
        }
    }
}
