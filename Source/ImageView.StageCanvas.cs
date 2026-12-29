using AForge;
using BioLib;
using BruTile;
using OpenSlideGTK;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using BitmapData = System.Drawing.Imaging.BitmapData;
using ImageLockMode = System.Drawing.Imaging.ImageLockMode;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

namespace BioImager
{
    public partial class ImageView
    {
        private bool stageCanvasMode;
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public bool StageCanvasMode
        {
            get => stageCanvasMode;
            set
            {
                if (stageCanvasMode == value) return;
                stageCanvasMode = value;
                if (value)
                {
                    InitializeLiveCameraPreview();
                    stageViewTimer ??= CreateStageViewTimer();
                    stageViewTimer.Start();
                    fitAllStageImagesMenu ??= new ToolStripMenuItem("Fit All Images", null,
                        (_, _) => FitAllStageImages());
                    if (!contextMenuStrip.Items.Contains(fitAllStageImagesMenu))
                        contextMenuStrip.Items.Insert(contextMenuStrip.Items.IndexOf(goToImageToolStripMenuItem),
                            fitAllStageImagesMenu);
                }
                else
                {
                    stageViewTimer?.Stop();
                    stageDisplayedLevel = null;
                    if (liveCameraPreviewMenu != null)
                        liveCameraPreviewMenu.Available = false;
                    ClearLiveCameraPreview();
                    ClearCapturedCameraPreview();
                }
                if (fitAllStageImagesMenu != null)
                    fitAllStageImagesMenu.Visible = value;
                viewpanel?.Invalidate();
            }
        }

        private PointD stageCenter = new(0, 0);
        private double stageUnitsPerPixel = 1;
        private bool stageViewportInitialized;
        private System.Windows.Forms.Timer? stageViewTimer;
        private ToolStripMenuItem? fitAllStageImagesMenu;
        private RectangleD? drawnStageView;
        private BioImage? stageOverlayImage;
        private (BioImage Image, int Level)? stageDisplayedLevel;
        private readonly Dictionary<BioImage, Drawing.Bitmap> stageRasters = new();
        private readonly HashSet<BioImage> capturedStageImages = new();
        private readonly Dictionary<BioImage, Drawing.Bitmap> stageRasterPreviews = new();
        private readonly Dictionary<BioImage, StageCziRenderKey> stageCziRasterContents = new();
        private readonly Dictionary<BioImage, StageCziRenderKey> pendingStageCziRasters = new();
        private readonly HashSet<BioImage> failedStageCziRasters = new();
        private readonly SemaphoreSlim stageCziReads = new(2, 2);
        private int stageCziGeneration;
        private readonly Dictionary<BioImage, PointD?> stagePlaneOrigins = new();
        private readonly Dictionary<StageTileKey, StageTile> stageTiles = new();
        private readonly Dictionary<BioImage, StageTileKey[]> presentedStageTiles = new();
        private readonly HashSet<StageTileKey> visibleStageTiles = new();
        private readonly HashSet<StageTileKey> pendingStageTiles = new();
        private readonly SemaphoreSlim stageTileFetches = new(6, 6);
        private readonly SemaphoreSlim stageOverviewFetches = new(1, 1);
        private int stageTileGeneration;
        private int stageRasterVersion;
        private BioImage? stageReferenceSlide;
        private ITileSchema? nativeStageReferenceSchema;
        private readonly Dictionary<BioImage, ZarrStageLayer> restoredStageLayers = new();
        private readonly Dictionary<BioImage, string> storedZarrImagePaths = new();
        private readonly Dictionary<BioImage, Guid> zarrCaptureIds = new();
        private readonly HashSet<BioImage> unsavedZarrCaptures = new();
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal string? StageZarrStorePath { get; set; }
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        internal bool SavingZarrCaptures { get; set; }
        internal (BioImage Image, RectangleD Bounds)? SavedStageBackground { get; private set; }
        internal bool HasUnsavedZarrCaptures => unsavedZarrCaptures.Count > 0;
        private const int MaxStageTiles = 256;
        private const int MaxStageOverviewTiles = 16;
        private const long MaxWholeCziPixels = 8_000_000;

        private System.Windows.Forms.Timer CreateStageViewTimer()
        {
            var timer = new System.Windows.Forms.Timer(components) { Interval = 200 };
            timer.Tick += (_, _) =>
            {
                if (!Visible || !viewpanel.IsHandleCreated) return;
                UpdateStageReferenceSlide();
                UpdateCapturedCameraPreview();
                if (!ShowStage)
                {
                    UpdateLiveCameraPreview(default);
                    return;
                }
                try
                {
                    RectangleD current = Microscope.GetViewRectangle(false);
                    UpdateLiveCameraPreview(current);
                    if (ValidStageView(current) &&
                        (drawnStageView is not { } previous ||
                         previous.X != current.X || previous.Y != current.Y ||
                         previous.W != current.W || previous.H != current.H))
                        viewpanel.Invalidate();
                }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not update stage outline: {error.Message}");
                }
            };
            return timer;
        }

        private static bool ValidStageView(RectangleD rectangle) =>
            double.IsFinite(rectangle.X) && double.IsFinite(rectangle.Y) &&
            double.IsFinite(rectangle.W) && double.IsFinite(rectangle.H) &&
            rectangle.W > 0 && rectangle.H > 0;

        private readonly record struct StageTileKey(BioImage Image, int Level, int Col, int Row,
            int Z, int C, int T, ViewMode Mode, int Channels);

        private readonly record struct StageTile(Drawing.Bitmap Bitmap, Extent Extent);

        private readonly record struct StageCziRenderKey(int Z, int C, int T, ViewMode Mode,
            int RedMin, int RedMax, int GreenMin, int GreenMax, int BlueMin, int BlueMax,
            int RgbRed, int RgbGreen, int RgbBlue, bool RedEnabled, bool GreenEnabled, bool BlueEnabled);

        private void UpdateStageReferenceSlide()
        {
            BioImage? source = ShowStage && StageZarrStorePath == null ? Microscope.LiveSimulatedSlide : null;
            if (ReferenceEquals(stageReferenceSlide, source))
                return;

            stageReferenceSlide = source;
            nativeStageReferenceSchema = source is { openSlideImage: not null, OpenSlideBase: null, SlideBase: null }
                ? Microscope.GetSimulatedSlideSchema(source) : null;
            RemoveUnusedStageTiles();
            if (source != null && Images.Count == 0 && ViewWidth > 1 && ViewHeight > 1)
                FitStageViewport(StageBounds(source));
            viewpanel.Invalidate();
        }

        private static bool IsSameStageSource(BioImage image, BioImage source) => ReferenceEquals(image, source) ||
            (image.series == source.series && string.Equals(image.SourceFile.Replace('\\', '/'),
                source.SourceFile.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));

        private bool IsStageReferenceSlide(BioImage image) => stageReferenceSlide is { } source && IsSameStageSource(image, source);

        private bool IsStageBackground(BioImage image) => restoredStageLayers.TryGetValue(image, out var saved)
            ? saved.Background : IsStageReferenceSlide(image) || (!capturedStageImages.Contains(image) &&
                (image.OpenSlideBase != null || (image.SlideBase != null && image.Resolutions.Count > 1)));

