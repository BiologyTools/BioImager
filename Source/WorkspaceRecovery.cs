#nullable enable

using AForge;
using BioLib;
using System.Windows.Forms;

namespace BioImager;

/// <summary>Periodic, per-process workspace checkpoints and WinForms recovery.</summary>
internal static class WorkspaceRecovery
{
    private sealed record Pending(BioImage Image, WorkspaceImage Record,
        AnnotationArchive.Document Annotations, BioImage? Pixels, string? CopySource);

    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BioImager", "Workspace");
    private static readonly SemaphoreSlim Writes = new(1, 1);
    private static WorkspaceStore? store;
    private static System.Windows.Forms.Timer? timer;
    private static bool initialized, restoring, closing, offered, reportedFailure;

    internal static void Initialize(TabsView owner)
    {
        if (initialized) return;
        initialized = true;
        try
        {
            store = new WorkspaceStore(Root);
            timer = new System.Windows.Forms.Timer { Interval = 60_000 };
            timer.Tick += async (_, _) => await CheckpointAsync(owner);
            timer.Start();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => store?.Dispose();
        }
        catch (Exception error) { ShowError(owner, error); }
    }

    internal static async Task OfferRestoreAtStartupAsync(TabsView owner)
    {
        if (offered) return;
        offered = true;
        await OfferRestoreAsync(owner, false);
    }

