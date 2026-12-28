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
            Disposed += (_, _) => ClearLiveCameraPreview();
        }

        private void UpdateLiveCameraPreview(RectangleD field)
        {
            if (liveCameraPreviewMenu == null)
                return;

            BioImage? slide = ShowStage ? Microscope.LiveSimulatedSlide : null;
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

            if (!readingLiveCameraFrame &&
                displayedLiveCameraField != request && Environment.TickCount64 >= retryLiveCameraAfter)
                _ = ReadLiveCameraFrameAsync(request);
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
