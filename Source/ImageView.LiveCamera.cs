using AForge;
using BioLib;
using System.Drawing.Imaging;
using Drawing = System.Drawing;

namespace BioImager
{
    public partial class ImageView
    {
        private readonly record struct LiveCameraField(BioImage Source, RectangleD Bounds);

        private ToolStripMenuItem? liveCameraPreviewMenu;
        private LiveCameraField? requestedLiveCameraField;
        private LiveCameraField? displayedLiveCameraField;
        private Drawing.Bitmap? liveCameraFrame;
        private bool readingLiveCameraFrame;
        private long retryLiveCameraAfter;
        private CameraCapturePreview.Frame[] capturedFrames = [];
        private readonly Dictionary<CameraCapturePreview.Frame, Drawing.Bitmap> capturedFrameRasters = new();

        private void InitializeLiveCameraPreview()
        {
            if (liveCameraPreviewMenu != null)
                return;

            liveCameraPreviewMenu = new ToolStripMenuItem("Live Camera Preview")
            {
                CheckOnClick = true,
                Checked = true,
                Available = ShowStage && Microscope.LiveSimulatedSlide != null
            };
            liveCameraPreviewMenu.CheckedChanged += (_, _) =>
            {
                if (!liveCameraPreviewMenu.Checked)
                    ClearLiveCameraPreview();
            };
            contextMenuStrip.Items.Insert(contextMenuStrip.Items.IndexOf(goToStageToolStripMenuItem) + 1,
                liveCameraPreviewMenu);
            Disposed += (_, _) =>
            {
                ClearLiveCameraPreview();
                ClearCapturedCameraPreview();
            };
        }

        private void UpdateLiveCameraPreview(RectangleD field)
        {
            if (liveCameraPreviewMenu == null)
                return;

            BioImage? slide = ShowStage && StageZarrStorePath == null ? Microscope.LiveSimulatedSlide : null;
            liveCameraPreviewMenu.Available = slide != null;
            if (slide == null || !liveCameraPreviewMenu.Checked || !ValidStageView(field))
            {
                ClearLiveCameraPreview();
                return;
            }
            if (Microscope.IsCameraAcquiring)
                return;

            var request = new LiveCameraField(slide, field);
            if (requestedLiveCameraField != request)
            {
                if (displayedLiveCameraField is { } displayed && !ReferenceEquals(displayed.Source, slide))
                    ClearLiveCameraPreview();

                requestedLiveCameraField = request;
                retryLiveCameraAfter = 0;
                FollowCameraField(field);
            }

            if (!readingLiveCameraFrame &&
                displayedLiveCameraField != request && Environment.TickCount64 >= retryLiveCameraAfter)
                _ = ReadLiveCameraFrameAsync(request);
        }

        private void FollowCameraField(RectangleD field)
        {
            InitializeEmptyStageViewport(field);
            var center = new PointD(field.X + field.W / 2, field.Y + field.H / 2);
            RectangleD viewport = StageViewport();
            bool clipsHorizontally = field.W <= viewport.W && (field.X < viewport.X ||
                field.X + field.W > viewport.X + viewport.W);
            bool clipsVertically = field.H <= viewport.H && (field.Y < viewport.Y ||
                field.Y + field.H > viewport.Y + viewport.H);
            if (stageViewportInitialized && (clipsHorizontally || clipsVertically || !viewport.IntersectsWith(center)))
            {
                stageCenter = center;
                viewpanel.Invalidate();
            }
        }

        private void UpdateCapturedCameraPreview()
        {
            var preview = ShowStage ? Microscope.CapturePreview : null;
            if (preview == null)
            {
                ClearCapturedCameraPreview();
                return;
            }
            if (preview.GetFramesSince(capturedFrames.LastOrDefault()) is not { } frames)
                return;

            var retained = frames.ToHashSet();
            foreach (var frame in capturedFrameRasters.Keys.Where(frame => !retained.Contains(frame)).ToArray())
            {
                capturedFrameRasters[frame].Dispose();
                capturedFrameRasters.Remove(frame);
            }
            capturedFrames = frames;
            if (frames.LastOrDefault() is { } latest && ValidStageView(latest.Bounds))
                FollowCameraField(latest.Bounds);
            viewpanel.Invalidate();
        }