        private BioImage? StandaloneStageReference => stageReferenceSlide is { } source &&
            !Images.Any(image => IsSameStageSource(image, source) &&
                (image.OpenSlideBase != null || image.SlideBase != null)) ? source : null;

        private bool IsStageTileSource(BioImage image) => Images.Contains(image) || ReferenceEquals(image, stageReferenceSlide);

        private RectangleD StageBounds(BioImage image)
        {
            if (restoredStageLayers.TryGetValue(image, out var saved))
                return saved.Bounds;
            if (stageReferenceSlide is { Resolutions.Count: > 0 } source && IsSameStageSource(image, source))
            {
                PointD size = SimulatedSlideCamera.SlideSize(source);
                return new RectangleD(0, 0, size.X, size.Y);
            }

            double width = image.Volume.Width;
            double height = image.Volume.Height;
            if (!double.IsFinite(width) || width <= 0)
                width = image.SizeX * image.PhysicalSizeX;
            if (!double.IsFinite(height) || height <= 0)
                height = image.SizeY * image.PhysicalSizeY;
            if (!double.IsFinite(width) || width <= 0) width = image.SizeX;
            if (!double.IsFinite(height) || height <= 0) height = image.SizeY;
            PointD origin = StageOrigin(image);
            return new RectangleD(origin.X, origin.Y, width, height);
        }

        private PointD StageOrigin(BioImage image)
        {
            if (restoredStageLayers.TryGetValue(image, out var saved))
                return new PointD(saved.X, saved.Y);
            if (IsStageReferenceSlide(image))
                return new PointD(0, 0);

            var volume = image.Volume.Location;
            if (image.isPyramidal || volume.X != 0 || volume.Y != 0)
                return new PointD(volume.X, volume.Y);

            // Bio-Formats can provide a CZI plane position without a StageLabel.
            // BioLib then leaves Volume.Location at (0, 0), while the planes retain
            // their physical stage positions in micrometers.
            ZCT coordinate = image.Coordinate;
            int index = image.GetFrameIndex(coordinate.Z, coordinate.C, coordinate.T);
            if ((uint)index < (uint)image.Buffers.Count && image.Buffers[index]?.Plane is { } current &&
                HasStagePosition(current.Location.X, current.Location.Y))
                return new PointD(current.Location.X, current.Location.Y);

            if (!stagePlaneOrigins.TryGetValue(image, out PointD? cached))
            {
                cached = null;
                foreach (var buffer in image.Buffers)
                {
                    var plane = buffer?.Plane;
                    if (plane != null && HasStagePosition(plane.Location.X, plane.Location.Y))
                    {
                        cached = new PointD(plane.Location.X, plane.Location.Y);
                        break;
                    }
                }
                stagePlaneOrigins[image] = cached;
            }
            return cached ?? new PointD(volume.X, volume.Y);
        }

        private static bool HasStagePosition(double x, double y) =>
            double.IsFinite(x) && double.IsFinite(y) && (x != 0 || y != 0);

        internal void MarkCapturedStageImage(BioImage image) => capturedStageImages.Add(image);

        private bool HasKnownStagePosition(BioImage image)
        {
            if (restoredStageLayers.TryGetValue(image, out var saved))
                return saved.Positioned;
            PointD origin = StageOrigin(image);
            return double.IsFinite(origin.X) && double.IsFinite(origin.Y) &&
                (capturedStageImages.Contains(image) || HasStagePosition(origin.X, origin.Y));
        }

        internal (BioImage[] Images, ZarrStageLayout Layout) CaptureZarrStageLayout()
        {
            UpdateStageReferenceSlide();
            IEnumerable<BioImage> images = Images;
            if (StandaloneStageReference is { } reference)
                images = images.Prepend(reference);
            var ordered = images.OrderBy(image => IsStageBackground(image) ? 0 : 1).ToArray();
            var layers = ordered.Select(GetZarrStageLayer).ToArray();
            return (ordered, new ZarrStageLayout(1, layers));
        }

        private ZarrStageLayer GetZarrStageLayer(BioImage image)
        {
            RectangleD bounds = StageBounds(image);
            Guid? captureId = zarrCaptureIds.TryGetValue(image, out Guid id) ? id : null;
            return new ZarrStageLayer(IsStageBackground(image), HasKnownStagePosition(image),
                bounds.X, bounds.Y, bounds.W, bounds.H, captureId);
        }

        internal WorkspaceZarrStageImage? CaptureWorkspaceZarrStage(BioImage image) => StageZarrStorePath is { } path
            ? new(path, GetZarrStageLayer(image), storedZarrImagePaths.GetValueOrDefault(image), unsavedZarrCaptures.Contains(image))
            : null;

        internal void RestoreZarrStageLayout(IReadOnlyList<BioImage> images, ZarrStageLayout layout,
            IReadOnlyList<string?> storedPaths, IReadOnlySet<BioImage>? pendingCaptures = null)
        {
            StageCanvasMode = true;
            Images.AddRange(images);
            for (int i = 0; i < images.Count; i++)
            {
                restoredStageLayers.Add(images[i], layout.Layers[i]);
                if (storedPaths[i] is { } path)
                    storedZarrImagePaths.Add(images[i], path);
                if (layout.Layers[i].CaptureId is { } captureId)
                    zarrCaptureIds.Add(images[i], captureId);
            }
            if (pendingCaptures != null)
                unsavedZarrCaptures.UnionWith(pendingCaptures);
            Layers.AddRange(images.Select(LayerResolution).Distinct().Select(resolution => new Layer(resolution)));
            int background = Array.FindIndex(layout.Layers, layer => layer.Background);
            if (background >= 0)
                SavedStageBackground = (images[background], layout.Layers[background].Bounds);
            SelectedIndex = Math.Max(0, background);
            Images[SelectedIndex].selected = true;
            UpdateImages();
        }

        internal void AddZarrStageCapture(BioImage image)
        {
            MarkCapturedStageImage(image);
            if (Images.Contains(image))
                return;
            zarrCaptureIds.Add(image, Guid.NewGuid());
            unsavedZarrCaptures.Add(image);
            AddImage(image);
            (FindForm() as TabsView)?.UpdateZarrStageTabTitle(this);
        }

        internal (BioImage Image, ZarrStageLayer Layer)[] GetUnsavedZarrCaptures(IReadOnlySet<BioImage>? included = null) => Images
            .Where(image => unsavedZarrCaptures.Contains(image) && (included == null || included.Contains(image)))
            .Select(image => (image, GetZarrStageLayer(image) with { Background = false, Positioned = true })).ToArray();

        internal void MarkZarrCapturesSaved(IReadOnlyList<BioImage> images, IReadOnlyList<string> storedPaths)
        {
            for (int i = 0; i < images.Count; i++)
                if (Images.Contains(images[i]))
                    storedZarrImagePaths[images[i]] = storedPaths[i];
            unsavedZarrCaptures.ExceptWith(images);
            (FindForm() as TabsView)?.UpdateZarrStageTabTitle(this);
        }

        private void RemoveClosedZarrCaptures()
        {
            if (unsavedZarrCaptures.RemoveWhere(image => !Images.Contains(image)) > 0)
                (FindForm() as TabsView)?.UpdateZarrStageTabTitle(this);
        }