    internal static async Task<bool> CheckpointAsync(TabsView owner, bool cleanExit = false, bool reportErrors = true,
        IReadOnlySet<BioImage>? excluded = null)
    {
        if (store == null || restoring || (closing && !cleanExit)) return false;
        await Writes.WaitAsync();
        var pending = new List<Pending>();
        try
        {
            if (closing && !cleanExit) return false;
            if (cleanExit) App.tools?.FinishAnnotationGesture();
            string? active = null;
            int group = 0;
            foreach (var tabs in Application.OpenForms.OfType<TabsView>())
            {
                foreach (var (viewer, selectedTab) in tabs.WorkspaceViewers())
                {
                    for (int index = 0; index < viewer.Images.Count; index++)
                    {
                        var image = viewer.Images[index];
                        if (image == null) continue;
                        if (tabs.IsSharedOpenedFile(viewer, image)) continue;
                        if (excluded?.Contains(image) == true) continue;
                        if (AnnotationHistory.For(image).IsBusy) return false;
                        string source = image.SourceFile;
                        if (!AnnotationArchive.IsRemote(source) && !string.IsNullOrWhiteSpace(source))
                            source = Path.GetFullPath(source);
                        string id = Guid.NewGuid().ToString("N");
                        bool pyramid = image.isPyramidal;
                        string? pixelFile = pyramid ? null : $"pixels-{id}.ome.tif";
                        string? copySource = null;
                        if (pyramid && Exists(source) && source.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
                        {
                            pixelFile = $"pixels-{id}" + (Directory.Exists(source) ? ".zarr" : Path.GetExtension(source));
                            copySource = source;
                        }
                        if (pyramid && !Exists(source) && !AnnotationArchive.IsRemote(source))
                            throw new FileNotFoundException("A pyramidal image has no recoverable source.", source);
                        var view = CaptureView(viewer, image);
                        var sourceStamp = AnnotationArchive.Source.Capture(image, source);
                        var record = new WorkspaceImage(id, sourceStamp, $"annotations-{id}.bgannotations", pixelFile,
                            false, false, view, group, index, viewer.SelectedIndex == index,
                            null, image.Filename, !Exists(source) && !AnnotationArchive.IsRemote(source));
                        pending.Add(new(image, record, AnnotationArchive.Capture(image, source),
                            pyramid ? null : CopyPixels(image), copySource));
                        if (ReferenceEquals(tabs, owner) && selectedTab && viewer.SelectedIndex == index) active = id;
                    }
                    group++;
                }
            }
            var session = new WorkspaceSession(1, DateTime.UtcNow, cleanExit,
                pending.Select(p => p.Record).ToArray(), active);
            await Task.Run(() =>
            {
                foreach (var item in pending)
                {
                    AnnotationArchive.Write(store.Resolve(item.Record.AnnotationFile!), item.Annotations);
                    if (item.Pixels != null) BioImage.SaveOME(item.Pixels, store.Resolve(item.Record.PixelFile!));
                    if (item.CopySource != null) WorkspaceStore.CopyDataset(item.CopySource, store.Resolve(item.Record.PixelFile!));
                }
                store.Write(session);
                store.Prune(session);
            });
            reportedFailure = false;
            return true;
        }
        catch (Exception error)
        {
            if (reportErrors && !reportedFailure)
            {
                reportedFailure = true;
                ShowError(owner, error);
            }
            return false;
        }
        finally
        {
            foreach (var item in pending) item.Pixels?.Dispose();
            Writes.Release();
        }
    }

    internal static async Task<bool> FinishAsync(TabsView owner, IReadOnlySet<BioImage>? excluded = null)
    {
        if (closing) return false;
        closing = true;
        timer?.Stop();
        bool saved = await CheckpointAsync(owner, cleanExit: true, excluded: excluded);
        if (!saved)
        {
            closing = false;
            timer?.Start();
            if (!reportedFailure)
                MessageBox.Show(owner, "The session could not be saved. Finish the current image operation and try closing again.",
                    "Workspace recovery", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else store?.Dispose();
        return saved;
    }

    internal static async Task OfferRestoreAsync(TabsView owner, bool showWhenUnavailable = true)
    {
        if (restoring || store == null) return;
        restoring = true;
        try
        {
            var candidates = new List<(string Path, WorkspaceSession Session)>();
            foreach (var path in WorkspaceStore.Candidates(Root))
            {
                try { candidates.Add((path, WorkspaceStore.Read(path))); }
                catch (Exception error) { Console.Error.WriteLine($"Unable to read session: {error.Message}"); }
            }
            var candidate = WorkspaceStore.SelectCandidate(candidates);
            if (candidate.Session == null || candidate.Session.Images.Length == 0)
            {
                if (showWhenUnavailable) MessageBox.Show(owner, "There is no previous session available to restore.",
                    "Restore session", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string prompt = candidate.Session.CleanExit ? "Restore the previous session" : "Recover the interrupted session";
            var response = MessageBox.Show(owner, $"{prompt} ({candidate.Session.Images.Length} images)?\n\n" +
                "Yes: restore    No: discard    Cancel: later", "Restore session",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
            if (response == DialogResult.Cancel) return;
            string directory = Path.GetDirectoryName(candidate.Path)!;
            using var lease = File.Open(Path.Combine(directory, ".lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            if (response == DialogResult.No)
            {
                File.Move(candidate.Path, candidate.Path + ".dismissed", overwrite: true);
                return;
            }
            var errors = new List<string>();
            var groups = new Dictionary<int, ImageView>();
            var selected = new Dictionary<int, (BioImage Image, WorkspaceView View)>();
            int? activeGroup = null;
            foreach (var item in candidate.Session.Images.OrderBy(i => i.Group).ThenBy(i => i.Index))
            {
                try
                {
                    string path = item.PixelFile == null ? item.Source.Path : WorkspaceStore.ResolveUnder(directory, item.PixelFile);
                    if (item.PixelFile == null) item.Source.ValidateFile();
                    BioImage image = await BioImage.OpenFileAsync(path, item.PixelFile == null ? item.Source.Series : 0,
                        tab: false, addToImages: false);
                    image.Filename = item.Name ?? image.Filename;
                    if (owner.HasTab(image))
                        image.Filename = $"{Path.GetFileNameWithoutExtension(image.Filename)}-restored-{item.Id[..6]}{Path.GetExtension(image.Filename)}";
                    if (groups.TryGetValue(item.Group, out var groupViewer))
                        groupViewer.AddImage(image);
                    else
                    {
                        owner.AddTab(image);
                        groupViewer = owner.Viewer;
                        groups.Add(item.Group, groupViewer);
                    }
                    Images.AddImage(image);
                    string? annotation = item.AnnotationFile == null ? item.SavedAnnotations :
                        WorkspaceStore.ResolveUnder(directory, item.AnnotationFile);
                    if (annotation != null)
                    {
                        AnnotationArchive.Read(annotation).Apply(image);
                        ImageView.RefreshAnnotationHistory(image);
                    }
                    WorkspaceViewSettings.Apply(image, item.View);
                    if (item.Selected) selected[item.Group] = (image, item.View);
                    if (item.Id == candidate.Session.ActiveImage) activeGroup = item.Group;
                }
                catch (Exception error) { errors.Add($"{item.Source.Path}: {error.Message}"); }
            }
            foreach (var (group, state) in selected)
                if (groups.TryGetValue(group, out var viewer)) RestoreView(viewer, state.Image, state.View);
            if (activeGroup.HasValue && groups.TryGetValue(activeGroup.Value, out var active))
                owner.SelectWorkspaceViewer(active);
            if (errors.Count == 0)
            {
                restoring = false;
                bool checkpointed = await CheckpointAsync(owner);
                restoring = true;
                if (checkpointed)
                    File.Move(candidate.Path, candidate.Path + ".restored", overwrite: true);
            }
            else
                ShowError(owner, new IOException("Some images could not be restored. Their recovery files were kept.\n\n" +
                    string.Join("\n", errors)));
        }
        catch (Exception error) { ShowError(owner, error); }
        finally { restoring = false; }
    }

    private static WorkspaceView CaptureView(ImageView viewer, BioImage image)
    {
        var origin = viewer.Origin;
        var pyramid = image.PyramidalOrigin;
        var scale = viewer.Scale;
        return new(image.Coordinate.Z, image.Coordinate.C, image.Coordinate.T,
            FiniteOr(origin.X, 0), FiniteOr(origin.Y, 0),
            PositiveFiniteOr(scale.Width, 1), PositiveFiniteOr(scale.Height, 1),
            FiniteOr(pyramid.X, 0), FiniteOr(pyramid.Y, 0),
            PositiveFiniteOr(image.Resolution, 1),
            (int)viewer.Mode, false, true, true, true, (int[])image.rgbChannels.Clone(),
            image.Channels.Select(WorkspaceViewSettings.CaptureChannel).ToArray());
    }

    private static double FiniteOr(double value, double fallback) =>
        double.IsFinite(value) ? value : fallback;

    private static double PositiveFiniteOr(double value, double fallback) =>
        double.IsFinite(value) && value > 0 ? value : fallback;

    private static void RestoreView(ImageView viewer, BioImage image, WorkspaceView view)
    {
        int index = viewer.Images.FindIndex(i => ReferenceEquals(i, image));
        if (index < 0) return;
        viewer.SelectedIndex = index;
        viewer.SetCoordinate(view.Z, view.C, view.T);
        if (Enum.IsDefined(typeof(ImageView.ViewMode), view.Mode)) viewer.Mode = (ImageView.ViewMode)view.Mode;
        if (double.IsFinite(view.Resolution) && view.Resolution > 0) viewer.Resolution = view.Resolution;
        if (double.IsFinite(view.PyramidX) && double.IsFinite(view.PyramidY))
            image.PyramidalOrigin = new PointD(view.PyramidX, view.PyramidY);
        if (double.IsFinite(view.ScaleX) && double.IsFinite(view.ScaleY) && view.ScaleX != 0 && view.ScaleY != 0)
            viewer.Scale = new AForge.SizeF((float)view.ScaleX, (float)view.ScaleY);
        if (double.IsFinite(view.OriginX) && double.IsFinite(view.OriginY))
            viewer.Origin = new PointD(view.OriginX, view.OriginY);
        viewer.UpdateView();
    }

    private static BioImage CopyPixels(BioImage image)
    {
        var copy = new BioImage($"recovery-{Guid.NewGuid():N}.ome.tif");
        try
        {
            foreach (var buffer in image.Buffers) copy.Buffers.Add(buffer.Copy());
            copy.Channels = image.Channels.Select(c => { var clone = c.Copy(); clone.range = c.range.ToArray(); return clone; }).ToList();
            copy.Resolutions = image.Resolutions.Select(r => r.Copy()).ToList();
            copy.UpdateCoords(image.SizeZ, image.SizeC, image.SizeT);
            copy.Coords = (int[,,])image.Coords.Clone();
            copy.StackOrder = image.StackOrder;
            copy.Volume = image.Volume;
            copy.littleEndian = image.littleEndian;
            copy.frameInterval = image.frameInterval;
            copy.Coordinate = image.Coordinate;
            copy.rgbChannels = (int[])image.rgbChannels.Clone();
            return copy;
        }
        catch { copy.Dispose(); throw; }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static void ShowError(IWin32Window owner, Exception error)
    {
        Console.Error.WriteLine($"Workspace recovery failed: {error}");
        MessageBox.Show(owner, error.Message, "Workspace recovery", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