        private void DrawCapturedCameraPreview(Drawing.Graphics graphics, ImageAttributes attributes)
        {
            foreach (var frame in capturedFrames)
            {
                if (!ValidStageView(frame.Bounds))
                    continue;
                Drawing.RectangleF destination = StageScreenRect(frame.Bounds, alignToPixels: true);
                if (destination.Width <= 0 || destination.Height <= 0 || !destination.IntersectsWith(viewpanel.ClientRectangle))
                    continue;
                if (!capturedFrameRasters.TryGetValue(frame, out Drawing.Bitmap? bitmap))
                {
                    bitmap = StageTileBitmap(frame.Pixels, frame.Width, frame.Height, frame.Width, frame.Height, rgba: false);
                    capturedFrameRasters.Add(frame, bitmap);
                }
                DrawStageRaster(graphics, bitmap, destination, attributes, smooth: true);
            }
        }

        private void ClearCapturedCameraPreview()
        {
            if (capturedFrames.Length == 0)
                return;
            capturedFrames = [];
            foreach (Drawing.Bitmap bitmap in capturedFrameRasters.Values)
                bitmap.Dispose();
            capturedFrameRasters.Clear();
            if (!IsDisposed && !Disposing && viewpanel.IsHandleCreated)
                viewpanel.Invalidate();
        }

        private async Task ReadLiveCameraFrameAsync(LiveCameraField request)
        {
            readingLiveCameraFrame = true;
            Drawing.Bitmap? frame = null;
            try
            {
                frame = await Task.Run(() =>
                {
                    using var captured = Microscope.ReadSimulatedSlidePreview(request.Source, request.Bounds);
                    return captured == null ? null : StageTileBitmap(captured.Bytes, captured.Width, captured.Height,
                        captured.Width, captured.Height, rgba: false);
                });
                if (frame == null || IsDisposed || Disposing || !Visible ||
                    !ReferenceEquals(requestedLiveCameraField?.Source, request.Source) ||
                    !ReferenceEquals(Microscope.LiveSimulatedSlide, request.Source))
                    return;

                liveCameraFrame?.Dispose();
                liveCameraFrame = frame;
                displayedLiveCameraField = request;
                frame = null;
                viewpanel.Invalidate();
            }
            catch (Exception error)
            {
                if (requestedLiveCameraField == request)
                    retryLiveCameraAfter = Environment.TickCount64 + 1000;
                System.Diagnostics.Trace.WriteLine($"Could not update the live camera preview: {error.Message}");
            }
            finally
            {
                frame?.Dispose();
                readingLiveCameraFrame = false;
            }
        }

        private void DrawLiveCameraPreview(Drawing.Graphics graphics, ImageAttributes attributes)
        {
            if (liveCameraFrame == null || displayedLiveCameraField is not { } field ||
                !ReferenceEquals(Microscope.LiveSimulatedSlide, field.Source))
                return;

            // While the next frame loads, keep the last frame at the stage coordinates where it was read.
            Drawing.RectangleF destination = StageScreenRect(field.Bounds, alignToPixels: true);
            if (destination.Width > 0 && destination.Height > 0 && destination.IntersectsWith(viewpanel.ClientRectangle))
                DrawStageRaster(graphics, liveCameraFrame, destination, attributes, smooth: true);
        }

        private void ClearLiveCameraPreview()
        {
            requestedLiveCameraField = null;
            displayedLiveCameraField = null;
            if (liveCameraFrame == null)
                return;

            liveCameraFrame.Dispose();
            liveCameraFrame = null;
            if (viewpanel.IsHandleCreated && !IsDisposed)
                viewpanel.Invalidate();
        }
    }
}