        private BioImage[] StageImagesForDisplay()
        {
            BioImage[] visible = Images.Where(IsLayerEnabled).ToArray();
            // Files without stage coordinates share the default (0, 0). Drawing all
            // of them there makes them overlap. A whole slide can deliberately use
            // the stage origin as its top-left corner.
            BioImage? selected = OverviewSelectedImage;
            bool showUnplacedSelection = selected != null && visible.Contains(selected) &&
                !IsStageBackground(selected) && !HasKnownStagePosition(selected);
            BioImage[] displayed = visible.Where(image => IsStageBackground(image) ||
                (showUnplacedSelection ? ReferenceEquals(image, selected) : HasKnownStagePosition(image)))
                .OrderBy(image => IsStageBackground(image) ? 0 : 1)
                .ThenBy(image => ReferenceEquals(image, selected) ? 1 : 0).ToArray();
            return displayed.Length > 0 ? displayed : visible.Take(1).ToArray();
        }

        private PointD StageToImageWorld(BioImage image, PointD stage)
        {
            if (image.isPyramidal) return StageToSchemaWorld(image, stage);
            PointD origin = StageOrigin(image);
            return new PointD(stage.X - origin.X + image.Volume.Location.X,
                stage.Y - origin.Y + image.Volume.Location.Y);
        }

        private PointD ImageToStageWorld(BioImage image, PointD point)
        {
            if (image.isPyramidal) return SchemaToStageWorld(image, point);
            PointD origin = StageOrigin(image);
            return new PointD(point.X + origin.X - image.Volume.Location.X,
                point.Y + origin.Y - image.Volume.Location.Y);
        }

        internal RectangleD GetSelectedRoiScanArea()
        {
            if (OverviewSelectedImage is not { } image ||
                image.Annotations.Where(annotation => annotation.Selected).Take(2).ToArray() is not [var roi])
                throw new InvalidOperationException("Select one ROI in the image viewer, then reopen Take Pyramidal Image.");

            RectangleD bounds = roi.BoundingBox;
            if (roi.type is ROI.Type.Point or ROI.Type.Label or ROI.Type.Line or ROI.Type.Polyline || !ValidStageView(bounds))
                throw new InvalidOperationException("Select an ROI with a positive width and height.");

            RectangleD stageBounds;
            if (Microscope.LiveSimulatedSlide is { Resolutions.Count: > 0 } slide && IsSameStageSource(image, slide))
            {
                // The simulated camera maps the source slide's first pixel to stage (0, 0).
                PointD size = SimulatedSlideCamera.SlideSize(slide);
                stageBounds = new RectangleD(0, 0, size.X, size.Y);
            }
            else
            {
                if (!HasKnownStagePosition(image))
                    throw new InvalidOperationException("The selected image has no known stage position. Select an ROI on a stage-positioned image or the simulated camera slide.");
                stageBounds = StageBounds(image);
            }

            RectangleD area;
            if (roi.CoordSpace == ROI.CoordinateSystem.pixel)
            {
                int level = image.isPyramidal ? roi.Resolution : 0;
                if ((uint)level >= (uint)image.Resolutions.Count || !ValidStageView(stageBounds))
                    throw new InvalidOperationException("The selected ROI has no valid image calibration.");
                var resolution = image.Resolutions[level];
                double pixelWidth = stageBounds.W / resolution.SizeX;
                double pixelHeight = stageBounds.H / resolution.SizeY;
                area = new RectangleD(stageBounds.X + bounds.X * pixelWidth,
                    stageBounds.Y + bounds.Y * pixelHeight, bounds.W * pixelWidth, bounds.H * pixelHeight);
            }
            else if (image.isPyramidal)
            {
                if ((image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema) is not { } schema || !ValidStageView(stageBounds))
                    throw new InvalidOperationException("The selected ROI has no valid slide calibration.");

                PointD origin = SchemaToStageWorld(image, new PointD(bounds.X, bounds.Y), stageBounds);
                area = new RectangleD(origin.X, origin.Y, bounds.W / schema.Extent.Width * stageBounds.W,
                    bounds.H / schema.Extent.Height * stageBounds.H);
            }
            else
            {
                PointD origin = ImageToStageWorld(image, new PointD(bounds.X, bounds.Y));
                area = new RectangleD(origin.X, origin.Y, bounds.W, bounds.H);
            }

            if (!ValidStageView(area))
                throw new InvalidOperationException("The selected ROI has no valid stage bounds.");
            return area;
        }

        private RectangleD StageViewport()
        {
            double width = ViewWidth * stageUnitsPerPixel;
            double height = ViewHeight * stageUnitsPerPixel;
            return new RectangleD(stageCenter.X - width / 2, stageCenter.Y - height / 2, width, height);
        }

        private PointD StageFromScreen(double x, double y)
        {
            RectangleD viewport = StageViewport();
            return new PointD(viewport.X + x * stageUnitsPerPixel,
                viewport.Y + y * stageUnitsPerPixel);
        }

        private PointD StageToScreen(double x, double y)
        {
            RectangleD viewport = StageViewport();
            return new PointD((x - viewport.X) / stageUnitsPerPixel,
                (y - viewport.Y) / stageUnitsPerPixel);
        }

        private PointD SchemaToStageWorld(BioImage image, PointD point, RectangleD? stageBounds = null)
        {
            ITileSchema? schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            if (schema == null) return point;
            RectangleD bounds = stageBounds ?? StageBounds(image);
            var extent = schema.Extent;
            return new PointD(bounds.X + (point.X - extent.MinX) / extent.Width * bounds.W,
                bounds.Y + (point.Y + extent.MaxY) / extent.Height * bounds.H);
        }

        private PointD StageToSchemaWorld(BioImage image, PointD point)
        {
            ITileSchema? schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            if (schema == null) return point;
            RectangleD bounds = StageBounds(image);
            var extent = schema.Extent;
            return new PointD(extent.MinX + (point.X - bounds.X) / bounds.W * extent.Width,
                -extent.MaxY + (point.Y - bounds.Y) / bounds.H * extent.Height);
        }

        private double StageSchemaResolution(BioImage image)
        {
            ITileSchema? schema = image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            if (schema == null) return image.Resolution;
            return stageUnitsPerPixel * schema.Extent.Width / StageBounds(image).W;
        }

        private Drawing.RectangleF StageScreenRect(RectangleD bounds, bool alignToPixels = false)
        {
            PointD topLeft = StageToScreen(bounds.X, bounds.Y);
            if (alignToPixels)
            {
                // Project both edges so neighboring fields round their shared edge the same way.
                PointD bottomRight = StageToScreen(bounds.X + bounds.W, bounds.Y + bounds.H);
                return Drawing.RectangleF.FromLTRB((float)Math.Round(topLeft.X), (float)Math.Round(topLeft.Y),
                    (float)Math.Round(bottomRight.X), (float)Math.Round(bottomRight.Y));
            }
            return new Drawing.RectangleF((float)topLeft.X, (float)topLeft.Y,
                (float)(bounds.W / stageUnitsPerPixel), (float)(bounds.H / stageUnitsPerPixel));
        }

