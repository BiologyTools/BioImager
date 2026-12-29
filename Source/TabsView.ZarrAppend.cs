using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BioLib;
using BioImage = BioLib.BioImage;

namespace BioImager;

public partial class TabsView
{
    private readonly ToolStripMenuItem saveZarrCapturesMenu = new("Save Captures to OME-Zarr");
    private static readonly AsyncLocal<StageCaptureScope?> stageCaptureScope = new();

    internal static ImageView? StageCaptureViewer
    {
        get
        {
            if (stageCaptureScope.Value is { } scope)
                return scope.Viewer;
            var selected = App.tabsView is { IsDisposed: false, Disposing: false } tabs && !tabs.InvokeRequired
                ? tabs.Viewer : App.viewer;
            return selected is { StageZarrStorePath: not null, IsDisposed: false, Disposing: false } ? selected : null;
        }
    }

    internal static IDisposable PinStageCaptureViewer() => new StageCaptureScope(StageCaptureViewer);

    private sealed class StageCaptureScope : IDisposable
    {
        private readonly StageCaptureScope? previous = stageCaptureScope.Value;
        internal ImageView? Viewer { get; }

        internal StageCaptureScope(ImageView? viewer)
        {
            Viewer = viewer;
            stageCaptureScope.Value = this;
        }

        public void Dispose() => stageCaptureScope.Value = previous;
    }

    private void InitializeZarrCaptureSave()
    {
        var items = fileToolStripMenuItem.DropDownItems;
        items.Insert(items.IndexOf(saveZarrToolStripMenuItem), saveZarrCapturesMenu);
        saveZarrCapturesMenu.Click += async (_, _) => await SavePendingZarrCapturesAsync();
        fileToolStripMenuItem.DropDownOpening += (_, _) =>
        {
            saveZarrCapturesMenu.Visible = Viewer?.StageZarrStorePath != null;
            saveZarrCapturesMenu.Enabled = Viewer is { SavingZarrCaptures: false } viewer &&
                viewer.HasUnsavedZarrCaptures && saveZarrToolStripMenuItem.Enabled;
        };
    }

    internal bool HandleZarrSaveShortcut(Keys keyData)
    {
        if (keyData != (Keys.Control | Keys.S) || Viewer?.StageZarrStorePath == null)
            return false;
        _ = SavePendingZarrCapturesAsync();
        return true;
    }

