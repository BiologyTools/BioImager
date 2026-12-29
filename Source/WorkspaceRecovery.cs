#nullable enable

using AForge;
using BioLib;
using BitMiracle.LibTiff.Classic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DrawingImageFormat = System.Drawing.Imaging.ImageFormat;
using DrawingImageLockMode = System.Drawing.Imaging.ImageLockMode;
using DrawingPixelFormat = System.Drawing.Imaging.PixelFormat;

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
                        var stage = viewer.CaptureWorkspaceZarrStage(image);
                        string? storedPath = DocumentChanges.PixelsDirty(image) ? null : stage?.StoredImagePath;
                        string source = storedPath ?? image.SourceFile;
                        if (stage != null && storedPath == null)
                            stage = stage with { StoredImagePath = null };
                        if (!AnnotationArchive.IsRemote(source) && !string.IsNullOrWhiteSpace(source))
                            source = Path.GetFullPath(source);
                        string id = Guid.NewGuid().ToString("N");
                        bool associatedRaster = IsAssociatedRaster(image);
                        bool pyramid = image.isPyramidal && !associatedRaster;
                        string? pixelFile = storedPath != null || pyramid ? null : $"pixels-{id}" +
                            (associatedRaster ? ".png" : ".ome.tif");
                        string? copySource = null;
                        if (storedPath == null && pyramid && Exists(source) && source.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase))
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
                            null, image.Filename, !Exists(source) && !AnnotationArchive.IsRemote(source), stage);
                        pending.Add(new(image, record, AnnotationArchive.Capture(image, source),
                            storedPath != null || pyramid ? null : CopyPixels(image), copySource));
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
                    if (item.Pixels != null)
                    {
                        string pixelPath = store.Resolve(item.Record.PixelFile!);
                        if (item.Record.PixelFile!.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                            SaveAssociatedPng(item.Pixels, pixelPath);
                        else
                            BioImage.SaveOME(item.Pixels, pixelPath);
                    }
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
            var errors = await RestoreSessionImagesAsync(owner, candidate.Session, directory);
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

    internal static async Task<List<string>> RestoreSessionImagesAsync(TabsView owner, WorkspaceSession session, string directory)
    {
        var errors = new List<string>();
        var selected = new List<(ImageView Viewer, BioImage Image, WorkspaceView View)>();
        var savedAssociatedSources = session.Images.Where(item => item.PixelFile != null && IsAssociatedRaster(item))
            .Select(item => item.Source.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ImageView? active = null;
        foreach (var group in session.Images.OrderBy(item => item.Group).ThenBy(item => item.Index).GroupBy(item => item.Group))
        {
            if (group.First().ZarrStage is { } stage)
            {
                try
                {
                    var entries = group.ToArray();
                    var (viewer, images) = await RestoreZarrStageGroupAsync(owner, directory, entries, stage.StorePath);
                    int index = Array.FindIndex(entries, item => item.Selected);
                    if (index >= 0) selected.Add((viewer, images[index], entries[index].View));
                    if (entries.Any(item => item.Id == session.ActiveImage)) active = viewer;
                }
                catch (Exception error) { errors.Add($"{stage.StorePath}: {error.Message}"); }
                continue;
            }

            ImageView? groupViewer = null;
            foreach (var item in group)
            {
                try
                {
                    BioImage image = await OpenCheckpointImageAsync(owner, directory, item);
                    if (owner.HasTab(image))
                        image.Filename = $"{Path.GetFileNameWithoutExtension(image.Filename)}-restored-{item.Id[..6]}{Path.GetExtension(image.Filename)}";
                    if (groupViewer != null)
                        groupViewer.AddImage(image);
                    else
                    {
                        owner.AddTab(image, includeAssociatedImages: !savedAssociatedSources.Contains(item.Source.Path),
                            includeInStageViewer: !IsAssociatedRaster(item));
                        groupViewer = owner.Viewer;
                    }
                    Images.AddImage(image);
                    ApplyCheckpoint(image, directory, item);
                    if (item.Selected) selected.Add((groupViewer, image, item.View));
                    if (item.Id == session.ActiveImage) active = groupViewer;
                }
                catch (Exception error) { errors.Add($"{item.Source.Path}: {error.Message}"); }
            }
        }
        foreach (var (viewer, image, view) in selected)
            RestoreView(viewer, image, view);
        if (active != null)
            owner.SelectWorkspaceViewer(active);
        return errors;
    }

    private static async Task<(ImageView Viewer, BioImage[] Images)> RestoreZarrStageGroupAsync(TabsView owner,
        string directory, WorkspaceImage[] entries, string storePath)
    {
        var collection = await TabsView.GetLocalZarrCollectionAsync(storePath);
        if (collection?.Layout is not { } publishedLayout)
            throw new InvalidDataException("The original OME-Zarr stage store is unavailable.");
        var publishedPaths = collection.Value.Paths;
        var published = publishedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (entries.Any(entry => entry.ZarrStage == null ||
                !string.Equals(entry.ZarrStage.StorePath, storePath, StringComparison.OrdinalIgnoreCase) ||
                entry.ZarrStage.StoredImagePath is { } path && !published.Contains(path)))
            throw new InvalidDataException("The saved stage tab does not match the OME-Zarr store.");

        var committedCaptures = publishedLayout.GetCaptureIndices();
        var layers = new ZarrStageLayer[entries.Length];
        var paths = new string?[entries.Length];
        var images = new List<BioImage>(entries.Length);
        var pending = new HashSet<BioImage>();
        try
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var item = entries[i];
                var stage = item.ZarrStage!;
                paths[i] = stage.StoredImagePath;
                layers[i] = stage.Placement;
                bool stillPending = stage.PendingCapture;
                string? committedPath = null;
                if (stillPending)
                {
                    // Legacy checkpoints already have a stable entry ID to use on subsequent replays.
                    Guid id = stage.Placement.CaptureId ??
                        (Guid.TryParseExact(item.Id, "N", out Guid legacyId) ? legacyId : Guid.NewGuid());
                    if (committedCaptures.TryGetValue(id, out int index))
                    {
                        committedPath = paths[i] = publishedPaths[index];
                        layers[i] = publishedLayout.Layers[index];
                        stillPending = false;
                    }
                    else
                        layers[i] = stage.Placement with { CaptureId = id };
                }

                BioImage image = await OpenCheckpointImageAsync(owner, directory, item, committedPath);
                images.Add(image);
                ApplyCheckpoint(image, directory, item);
                if (stillPending)
                    pending.Add(image);
            }
            var layout = new ZarrStageLayout(1, layers);
            layout.Validate(entries.Length);
            var viewer = owner.AddZarrStageTab(storePath, images, layout, paths, pending);
            foreach (var image in images)
                Images.AddImage(image);
            return (viewer, images.ToArray());
        }
        catch
        {
            foreach (var image in images)
                image.Dispose();
            throw;
        }
    }

    private static async Task<BioImage> OpenCheckpointImageAsync(TabsView owner, string directory, WorkspaceImage item,
        string? committedPath = null)
    {
        if (committedPath != null)
        {
            var committed = await TabsView.OpenZarrImageAsync(committedPath);
            committed.Filename = item.Name ?? committed.Filename;
            return committed;
        }
        string path = item.PixelFile == null ? item.Source.Path : WorkspaceStore.ResolveUnder(directory, item.PixelFile);
        if (item.PixelFile == null) item.Source.ValidateFile();
        bool associated = IsAssociatedRaster(item);
        BioImage image = associated ? OpenAssociatedRaster(path, item.Source.Path)
            : item.ZarrStage != null && Directory.Exists(path) ? await TabsView.OpenZarrImageAsync(path)
            : await BioImage.OpenFileAsync(path, item.PixelFile == null ? item.Source.Series : 0, tab: false, addToImages: false);
        if (image == null)
            throw new InvalidDataException("The checkpoint file did not contain a readable image.");
        if (associated && item.PixelFile?.EndsWith(".png", StringComparison.OrdinalIgnoreCase) == true && IsNearlyBlank(image.Buffers[0]))
        {
            BioImage? fromSlide = RestoreAssociatedFromSlide(owner, item);
            if (fromSlide != null && !IsNearlyBlank(fromSlide.Buffers[0]))
            {
                image.Dispose();
                image = fromSlide;
            }
            else
                fromSlide?.Dispose();
        }
        image.Filename = item.Name ?? image.Filename;
        return image;
    }

    private static void ApplyCheckpoint(BioImage image, string directory, WorkspaceImage item)
    {
        string? annotation = item.AnnotationFile == null ? item.SavedAnnotations : WorkspaceStore.ResolveUnder(directory, item.AnnotationFile);
        if (annotation != null)
        {
            var archive = AnnotationArchive.Read(annotation);
            // Older OME-TIFF checkpoints can report preview dimensions. An empty archive has no coordinates to validate.
            if (archive.Annotations.Length > 0 || archive.Source.Width == image.SizeX && archive.Source.Height == image.SizeY)
            {
                archive.Apply(image);
                ImageView.RefreshAnnotationHistory(image);
            }
        }
        WorkspaceViewSettings.Apply(image, item.View);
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
        if (viewer.StageCanvasMode)
        {
            viewer.UpdateView();
            return;
        }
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

    private static bool IsAssociatedRaster(BioImage image) =>
        !image.isPyramidal && image.Buffers.Count == 1 &&
        image.SizeZ == 1 && image.SizeC == 1 && image.SizeT == 1 &&
        image.Buffers[0].PixelFormat == AForge.PixelFormat.Format32bppArgb &&
        image.Filename.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
        !image.SourceFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    private static bool IsAssociatedRaster(WorkspaceImage item) =>
        item.Name?.EndsWith(".png", StringComparison.OrdinalIgnoreCase) == true &&
        (item.PixelFile != null &&
            !item.Source.Path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
         item.PixelFile == null &&
            item.Source.Path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) &&
            Path.GetFullPath(item.Source.Path).StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase));

    private static void SaveAssociatedPng(BioImage image, string path)
    {
        using var bitmap = ToSystemBitmap(image.Buffers[0]);
        bitmap.Save(path, DrawingImageFormat.Png);
    }

    private static BioImage OpenAssociatedRaster(string path, string source)
    {
        int width, height;
        byte[] pixels;
        if (path.EndsWith(".tif", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase))
            (width, height, pixels) = ReadAssociatedTiff(path);
        else
        {
            using var bitmap = new System.Drawing.Bitmap(path);
            width = bitmap.Width;
            height = bitmap.Height;
            pixels = new byte[checked(width * height * 4)];
            var region = new System.Drawing.Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(region, DrawingImageLockMode.ReadOnly, DrawingPixelFormat.Format32bppArgb);
            try
            {
                for (int row = 0; row < height; row++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), pixels, row * width * 4, width * 4);
            }
            finally { bitmap.UnlockBits(data); }
        }

        var image = new BioImage(source + "::associated");
        image.file = source;
        image.Resolutions.Add(new Resolution(width, height,
            AForge.PixelFormat.Format32bppArgb, 1, 1, 1, 0, 0, 0));
        image.Buffers.Add(new AForge.Bitmap("", width, height,
            AForge.PixelFormat.Format32bppArgb, pixels, new ZCT(), 0, null!,
            littleEndian: true, interleaved: true));
        image.Channels.Add(new Channel(0, 8, 4));
        image.UpdateCoords(1, 1, 1);
        image.Volume = new VolumeD(new Point3D(0, 0, 0), new Point3D(width, height, 1));
        image.Coordinate = new ZCT(0, 0, 0);
        return image;
    }

    private static (int Width, int Height, byte[] Pixels) ReadAssociatedTiff(string path)
    {
        using var tiff = Tiff.Open(path, "r") ?? throw new IOException("Could not open the associated image TIFF.");
        int width = tiff.GetField(TiffTag.IMAGEWIDTH)![0].ToInt();
        int height = tiff.GetField(TiffTag.IMAGELENGTH)![0].ToInt();
        int samples = tiff.GetField(TiffTag.SAMPLESPERPIXEL)![0].ToInt();
        int bits = tiff.GetField(TiffTag.BITSPERSAMPLE)![0].ToInt();
        if (width <= 0 || height <= 0 || samples != 4 || bits != 8 ||
            tiff.ScanlineSize() < (long)width * 4)
            throw new InvalidDataException("The associated image TIFF does not contain 8-bit four-sample pixels.");
        var pixels = new byte[checked(width * height * 4)];
        var scanline = new byte[tiff.ScanlineSize()];
        for (int row = 0; row < height; row++)
        {
            if (!tiff.ReadScanline(scanline, row))
                throw new IOException($"Could not read associated image row {row}.");
            Buffer.BlockCopy(scanline, 0, pixels, row * width * 4, width * 4);
        }
        return (width, height, pixels);
    }

    private static bool IsNearlyBlank(AForge.Bitmap bitmap)
    {
        byte[] pixels = bitmap.Bytes;
        int samples = Math.Min(bitmap.Width * bitmap.Height, pixels.Length / 4);
        int nonBlack = 0;
        for (int i = 0; i < samples * 4; i += 4)
            if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0 && ++nonBlack > samples / 1000)
                return false;
        return true;
    }

    private static BioImage? RestoreAssociatedFromSlide(TabsView owner, WorkspaceImage item)
    {
        foreach (var (viewer, _) in owner.WorkspaceViewers())
            foreach (BioImage slide in viewer.Images)
            {
                if (!string.Equals(slide.SourceFile, item.Source.Path, StringComparison.OrdinalIgnoreCase) ||
                    slide.OpenSlideBase?.SlideImage == null)
                    continue;
                foreach (var entry in slide.OpenSlideBase.SlideImage.GetAssociatedImages())
                    if (!string.IsNullOrWhiteSpace(entry.Key) &&
                        item.Name?.Contains("-" + entry.Key, StringComparison.OrdinalIgnoreCase) == true)
                        return TabsView.CreateAssociatedImageTab(slide, entry.Key, entry.Value);
            }
        return null;
    }

    private static System.Drawing.Bitmap ToSystemBitmap(AForge.Bitmap source)
    {
        var bitmap = new System.Drawing.Bitmap(source.Width, source.Height, DrawingPixelFormat.Format32bppArgb);
        var region = new System.Drawing.Rectangle(0, 0, source.Width, source.Height);
        var data = bitmap.LockBits(region, DrawingImageLockMode.WriteOnly, DrawingPixelFormat.Format32bppArgb);
        try
        {
            byte[] pixels = source.Bytes;
            if (pixels.Length < (long)source.Width * source.Height * 4)
                throw new InvalidDataException("The associated image has incomplete pixels.");
            for (int row = 0; row < source.Height; row++)
                Marshal.Copy(pixels, row * source.Width * 4,
                    IntPtr.Add(data.Scan0, row * data.Stride), source.Width * 4);
        }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    private static void ShowError(IWin32Window owner, Exception error)
    {
        Console.Error.WriteLine($"Workspace recovery failed: {error}");
        MessageBox.Show(owner, error.Message, "Workspace recovery", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }
}