        private void FitStageViewport(RectangleD bounds)
        {
            stageCenter = new PointD(bounds.X + bounds.W / 2, bounds.Y + bounds.H / 2);
            stageUnitsPerPixel = Math.Clamp(Math.Max(bounds.W / Math.Max(1, ViewWidth),
                bounds.H / Math.Max(1, ViewHeight)) * 1.1, 1e-9, 1e12);
            stageViewportInitialized = true;
        }

        private void InitializeEmptyStageViewport(RectangleD field)
        {
            if (!stageViewportInitialized && Images.Count == 0 && ViewWidth > 1 && ViewHeight > 1)
                FitStageViewport(field);
        }

        public void FitAllStageImages()
        {
            if (!StageCanvasMode)
                return;
            UpdateStageReferenceSlide();
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            IEnumerable<BioImage> displayed = StageImagesForDisplay();
            if (StandaloneStageReference is { } source)
                displayed = displayed.Prepend(source);
            foreach (BioImage image in displayed)
            {
                RectangleD bounds = StageBounds(image);
                minX = Math.Min(minX, bounds.X);
                minY = Math.Min(minY, bounds.Y);
                maxX = Math.Max(maxX, bounds.X + bounds.W);
                maxY = Math.Max(maxY, bounds.Y + bounds.H);
            }
            if (!double.IsFinite(minX) || !double.IsFinite(minY) ||
                !double.IsFinite(maxX) || !double.IsFinite(maxY))
                return;
            stageCenter = new PointD((minX + maxX) / 2, (minY + maxY) / 2);
            stageUnitsPerPixel = Math.Clamp(Math.Max((maxX - minX) / Math.Max(1, ViewWidth),
                (maxY - minY) / Math.Max(1, ViewHeight)) * 1.05, 1e-9, 1e12);
            stageViewportInitialized = true;
            UpdateView(false);
        }

        public void FitStageImagesForOpening()
        {
            FitAllStageImages();
        }

        private void FitStageImage(BioImage image)
        {
            RectangleD bounds = StageBounds(image);
            stageCenter = new PointD(bounds.X + bounds.W / 2, bounds.Y + bounds.H / 2);
            stageUnitsPerPixel = Math.Clamp(Math.Max(bounds.W / Math.Max(1, ViewWidth),
                bounds.H / Math.Max(1, ViewHeight)) * 1.05, 1e-9, 1e12);
            stageViewportInitialized = true;
            UpdateView(false);
        }

        public void PanStageCanvas(PointD delta)
        {
            if (!StageCanvasMode) return;
            stageCenter = new PointD(stageCenter.X - delta.X, stageCenter.Y - delta.Y);
            stageViewportInitialized = true;
            UpdateView(false);
        }

        private void ZoomStageCanvas(int x, int y, double factor)
        {
            PointD anchor = StageFromScreen(x, y);
            stageUnitsPerPixel = Math.Clamp(stageUnitsPerPixel / factor, 1e-9, 1e12);
            stageCenter = new PointD(anchor.X + (ViewWidth / 2.0 - x) * stageUnitsPerPixel,
                anchor.Y + (ViewHeight / 2.0 - y) * stageUnitsPerPixel);
            stageViewportInitialized = true;
            UpdateView(false);
        }

        private void UpdateStageImages()
        {
            UpdateRenderSurfaceMode();
            int version = ++stageRasterVersion;
            capturedStageImages.RemoveWhere(image => !Images.Contains(image));
            RemoveClosedZarrCaptures();
            if (SavedStageBackground is { } background && !Images.Contains(background.Image))
                SavedStageBackground = null;
            foreach (BioImage image in restoredStageLayers.Keys.Where(image => !Images.Contains(image)).ToArray())
                restoredStageLayers.Remove(image);
            foreach (BioImage image in storedZarrImagePaths.Keys.Where(image => !Images.Contains(image)).ToArray())
                storedZarrImagePaths.Remove(image);
            foreach (BioImage image in zarrCaptureIds.Keys.Where(image => !Images.Contains(image)).ToArray())
                zarrCaptureIds.Remove(image);
            foreach (BioImage image in stageRasters.Keys.ToArray())
            {
                bool keepCzi = Images.Contains(image) && CanRenderWholeCzi(image) &&
                    stageCziRasterContents.TryGetValue(image, out StageCziRenderKey content) &&
                    content == CziRenderKey(image);
                if (keepCzi) continue;
                stageRasters[image].Dispose();
                stageRasters.Remove(image);
                if (stageRasterPreviews.Remove(image, out Drawing.Bitmap? preview))
                    preview.Dispose();
                stageCziRasterContents.Remove(image);
            }
            foreach (BioImage image in pendingStageCziRasters.Keys.Where(image => !Images.Contains(image)).ToArray())
                pendingStageCziRasters.Remove(image);
            failedStageCziRasters.RemoveWhere(image => !Images.Contains(image));
            RemoveUnusedStageTiles();
            foreach (BioImage image in stagePlaneOrigins.Keys.Where(image => !Images.Contains(image)).ToArray())
                stagePlaneOrigins.Remove(image);
            foreach (BioImage image in Images)
            {
                if (!IsLayerEnabled(image)) continue;
                var coordinate = image.Coordinate;
                if (CanRenderWholeCzi(image))
                {
                    StageCziRenderKey key = CziRenderKey(image);
                    if (stageCziRasterContents.TryGetValue(image, out StageCziRenderKey loaded) && loaded == key)
                        continue;
                    if (pendingStageCziRasters.TryGetValue(image, out StageCziRenderKey pending) && pending == key)
                        continue;
                    failedStageCziRasters.Remove(image);
                    pendingStageCziRasters[image] = key;
                    _ = LoadStageCziRasterAsync(image, key, stageCziGeneration);
                    continue;
                }
                if (UsesSlideRenderer(image)) continue;
                if (image.IsZarrSource && image.levels?.Count > 0 &&
                    Mode is ViewMode.Filtered or ViewMode.RGBImage)
                    _ = LoadStageZarrRasterAsync(image, coordinate, version);
                else
                {
                    try
                    {
                        Drawing.Bitmap? raster = CreateStageRaster(image, coordinate);
                        if (raster != null) stageRasters[image] = raster;
                    }
                    catch (Exception error)
                    {
                        System.Diagnostics.Trace.WriteLine($"Could not render stage image {image.ID}: {error}");
                    }
                }
            }
            viewpanel.Invalidate();
        }

        private void RemoveUnusedStageTiles()
        {
            foreach (BioImage image in presentedStageTiles.Keys.Where(image => !IsStageTileSource(image)).ToArray())
                presentedStageTiles.Remove(image);
            foreach (StageTileKey key in stageTiles.Keys.Where(key => !IsStageTileSource(key.Image)).ToArray())
            {
                stageTiles[key].Bitmap.Dispose();
                stageTiles.Remove(key);
            }
        }

        private static bool CanRenderWholeCzi(BioImage image)
        {
            if (!UsesSlideRenderer(image) ||
                !string.Equals(System.IO.Path.GetExtension(image.SourceFile), ".czi",
                    StringComparison.OrdinalIgnoreCase) || image.Resolutions.Count == 0)
                return false;
            var baseLevel = image.Resolutions[0];
            return baseLevel.SizeX > 0 && baseLevel.SizeY > 0 &&
                (long)baseLevel.SizeX * baseLevel.SizeY <= MaxWholeCziPixels;
        }