    private async Task<bool> PrepareCloseZarrCapturesAsync(IReadOnlySet<BioImage> closing, bool forExit)
    {
        foreach (var tabs in Application.OpenForms.OfType<TabsView>().Append(this).Distinct().ToArray())
        foreach (var (viewer, _) in tabs.WorkspaceViewers().ToArray())
        {
            if (viewer.StageZarrStorePath is not { } path || !viewer.Images.Any(closing.Contains))
                continue;
            if (viewer.SavingZarrCaptures)
            {
                MessageBox.Show(this, "Wait for the OME-Zarr capture save to finish before closing.",
                    "Saving OME-Zarr captures", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            var captures = viewer.GetUnsavedZarrCaptures(closing);
            if (captures.Length == 0)
                continue;

            string label = captures.Length == 1 ? "1 new capture" : $"{captures.Length} new captures";
            var answer = MessageBox.Show(this,
                $"Save {label} to {Path.GetFileName(path)} before closing?\n\nChoose No to close without adding them to the store.",
                "Unsaved OME-Zarr captures", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button1);
            if (answer == DialogResult.Cancel)
                return false;
            if (answer == DialogResult.Yes && !await tabs.SavePendingZarrCapturesAsync(viewer, closing))
                return false;
            if (answer == DialogResult.No && forExit)
                discardedOnExit.UnionWith(captures.Select(capture => capture.Image));
        }
        return true;
    }

    private async Task<bool> SavePendingZarrCapturesAsync(ImageView? target = null, IReadOnlySet<BioImage>? included = null)
    {
        if ((target ?? Viewer) is not { StageZarrStorePath: { } path, SavingZarrCaptures: false } viewer || !saveZarrToolStripMenuItem.Enabled)
            return false;
        var captures = viewer.GetUnsavedZarrCaptures(included);
        if (captures.Length == 0)
            return true;

        var revisions = captures.Select(capture => DocumentChanges.Current(capture.Image)).ToArray();
        viewer.SavingZarrCaptures = true;
        saveZarrToolStripMenuItem.Enabled = false;
        string failure;
        try
        {
            StartProgress("Saving captures to OME-Zarr", "Saving");
            var storedPaths = await AppendStageZarrAsync(path, captures);
            viewer.MarkZarrCapturesSaved(captures.Select(capture => capture.Image).ToArray(), storedPaths);
            for (int i = 0; i < captures.Length; i++)
                DocumentChanges.MarkSaved(captures[i].Image, revisions[i], DocumentChange.Pixels);
            return true;
        }
        catch (Exception error)
        {
            failure = error.Message;
        }
        finally
        {
            StopProgress();
            viewer.SavingZarrCaptures = false;
            saveZarrToolStripMenuItem.Enabled = true;
        }
        MessageBox.Show(this, failure, "Save Captures to OME-Zarr", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return false;
    }

    internal static async Task<string[]> AppendStageZarrAsync(string path, IReadOnlyList<(BioImage Image, ZarrStageLayer Layer)> captures)
    {
        if (captures.Count == 0)
            return [];

        // Serialize cooperating writers while exporting and publishing the new series.
        using var storeLock = new FileStream(Path.Combine(path, ".bioimager-append.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        string manifestPath = Path.Combine(path, "OME", "zarr.json");
        string oldManifest = await File.ReadAllTextAsync(manifestPath);
        var metadata = JsonNode.Parse(oldManifest);
        if (metadata?["attributes"] is not JsonObject attributes || attributes["ome"]?["series"] is not JsonArray series)
            throw new InvalidDataException("The OME-Zarr store has no explicit image series list.");
        var collection = await GetLocalZarrCollectionAsync(path);
        if (collection?.Layout is not { } layout || series.Count != layout.Layers.Length)
            throw new InvalidDataException("This OME-Zarr store has no matching stage layout.");

        var storedPaths = new string[captures.Count];
        var published = layout.GetCaptureIndices();
        var requested = new HashSet<Guid>();
        var toWrite = new List<int>();
        for (int i = 0; i < captures.Count; i++)
        {
            if (captures[i].Layer.CaptureId is not { } id || id == Guid.Empty || !requested.Add(id))
                throw new InvalidDataException("Each pending OME-Zarr capture must have a unique ID.");
            if (published.TryGetValue(id, out int index))
                storedPaths[i] = collection.Value.Paths[index];
            else
                toWrite.Add(i);
        }
        if (toWrite.Count == 0)
            return storedPaths;

        var updatedLayout = layout with { Layers = [.. layout.Layers, .. toWrite.Select(i => captures[i].Layer)] };
        updatedLayout.Validate(series.Count + toWrite.Count);

        string staging = Path.Combine(path, ".bioimager-append-" + Guid.NewGuid().ToString("N"));
        var moved = new List<string>(toWrite.Count);
        bool committed = false;
        Directory.CreateDirectory(staging);
        try
        {
            int next = series.Count;
            var groups = new string[toWrite.Count];
            for (int i = 0; i < toWrite.Count; i++)
            {
                string group;
                do { group = (next++).ToString(CultureInfo.InvariantCulture); }
                while (Directory.Exists(Path.Combine(path, group)) || File.Exists(Path.Combine(path, group)));
                groups[i] = group;
                int capture = toWrite[i];
                storedPaths[capture] = Path.Combine(path, group);
                BioImage.Status = $"Saving capture {i + 1} of {toWrite.Count}";
                await SaveZarrImageAsync(captures[capture].Image, Path.Combine(staging, group), captures[capture].Layer);
                series.Add(group);
            }

            if (attributes["bioimager"] is not JsonObject app)
            {
                app = new JsonObject();
                attributes["bioimager"] = app;
            }
            app["stageLayout"] = JsonSerializer.SerializeToNode(updatedLayout, ZarrStageLayout.JsonOptions);
            string stagedManifest = Path.Combine(staging, "zarr.json");
            await File.WriteAllTextAsync(stagedManifest, metadata.ToJsonString());

            foreach (string group in groups)
            {
                string destination = Path.Combine(path, group);
                Directory.Move(Path.Combine(staging, group), destination);
                moved.Add(destination);
            }

            if (await File.ReadAllTextAsync(manifestPath) != oldManifest)
                throw new IOException("Another application updated the OME-Zarr store during the save. Try saving again.");
            // A single replacement publishes the image list, placement, and capture IDs.
            File.Replace(stagedManifest, manifestPath, destinationBackupFileName: null);
            committed = true;
            return storedPaths;
        }
        finally
        {
            if (!committed)
                foreach (string group in moved)
                    DeleteZarrAppendDirectory(group);
            DeleteZarrAppendDirectory(staging);
        }
    }

    private static void DeleteZarrAppendDirectory(string path)
    {
        try { Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine($"Could not clean up the OME-Zarr append directory: {error.Message}");
        }
    }
}