        private StageCziRenderKey CziRenderKey(BioImage image)
        {
            ZCT coordinate = image.Coordinate;
            return new StageCziRenderKey(coordinate.Z, coordinate.C, coordinate.T, Mode,
                image.RChannel.RangeR.Min, image.RChannel.RangeR.Max,
                image.GChannel.RangeG.Min, image.GChannel.RangeG.Max,
                image.BChannel.RangeB.Min, image.BChannel.RangeB.Max,
                image.rgbChannels[0], image.rgbChannels[1], image.rgbChannels[2],
                rgbEnabled[0], rgbEnabled[1], rgbEnabled[2]);
        }

        private async Task LoadStageCziRasterAsync(BioImage image, StageCziRenderKey key, int generation)
        {
            await Task.Yield();
            bool entered = false;
            try
            {
                await stageCziReads.WaitAsync();
                entered = true;
                if (IsDisposed || generation != stageCziGeneration || !Images.Contains(image) ||
                    !pendingStageCziRasters.TryGetValue(image, out StageCziRenderKey requested) || requested != key)
                    return;

                ZCT coordinate = new(key.Z, key.C, key.T);
                int frame = image.GetFrameIndex(key.Z, key.C, key.T);
                int width = image.Resolutions[0].SizeX;
                int height = image.Resolutions[0].SizeY;
                var result = await Task.Run(() =>
                {
                    Drawing.Bitmap? raster = null;
                    try
                    {
                        lock (image)
                        {
                            using AForge.Bitmap tile = image.GetTile(frame, 0, 0, 0, width, height,
                                coordinate).GetAwaiter().GetResult();
                            if (tile == null)
                                throw new InvalidDataException("Bio-Formats did not return the CZI plane.");
                            raster = ToSysBitmap(tile);
                        }
                        if (key.Mode == ViewMode.RGBImage)
                            MaskRgbComponents(raster, new[] { key.RedEnabled, key.GreenEnabled, key.BlueEnabled });
                        return (Raster: raster, Preview: CreateStageRasterPreview(raster));
                    }
                    catch
                    {
                        raster?.Dispose();
                        throw;
                    }
                });
                if (IsDisposed || generation != stageCziGeneration || !Images.Contains(image) ||
                    !pendingStageCziRasters.TryGetValue(image, out requested) || requested != key)
                {
                    result.Raster.Dispose();
                    result.Preview?.Dispose();
                    return;
                }
                stageRasters[image] = result.Raster;
                if (result.Preview != null) stageRasterPreviews[image] = result.Preview;
                stageCziRasterContents[image] = key;
                viewpanel.Invalidate();
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not render complete stage CZI {image.ID}: {error}");
                if (!IsDisposed && generation == stageCziGeneration && Images.Contains(image) &&
                    pendingStageCziRasters.TryGetValue(image, out StageCziRenderKey requested) && requested == key)
                {
                    failedStageCziRasters.Add(image);
                    viewpanel.Invalidate();
                }
            }
            finally
            {
                if (pendingStageCziRasters.TryGetValue(image, out StageCziRenderKey requested) && requested == key)
                    pendingStageCziRasters.Remove(image);
                if (entered) stageCziReads.Release();
            }
        }

        private static Drawing.Bitmap? CreateStageRasterPreview(Drawing.Bitmap raster)
        {
            const int maxSide = 1024;
            int longest = Math.Max(raster.Width, raster.Height);
            if (longest <= maxSide) return null;
            double scale = (double)maxSide / longest;
            int width = Math.Max(1, (int)Math.Round(raster.Width * scale));
            int height = Math.Max(1, (int)Math.Round(raster.Height * scale));
            var preview = new Drawing.Bitmap(width, height, PixelFormat.Format32bppArgb);
            using var graphics = Drawing.Graphics.FromImage(preview);
            using var imageAttributes = CreateStageImageAttributes();
            graphics.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            graphics.DrawImage(raster, new Drawing.Rectangle(0, 0, width, height),
                0, 0, raster.Width, raster.Height, Drawing.GraphicsUnit.Pixel, imageAttributes);
            return preview;
        }

        private static ImageAttributes CreateStageImageAttributes()
        {
            var attributes = new ImageAttributes();
            // Mirror each edge so interpolation samples image colors beyond the last pixel.
            attributes.SetWrapMode(Drawing.Drawing2D.WrapMode.TileFlipXY);
            return attributes;
        }

        private static void DrawStageRaster(Drawing.Graphics graphics, Drawing.Bitmap bitmap,
            Drawing.RectangleF destination, ImageAttributes attributes, bool smooth)
        {
            graphics.InterpolationMode = smooth ? Drawing.Drawing2D.InterpolationMode.HighQualityBilinear
                : Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            Drawing.PointF[] corners = [destination.Location, new(destination.Right, destination.Top),
                new(destination.Left, destination.Bottom)];
            graphics.DrawImage(bitmap, corners, new Drawing.RectangleF(0, 0, bitmap.Width, bitmap.Height),
                Drawing.GraphicsUnit.Pixel, attributes);
        }

        private Drawing.Bitmap? CreateStageRaster(BioImage image, ZCT coordinate)
        {
            int z = Math.Clamp(coordinate.Z, 0, Math.Max(0, image.SizeZ - 1));
            int c = Math.Clamp(coordinate.C, 0, Math.Max(0, image.SizeC - 1));
            int t = Math.Clamp(coordinate.T, 0, Math.Max(0, image.SizeT - 1));
            var coords = new ZCT(z, c, t);
            int index = image.GetFrameIndex(z, c, t);
            if (index < 0 || index >= image.Buffers.Count || image.Buffers[index]?.Bytes == null)
                return null;
            using AForge.Bitmap bitmap = Mode switch
            {
                ViewMode.Filtered => image.GetFiltered(coords,
                    image.RChannel.RangeR, image.GChannel.RangeG, image.BChannel.RangeB),
                ViewMode.RGBImage => CreateStageRgbRaster(image, coords),
                ViewMode.Raw => (AForge.Bitmap)image.Buffers[index].GetImageRGBA(),
                _ => image.GetEmission(coords,
                    image.RChannel.RangeR, image.GChannel.RangeG, image.BChannel.RangeB)
            };
            Drawing.Bitmap raster = ToSysBitmap(bitmap);
            if (Mode == ViewMode.RGBImage)
                MaskRgbComponents(raster, rgbEnabled);
            return raster;
        }

        private AForge.Bitmap CreateStageRgbRaster(BioImage image, ZCT coords)
        {
            if (image.Buffers[0].RGBChannelsCount != 1)
                return image.GetRGBBitmap(coords,
                    image.RChannel.RangeR, image.GChannel.RangeG, image.BChannel.RangeB);
            var planes = new AForge.Bitmap[3];
            for (int color = 0; color < 3; color++)
            {
                int channel = Math.Clamp(image.rgbChannels[color], 0, image.SizeC - 1);
                planes[2 - color] = image.Buffers[image.GetFrameIndex(coords.Z, channel, coords.T)];
            }
            return AForge.Bitmap.GetRGBBitmap(planes,
                image.RChannel.RangeR, image.GChannel.RangeG, image.BChannel.RangeB);
        }

        private async Task LoadStageZarrRasterAsync(BioImage image, ZCT coordinate, int version)
        {
            try
            {
                int width = image.Buffers[0].SizeX, height = image.Buffers[0].SizeY;
                int[] channels = ZarrChannelView.SelectDisplayChannels(image, coordinate.C,
                    Mode == ViewMode.RGBImage ? SelectedRgbChannels(image) : null);
                byte[] rgba = await ZarrChannelView.ReadRgbTileAsync(image, 0, 0, 0,
                    width, height, coordinate, channels);
                if (IsDisposed || version != stageRasterVersion || !Images.Contains(image)) return;
                Drawing.Bitmap raster = StageTileBitmap(rgba, width, height, width, height, true);
                if (Mode == ViewMode.RGBImage) MaskRgbComponents(raster, rgbEnabled);
                stageRasters[image] = raster;
                viewpanel.Invalidate();
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not render stage Zarr image {image.ID}: {error}");
            }
        }

        private void DrawStageCanvas(Drawing.Graphics graphics)
        {
            UpdateStageReferenceSlide();
            RectangleD? stageView = null;
            if (ShowStage)
            {
                try
                {
                    RectangleD current = Microscope.GetViewRectangle(false);
                    if (ValidStageView(current))
                    {
                        stageView = current;
                        InitializeEmptyStageViewport(current);
                    }
                }
                catch (Exception error)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not read the stage outline: {error.Message}");
                }
            }
            graphics.Clear(Drawing.Color.FromArgb(92, 119, 150));
            graphics.SetClip(viewpanel.ClientRectangle);
            using var imageAttributes = CreateStageImageAttributes();
            var pixelOffsetMode = graphics.PixelOffsetMode;
            graphics.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.Half;
            BioImage[] displayedImages = StageImagesForDisplay();
            BioImage? selectedImage = OverviewSelectedImage;
            (BioImage Image, int Level)? displayedLevel = null;
            visibleStageTiles.Clear();
            void DrawImage(BioImage image)
            {
                RectangleD bounds = StageBounds(image);
                Drawing.RectangleF destination = StageScreenRect(bounds, alignToPixels: true);
                if (destination.Width <= 0 || destination.Height <= 0 ||
                    !destination.IntersectsWith(viewpanel.ClientRectangle)) return;
                if (stageRasters.TryGetValue(image, out Drawing.Bitmap? raster))
                {
                    Drawing.Bitmap display = stageRasterPreviews.TryGetValue(image, out Drawing.Bitmap? preview) &&
                        destination.Width <= preview.Width && destination.Height <= preview.Height
                        ? preview : raster;
                    DrawStageRaster(graphics, display, destination, imageAttributes, smooth: ReferenceEquals(display, preview));
                    if (ReferenceEquals(image, selectedImage) && image.isPyramidal)
                        displayedLevel = (image, 0);
                }
                else if (CanRenderWholeCzi(image) && !failedStageCziRasters.Contains(image))
                {
                    graphics.FillRectangle(Drawing.Brushes.LightGray, destination);
                    if (destination.Width > 100 && destination.Height > 30)
                        graphics.DrawString(image.Filename, Font, Drawing.Brushes.Black,
                            destination.X + 4, destination.Y + 4);
                }
                else if (UsesSlideRenderer(image) || ReferenceEquals(image, stageReferenceSlide))
                {
                    int? level = DrawStageTiles(graphics, image, bounds, imageAttributes);
                    if (ReferenceEquals(image, selectedImage) && level is int currentLevel)
                        displayedLevel = (image, currentLevel);
                }
            }

            if (StandaloneStageReference is { } source)
                DrawStageTiles(graphics, source, StageBounds(source), imageAttributes);
            foreach (BioImage image in displayedImages.Where(IsStageBackground))
                DrawImage(image);
            if (stageView.HasValue)
                DrawLiveCameraPreview(graphics, imageAttributes);
            foreach (BioImage image in displayedImages.Where(image => !IsStageBackground(image)))
                DrawImage(image);
            if (ShowStage)
                DrawCapturedCameraPreview(graphics, imageAttributes);

            TrimStageTileCache();
            if (stageDisplayedLevel != displayedLevel)
            {
                stageDisplayedLevel = displayedLevel;
                UpdateStatus();
            }
            graphics.PixelOffsetMode = pixelOffsetMode;
            using (var outline = new Drawing.Pen(Drawing.Color.Yellow, 2))
            {
                foreach (BioImage selected in displayedImages.Where(image => image.selected))
                {
                    Drawing.RectangleF destination = StageScreenRect(StageBounds(selected));
                    graphics.DrawRectangle(outline, destination.X, destination.Y,
                        destination.Width, destination.Height);
                }
            }
            if (stageView is { } stage)
            {
                Drawing.RectangleF rectangle = StageScreenRect(stage);
                using var stageOutline = new Drawing.Pen(Drawing.Color.Red, 2);
                graphics.DrawRectangle(stageOutline, rectangle.X, rectangle.Y,
                    rectangle.Width, rectangle.Height);
                drawnStageView = stage;
            }
            try { DrawOverlay(graphics); }
            finally { stageOverlayImage = null; }
            RenderStagePlugins(graphics);
        }

        private void RenderStagePlugins(Drawing.Graphics graphics)
        {
            try
            {
                Plugins.Render(this, new System.Windows.Forms.PaintEventArgs(graphics, viewpanel.ClientRectangle));
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not draw stage plugin overlay: {error.Message}");
            }
        }

        private int? DrawStageTiles(Drawing.Graphics graphics, BioImage image, RectangleD bounds, ImageAttributes imageAttributes)
        {
            bool nativeReference = ReferenceEquals(image, stageReferenceSlide) && nativeStageReferenceSchema != null;
            ITileSchema? schema = nativeReference ? nativeStageReferenceSchema : image.OpenSlideBase?.Schema ?? image.SlideBase?.Schema;
            if (schema == null || schema.Resolutions.Count == 0 || bounds.W <= 0 || bounds.H <= 0) return null;
            if (!nativeReference && image.OpenSlideBase == null)
                SlideRenderer.NormalizeSlideSchemaOrigin(schema);
            RectangleD viewport = StageViewport();
            double left = Math.Clamp((viewport.X - bounds.X) / bounds.W, 0, 1);
            double top = Math.Clamp((viewport.Y - bounds.Y) / bounds.H, 0, 1);
            double right = Math.Clamp((viewport.X + viewport.W - bounds.X) / bounds.W, 0, 1);
            double bottom = Math.Clamp((viewport.Y + viewport.H - bounds.Y) / bounds.H, 0, 1);
            if (right <= left || bottom <= top) return null;
            var extent = schema.Extent;
            var fetchExtent = new Extent(extent.MinX + left * extent.Width,
                extent.MaxY - bottom * extent.Height,
                extent.MinX + right * extent.Width,
                extent.MaxY - top * extent.Height);
            double desiredResolution = stageUnitsPerPixel * extent.Width / bounds.W;
            int level = TileUtil.GetLevel(schema.Resolutions, desiredResolution);
            var levels = schema.Resolutions.Keys.OrderBy(key => schema.Resolutions[key].UnitsPerPixel).ToArray();
            TileInfo[] GetTiles(Extent area, int tileLevel, int limit = int.MaxValue)
            {
                double units = schema.Resolutions[tileLevel].UnitsPerPixel;
                bool HasPixels(TileInfo tile)
                {
                    var clipped = SlideRenderer.ClipTileExtent(tile, schema);
                    return Math.Round(clipped.Width / units) > 0 && Math.Round(clipped.Height / units) > 0;
                }
                var result = schema.GetTileInfos(area, tileLevel).Where(HasPixels).Take(limit).ToArray();
                if (result.Length > 0) return result;
                var lookup = BioLib.ExtentEx.WorldToPixelInvertedY(area, units);
                return schema.GetTileInfos(lookup, tileLevel).Where(HasPixels).Take(limit).ToArray();
            }

            TileInfo[] tiles;
            while (true)
            {
                tiles = GetTiles(fetchExtent, level);
                int levelIndex = Array.IndexOf(levels, level);
                if (tiles.Length <= MaxStageTiles || levelIndex < 0 || levelIndex == levels.Length - 1)
                    break;
                level = levels[levelIndex + 1];
            }
            ZCT coordinate = image.Coordinate;
            ViewMode mode = ReferenceEquals(image, stageReferenceSlide) ? ViewMode.Raw : Mode;
            int[] rgbSelection = image.IsZarrSource && mode is (ViewMode.Filtered or ViewMode.RGBImage)
                ? ZarrChannelView.SelectDisplayChannels(image, coordinate.C,
                    mode == ViewMode.RGBImage ? SelectedRgbChannels(image) : null)
                : StageRgbChannels(image);
            int selection = HashCode.Combine(rgbSelection[0], rgbSelection[1], rgbSelection[2]);
            StageTileKey KeyFor(TileInfo tile) => new(image, tile.Index.Level, tile.Index.Col, tile.Index.Row,
                coordinate.Z, coordinate.C, coordinate.T, mode, selection);

            double offsetX = (bounds.X - viewport.X) / stageUnitsPerPixel;
            double offsetY = (bounds.Y - viewport.Y) / stageUnitsPerPixel;
            double scaleX = bounds.W / extent.Width / stageUnitsPerPixel;
            double scaleY = bounds.H / extent.Height / stageUnitsPerPixel;
            void DrawTile(StageTile tile)
            {
                // Round shared tile edges the same way at every zoom.
                var area = tile.Extent;
                var destination = Drawing.Rectangle.FromLTRB(
                    (int)Math.Round(offsetX + (area.MinX - extent.MinX) * scaleX),
                    (int)Math.Round(offsetY + (extent.MaxY - area.MaxY) * scaleY),
                    (int)Math.Round(offsetX + (area.MaxX - extent.MinX) * scaleX),
                    (int)Math.Round(offsetY + (extent.MaxY - area.MinY) * scaleY));
                if (destination.Width > 0 && destination.Height > 0)
                    graphics.DrawImage(tile.Bitmap, destination, 0, 0, tile.Bitmap.Width, tile.Bitmap.Height,
                        Drawing.GraphicsUnit.Pixel, imageAttributes);
            }

            StageTileKey QueueTile(TileInfo tile, SemaphoreSlim fetches)
            {
                var key = KeyFor(tile);
                visibleStageTiles.Add(key);
                if (stageTiles.ContainsKey(key)) return key;

                var clipped = SlideRenderer.ClipTileExtent(tile, schema);
                if (clipped.Width <= 0 || clipped.Height <= 0 || !pendingStageTiles.Add(key)) return key;
                double units = schema.Resolutions[key.Level].UnitsPerPixel;
                int width = (int)Math.Round(clipped.Width / units);
                int height = (int)Math.Round(clipped.Height / units);
                _ = LoadStageTileAsync(image, schema, tile, key, coordinate, rgbSelection, clipped, width, height, fetches);
                return key;
            }

            // Detail reads can start immediately. Only one additional overview read can run at a time.
            StageTileKey[] detail = tiles.Select(tile => QueueTile(tile, stageTileFetches)).ToArray();
            int nativePreviewLevel = GetPreviewLevel(image);
            int overviewLevel = levels.Last(key => key <= nativePreviewLevel || key == levels[0]);
            TileInfo[] overviewTiles = [];
            if (levels.Length > 1 && schema.Resolutions[overviewLevel].UnitsPerPixel >= schema.Resolutions[level].UnitsPerPixel)
            {
                overviewTiles = GetTiles(extent, overviewLevel, MaxStageOverviewTiles + 1);
                if (overviewTiles.Length > MaxStageOverviewTiles)
                    overviewTiles = overviewLevel == level ? [] : GetTiles(fetchExtent, overviewLevel, MaxStageOverviewTiles + 1);
            }
            StageTileKey[] overview = overviewTiles.Length <= MaxStageOverviewTiles
                ? overviewTiles.Select(tile => QueueTile(tile, stageOverviewFetches)).ToArray() : [];

            bool Complete(StageTileKey[] keys) => keys.Length > 0 && keys.All(stageTiles.ContainsKey);
            bool MatchesPlane(StageTileKey key) => key.Z == coordinate.Z && key.C == coordinate.C &&
                key.T == coordinate.T && key.Mode == mode && key.Channels == selection;
            StageTileKey[] frame;
            if (Complete(detail))
                frame = detail;
            else if (Complete(overview))
                frame = overview;
            else if (presentedStageTiles.TryGetValue(image, out StageTileKey[]? previous) &&
                MatchesPlane(previous[0]) && Complete(previous))
                frame = previous;
            else
            {
                presentedStageTiles.Remove(image);
                return null;
            }

            // Present a complete layer in one paint instead of revealing tiles as they finish.
            presentedStageTiles[image] = frame;
            graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
            foreach (StageTileKey key in frame)
            {
                visibleStageTiles.Add(key);
                StageTile tile = stageTiles[key];
                if (tile.Extent.Intersects(fetchExtent))
                    DrawTile(tile);
            }
            return frame[0].Level;
        }

        private void TrimStageTileCache()
        {
            if (stageTiles.Count <= MaxStageTiles)
                return;

            // The visible tiles and their fallbacks must survive even when they fill the cache.
            foreach (StageTileKey key in stageTiles.Keys.Where(key => !visibleStageTiles.Contains(key))
                .Take(stageTiles.Count - MaxStageTiles).ToArray())
            {
                stageTiles[key].Bitmap.Dispose();
                stageTiles.Remove(key);
            }
        }

        private async Task LoadStageTileAsync(BioImage image, ITileSchema schema, TileInfo tile,
            StageTileKey key, ZCT coordinate, int[] rgbSelection, Extent clipped,
            int width, int height, SemaphoreSlim fetches)
        {
            bool entered = false;
            int generation = stageTileGeneration;
            bool IsCurrentSource() => generation == stageTileGeneration && !IsDisposed && !Disposing &&
                StageCanvasMode && IsStageTileSource(image);
            try
            {
                if (width <= 0 || height <= 0) return;
                await fetches.WaitAsync();
                entered = true;
                // Finish collecting the viewport's tiles before checking whether this read is still needed.
                await Task.Yield();
                if (!IsCurrentSource() || !visibleStageTiles.Contains(key)) return;
                bool directZarr = image.IsZarrSource &&
                    key.Mode is (ViewMode.Filtered or ViewMode.RGBImage);
                byte[]? pixels;
                if (directZarr)
                {
                    double units = schema.Resolutions[key.Level].UnitsPerPixel;
                    int sourceX = (int)Math.Round((clipped.MinX - tile.Extent.MinX) / units);
                    int sourceY = (int)Math.Round((tile.Extent.MaxY - clipped.MaxY) / units);
                    pixels = await ZarrChannelView.ReadRgbTileAsync(image, key.Level,
                        tile.Index.Col * schema.GetTileWidth(key.Level) + sourceX,
                        tile.Index.Row * schema.GetTileHeight(key.Level) + sourceY,
                        width, height, coordinate, rgbSelection);
                }
                else if (image.OpenSlideBase != null)
                {
                    var source = image.OpenSlideBase;
                    pixels = await Task.Run(() =>
                    {
                        lock (source)
                            return source.GetTile(tile);
                    });
                }
                else if (image.SlideBase != null)
                    pixels = await image.SlideBase.GetTileAsync(tile, coordinate);
                else if (ReferenceEquals(image, stageReferenceSlide) && ReferenceEquals(schema, nativeStageReferenceSchema))
                {
                    int nativeTileWidth = schema.GetTileWidth(key.Level);
                    int nativeTileHeight = schema.GetTileHeight(key.Level);
                    pixels = await Task.Run(() => Microscope.ReadSimulatedSlideTile(image, key.Level,
                        tile.Index.Col * nativeTileWidth, tile.Index.Row * nativeTileHeight, nativeTileWidth, nativeTileHeight));
                }
                else return;
                if (pixels == null || !IsCurrentSource()) return;
                double pixelUnits = schema.Resolutions[key.Level].UnitsPerPixel;
                int tileWidth = (int)Math.Round(tile.Extent.Width / pixelUnits);
                int tileHeight = (int)Math.Round(tile.Extent.Height / pixelUnits);
                int sourceWidth = directZarr ? width : schema.GetTileWidth(key.Level);
                int sourceHeight = directZarr ? height : schema.GetTileHeight(key.Level);
                int offsetX = directZarr ? 0 :
                    (int)Math.Round((clipped.MinX - tile.Extent.MinX) / pixelUnits);
                int offsetY = directZarr ? 0 :
                    (int)Math.Round((tile.Extent.MaxY - clipped.MaxY) / pixelUnits);
                if (!directZarr && pixels.Length % (sourceWidth * sourceHeight) != 0 &&
                    tileWidth > 0 && tileHeight > 0 && pixels.Length % (tileWidth * tileHeight) == 0)
                {
                    sourceWidth = tileWidth;
                    sourceHeight = tileHeight;
                }
                if (!directZarr && pixels.Length % (sourceWidth * sourceHeight) != 0 &&
                    pixels.Length % (width * height) == 0)
                {
                    sourceWidth = width;
                    sourceHeight = height;
                    offsetX = offsetY = 0;
                }
                Drawing.Bitmap bitmap = StageTileBitmap(pixels, sourceWidth,
                    sourceHeight, width, height, directZarr, offsetX, offsetY);
                if (key.Mode == ViewMode.RGBImage && !directZarr)
                    MaskRgbComponents(bitmap, rgbSelection.Select(channel => channel >= 0).ToArray());
                stageTiles[key] = new StageTile(bitmap, clipped);
                viewpanel.Invalidate();
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.WriteLine($"Could not render stage tile {tile.Index}: {error}");
            }
            finally
            {
                if (generation == stageTileGeneration)
                    pendingStageTiles.Remove(key);
                if (entered) fetches.Release();
            }
        }

        private int[] StageRgbChannels(BioImage image) => Enumerable.Range(0, 3)
            .Select(index => rgbEnabled[index]
                ? Math.Clamp(image.rgbChannels[index], 0, Math.Max(0, image.SizeC - 1)) : -1)
            .ToArray();

        private static Drawing.Bitmap StageTileBitmap(byte[] source, int sourceWidth,
            int sourceHeight, int width, int height, bool rgba, int offsetX = 0, int offsetY = 0)
        {
            if (source.Length == width * height * 4 &&
                (sourceWidth != width || sourceHeight != height))
            {
                sourceWidth = width;
                sourceHeight = height;
            }
            int sourcePixels = checked(sourceWidth * sourceHeight);
            int bytesPerPixel = sourcePixels > 0 ? source.Length / sourcePixels : 0;
            if (bytesPerPixel is < 1 or > 4 || source.Length != sourcePixels * bytesPerPixel ||
                offsetX < 0 || offsetY < 0 || offsetX + width > sourceWidth ||
                offsetY + height > sourceHeight)
                throw new InvalidDataException("The slide tile has an unsupported pixel format.");
            int grayMinimum = ushort.MaxValue, grayMaximum = 0;
            if (bytesPerPixel == 2)
            {
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int input = ((y + offsetY) * sourceWidth + x + offsetX) * 2;
                    int value = source[input] | source[input + 1] << 8;
                    grayMinimum = Math.Min(grayMinimum, value);
                    grayMaximum = Math.Max(grayMaximum, value);
                }
            }
            var bitmap = new Drawing.Bitmap(width, height, PixelFormat.Format32bppArgb);
            var rect = new Drawing.Rectangle(0, 0, width, height);
            BitmapData data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try
            {
                byte[] row = new byte[width * 4];
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int input = ((y + offsetY) * sourceWidth + x + offsetX) * bytesPerPixel;
                        int output = x * 4;
                        switch (bytesPerPixel)
                        {
                            case 4:
                                row[output] = source[input + (rgba ? 2 : 0)];
                                row[output + 1] = source[input + 1];
                                row[output + 2] = source[input + (rgba ? 0 : 2)];
                                row[output + 3] = source[input + 3];
                                break;
                            case 3:
                                row[output] = source[input];
                                row[output + 1] = source[input + 1];
                                row[output + 2] = source[input + 2];
                                row[output + 3] = 255;
                                break;
                            case 2:
                            case 1:
                                byte value = bytesPerPixel == 2
                                    ? (byte)(((source[input] | source[input + 1] << 8) - grayMinimum)
                                        * 255 / Math.Max(1, grayMaximum - grayMinimum))
                                    : source[input];
                                row[output] = row[output + 1] = row[output + 2] = value;
                                row[output + 3] = 255;
                                break;
                        }
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally { bitmap.UnlockBits(data); }
            return bitmap;
        }

        private void DisposeStageCanvas()
        {
            ClearCapturedCameraPreview();
            ++stageRasterVersion;
            ++stageCziGeneration;
            ++stageTileGeneration;
            foreach (Drawing.Bitmap bitmap in stageRasters.Values) bitmap.Dispose();
            stageRasters.Clear();
            foreach (Drawing.Bitmap bitmap in stageRasterPreviews.Values) bitmap.Dispose();
            stageRasterPreviews.Clear();
            stageCziRasterContents.Clear();
            pendingStageCziRasters.Clear();
            failedStageCziRasters.Clear();
            foreach (StageTile tile in stageTiles.Values) tile.Bitmap.Dispose();
            stageTiles.Clear();
            presentedStageTiles.Clear();
            visibleStageTiles.Clear();
            stagePlaneOrigins.Clear();
            capturedStageImages.Clear();
            pendingStageTiles.Clear();
            stageDisplayedLevel = null;
        }
    }
}
