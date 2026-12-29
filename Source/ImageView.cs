using AForge;
using AForge.Imaging.Filters;
using BioLib;
using CSScripting;
using OpenSlideGTK;
using OpenTK.Mathematics;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using SkiaSharp;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Application = System.Windows.Forms.Application;
using Bitmap = AForge.Bitmap;
using Image = System.Drawing.Image;
using Keys = System.Windows.Forms.Keys;
using PointF = AForge.PointF;
using Rectangle = AForge.Rectangle;
using RectangleD = AForge.RectangleD;
using RectangleF = AForge.RectangleF;
using SizeF = AForge.SizeF;

namespace BioImager
{

    /// <summary>
    /// ImageView control for image stacks, pyramidal and whole-slide-images.
    /// </summary>
    public partial class ImageView : UserControl, IDisposable
    {
        GLWindow window;
        SlideGLArea gl = new SlideGLArea();
        SlideRenderer slideRenderer;
        ///Initializing the image viewer. */
        public ImageView(BioImage im, bool OpenWithOpenSlide = true)
        {
            string file = im.ID.Replace("\\", "/");
            InitializeComponent();
            InitializeTimePlayback();
            bool useGpuTiles = im.Resolutions.Count > 1;
            BioLib.SlideSourceBase.UseGPU = useGpuTiles;
            OpenSlideGTK.SlideSourceBase.useGPU = useGpuTiles;
            viewpanel.Paint += Viewpanel_Paint;
            AttachViewerInput(viewpanel);

            if (im.isPyramidal)
            {
                gl.Size = new System.Drawing.Size(800, 600);
                if (im.openSlideImage != null && OpenWithOpenSlide)
                {
                    Initialize(im.file, im);
                }
                else
                    Initialize(im.file, im);
                hScrollBar.Visible = true;
                vScrollBar.Visible = true;
            }
            else
            {
                hScrollBar.Visible = false;
                vScrollBar.Visible = false;
                Tools.selectBoxSize = GetSelectBoxSize();
            }
            App.viewer = this;
            serie = im.series;
            gl.Dock = DockStyle.Fill;
            viewpanel.Controls.Add(gl);
            gl.Resize += SlideViewport_Resize;
            AttachViewerInput(gl);
            InitializeOverview();
            InitializeFileDrop();
            Dock = DockStyle.Fill;
            AddImage(im);
            UpdateRenderSurfaceMode();
            App.viewer = this;
            if (file == "" || file == null)
                return;
            InitGUI();
            MouseWheel += new System.Windows.Forms.MouseEventHandler(ImageView_MouseWheel);
            zBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(ZTrackBar_MouseWheel);
            cBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(CTrackBar_MouseWheel);
            tBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(TimeTrackBar_MouseWheel);
            //We set the trackbar event to handled so that it only scrolls one tick not the default multiple.
            zBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            tBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            cBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            this.SizeChanged += ImageView_SizeChanged;
            this.KeyDown += ImageView_KeyDown;
            this.KeyPress += ImageView_KeyPress;
            this.KeyUp += ImageView_KeyUp;
            ZFps = 60;
            CFps = 1;
            resolutions = im.Resolutions;
            if (im.isPyramidal)
            {
                // Keep the renderer bound to the currently selected pyramidal source.
                if (im.OpenSlideBase != null)
                {
                    if (slideRenderer == null)
                        slideRenderer = new SlideRenderer(gl);
                    if (!slideRenderer.IsSource(im.OpenSlideBase))
                        slideRenderer.SetSource(im.OpenSlideBase);
                }
                else if (im.SlideBase != null)
                {
                    if (slideRenderer == null)
                        slideRenderer = new SlideRenderer(gl);
                    if (!slideRenderer.IsSource(im.SlideBase))
                        slideRenderer.SetSource(im.SlideBase);
                }
            }
            InitGL();
            update = true;
            InitPreview();
            GoToImage();
            UpdateImages();
            Mode = ViewMode.Filtered;
            UpdateView();

        }
        ///Initializing the ImageView class. */
        public ImageView()
        {
            InitializeComponent();
            InitializeTimePlayback();
            viewpanel.Paint += Viewpanel_Paint;
            AttachViewerInput(viewpanel);
            InitGL();
            gl.Resize += SlideViewport_Resize;
            AttachViewerInput(gl);
            InitializeOverview();
            InitializeFileDrop();
            Dock = DockStyle.Fill;
            App.viewer = this;
            InitGUI();
            //Buf = image.GetBufByCoord(GetCoordinate());
            MouseWheel += new System.Windows.Forms.MouseEventHandler(ImageView_MouseWheel);
            zBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(ZTrackBar_MouseWheel);
            cBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(CTrackBar_MouseWheel);
            tBar.MouseWheel += new System.Windows.Forms.MouseEventHandler(TimeTrackBar_MouseWheel);
            this.SizeChanged += ImageView_SizeChanged;
            //We set the trackbar event to handled so that it only scrolls one tick not the default multiple.
            zBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            tBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            cBar.MouseWheel += (sender, e) => ((HandledMouseEventArgs)e).Handled = true;
            ZFps = 60;
            CFps = 1;
            update = true;
            UpdateImages();
            GoToImage();
            UpdateView();
        }
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (msg.Msg == 0x0100 && App.tabsView is { } tabs &&
                (tabs.HandleZarrSaveShortcut(keyData) || tabs.HandleHistoryShortcut(keyData)))
                return true;
            const int WM_KEYDOWN = 0x0100;
            const int WM_KEYUP = 0x0101;
            const int WM_CHAR = 0x0102;

            switch (msg.Msg)
            {
                case WM_KEYDOWN:
                    ImageView_KeyDown(this, new KeyEventArgs(keyData));
                    break;

                case WM_KEYUP:
                    ImageView_KeyUp(this, new KeyEventArgs(keyData));
                    break;

                case WM_CHAR:
                    char ch = (char)msg.WParam;
                    ImageView_KeyPress(this, new System.Windows.Forms.KeyPressEventArgs(ch));
                    break;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ImageView_SizeChanged(object? sender, EventArgs e)
        {
            BioImage? image = SelectedIndex >= 0 && SelectedIndex < Images.Count
                ? Images[SelectedIndex] : null;
            if (!StageCanvasMode && image != null && UsesSlideRenderer(image) &&
                gl.Width > 1 && gl.Height > 1)
                image.PyramidalSize = new AForge.Size(gl.Width, gl.Height);
            if (centerOnNextResize && image != null && ViewWidth > 1 && ViewHeight > 1)
            {
                centerOnNextResize = false;
                if (StageCanvasMode) FitStageImagesForOpening();
                else GoToImage(SelectedIndex);
            }
            UpdateOverviewVisibility();
        }

        private bool slideViewportRefreshQueued;

        private void SlideViewport_Resize(object? sender, EventArgs e)
        {
            if (slideViewportRefreshQueued || !IsHandleCreated || IsDisposed ||
                !Visible || !gl.Visible || gl.Width <= 1 || gl.Height <= 1 ||
                StageCanvasMode || App.viewer != this || Images.Count == 0 ||
                !UsesSlideRenderer(Images[Math.Clamp(SelectedIndex, 0, Images.Count - 1)]))
                return;

            slideViewportRefreshQueued = true;
            BeginInvoke(new System.Action(() =>
            {
                slideViewportRefreshQueued = false;
                if (!IsDisposed && Visible && gl.Visible && gl.Width > 1 && gl.Height > 1 &&
                    App.viewer == this && !StageCanvasMode)
                    UpdateView();
            }));
        }

        private void InitGL()
        {
            var gameWindowSettings = new GameWindowSettings()
            {
                UpdateFrequency = 60,
            };
            NativeWindowSettings nativeSettings;

            nativeSettings = new NativeWindowSettings()
            {
                ClientSize = new Vector2i(600, 400),
                Location = new Vector2i(0, 0),
                Title = "OpenGL Context",
                StartVisible = false,  // Window starts hidden
                API = ContextAPI.OpenGL,
                Profile = ContextProfile.Core,
                APIVersion = new Version(3, 3)
            };
            window = new GLWindow(gameWindowSettings, nativeSettings);
            GLFWProvider.SetErrorCallback((error, description) =>
            {
                Console.WriteLine($"BioImager GLFW Error {error}: {description}");
            });
        }

        private void BringRenderSurfacesToFront()
        {
            if (gl.Parent == viewpanel)
                gl.BringToFront();
            if (overviewPanel != null && overviewPanel.Parent == viewpanel)
                overviewPanel.BringToFront();
        }

        private void AttachViewerInput(Control surface)
        {
            surface.MouseDown += pictureBox_MouseDown;
            surface.MouseMove += rgbPictureBox_MouseMove;
            surface.MouseLeave += (_, _) =>
            {
                mouseStatusImage = null;
                UpdateStatus();
            };
            surface.MouseUp += pictureBox_MouseUp;
            surface.MouseDoubleClick += pictureBox_MouseDoubleClick;
            surface.MouseWheel += ImageView_MouseWheel;
            surface.MouseEnter += (sender, e) => surface.Focus();
        }

        ~ImageView()
        {

        }
        public struct Layer
        {
            public double Resolution
            {
                get; set;
            }
            public bool Enabled { get; set; }
            public Layer(double d)
            {
                Enabled = true;
                Resolution = d;
            }
            public Layer(double d, bool enabled)
            {
                Enabled = enabled;
                Resolution = d;
            }
        }

        public List<Layer> Layers = new List<Layer>();
        private Layers? layersTool;
        private static double LayerResolution(BioImage image) =>
            image.isPyramidal && image.Resolutions.Count > 0
                ? image.Resolutions[0].PhysicalSizeX
                : image.PhysicalSizeX;

        private bool IsLayerEnabled(BioImage image) => IsLayerEnabled(LayerResolution(image));

        private bool IsLayerEnabled(double d)
        {
            foreach (Layer item in Layers)
            {
                if (d == item.Resolution)
                    return item.Enabled;
            }
            return true;
        }
        List<System.Drawing.Bitmap> Bitmaps = new List<System.Drawing.Bitmap>();
        List<Resolution> resolutions = new List<Resolution>();
        public static List<ROI> selectedAnnotations = new List<ROI>();
        public static BioImage SelectedImage
        {
            get
            {
                ImageView? viewer = App.viewer;
                if (viewer == null || viewer.IsDisposed)
                    return null;
                int index = viewer.SelectedIndex;
                return (uint)index < (uint)viewer.Images.Count ? viewer.Images[index] : null;
            }
            set
            {
                ImageView? viewer = App.viewer;
                if (viewer == null || viewer.IsDisposed)
                    return;
                if (viewer.Images.Count == 0)
                {
                    if (value != null)
                        viewer.AddImage(value);
                    return;
                }
                int index = Math.Clamp(viewer.SelectedIndex, 0, viewer.Images.Count - 1);
                viewer.Images[index] = value;
                if (viewer.SelectedIndex != index)
                    viewer.SelectedIndex = index;
            }
        }
        public static Bitmap SelectedBuffer
        {
            get
            {
                int ind = SelectedImage.Coords[SelectedImage.Coordinate.Z, SelectedImage.Coordinate.C, SelectedImage.Coordinate.T];
                return SelectedImage.Buffers[ind];
            }
        }
        public static PointD mouseDown;
        public static bool down;
        public static PointD mouseUp;
        public static bool up;
        public static bool Ctrl
        {
            get
            {
                return (Control.ModifierKeys & Keys.Control) == Keys.Control;
            }
        }
        private bool x1State = false;
        private bool x2State = false;
        public static MouseButtons mouseUpButtons;
        public static MouseButtons mouseDownButtons;
        private PointD pd;
        public static bool showBounds = true;
        public static bool showText = true;
        public Image Buf = null;
        public bool init = false;
        private bool update = false;
        public List<BioImage> Images = new List<BioImage>();
        private bool centerOnNextResize;
        /// <summary>
        /// Called by SlideGLArea during the Skia rendering phase.
        /// Draws annotations on top of the GL-rendered tiles.
        /// </summary>
        private void Render(System.Drawing.Graphics canvas)
        {
            try
            {
                DrawOverlay(canvas);
                System.Drawing.Rectangle rf = new System.Drawing.Rectangle((int)canvas.Clip.GetBounds(canvas).X, (int)canvas.Clip.GetBounds(canvas).Y,
                   (int)canvas.Clip.GetBounds(canvas).Width, (int)canvas.Clip.GetBounds(canvas).Height);
                // Plugin rendering hook
                Plugins.Render(this, new PaintEventArgs(canvas, rf));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Annotation render error: {ex.Message}");
            }
        }

        private bool pyramidalOverlayCleared;
        private void RefreshPyramidalOverlayTexture()
        {
            if (SelectedImage == null || !SelectedImage.isPyramidal || gl == null)
                return;
            if (gl.Width <= 0 || gl.Height <= 0)
                return;

            if (!IsLayerEnabled(SelectedImage) ||
                Images.All(image => image.Annotations.Count == 0) && Plugin.Plugins.Count == 0)
            {
                if (!pyramidalOverlayCleared)
                {
                    gl.ClearOverlayBitmap();
                    pyramidalOverlayCleared = true;
                }
                return;
            }

            using System.Drawing.Bitmap overlay = new System.Drawing.Bitmap(gl.Width, gl.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(overlay))
            {
                g.Clear(System.Drawing.Color.Transparent);
                Render(g);
            }

            gl.SetOverlayBitmap(overlay);
            pyramidalOverlayCleared = false;
        }

        private void BindSlideRendererSource(BioImage image)
        {
            if (image == null || !UsesSlideRenderer(image))
                return;

            if (slideRenderer == null)
                slideRenderer = new SlideRenderer(gl);

            if (image.OpenSlideBase != null)
            {
                if (!slideRenderer.IsSource(image.OpenSlideBase))
                    slideRenderer.SetSource(image.OpenSlideBase);
            }
            else if (image.SlideBase != null)
            {
                if (!slideRenderer.IsSource(image.SlideBase))
                    slideRenderer.SetSource(image.SlideBase);
            }
        }

        private static bool UsesSlideRenderer(BioImage image)
        {
            return image != null && (image.isPyramidal || image.SlideBase != null || image.OpenSlideBase != null);
        }

        ///A property that is used to set the selected index of the image. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int SelectedIndex
        {
            get;
            set
            {
                if (value >= 0 && value < Images.Count)
                {
                    if (value != field)
                    {
                        App.tools?.FinishAnnotationGesture();
                        if (!selectingImagesByMouse)
                            foreach (BioImage image in Images)
                                image.selected = ReferenceEquals(image, Images[value]);
                    }
                    App.viewer = this;
                    field = value;
                    InitGUI();
                    if (UsesSlideRenderer(Images[field]))
                        BindSlideRendererSource(Images[field]);
                }
            }
        } = 0;
        private bool selectingImagesByMouse;
        public Tools tools { get { return App.tools; } }
        public string filepath = "";
        public int serie = 0;
        public int minSizeX = 50;
        public int minSizeY = 20;
        public bool loopZ = true;
        public bool loopT = true;
        public bool loopC = true;
        private AForge.Rectangle overview;
        public Rectangle OverView
        {
            get { return overview; }
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowStage { get; set; }
        private double pxWmicron = 0.004;
        private double pxHmicron = 0.004;
        AForge.SizeF scale = new AForge.SizeF(1, 1);
        /// > Sets the coordinate of the image to the specified Z, C, and T values
        /// 
        /// @param z the z-coordinate of the image
        /// @param c channel
        /// @param t time
        /// 
        /// @return The method is returning the value of the zBar.Value, cBar.Value, and tBar.Value.
        private bool initializingCoordinates;
        public void SetCoordinate(int z, int c, int t)
        {
            if (IsDisposed)
                return;

            if (InvokeRequired)
            {
                BeginInvoke(new MethodInvoker(() => SetCoordinate(z, c, t)));
                return;
            }

            if (SelectedImage == null)
                return;

            int targetZ = Math.Clamp(z, zBar.Minimum, zBar.Maximum);
            int targetC = Math.Clamp(c, cBar.Minimum, cBar.Maximum);
            int targetT = Math.Clamp(t, tBar.Minimum, tBar.Maximum);

            initializingCoordinates = true;
            if (zBar.Value != targetZ)
                zBar.Value = targetZ;
            if (cBar.Value != targetC)
                cBar.Value = targetC;
            if (tBar.Value != targetT)
                tBar.Value = targetT;
            initializingCoordinates = false;
            SelectedImage.Coordinate = new ZCT(targetZ, targetC, targetT);
            RestartRecordedTime();
            UpdateView();
        }
        /// It returns the coordinate of the selected image
        /// 
        /// @return The Coordinate property of the SelectedImage object.
        public ZCT GetCoordinate()
        {
            if (SelectedImage != null)
                return SelectedImage.Coordinate;
            else
                return new ZCT();
        }
        /// This function adds an image to the list of images, and then updates the GUI to reflect the
        /// new image
        /// 
        /// @param BioImage This is a class that contains the image data, and some other information
        /// about the image.
        public void AddImage(BioImage im)
        {
            ZCT initialCoordinate = new ZCT(im.Coordinate.Z, im.Coordinate.C, im.Coordinate.T);
            Images.Add(im);
            SelectedIndex = Images.Count - 1;
            foreach (BioImage image in Images)
                image.selected = ReferenceEquals(image, im);
            centerOnNextResize = true;
            bool c = false;
            double layerResolution = LayerResolution(im);
            foreach (var item in Layers)
            {
                if (item.Resolution == layerResolution)
                    c = true;
            }
            if (!c)
                Layers.Add(new Layer(layerResolution));
            if (im.isPyramidal)
            {
                hScrollBar.Visible = true;
                vScrollBar.Visible = true;
            }
            else
            {
                hScrollBar.Visible = false;
                vScrollBar.Visible = false;
                Tools.selectBoxSize = GetSelectBoxSize();
            }
            InitGUI();
            SetCoordinate(initialCoordinate.Z, initialCoordinate.C, initialCoordinate.T);
            UpdateImages();

            GoToImage(Images.Count - 1);
            QueueInitialCenterAfterLayout(Images.Count - 1);
            if (StageCanvasMode) FitStageImagesForOpening();
            if (FindForm() is TabsView tabs)
                tabs.RegisterOpenedImage(this, im);
        }

        private void QueueInitialCenterAfterLayout(int imageIndex)
        {
            if (!IsHandleCreated)
                return;
            BeginInvoke(new System.Action(() =>
            {
                if (IsDisposed || !centerOnNextResize || imageIndex >= Images.Count)
                    return;
                centerOnNextResize = false;
                if (StageCanvasMode) FitStageImagesForOpening();
                else GoToImage(imageIndex);
            }));
        }
        /// <summary>
        /// It takes a large image, resizes it to a small image, and then displays it.
        /// </summary>

        private static int GetPreviewLevel(BioImage image)
        {
            if (image == null || image.Resolutions.Count == 0)
                return 0;

            int nativeLevelCount = image.PyramidNativeLevelCount > 0
                ? Math.Min(image.PyramidNativeLevelCount, image.Resolutions.Count)
                : image.Resolutions.Count;
            return Math.Max(0, nativeLevelCount - 1);
        }
        ///Declaring a variable called showControls and setting it to true. */
        private bool showControls = true;
        ///Setting the visibility of the trackBarPanel. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowControls
        {
            get => showControls;
            set
            {
                showControls = value;
                trackBarPanel.Visible = value;
                hideControlsToolStripMenuItem1.Text = value ? "Hide Controls" : "Show Controls";
                showControlsToolStripMenuItem.Text = value ? "Hide Controls" : "Show Controls";
                PerformLayout();
                UpdateView();
            }
        }
        ///Declaring a variable called showStatus and setting it to true. */
        private bool showStatus = true;
        ///Setting the value of the property ShowStatus. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowStatus
        {
            get => showStatus;
            set
            {
                showStatus = value;
                statusPanel.Visible = value;
                hideControlsToolStripMenuItem.Text = value ? "Hide Status" : "Show Status";
                PerformLayout();
                UpdateView();
            }
        }
        /// <summary>
        /// Only used when opening stacks.
        /// </summary>

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double PxWmicron
        {
            get
            {
                return pxWmicron;
            }
            set
            {
                pxWmicron = value;
            }
        }
        /// <summary>
        /// Only used when opening stacks.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double PxHmicron
        {
            get
            {
                return pxHmicron;
            }
            set
            {
                pxHmicron = value;
            }
        }
        public enum ViewMode
        {
            Raw,
            Filtered,
            RGBImage,
            Emission,
        }
        private ViewMode viewMode = ViewMode.Filtered;
        ///Setting the view mode of the application. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ViewMode Mode
        {
            get
            {
                return viewMode;
            }
            set
            {
                viewMode = value;
                //If view mode is changed we update.
                update = true;
                UpdateImages();
                App.tabsView.UpdateViewMode(viewMode);
                UpdateView();
                UpdateOverlay();
                if (viewMode == ViewMode.RGBImage)
                {
                cBar.Value = 0;
                rgbBoxsPanel.BringToFront();
                cBar.SendToBack();
                cLabel.SendToBack();
                BringRenderSurfacesToFront();
                }
                else
                if (viewMode == ViewMode.Filtered)
                {
                rgbBoxsPanel.SendToBack();
                cBar.BringToFront();
                cLabel.BringToFront();
                BringRenderSurfacesToFront();
                }
                else
                if (viewMode == ViewMode.Raw)
                {
                rgbBoxsPanel.SendToBack();
                cBar.BringToFront();
                cLabel.BringToFront();
                BringRenderSurfacesToFront();
                }
                else
                {
                cBar.Value = 0;
                rgbBoxsPanel.BringToFront();
                cBar.SendToBack();
                cLabel.SendToBack();
                BringRenderSurfacesToFront();
                }
            }
        }
        ///A property that returns the filepath. */
        public string Path
        {
            get
            {
                return filepath;
            }
        }
        ///A property that returns the R channel of the selected image. */
        public Channel RChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[0]];
            }
        }
        ///A property that returns the G channel of the image. */
        public Channel GChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[1]];
            }
        }
        ///Getting the B channel of the image. */
        public Channel BChannel
        {
            get
            {
                return SelectedImage.Channels[SelectedImage.rgbChannels[2]];
            }
        }
        PointD origin = new PointD(0, 0);
        bool hardwareAcceleration = true;
        public bool OpenSlide
        {
            get { if (SelectedImage.SlideBase == null) return true; else return false; }
        }
        public int? MacroResolution { get { return SelectedImage.MacroResolution; } }
        public int? LabelResolution { get { return SelectedImage.LabelResolution; } }
        public int ViewWidth
        {
            get
            {
                if ((StageCanvasMode || SelectedImage != null && !SelectedImage.isPyramidal) &&
                    viewpanel != null && viewpanel.ClientSize.Width > 1)
                    return viewpanel.ClientSize.Width;
                return gl.Width;
            }
        }
        public int ViewHeight
        {
            get
            {
                if ((StageCanvasMode || SelectedImage != null && !SelectedImage.isPyramidal) &&
                    viewpanel != null && viewpanel.ClientSize.Height > 1)
                    return viewpanel.ClientSize.Height;
                return gl.Height;
            }
        }
        ///A property of the class PointD. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD Origin
        {
            get { return origin; }
            set
            {
                origin = value;
                update = true;
                UpdateView();
            }
        }
        ///Setting the value of the pyramidalOrigin variable. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD PyramidalOrigin
        {
            get
            {
                if (SelectedImage != null)
                    return SelectedImage.PyramidalOrigin;
                else
                    return new PointD(0, 0);
            }
            set
            {
                SelectedImage.PyramidalOrigin = value;
            }
        }
        ///A property of the class ImageViewer. It is a getter and setter for the resolution of the image.
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public double Resolution
        {
            get
            {
                if (SelectedImage == null)
                    return 1;
                return SelectedImage.Resolution;
            }
            set
            {
                SelectedImage.Resolution = value;
                if (SelectedImage.Type == BioImage.ImageType.well)
                    SelectedImage.Level = (int)value;
            }
        }

        /// <summary>
        /// Current level when viewing whole-slide and pyramidal images.
        /// </summary>
        public int Level
        {
            get
            {
                if (SelectedImage != null)
                    return SelectedImage.Level;
                else
                    return 0;
            }
        }
        /// <summary>
        /// Scale when opening image stacks.
        /// </summary>
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public new AForge.SizeF Scale
        {
            get
            {
                return scale;
            }
            set
            {
                scale = value;
                update = true;
                UpdateView();
                Tools.selectBoxSize = GetSelectBoxSize();
            }
        }
        ///A property that returns a ContextMenuStrip object. */
        public ContextMenuStrip ViewContextMenu
        {
            get
            {
                return contextMenuStrip;
            }
        }
        /// "If the user has selected a channel, then set the channel to the selected index, otherwise
        /// set it to 0."
        /// 
        /// The above function is called when the user changes the channel selection
        private readonly bool[] rgbEnabled = { true, true, true };
        private bool initializingRgbSelectors;
        private BioImage rgbSelectorImage;

        private int[] SelectedRgbChannels(BioImage image) => Enumerable.Range(0, 3)
            .Select(i => rgbEnabled[i] ? image.rgbChannels[i] : -1).ToArray();

        public void UpdateRGBChannels()
        {
            if (SelectedImage == null) return;
            System.Windows.Forms.ComboBox[] boxes = { channelBoxR, channelBoxG, channelBoxB };
            for (int i = 0; i < boxes.Length; i++)
            {
                rgbEnabled[i] = boxes[i].SelectedIndex > 0;
                if (rgbEnabled[i]) SelectedImage.rgbChannels[i] = boxes[i].SelectedIndex - 1;
            }
        }

        private bool timeEnabled = false;
        private int zfps;
        ///Setting the interval of the timer to the value of the fps. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int ZFps
        {
            get
            {
                return zfps;
            }
            set
            {
                zfps = value;
                float f = value;
                zTimer.Interval = (int)Math.Floor(1000 / f);
            }
        }
        private int timefps = 60;
        ///Setting the interval of the timer to the value of the timefps variable. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int TimeFps
        {
            get
            {
                return timefps;
            }
            set
            {
                timefps = value;
                float f = value;
                SetFixedTimeInterval((int)Math.Floor(1000 / f), useFixedPlayback: true);
            }
        }
        private int cfps;
        ///Setting the interval of the timer to the inverse of the fps. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int CFps
        {
            get
            {
                return cfps;
            }
            set
            {
                cfps = value;
                float f = value;
                cTimer.Interval = (int)Math.Floor(1000 / f);
            }
        }
        /// It initializes the GUI
        /// 
        /// @return The image is being returned.
        public void InitGUI()
        {
            if (playTimeToolStripMenu.Checked && !ReferenceEquals(timePlaybackImage, SelectedImage))
                StopTimePlayback();
            if (SelectedImage == null)
                return;
            ZCT coordinate = new ZCT(SelectedImage.Coordinate.Z, SelectedImage.Coordinate.C, SelectedImage.Coordinate.T);
            initializingCoordinates = true;
            ZarrChannelView.InitializeChannels(SelectedImage);
            zBar.Maximum = Math.Max(0, SelectedImage.SizeZ - 1);
            if (!SelectedImage.IsZarrSource && SelectedImage.Buffers.Count > 0 && SelectedImage.Buffers[0].RGBChannelsCount == 3)
                cBar.Maximum = 0;
            else
                cBar.Maximum = Math.Max(0, SelectedImage.SizeC - 1);
            if (SelectedImage.SizeT > 1)
            {
                tBar.Maximum = Math.Max(0, SelectedImage.SizeT - 1);
                tBar.Enabled = true;
                timeEnabled = true;
            }
            else
            {
                tBar.Enabled = false;
                timeEnabled = false;
                tBar.Maximum = Math.Max(0, SelectedImage.SizeT - 1);
            }
            //rgbPictureBox.Image = image.plane.GetBitmap();
            //we clear the channel comboboxes incase we have channels from previous loaded image.
            bool sameImage = ReferenceEquals(rgbSelectorImage, SelectedImage);
            rgbSelectorImage = SelectedImage;
            bool[] previousEnabled = (bool[])rgbEnabled.Clone();
            int[] previousChannels = (int[])SelectedImage.rgbChannels.Clone();
            initializingRgbSelectors = true;
            channelBoxR.Items.Clear();
            channelBoxG.Items.Clear();
            channelBoxB.Items.Clear();

            channelBoxR.Items.Add("");
            channelBoxG.Items.Add("");
            channelBoxB.Items.Add("");
            foreach (Channel ch in SelectedImage.Channels)
            {
                channelBoxR.Items.Add(ch);
                channelBoxG.Items.Add(ch);
                channelBoxB.Items.Add(ch);
            }
            System.Windows.Forms.ComboBox[] rgbBoxes = { channelBoxR, channelBoxG, channelBoxB };
            int count = SelectedImage.Channels.Count;
            for (int i = 0; i < rgbBoxes.Length; i++)
                rgbBoxes[i].SelectedIndex = count == 0 || (sameImage && !previousEnabled[i]) ? 0 :
                    (sameImage ? Math.Clamp(previousChannels[i], 0, count - 1) : (i < count ? i : 0)) + 1;
            initializingRgbSelectors = false;
            zBar.Value = Math.Clamp(coordinate.Z, zBar.Minimum, zBar.Maximum);
            cBar.Value = Math.Clamp(coordinate.C, cBar.Minimum, cBar.Maximum);
            tBar.Value = Math.Clamp(coordinate.T, tBar.Minimum, tBar.Maximum);
            SelectedImage.Coordinate = new ZCT(zBar.Value, cBar.Value, tBar.Value);
            initializingCoordinates = false;
            UpdateRGBChannels();

            init = true;
        }
        /// This function is called from the Unity Editor when the user changes the size of the select
        /// box
        /// 
        /// @param size The size of the box that will be drawn around the ROI.
        public void UpdateSelectBoxSize(float size)
        {
            ROI.selectBoxSize = size;
            UpdateToolSelectBoxSize();
        }

        private const float MinSelectBoxScreenSize = 8f;
        private const float MinSelectionHitScreenSize = 8f;

        private float GetSelectBoxSize()
        {
            return GetSelectBoxSizeForScreenPixels(MinSelectBoxScreenSize);
        }

        private float GetSelectBoxSizeForScreenPixels(float minScreenSize)
        {
            if (StageCanvasMode)
            {
                double units = stageUnitsPerPixel;
                if (SelectedImage?.isPyramidal == true &&
                    (SelectedImage.OpenSlideBase?.Schema ?? SelectedImage.SlideBase?.Schema) is { } schema)
                    units *= schema.Extent.Width / StageBounds(SelectedImage).W;
                return (float)(Math.Max(ROI.selectBoxSize, minScreenSize) * units);
            }
            if (SelectedImage != null && SelectedImage.isPyramidal)
            {
                float logicalSize = Math.Max(ROI.selectBoxSize, minScreenSize);
                double resolution = Resolution;
                if (resolution <= 0 || double.IsNaN(resolution) || double.IsInfinity(resolution))
                    resolution = 1;
                return (float)(logicalSize * resolution);
            }

            float zoom = Math.Abs(Scale.Width);
            if (zoom <= 0 || float.IsNaN(zoom) || float.IsInfinity(zoom))
                zoom = 1f;

            double pixelSize = Math.Min(PxWmicron, PxHmicron);
            if (pixelSize <= 0 || double.IsNaN(pixelSize) || double.IsInfinity(pixelSize))
                pixelSize = 1;

            float screenSize = Math.Max(ROI.selectBoxSize, minScreenSize);
            return (float)(screenSize / (zoom * pixelSize));
        }

        private void UpdateToolSelectBoxSize()
        {
            Tools.selectBoxSize = GetSelectBoxSize();
        }
        /// If hardware acceleration is enabled, render the frame. Otherwise, set a flag to update the
        /// overlay and invalidate the overlay picture box
        /// 
        /// @return The return value is the value of the last expression evaluated in the method.
        public void UpdateOverlay()
        {
            if (StageCanvasMode)
            {
                viewpanel.Invalidate();
                return;
            }
            UpdateToolSelectBoxSize();
            if (SelectedImage != null && UsesSlideRenderer(SelectedImage))
            {
                RefreshPyramidalOverlayTexture();
                gl.Invalidate();
                overviewPanel.Invalidate();
            }
            else
                viewpanel.Invalidate();
        }
        /// It updates the status bar of the image viewer
        /// 
        /// @return The statusLabel.Text is being returned.
        public void UpdateStatus()
        {
            BioImage image = OverviewSelectedImage;
            if (image == null)
            {
                statusLabel.Text = string.Empty;
                return;
            }
            string res = "";
            if (image.Type == BioImage.ImageType.well)
                res = $"Well:{image.Level}";
            else if (image.isPyramidal)
            {
                double resolution = StageCanvasMode ? StageSchemaResolution(image) : image.Resolution;
                res = $"Res.:{resolution:G4}";
                int? level = !StageCanvasMode ? image.Level
                    : stageDisplayedLevel is { } displayed && ReferenceEquals(displayed.Image, image) ? displayed.Level : null;
                if (level is int currentLevel)
                {
                    res += $" Level:{currentLevel}";
                    if (image.PyramidNativeLevelCount > 0 && currentLevel >= image.PyramidNativeLevelCount)
                        res += " (preview)";
                }
            }
            // Pyramidal buffers may be 32-bit display previews of 48-bit source pixels.
            string pixelFormat = image.isPyramidal && image.Resolutions.Count > 0
                ? image.Resolutions[0].PixelFormat.ToString()
                : image.Buffers.Count > 0
                    ? image.Buffers[0].PixelFormat.ToString()
                    : image.Resolutions.Count > 0
                        ? image.Resolutions[0].PixelFormat.ToString()
                        : "";
            string position = StageCanvasMode
                ? $"({StageViewport().X:0.##}, {StageViewport().Y:0.##})"
                : image.isPyramidal
                ? $"({image.PyramidalOrigin.X:0.##}, {image.PyramidalOrigin.Y:0.##})"
                : $"({-Origin.X:0.##}, {-Origin.Y:0.##})";
            PointD displayLocation = StageCanvasMode
                ? new PointD(StageBounds(image).X, StageBounds(image).Y)
                : new PointD(image.Volume.Location.X, image.Volume.Location.Y);
            string location = $"({displayLocation.X:0.##}, {displayLocation.Y:0.##})";
            string plane = $"{zBar.Value + 1}/{zBar.Maximum + 1}";
            if (Mode != ViewMode.RGBImage)
                plane += $", {cBar.Value + 1}/{cBar.Maximum + 1}";
            if (timeEnabled)
                plane += $", {tBar.Value + 1}/{tBar.Maximum + 1}";
            string cursor = ReferenceEquals(mouseStatusImage, image) && mousePoint.Length != 0
                ? $"{mousePoint}{mouseColor}, " : string.Empty;
            statusLabel.Text = $"{plane}, {cursor}{pixelFormat}, Origin: {position}, {location} {res}";
        }
        /// If hardware acceleration is enabled, render the frame. Otherwise, invalidate the picture
        /// box.
        /// 
        /// @return The method is returning void.
        public void UpdateView(bool refreshImages = true, bool panOnly = false)
        {
            if (StageCanvasMode)
            {
                if (IsDisposed || Disposing) return;
                if (InvokeRequired)
                {
                    BeginInvoke(new MethodInvoker(() => UpdateView(refreshImages, panOnly)));
                    return;
                }

                UpdateStatus();
                // The live slide and capture previews can be present without an open image.
                // Prune closed image resources without resetting the stage canvas.
                if (refreshImages || Images.Count == 0)
                    UpdateStageImages();
                else
                {
                    UpdateRenderSurfaceMode();
                    viewpanel.Invalidate();
                }
                return;
            }
            if (panOnly && SelectedImage != null && UsesSlideRenderer(SelectedImage))
            {
                UpdateStatus();
                UpdateImages(panOnly: true);
                overviewPanel.Invalidate();
                return;
            }
            UpdateStatus();
            update = true;
            UpdateToolSelectBoxSize();
            if (refreshImages)
                UpdateImages();
            UpdateRenderSurfaceMode();
            UpdateScrollBars();
            overviewPanel.Invalidate();
            if (SelectedImage != null && UsesSlideRenderer(SelectedImage))
            {
                RefreshPyramidalOverlayTexture();
                gl.Invalidate();
                overviewPanel.Invalidate();
            }
            else
                viewpanel.Invalidate();
        }
        /// It draws the images and annotations to the screen
        /// 
        /// @return A Bitmap
        /*
        public void RenderFrame()
        {
            if (!update)
                return;
            drawing = true;
            if (dBitmaps.Count != Images.Count)
                UpdateImages();
            if (HardwareAcceleration && sk != null)
            {
                Plugins.Render(this, sk);
                sk.BeginDraw();
                sk.RenderTarget2D.Clear(new RawColor4(1.0f, 1.0f, 1.0f, 1.0f));
                RectangleF rg = ToScreenRect(PointD.MinX, PointD.MinY, PointD.MaxX - PointD.MinX, PointD.MaxY - PointD.MinY);
                //dx.RenderTarget2D.Transform = SharpDX.Matrix3x2.Rotation((float)Math.PI);
                SharpDX.Direct2D1.SolidColorBrush pen = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(1.0f, 0.0f, 0.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush red = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(1.0f, 0.0f, 0.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush green = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(0.0f, 1.0f, 0.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush mag = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(1.0f, 0.0f, 1.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush blue = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(0.0f, 0.0f, 1.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush b = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(1.0f, 1.0f, 0.0f, 1.0f));
                SharpDX.Direct2D1.SolidColorBrush gray = new SharpDX.Direct2D1.SolidColorBrush(sk.RenderTarget2D, new RawColor4(0.5f, 0.5f, 0.5f, 1.0f));

                sk.RenderTarget2D.FillRectangle(ToSKRect(rg.X, rg.Y, rg.Width, rg.Height), gray);
                for (int x = 0; x < Images.Count; x++)
                {
                    if (!IsLayerEnabled(Images[x].PhysicalSizeX) && !Images[x].isPyramidal)
                        continue;
                    RectangleF r = ToScreenRect(Images[x].Volume.Location.X, Images[x].Volume.Location.Y, Images[x].Volume.Width, Images[x].Volume.Height);
                    double w = ToViewW(ViewWidth);
                    double h = ToViewH(ViewHeight);
                    RectangleF rge = new RectangleF((float)((-Origin.X) - (w / 2)), (float)((-Origin.Y) - (h / 2)), (float)(Math.Abs(w)), (float)(Math.Abs(h)));
                    RectangleF rec = new RectangleF((float)Images[x].Volume.Location.X, (float)Images[x].Volume.Location.Y, (float)Images[x].Volume.Width, (float)Images[x].Volume.Height);
                    //if (rge.IntersectsWith(rec))
                    sk.RenderTarget2D.DrawBitmap(dBitmaps[x], ToSKRect(r.X, r.Y, r.Width, r.Height), 1.0f, SharpDX.Direct2D1.BitmapInterpolationMode.Linear);
                    if (x == SelectedIndex)
                        sk.RenderTarget2D.DrawRectangle(ToSKRect(r.X, r.Y, r.Width, r.Height), blue);
                }
                bool bounds = showBounds;
                bool labels = showText;
                foreach (BioImage bi in Images)
                {
                    if (!IsLayerEnabled(bi.PhysicalSizeX) && !bi.isPyramidal)
                        continue;
                    foreach (ROI an in bi.Annotations)
                    {
                        if (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline)
                        {
                            if (zBar.Value != an.coord.Z || tBar.Value != an.coord.T)
                                continue;
                        }
                        else if (zBar.Value != an.coord.Z || cBar.Value != an.coord.C || tBar.Value != an.coord.T)
                            continue;
                        float w = Math.Abs(Scale.Width);
                        Font fo = new Font(new FontFamily(an.family), (float)((an.strokeWidth / w) * an.fontSize));
                        PointF pc = new PointF((float)(an.BoundingBox.X + (an.BoundingBox.W / 2)), (float)(an.BoundingBox.Y + (an.BoundingBox.H / 2)));
                        float width = (float)an.strokeWidth / w;
                        if (width <= 0)
                            width = 1;
                        sk.RenderTarget2D.StrokeWidth = width;
                        if (an.Selected)
                            b.Color = new RawColor4(1.0f, 0.0f, 1.0f, 1.0f);
                        else
                            b.Color = new RawColor4((float)an.strokeColor.R / 255f, (float)an.strokeColor.G / 255f, (float)an.strokeColor.B / 255f, 1.0f);
                        if (an.type == ROI.Type.Point)
                        {
                            PointD pf = ToScreenSpace(an.Points[0]);
                            SharpDX.Direct2D1.Ellipse dot = new SharpDX.Direct2D1.Ellipse(new RawVector2((float)pf.X, (float)pf.Y), 2f, 2f);
                            sk.RenderTarget2D.FillEllipse(dot, b);
                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }
                        }
                        else
                        if (an.type == ROI.Type.Line)
                        {
                            PointD pf = ToScreenSpace(an.GetPoint(0));
                            PointD pf2 = ToScreenSpace(an.GetPoint(1));
                            sk.RenderTarget2D.DrawLine(new RawVector2((float)pf.X, (float)pf.Y), new RawVector2((float)pf2.X, (float)pf2.Y), b);
                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }
                        }
                        else
                        if (an.type == ROI.Type.Rectangle && an.BoundingBox.W > 0 && an.BoundingBox.H > 0)
                        {
                            RectangleF rec = ToScreenSpace(an.BoundingBox);
                            sk.RenderTarget2D.DrawRectangle(ToSKRect(rec.X, rec.Y, rec.Width, rec.Height), red);
                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }
                        }
                        else
                        if (an.type == ROI.Type.Ellipse)
                        {
                            RectangleF r = ToScreenSpace(an.BoundingBox);
                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            RawRectangleF rf = ToSKRect(rfs[0].X, rfs[0].Y, rfs[0].Width, rfs[0].Height);
                            SharpDX.Direct2D1.Ellipse e = new SharpDX.Direct2D1.Ellipse(new RawVector2(rf.Left + (Math.Abs(r.Width) / 2) - (rfs[0].Width / 2), rf.Top + (Math.Abs(r.Height) / 2) - (rfs[0].Height / 2)), -r.Width / 2, -r.Height / 2);
                            sk.RenderTarget2D.DrawEllipse(e, b);
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }
                        }
                        else
                        if (an.type == ROI.Type.Polygon && an.closed)
                        {
                            RawVector2 pf;
                            RawVector2 pf2;
                            for (int i = 0; i < an.Points.Count - 1; i++)
                            {
                                pf = new RawVector2((float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).X, (float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).Y);
                                pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).X, (float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).Y);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                            }
                            pf = new RawVector2((float)ToScreenSpace(an.GetPoint(0)).X, (float)ToScreenSpace(an.GetPoint(0)).Y);
                            pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(an.Points.Count - 1)).X, (float)ToScreenSpace(an.GetPoint(an.Points.Count - 1)).Y);
                            sk.RenderTarget2D.DrawLine(pf, pf2, b);

                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }
                        }
                        else
                        if ((an.type == ROI.Type.Polygon && !an.closed) || an.type == ROI.Type.Polyline)
                        {
                            RawVector2 pf;
                            RawVector2 pf2;
                            for (int i = 0; i < an.Points.Count - 1; i++)
                            {
                                pf = new RawVector2((float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).X, (float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).Y);
                                pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).X, (float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).Y);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                            }

                            RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                            for (int i = 0; i < rfs.Length; i++)
                            {
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                            }

                        }
                        else
                        if (an.type == ROI.Type.Freeform && an.closed)
                        {
                            RawVector2 pf;
                            RawVector2 pf2;
                            for (int i = 0; i < an.Points.Count - 1; i++)
                            {
                                pf = new RawVector2((float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).X, (float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).Y);
                                pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).X, (float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).Y);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                            }
                            pf = new RawVector2((float)ToScreenSpace(an.GetPoint(0)).X, (float)ToScreenSpace(an.GetPoint(0)).Y);
                            pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(an.Points.Count - 1)).X, (float)ToScreenSpace(an.GetPoint(an.Points.Count - 1)).Y);
                            sk.RenderTarget2D.DrawLine(pf, pf2, b);
                            if (an.Selected)
                            {
                                RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                                for (int i = 0; i < rfs.Length; i++)
                                {
                                    sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                                }
                            }
                        }
                        else
                        if (an.type == ROI.Type.Freeform && !an.closed)
                        {
                            RawVector2 pf;
                            RawVector2 pf2;
                            for (int i = 0; i < an.Points.Count - 1; i++)
                            {
                                pf = new RawVector2((float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).X, (float)ToScreenSpace(an.GetPoint(i).X, an.GetPoint(i).Y).Y);
                                pf2 = new RawVector2((float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).X, (float)ToScreenSpace(an.GetPoint(i + 1).X, an.GetPoint(i + 1).Y).Y);
                                sk.RenderTarget2D.DrawLine(pf, pf2, b);
                            }
                            if (an.Selected)
                            {
                                RectangleF[] rfs = ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize));
                                for (int i = 0; i < rfs.Length; i++)
                                {
                                    sk.RenderTarget2D.DrawRectangle(ToSKRect(rfs[i].X, rfs[i].Y, rfs[i].Width, rfs[i].Height), red);
                                }
                            }
                        }
                        if (an.type == ROI.Type.Label)
                        {
                            using Font labelFont = GetScaledLabelFont(an, (float)w);
                            System.Drawing.Size textSize = System.Windows.Forms.TextRenderer.MeasureText(an.Text ?? string.Empty, labelFont);
                            System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                            float tx = rec.X + ((rec.Width - textSize.Width) / 2f);
                            float ty = rec.Y + ((rec.Height - textSize.Height) / 2f);
                            RawRectangleF r = ToSKRect(tx, ty, textSize.Width, textSize.Height);
                            SharpDX.DirectWrite.TextFormat tex = new SharpDX.DirectWrite.TextFormat(sk.FactoryDWrite, an.family.ToString(), an.fontSize);
                            sk.RenderTarget2D.DrawText(an.Text ?? string.Empty, tex, r, b);
                            tex.Dispose();
                            sk.RenderTarget2D.DrawRectangle(ToSKRect(rec.X, rec.Y, rec.Width, rec.Height), red);
                        }
                        if (labels)
                        {
                            if (an.Text != null && an.type != ROI.Type.Label)
                            {
                                System.Drawing.Size s = TextRenderer.MeasureText(an.Text, new Font(an.family, an.fontSize));
                                //Lets draw the text of this ROI in the middle of the ROI.
                                float fw = ((float)an.BoundingBox.X + ((float)an.BoundingBox.W / 2)) - ((float)s.Width / 2);
                                float fh = ((float)an.BoundingBox.Y + ((float)an.BoundingBox.H / 2)) - ((float)s.Height / 2);
                                RawRectangleF r = ToSKRect(fw, fh, s.Width, s.Height);
                                SharpDX.DirectWrite.TextFormat tex = new SharpDX.DirectWrite.TextFormat(sk.FactoryDWrite, an.family.ToString(), an.fontSize);
                                sk.RenderTarget2D.DrawText(an.Text, tex, r, b);
                                tex.Dispose();
                            }
                        }
                        if (bounds)
                        {
                            if (an.type == ROI.Type.Point)
                            {
                                PointD pt = ToScreenSpace(an.Points[0]);
                                SharpDX.Direct2D1.Ellipse dot = new SharpDX.Direct2D1.Ellipse(new RawVector2((float)pt.X, (float)pt.Y), 2f, 2f);
                                sk.RenderTarget2D.FillEllipse(dot, green);
                            }
                            else if (an.type == ROI.Type.Label)
                            {
                                System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rec.X, rec.Y, rec.Width, rec.Height), green);
                            }
                            else
                            {
                                RectangleF r = ToScreenSpace(an.BoundingBox);
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(r.X, r.Y, r.Width, r.Height), green);
                            }
                        }
                        if (an.Selected)
                        {
                            if (an.type == ROI.Type.Point)
                            {
                                PointD pt = ToScreenSpace(an.Points[0]);
                                SharpDX.Direct2D1.Ellipse dot = new SharpDX.Direct2D1.Ellipse(new RawVector2((float)pt.X, (float)pt.Y), 2f, 2f);
                                sk.RenderTarget2D.FillEllipse(dot, mag);
                                continue;
                            }
                            else if (an.type == ROI.Type.Label)
                            {
                                System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                                sk.RenderTarget2D.DrawRectangle(ToSKRect(rec.X, rec.Y, rec.Width, rec.Height), mag);
                                continue;
                            }

                            //Lets draw the selected bounding box.
                            RectangleF r = ToScreenSpace(an.BoundingBox);
                            sk.RenderTarget2D.DrawRectangle(ToSKRect(r.X, r.Y, r.Width, r.Height), mag);

                            //Lets draw the selectBoxes.
                            List<RectangleD> rects = new List<RectangleD>();
                            RectangleD[] sels = an.GetSelectBoxes(Tools.selectBoxSize);
                            for (int i = 0; i < an.selectedPoints.Count; i++)
                            {
                                if (an.selectedPoints[i] < an.GetPointCount())
                                {
                                    rects.Add(sels[an.selectedPoints[i]]);
                                }
                            }
                            if (rects.Count > 0)
                            {
                                for (int i = 0; i < rects.Count; i++)
                                {
                                    RectangleF ri = ToScreenSpace(rects[i]);
                                    sk.RenderTarget2D.DrawRectangle(ToSKRect(ri.X, ri.Y, ri.Width, ri.Height), blue);
                                }
                            }
                            rects.Clear();
                        }

                    }
                }
                if (ShowStage)
                {
                    AForge.RectangleD re = Microscope.GetViewRectangle(false);
                    RectangleF vr = ToScreenRect(re.X, re.Y, re.W, re.H);
                    RawRectangleF rr = ToSKRect(vr.X, vr.Y, vr.Width, vr.Height);
                    sk.RenderTarget2D.DrawRectangle(rr, red);
                }

                if(Tools.currentTool!=null)
                if (Tools.currentTool.type == Tools.Tool.Type.rectSel || Tools.currentTool.type == Tools.Tool.Type.rect)// && Modifiers == ModifierType.Button1Mask)
                {
                    var recd = ToScreenRect(Tools.currentTool.Rectangle.X, Tools.currentTool.Rectangle.Y, Tools.currentTool.Rectangle.W, Tools.currentTool.Rectangle.H);
                    sk.RenderTarget2D.DrawRectangle(ToSKRect((float)recd.X, (float)recd.Y, (float)recd.Width, (float)recd.Height), blue);
                }
                pen.Dispose();
                red.Dispose();
                mag.Dispose();
                green.Dispose();
                blue.Dispose();
                gray.Dispose();
                b.Dispose();
                sk.EndDraw();
            }
            drawing = false;
        }
        */
        /// > Update the status of the application and then render the frame
        /// 
        /// @param refresh boolean
        public void UpdateViewLegacy(bool refresh)
        {
            UpdateStatus();
            update = refresh;
            if (update)
            {
                gl.Invalidate();
                overviewPanel.Invalidate();
            }
        }
        /// It takes a list of images, and for each image, it gets the image at the current Z, C, T
        /// coordinates, and then converts it to a bitmap
        /// 
        /// @return A Bitmap
        private int zarrRgbRequest;
        public async void UpdateImages(bool updatePyramidal = true, bool panOnly = false)
        {
            if (SelectedImage == null)
                return;
            if (StageCanvasMode)
            {
                UpdateStageImages();
                return;
            }
            if (!panOnly)
            {
                App.channelsTool?.RefreshHistogram();
                UpdateRenderSurfaceMode();
            }
            if (UsesSlideRenderer(SelectedImage))
            {
                if (!IsLayerEnabled(SelectedImage))
                {
                    gl.SetTilesToRender(Array.Empty<TileRenderInfo>());
                    gl.RequestRedraw();
                    UpdateOverviewVisibility();
                    return;
                }
                if (!panOnly) InitPreview();
                if (!updatePyramidal || gl.Width <= 1 || gl.Height <= 1)
                    return;
                SelectedImage.PyramidalOrigin = PyramidalOrigin;
                SelectedImage.PyramidalSize = new AForge.Size(gl.Width, gl.Height);

                // Use the new renderer - no more ReadPixels!
                BindSlideRendererSource(SelectedImage);
                try
                {
                    var image = SelectedImage;
                    ZCT coordinate = GetCoordinate();
                    int[]? rgbSelection = Mode == ViewMode.RGBImage ? SelectedRgbChannels(image) : null;
                    BioImage? directZarr = image.IsZarrSource && Mode is (ViewMode.Filtered or ViewMode.RGBImage)
                        ? image : null;
                    if (directZarr != null)
                        rgbSelection = ZarrChannelView.SelectDisplayChannels(image, coordinate.C, rgbSelection);

                    await slideRenderer.UpdateViewAsync(
                        PyramidalOrigin,
                        gl.Width,
                        gl.Height,
                        Resolution,
                        coordinate,
                        directZarr,
                        rgbSelection
                    );
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not update slide view: {ex}");
                }
                RefreshPyramidalOverlayTexture();
                UpdateScrollBars();
                // Pyramidal images are drawn from tiles, not the full-plane buffers below.
                return;
            }

            if (SelectedImage.IsZarrSource &&
                (Mode == ViewMode.RGBImage || Mode == ViewMode.Filtered) &&
                Images.Count == 1 && SelectedImage.levels?.Count > 0)
            {
                var image = SelectedImage;
                var requestedMode = Mode;
                int request = ++zarrRgbRequest;
                int width = image.Buffers[0].SizeX, height = image.Buffers[0].SizeY;
                try
                {
                    ZCT coordinate = GetCoordinate();
                    int[] channels = ZarrChannelView.SelectDisplayChannels(image, coordinate.C,
                        requestedMode == ViewMode.RGBImage ? SelectedRgbChannels(image) : null);
                    byte[] rgba = await ZarrChannelView.ReadRgbTileAsync(image, 0, 0, 0, width, height,
                        coordinate, channels);
                    if (request != zarrRgbRequest || SelectedImage != image || Mode != requestedMode)
                        return;
                    var frame = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    var data = frame.LockBits(new System.Drawing.Rectangle(0, 0, width, height),
                        System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        for (int i = 0; i < rgba.Length; i += 4)
                            (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
                        for (int row = 0; row < height; row++)
                            Marshal.Copy(rgba, row * width * 4, IntPtr.Add(data.Scan0, row * data.Stride), width * 4);
                    }
                    finally { frame.UnlockBits(data); }
                    foreach (var old in Bitmaps) old?.Dispose();
                    Bitmaps.Clear();
                    Bitmaps.Add(frame);
                    update = true;
                    UpdateRegularOverview();
                    InvalidateView();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine($"Could not render Zarr RGB channels: {ex.Message}");
                }
                return;
            }

            // AForge's filters copy from unmanaged pixel pointers. Missing or disposed
            // buffers have a null pointer, so keep the last frame until pixels are available.
            foreach (BioImage image in Images)
            {
                int index = image.GetFrameIndex(zBar.Value, cBar.Value, tBar.Value);
                bool unavailable = index < 0 || index >= image.Buffers.Count;
                if (!unavailable)
                {
                    var buffers = Mode == ViewMode.Filtered || Mode == ViewMode.Raw
                        ? new[] { image.Buffers[index] }
                        : image.Buffers.AsEnumerable();
                    unavailable = buffers.Any(buffer =>
                        buffer == null || buffer.Bytes == null || buffer.Bytes.Length == 0);
                }
                if (unavailable)
                {
                    System.Diagnostics.Trace.WriteLine($"Image pixels are unavailable: {image.ID}");
                    return;
                }
            }
            for (int i = 0; i < Bitmaps.Count; i++)
            {
                Bitmaps[i].Dispose();
                Bitmaps[i] = null;
            }
            Bitmaps.Clear();
            if (zBar.Maximum != SelectedImage.SizeZ - 1 || tBar.Maximum != SelectedImage.SizeT - 1)
            {
                InitGUI();
            }

            int bi = 0;
            foreach (BioImage b in Images)
            {
                if (b.isPyramidal)
                    b.PyramidalOrigin = PyramidalOrigin;
                b.PyramidalSize = new AForge.Size(gl.Width, gl.Height);
                ZCT coords = new ZCT(zBar.Value, cBar.Value, tBar.Value);
                Bitmap bitmap = null;

                int index = b.Coords[zBar.Value, cBar.Value, tBar.Value];
                if (Mode == ViewMode.Filtered)
                {
                    bitmap = b.GetFiltered(coords, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                }
                else if (Mode == ViewMode.RGBImage)
                {
                    if (b.Buffers[0].RGBChannelsCount == 1)
                    {
                        var planes = new Bitmap[3];
                        for (int color = 0; color < 3; color++)
                        {
                            int channel = Math.Clamp(b.rgbChannels[color], 0, b.SizeC - 1);
                            planes[2 - color] = b.Buffers[b.GetFrameIndex(coords.Z, channel, coords.T)];
                        }
                        bitmap = Bitmap.GetRGBBitmap(planes, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                    }
                    else
                        bitmap = b.GetRGBBitmap(coords, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                }
                else if (Mode == ViewMode.Raw)
                {
                    bitmap = (Bitmap)b.Buffers[index].GetImageRGBA();
                }
                else
                {
                    bitmap = b.GetEmission(coords, b.RChannel.RangeR, b.GChannel.RangeG, b.BChannel.RangeB);
                }
                var display = ToSysBitmap(bitmap);
                if (Mode == ViewMode.RGBImage)
                    MaskRgbComponents(display, rgbEnabled);
                Bitmaps.Add(display);
                bi++;
            }
            UpdateRegularOverview();
            update = true;
            InvalidateView();
        }

        private void UpdateRenderSurfaceMode()
        {
            if (StageCanvasMode)
            {
                if (gl.Parent == viewpanel)
                    viewpanel.Controls.Remove(gl);
                gl.Visible = false;
                hScrollBar.Visible = false;
                vScrollBar.Visible = false;
                overviewPanel.Visible = false;
                PerformLayout();
                return;
            }
            if (SelectedImage == null)
            {
                // The last pyramidal image may have left a live GL surface behind.
                // Invalidate pending tile uploads before its source is disposed.
                if (gl.Parent == viewpanel)
                {
                    slideRenderer?.ClearCache();
                    gl.SetTilesToRender(Array.Empty<TileRenderInfo>());
                    gl.Visible = false;
                    viewpanel.Controls.Remove(gl);
                    gl.ClearOverlayBitmap();
                }
                hScrollBar.Visible = false;
                vScrollBar.Visible = false;
                PerformLayout();
                if (overviewPanel != null)
                    overviewPanel.Visible = false;
                return;
            }

            if (UsesSlideRenderer(SelectedImage))
            {
                if (gl.Parent != viewpanel)
                    viewpanel.Controls.Add(gl);
                if (!gl.Visible)
                    gl.Visible = true;
                BringRenderSurfacesToFront();
            }
            else
            {
                if (gl.Parent == viewpanel)
                {
                    slideRenderer?.ClearCache();
                    gl.SetTilesToRender(Array.Empty<TileRenderInfo>());
                    gl.Visible = false;
                    viewpanel.Controls.Remove(gl);
                    gl.ClearOverlayBitmap();
                }
            }
            hScrollBar.Visible = UsesSlideRenderer(SelectedImage);
            vScrollBar.Visible = UsesSlideRenderer(SelectedImage);
            PerformLayout();
            UpdateOverviewVisibility();
        }
        bool drawing = false;
        public void RemoveImage(int i)
        {
            App.tools?.FinishAnnotationGesture();
            BioImage image = Images[i];
            image.selected = false;
            bool sharedFile = App.tabsView?.IsSharedOpenedFile(this, image) == true;
            if (!sharedFile)
                BioLib.Images.images.Remove(image);
            App.tabsView?.ForgetSharedOpenedFile(this, image);
            if (!sharedFile)
                App.tabsView?.UnregisterOpenedImage(this, image);
            Images.RemoveAt(i);
            RemoveClosedZarrCaptures();
            ++zarrRgbRequest;
            if (Images.Count > 0)
            {
                SelectedIndex = Math.Min(SelectedIndex, Images.Count - 1);
                if (!Images.Any(image => image.selected))
                    Images[SelectedIndex].selected = true;
                UpdateImages();
            }
            else
            {
                if (StageCanvasMode)
                    stageViewportInitialized = false;
                UpdateView(false);
            }
            if (!sharedFile)
            {
                AnnotationHistory.For(image).Clear();
                image.Dispose();
            }
            App.tabsView?.CloseEmptyImageTab(this);
        }
        public void RemoveImages() => RemoveImages(Images.ToArray(), FindForm() as TabsView ?? App.tabsView);

        private void RemoveImages(BioImage[] images, TabsView? tabs)
        {
            App.tools?.FinishAnnotationGesture();
            var ownedImages = new List<BioImage>();
            foreach (BioImage image in images)
            {
                if (!Images.Remove(image) || tabs?.DetachImageFromTab(this, image) == true)
                    continue;

                image.selected = false;
                BioLib.Images.images.Remove(image);
                ownedImages.Add(image);
            }
            RemoveClosedZarrCaptures();
            ++zarrRgbRequest;
            if (Images.Count == 0)
            {
                if (StageCanvasMode)
                    stageViewportInitialized = false;
                UpdateView(false);
            }
            else
            {
                SelectedIndex = Math.Min(SelectedIndex, Images.Count - 1);
                UpdateView();
            }
            foreach (BioImage image in ownedImages)
            {
                AnnotationHistory.For(image).Clear();
                image.Dispose();
            }
            tabs?.CloseEmptyImageTab(this);
        }
        Bitmap bitmap;
        /// It takes a 16-bit image, converts it to 8-bit, and then converts it to a DirectX texture
        /// 
        /// @return A bitmap
        public void UpdateImage()
        {
            UpdateImages();
        }
        /// When the user selects a new channel from the dropdown menu, the program updates the image to
        /// display the new channel
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        /// 
        /// @return The index of the selected item in the ComboBox.
        private void channelBoxR_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (initializingRgbSelectors || SelectedImage == null || channelBoxR.SelectedIndex == -1)
                return;
            rgbEnabled[0] = channelBoxR.SelectedIndex > 0;
            if (rgbEnabled[0]) SelectedImage.rgbChannels[0] = channelBoxR.SelectedIndex - 1;
            update = true;
            UpdateView();
        }
        /// When the user selects a new channel from the dropdown menu, the program updates the image to
        /// reflect the new channel
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        /// 
        /// @return The index of the selected item in the ComboBox.
        private void channelBoxG_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (initializingRgbSelectors || SelectedImage == null || channelBoxG.SelectedIndex == -1)
                return;
            rgbEnabled[1] = channelBoxG.SelectedIndex > 0;
            if (rgbEnabled[1]) SelectedImage.rgbChannels[1] = channelBoxG.SelectedIndex - 1;
            update = true;
            UpdateView();
        }
        /// When the user selects a channel from the dropdown menu, the program updates the image to
        /// display the selected channel
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        /// 
        /// @return The selected index of the channelBoxB ComboBox.
        private void channelBoxB_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (initializingRgbSelectors || SelectedImage == null || channelBoxB.SelectedIndex == -1)
                return;
            rgbEnabled[2] = channelBoxB.SelectedIndex > 0;
            if (rgbEnabled[2]) SelectedImage.rgbChannels[2] = channelBoxB.SelectedIndex - 1;
            update = true;
            UpdateView();
        }
        /// If the trackBarPanel is visible, hide it, set its height to 0, and set the gl height
        /// to 75. 
        /// If the trackBarPanel is not visible, show it, set the gl height to 75, and set the
        /// trackBarPanel height to 75
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        private void showControlsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            ShowControls = !ShowControls;
        }
        /// If the playZToolStripMenuItem is checked, we stop the timer, otherwise we start the timer
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void playZToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (playZToolStripMenuItem.Checked)
            {
                //We stop
                playZToolStripMenuItem.Checked = false;
                stopZToolStripMenuItem.Checked = true;
                zTimer.Stop();
            }
            else
            {
                //We start
                playZToolStripMenuItem.Checked = true;
                stopZToolStripMenuItem.Checked = false;
                zTimer.Start();
            }
        }
        /// If the stopZToolStripMenuItem is checked, we start the zTimer, otherwise we stop it
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments that are passed to the event handler.
        private void stopZToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (stopZToolStripMenuItem.Checked)
            {
                //We start
                playZToolStripMenuItem.Checked = true;
                stopZToolStripMenuItem.Checked = false;
                zTimer.Start();

            }
            else
            {
                //We stop
                playZToolStripMenuItem.Checked = false;
                stopZToolStripMenuItem.Checked = true;
                zTimer.Stop();
            }
        }
        /// If the playTimeToolStripMenu is checked, we stop the timer, otherwise we start the timer
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void playTimeToolStripMenu_Click(object sender, EventArgs e)
        {
            if (playTimeToolStripMenu.Checked)
                StopTimePlayback();
            else
                StartTimePlayback();
        }
        /// This function stops the timer and unchecks the playTimeToolStripMenu and checks the
        /// stopTimeToolStripMenu
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void stopTimeToolStripMenu_Click(object sender, EventArgs e)
        {
            StopTimePlayback();
        }
        /// If the play button is checked, we stop the timer, otherwise we start the timer
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void playCToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (playCToolStripMenuItem.Checked)
            {
                //We stop
                playCToolStripMenuItem.Checked = false;
                stopCToolStripMenuItem.Checked = true;
                cTimer.Stop();
            }
            else
            {
                //We start
                playCToolStripMenuItem.Checked = true;
                stopCToolStripMenuItem.Checked = false;
                cTimer.Start();
            }
        }
        /// If the user clicks the stop button, then the stop button is unchecked and the play button is
        /// checked, and the timer is stopped
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void stopCToolStripMenuItem_Click(object sender, EventArgs e)
        {
            stopCToolStripMenuItem.Checked = false;
            playCToolStripMenuItem.Checked = true;
            cTimer.Stop();
        }
        private string mousePoint = "";
        private BioImage? mouseStatusImage;
        private string mouseColor = "";
        /// The function is called when the user clicks on the "Play Speed" menu item
        /// 
        /// @param sender System.Object
        /// @param EventArgs e
        /// 
        /// @return The return value is a DialogResult.
        private void playSpeedToolStripMenuItem_Click(object sender, EventArgs e)
        {
            PlaySpeed sp = null;
            if (Mode == ViewMode.RGBImage)
                sp = new PlaySpeed(timeEnabled, false, ZFps, TimeFps, CFps);
            else
                sp = new PlaySpeed(timeEnabled, true, ZFps, TimeFps, CFps);
            if (sp.ShowDialog() != DialogResult.OK)
                return;
            zTimer.Interval = sp.TimePlayspeed;
            cTimer.Interval = sp.CPlayspeed;
            SetFixedTimeInterval(sp.TimePlayspeed, useFixedPlayback: true);
        }
        /// The function is called when the user clicks on the "Play Speed" menu item in the "View" menu
        /// 
        /// @param sender System.Object
        /// @param EventArgs System.EventArgs
        /// 
        /// @return The DialogResult.OK is being returned.
        private void playSpeedToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            PlaySpeed sp = null;
            if (Mode == ViewMode.RGBImage)
                sp = new PlaySpeed(timeEnabled, false, ZFps, TimeFps, CFps);
            else
                sp = new PlaySpeed(timeEnabled, true, ZFps, TimeFps, CFps);
            if (sp.ShowDialog() != DialogResult.OK)
                return;
            zTimer.Interval = sp.TimePlayspeed;
            cTimer.Interval = sp.CPlayspeed;
            SetFixedTimeInterval(sp.TimePlayspeed, useFixedPlayback: true);
        }
        /// The function is called when the user clicks on the "Play Speed" menu item. It opens a dialog
        /// box that allows the user to change the speed at which the images are played
        /// 
        /// @param sender System.Object
        /// @param EventArgs e
        /// 
        /// @return The DialogResult.OK is being returned.
        private void CPlaySpeedToolStripMenuItem_Click(object sender, EventArgs e)
        {
            PlaySpeed sp = null;
            if (Mode == ViewMode.RGBImage)
                sp = new PlaySpeed(timeEnabled, false, ZFps, TimeFps, CFps);
            else
                sp = new PlaySpeed(timeEnabled, true, ZFps, TimeFps, CFps);
            if (sp.ShowDialog() != DialogResult.OK)
                return;
            zTimer.Interval = sp.TimePlayspeed;
            cTimer.Interval = sp.CPlayspeed;
            SetFixedTimeInterval(sp.TimePlayspeed, useFixedPlayback: true);
        }
        /// It creates a new RangeTool object, which is a form that allows the user to set the range of
        /// the data to be displayed. 
        /// 
        /// The RangeTool object is created with the following parameters: 
        /// 
        /// - timeEnabled: a boolean that indicates whether the data has a time component. 
        /// - Mode: a ViewMode enum that indicates whether the data is filtered or not. 
        /// - zBar.Minimum: the minimum value of the zBar. 
        /// - zBar.Maximum: the maximum value of the zBar. 
        /// - tBar.Minimum: the minimum value of the tBar. 
        /// - tBar.Maximum: the maximum value of the tBar. 
        /// - cBar.Minimum: the minimum value of the cBar. 
        /// - cBar.Maximum: the maximum value of the cBar. 
        /// 
        /// The RangeTool object is then shown to the user. 
        /// 
        /// If the user clicks the
        /// 
        /// @return A RangeTool object.
        public void GetRange()
        {
            RangeTool t;
            if (Mode == ViewMode.Filtered)
                t = new RangeTool(timeEnabled, true, zBar.Minimum, zBar.Maximum, tBar.Minimum, tBar.Maximum, cBar.Minimum, cBar.Maximum);
            else
                t = new RangeTool(timeEnabled, false, zBar.Minimum, zBar.Maximum, tBar.Minimum, tBar.Maximum, cBar.Minimum, cBar.Maximum);
            if (t.ShowDialog() != DialogResult.OK)
                return;
            zBar.Minimum = t.ZMin;
            zBar.Maximum = t.ZMax;
            tBar.Minimum = t.TimeMin;
            tBar.Maximum = t.TimeMax;
            cBar.Minimum = t.CMin;
            cBar.Maximum = t.CMax;
        }
        private void setValueRangeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            GetRange();
        }
        private void setValueRangeToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            GetRange();
        }
        private void setCValueRangeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            GetRange();
        }
        /// It's a function that handles the mouse wheel event for the image view
        /// 
        /// @param sender The object that raised the event.
        /// @param e the mouse event
        private void ImageView_MouseWheel(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e is HandledMouseEventArgs handled && handled.Handled)
                return;
            var source = sender as System.Windows.Forms.Control ?? this;
            System.Drawing.Point cursor = source.Parent == viewpanel
                ? new System.Drawing.Point(source.Left + e.X, source.Top + e.Y)
                : viewpanel.PointToClient(source.PointToScreen(e.Location));
            if (e.Delta == 0 || !viewpanel.ClientRectangle.Contains(cursor) ||
                (!StageCanvasMode && Images.Count == 0))
                return;

            App.viewer = this;
            Plugins.ScrollEvent(sender, e);
            if (e is HandledMouseEventArgs wheel)
            {
                if (wheel.Handled)
                    return;
                // Prevent a canvas event from bubbling up and zooming a second time.
                wheel.Handled = true;
            }

            const double minZoom = 0.000001;
            const double maxZoom = 1000000;
            double factor = Math.Pow(1.2, e.Delta / 120.0);
            if (StageCanvasMode)
            {
                ZoomStageCanvas(cursor.X, cursor.Y, factor);
                return;
            }
            PointD anchor = ImageToViewSpace(cursor.X, cursor.Y);
            if (SelectedImage.isPyramidal)
            {
                // Resolution is world units per screen pixel, so zooming in reduces it.
                Resolution = Math.Clamp(Resolution / factor, minZoom, maxZoom);
                PyramidalOrigin = new PointD(anchor.X - cursor.X * Resolution,
                    anchor.Y - cursor.Y * Resolution);
                Tools.selectBoxSize = (float)(ROI.selectBoxSize * Resolution);
                UpdateImages();
            }
            else
            {
                // Clamp the common factor to preserve the X/Y scale ratio.
                factor = Math.Clamp(factor,
                    minZoom / Math.Min(Scale.Width, Scale.Height),
                    maxZoom / Math.Max(Scale.Width, Scale.Height));
                Scale = new SizeF((float)(Scale.Width * factor), (float)(Scale.Height * factor));
                PointD shifted = ImageToViewSpace(cursor.X, cursor.Y);
                Origin = new PointD(Origin.X + shifted.X - anchor.X, Origin.Y + shifted.Y - anchor.Y);
            }
            UpdateView();
        }

        private void ZoomPyramidalAt(System.Drawing.Point mouseLocation, double zoomFactor)
        {
            if (SelectedImage == null || !SelectedImage.isPyramidal)
                return;

            double oldResolution = Resolution;
            double oldOriginX = PyramidalOrigin.X;
            double oldOriginY = PyramidalOrigin.Y;
            double newResolution = oldResolution * zoomFactor;
            if (newResolution <= 0 || Math.Abs(newResolution - oldResolution) < double.Epsilon)
                return;

            // PyramidalOrigin is stored in world units. Convert the cursor anchor
            // into the same space before changing resolution.
            double worldX = oldOriginX + (mouseLocation.X * oldResolution);
            double worldY = oldOriginY + (mouseLocation.Y * oldResolution);

            SelectedImage.Resolution = newResolution;

            var schema = SelectedImage.OpenSlideBase != null
                ? (BruTile.ITileSchema)SelectedImage.OpenSlideBase.Schema
                : SelectedImage.SlideBase.Schema;

            double newOriginX = worldX - (mouseLocation.X * Resolution);
            double newOriginY = worldY - (mouseLocation.Y * Resolution);

            double maxX = schema != null ? schema.Extent.MaxX : newOriginX;
            double maxY = schema != null ? -schema.Extent.MinY : newOriginY;

            PyramidalOrigin = new PointD(
                Math.Max(0, Math.Min(newOriginX, maxX)),
                Math.Max(0, Math.Min(newOriginY, maxY)));

            UpdateView();
        }

        /// If the mouse wheel is scrolled up, increase the value of the trackbar by 1, if the mouse
        /// wheel is scrolled down, decrease the value of the trackbar by 1
        /// 
        /// @param sender The object that raised the event.
        /// @param e The mouse event that was triggered
        private void ZTrackBar_MouseWheel(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Delta > 0)
            {
                if (zBar.Value + 1 <= zBar.Maximum)
                    zBar.Value += 1;
            }
            else
            {
                if (zBar.Value - 1 >= zBar.Minimum)
                    zBar.Value -= 1;
            }

        }
        /// If the mouse wheel is scrolled up, the time trackbar value is increased by 1, and if the
        /// mouse wheel is scrolled down, the time trackbar value is decreased by 1
        /// 
        /// @param sender The object that raised the event.
        /// @param e The mouse event that was triggered
        /// 
        /// @return The value of the time trackbar.
        private void TimeTrackBar_MouseWheel(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (!timeEnabled)
                return;
            if (e.Delta > 0)
            {
                if (tBar.Value + 1 <= tBar.Maximum)
                    tBar.Value += 1;
            }
            else
            {
                if (tBar.Value - 1 >= tBar.Minimum)
                    tBar.Value -= 1;
            }
        }
        /// If the mouse wheel is scrolled up, increase the value of the trackbar by 1, if the mouse
        /// wheel is scrolled down, decrease the value of the trackbar by 1
        /// 
        /// @param sender The object that raised the event.
        /// @param e The mouse event arguments.
        private void CTrackBar_MouseWheel(object sender, System.Windows.Forms.MouseEventArgs e)
        {
            if (e.Delta > 0)
            {
                if (cBar.Value + 1 <= cBar.Maximum)
                    cBar.Value += 1;
            }
            else
            {
                if (cBar.Value - 1 >= cBar.Minimum)
                    cBar.Value -= 1;
            }
        }

        /// If the user has checked the "Play C" checkbox, and the C bar is not at its maximum value,
        /// then increment the C bar by 1. If the C bar is at its maximum value, and the user has
        /// checked the "Loop C" checkbox, then reset the C bar to its minimum value
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void cTimer_Tick(object sender, EventArgs e)
        {
            if (playCToolStripMenuItem.Checked)
            {
                if (cBar.Maximum >= cBar.Value + 1)
                    cBar.Value++;
                else
                {
                    if (loopC)
                        cBar.Value = cBar.Minimum;
                }
            }
        }
        /// If the user has checked the "play" checkbox, then if the maximum value of the slider is
        /// greater than the current value of the slider, then increment the slider by one. Otherwise,
        /// if the user has checked the "loop" checkbox, then set the slider to its minimum value
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void zTimer_Tick(object sender, EventArgs e)
        {
            if (playZToolStripMenuItem.Checked)
            {
                if (zBar.Maximum >= zBar.Value + 1)
                    zBar.Value++;
                else
                {
                    if (loopZ)
                        zBar.Value = zBar.Minimum;
                }
            }
        }
        /// If the playTimeToolStripMenu is checked, then if the maximum value of the trackbar is
        /// greater than or equal to the current value of the trackbar plus 1, then the value of the
        /// trackbar is incremented by 1. Otherwise, if the loopT variable is true, then the value of
        /// the trackbar is set to the minimum value of the trackbar.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void timer_Tick(object sender, EventArgs e)
        {
            AdvanceTimePlayback();
        }
        /// When the value of the zBar is changed, the z coordinate of the selected image is changed to
        /// the value of the zBar
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        /// 
        /// @return The value of the ZBar.Value is being returned.
        private void zBar_ValueChanged(object sender, EventArgs e)
        {
            if (initializingCoordinates || SelectedImage == null)
                return;
            SelectedImage.Coordinate = new ZCT(zBar.Value, SelectedImage.Coordinate.C, SelectedImage.Coordinate.T);
            RestartRecordedTime();
            update = true;
            UpdateView();
        }
        /// When the time bar is changed, the image's coordinate is changed to the new time value
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs e
        /// 
        /// @return The image is being returned.
        private void timeBar_ValueChanged(object sender, EventArgs e)
        {
            if (initializingCoordinates || SelectedImage == null)
                return;
            SelectedImage.Coordinate = new ZCT(SelectedImage.Coordinate.Z, SelectedImage.Coordinate.C, tBar.Value);
            RestartRecordedTime();
            update = true;
            UpdateView();
        }
        /// When the value of the cBar is changed, the coordinate of the selected image is changed to the
        /// new value of the cBar
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs System.EventArgs
        /// 
        /// @return The value of the slider.
        private void cBar_ValueChanged(object sender, EventArgs e)
        {
            if (initializingCoordinates || SelectedImage == null)
                return;
            SelectedImage.Coordinate = new ZCT(SelectedImage.Coordinate.Z, cBar.Value, SelectedImage.Coordinate.T);
            RestartRecordedTime();
            update = true;
            UpdateView();
        }

        private void loopTimeToolStripMenuItem_Click(object sender, EventArgs e)
        {
            loopT = loopTimeToolStripMenuItem.Checked;
        }
        private void loopZToolStripMenuItem_Click(object sender, EventArgs e)
        {
            loopZ = loopZToolStripMenuItem.Checked;
        }
        private void loopCToolStripMenuItem_Click(object sender, EventArgs e)
        {
            loopC = loopCToolStripMenuItem.Checked;
        }

        public bool showRROIs = true;
        public bool showGROIs = true;
        public bool showBROIs = true;

        private List<ROI> annotationsR = new List<ROI>();
        public List<ROI> AnnotationsR
        {
            get
            {
                if (SelectedImage == null)
                    return new List<ROI>();
                return SelectedImage.Annotations.Where(an =>
                    an != null &&
                    an.coord.Z == SelectedImage.Coordinate.Z &&
                    an.coord.T == SelectedImage.Coordinate.T &&
                    (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline || an.coord.C == RChannel.Index)).ToList();
            }
        }
        private List<ROI> annotationsG = new List<ROI>();
        public List<ROI> AnnotationsG
        {
            get
            {
                if (SelectedImage == null)
                    return new List<ROI>();
                return SelectedImage.Annotations.Where(an =>
                    an != null &&
                    an.coord.Z == SelectedImage.Coordinate.Z &&
                    an.coord.T == SelectedImage.Coordinate.T &&
                    (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline || an.coord.C == GChannel.Index)).ToList();
            }
        }
        private List<ROI> annotationsB = new List<ROI>();
        public List<ROI> AnnotationsB
        {
            get
            {
                if (SelectedImage == null)
                    return new List<ROI>();
                return SelectedImage.Annotations.Where(an =>
                    an != null &&
                    an.coord.Z == SelectedImage.Coordinate.Z &&
                    an.coord.T == SelectedImage.Coordinate.T &&
                    (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline || an.coord.C == BChannel.Index)).ToList();
            }
        }
        public List<ROI> AnnotationsRGB
        {
            get
            {
                if (SelectedImage == null)
                    return null;
                List<ROI> ans = new List<ROI>();
                if (Mode == ViewMode.RGBImage)
                {
                    if (showRROIs)
                        ans.AddRange(AnnotationsR);
                    if (showGROIs)
                        ans.AddRange(AnnotationsG);
                    if (showBROIs)
                        ans.AddRange(AnnotationsB);
                }
                else
                {
                    ans.AddRange(SelectedImage.Annotations.Where(an =>
                        an != null &&
                        an.coord.Z == SelectedImage.Coordinate.Z &&
                        an.coord.T == SelectedImage.Coordinate.T &&
                        (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline || an.coord.C == SelectedImage.Coordinate.C)));
                }
                return ans;
            }
        }
        private System.Drawing.Point ToPoint(AForge.Point p)
        {
            return new System.Drawing.Point((int)p.X, (int)p.Y);
        }
        private System.Drawing.PointF ToPointF(PointD p)
        {
            return new System.Drawing.PointF((float)p.X, (float)p.Y);
        }
        /// This function draws the ROIs on the image
        /// 
        /// @param g Graphics object
        /// 
        /// @return A list of ROI objects.
        private void DrawOverlay(System.Drawing.Graphics g)
        {
            if (SelectedImage == null)
                return;
            System.Drawing.Pen pen = null;
            System.Drawing.Pen red = null;
            System.Drawing.Pen green = null;
            System.Drawing.Pen mag = null;
            System.Drawing.Pen blue = null;
            Brush b = null;
            bool bounds = showBounds;
            bool labels = showText;
            ZCT cor = GetCoordinate();
            IEnumerable<BioImage> overlayImages = StageCanvasMode ? StageImagesForDisplay() : Images;
            foreach (BioImage bi in overlayImages)
            {
                if (!IsLayerEnabled(bi))
                    continue;
                if (StageCanvasMode) stageOverlayImage = bi;
                ZCT displayed = StageCanvasMode ? bi.Coordinate : cor;
                foreach (ROI an in bi.Annotations)
                {
                    if (an.type == ROI.Type.Polygon || an.type == ROI.Type.Freeform || an.type == ROI.Type.Polyline)
                    {
                        if (displayed.Z != an.coord.Z || displayed.T != an.coord.T)
                            continue;
                    }
                    else if (Mode == ViewMode.RGBImage)
                    {
                        if (!showRROIs && an.coord.C == 0)
                            continue;
                        if (!showGROIs && an.coord.C == 1)
                            continue;
                        if (!showBROIs && an.coord.C == 2)
                            continue;
                    }
                    else if (displayed.Z != an.coord.Z || displayed.C != an.coord.C || displayed.T != an.coord.T)
                        continue;
                    float w = StageCanvasMode
                        ? (float)(bi.isPyramidal ? StageSchemaResolution(bi) : stageUnitsPerPixel)
                        : Math.Abs(Scale.Width);
                    pen = new System.Drawing.Pen(new SolidBrush(System.Drawing.Color.FromArgb(an.strokeColor.R, an.strokeColor.G, an.strokeColor.B)), (float)an.strokeWidth / w);
                    red = new System.Drawing.Pen(Brushes.Red, (float)an.strokeWidth / w);
                    mag = new System.Drawing.Pen(Brushes.Magenta, (float)an.strokeWidth / w);
                    green = new System.Drawing.Pen(Brushes.Green, (float)an.strokeWidth / w);
                    blue = new System.Drawing.Pen(Brushes.Blue, (float)an.strokeWidth / w);
                    Font fo = new Font(an.family, (float)(an.strokeWidth / w) * an.fontSize);
                    if (an.Selected)
                    {
                        b = new SolidBrush(System.Drawing.Color.Magenta);
                    }
                    else
                        b = new SolidBrush(System.Drawing.Color.FromArgb(an.strokeColor.R, an.strokeColor.G, an.strokeColor.B));
                    PointF pc = new PointF((float)(an.BoundingBox.X + (an.BoundingBox.W / 2)), (float)(an.BoundingBox.Y + (an.BoundingBox.H / 2)));
                    float width = (float)ToViewSizeW(ROI.selectBoxSize / w);
                    if (bi.isPyramidal && !StageCanvasMode)
                    {
                        width = (float)(ROI.selectBoxSize * Resolution);
                    }
                    if (an.type == ROI.Type.Point)
                    {
                        PointD pt = ToScreenSpace(an.Points[0]);
                        g.FillEllipse(b, (float)pt.X - 2f, (float)pt.Y - 2f, 4f, 4f);
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Line)
                    {
                        g.DrawLine(pen, ToPointF(ToScreenSpace(an.Points[0])), ToPointF(ToScreenSpace(an.GetPoint(1))));
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Rectangle && an.BoundingBox.W > 0 && an.BoundingBox.H > 0)
                    {
                        RectangleD rec = ToScreenSpace(an.BoundingBox);
                        g.DrawRectangle(pen, new System.Drawing.RectangleF((float)rec.X, (float)rec.Y, (float)rec.W, (float)rec.H));
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Ellipse)
                    {
                        RectangleD rec = ToScreenSpace(an.BoundingBox);
                        g.DrawEllipse(pen, (float)rec.X, (float)rec.Y, (float)rec.W, (float)rec.H);
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Polygon && an.closed)
                    {
                        if (an.Points.Count > 1)
                        {
                            System.Drawing.PointF[] pts = new System.Drawing.PointF[an.Points.Count];
                            for (int i = 0; i < an.Points.Count; i++)
                            {
                                var p = ToScreenSpace(an.Points[i].X, an.Points[i].Y);
                                pts[i] = new System.Drawing.PointF((float)p.X, (float)p.Y);
                            }
                            g.DrawLines(pen, pts);
                            g.DrawLine(pen, pts[pts.Length - 1], pts[0]);
                        }
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Polygon && !an.closed)
                    {
                        if (an.Points.Count > 1)
                        {
                            System.Drawing.PointF[] pts = new System.Drawing.PointF[an.Points.Count];
                            for (int i = 0; i < an.Points.Count; i++)
                            {
                                var p = ToScreenSpace(an.Points[i].X, an.Points[i].Y);
                                pts[i] = new System.Drawing.PointF((float)p.X, (float)p.Y);
                            }
                            g.DrawLines(pen, pts);
                        }
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }
                    else
                    if (an.type == ROI.Type.Polyline)
                    {
                        if (an.Points.Count > 1)
                        {
                            System.Drawing.PointF[] pts = new System.Drawing.PointF[an.Points.Count];
                            for (int i = 0; i < an.Points.Count; i++)
                            {
                                var p = ToScreenSpace(an.Points[i].X, an.Points[i].Y);
                                pts[i] = new System.Drawing.PointF((float)p.X, (float)p.Y);
                            }
                            g.DrawLines(pen, pts);
                        }
                        foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                        {
                            g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                        }
                    }

                    else
                    if (an.type == ROI.Type.Freeform && an.closed)
                    {
                        if (an.Points.Count > 1)
                        {
                            System.Drawing.PointF[] pts = new System.Drawing.PointF[an.Points.Count];
                            for (int i = 0; i < an.Points.Count; i++)
                            {
                                var p = ToScreenSpace(an.Points[i].X, an.Points[i].Y);
                                pts[i] = new System.Drawing.PointF((float)p.X, (float)p.Y);
                            }
                            g.DrawLines(pen, pts);
                            g.DrawLine(pen, pts[pts.Length - 1], pts[0]);
                        }
                        if (an.Selected)
                        {
                            foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                            {
                                g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                            }
                        }
                    }
                    else
                    if (an.type == ROI.Type.Freeform && !an.closed)
                    {
                        if (an.Points.Count > 1)
                        {
                            System.Drawing.PointF[] pts = new System.Drawing.PointF[an.Points.Count];
                            for (int i = 0; i < an.Points.Count; i++)
                            {
                                var p = ToScreenSpace(an.Points[i].X, an.Points[i].Y);
                                pts[i] = new System.Drawing.PointF((float)p.X, (float)p.Y);
                            }
                            g.DrawLines(pen, pts);
                        }
                        if (an.Selected)
                        {
                            foreach (var item in ToScreenSpace(an.GetSelectBoxes(Tools.selectBoxSize)))
                            {
                                g.DrawRectangle(red, new System.Drawing.RectangleF((float)item.X, (float)item.Y, (float)item.W, (float)item.H));
                            }
                        }
                    }
                    if (an.type == ROI.Type.Label)
                    {
                        System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                        using Font labelFont = GetScaledLabelFont(an, w);
                        System.Drawing.Size textSize = System.Windows.Forms.TextRenderer.MeasureText(an.Text ?? string.Empty, labelFont);
                        float tx = rec.X + ((rec.Width - textSize.Width) / 2f);
                        float ty = rec.Y + ((rec.Height - textSize.Height) / 2f);
                        g.DrawString(an.Text ?? string.Empty, labelFont, b, tx, ty);
                        g.DrawRectangle(red, rec.X, rec.Y, rec.Width, rec.Height);
                    }
                    if (labels)
                    {
                        if (an.type == ROI.Type.Label)
                            continue;
                        System.Drawing.SizeF s = System.Windows.Forms.TextRenderer.MeasureText(an.Text, new Font(an.family, an.fontSize));
                        //Lets draw the text of this ROI in the middle of the RO
                        float fw = ((float)an.BoundingBox.X + ((float)an.BoundingBox.W / 2)) - ((float)s.Width / 2);
                        float fh = ((float)an.BoundingBox.Y + ((float)an.BoundingBox.H / 2)) - ((float)s.Height / 2);
                        var v = ToScreenSpace(new PointF(fw, fh));
                        g.DrawString(an.Text, fo, b, v.X, v.Y);
                    }
                    if (bounds)
                    {
                        if (an.type == ROI.Type.Point)
                        {
                            var pv = ToScreenSpace(an.Points[0]);
                            g.FillEllipse(Brushes.Green, (float)pv.X - 2f, (float)pv.Y - 2f, 4f, 4f);
                        }
                        else if (an.type == ROI.Type.Label)
                        {
                            System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                            g.DrawRectangle(green, rec.X, rec.Y, rec.Width, rec.Height);
                        }
                        else
                        {
                            var rb = ToScreenSpace(an.BoundingBox);
                            g.DrawRectangles(green, new System.Drawing.RectangleF[1] { new System.Drawing.RectangleF((float)rb.X, (float)rb.Y, (float)rb.W, (float)rb.H) });
                        }
                    }
                    if (an.Selected)
                    {
                        if (an.type == ROI.Type.Point)
                        {
                            var pv = ToScreenSpace(an.Points[0]);
                            g.FillEllipse(Brushes.Magenta, (float)pv.X - 2f, (float)pv.Y - 2f, 4f, 4f);
                            continue;
                        }
                        else if (an.type == ROI.Type.Label)
                        {
                            System.Drawing.RectangleF rec = GetLabelScreenRect(an);
                            g.DrawRectangle(mag, rec.X, rec.Y, rec.Width, rec.Height);
                            continue;
                        }

                        //Lets draw the bounding box.
                        var rb = ToScreenSpace(an.BoundingBox);
                        g.DrawRectangles(mag, new System.Drawing.RectangleF[1] { new System.Drawing.RectangleF((float)rb.X, (float)rb.Y, (float)rb.W, (float)rb.H) });
                        //Lets draw the selectBoxes.
                        List<RectangleD> rects = new List<RectangleD>();
                        RectangleD[] sels = an.GetSelectBoxes(Tools.selectBoxSize);
                        for (int i = 0; i < an.selectedPoints.Count; i++)
                        {
                            if (an.selectedPoints[i] < an.GetPointCount())
                            {
                                rects.Add(sels[an.selectedPoints[i]]);
                            }
                        }
                        for (int i = 0; i < rects.Count; i++)
                        {
                            var va = ToScreenSpace(rects.ToArray());
                            g.DrawRectangle(blue, new System.Drawing.RectangleF((float)va[0].X, (float)va[0].Y, (float)va[0].W, (float)va[0].H));
                        }

                        rects.Clear();
                        //Lets draw the text of this ROI in the middle of the ROI
                    if (an.type == ROI.Type.Label)
                        continue;
                    System.Drawing.Size s = System.Windows.Forms.TextRenderer.MeasureText(an.Text, new Font(an.family, an.fontSize));
                    float fw = ((float)an.BoundingBox.X + ((float)an.BoundingBox.W / 2)) - ((float)s.Width / 2);
                    float fh = ((float)an.BoundingBox.Y + ((float)an.BoundingBox.H / 2)) - ((float)s.Height / 2);
                    var vv = ToScreenSpace(new PointF(fw, fh));
                    g.DrawString(an.Text, fo, b, vv.X, vv.Y);
                }
                if (Tools.currentTool != null && Tools.currentTool.type == Tools.Tool.Type.rectSel)
                {
                    RectangleD sel = Tools.currentTool.Rectangle;
                    if (sel.W != 0 || sel.H != 0)
                    {
                        double x = Math.Min(sel.X, sel.X + sel.W);
                        double y = Math.Min(sel.Y, sel.Y + sel.H);
                        double selW = Math.Abs(sel.W);
                        double selH = Math.Abs(sel.H);
                        RectangleD normalized = new RectangleD(x, y, selW, selH);
                        RectangleD rec = ToScreenSpace(normalized);
                        g.DrawRectangle(blue, new System.Drawing.RectangleF((float)rec.X, (float)rec.Y, (float)rec.W, (float)rec.H));
                    }
                }
                    pen.Dispose();
                    red.Dispose();
                    mag.Dispose();
                    green.Dispose();
                    blue.Dispose();
                    b.Dispose();
                }
            }
        }
        /// It draws the overlay on the picturebox
        /// 
        /// @param sender The object that raised the event.
        /// @param PaintEventArgs e
        AForge.SizeF dSize = new AForge.SizeF(1, 1);
        /// <summary>
        /// Draws the viewport when Hardware Acceleration is off.
        /// </summary>
        /// <param name="g"></param>
        public void DrawView(System.Drawing.Graphics g)
        {
            try
            {
                drawing = true;
                if (SelectedImage == null)
                    return;
                if (UsesSlideRenderer(SelectedImage))
                {
                    UpdateImages();
                    return;
                }
                g.TranslateTransform(ViewWidth / 2, ViewHeight / 2);
                if (Scale.Width == 0 || float.IsInfinity(Scale.Width))
                    Scale = new SizeF(1, 1);
                g.ScaleTransform(Scale.Width, Scale.Height);
                if (Bitmaps.Count == 0)
                    return;
                System.Drawing.RectangleF[] rf = new System.Drawing.RectangleF[1];
                System.Drawing.Pen selectionOutline = new System.Drawing.Pen(Brushes.Yellow, 1 / Scale.Width);
                for (int i = 0; i < Images.Count && i < Bitmaps.Count; i++)
                {
                    BioImage im = Images[i];
                    if (!IsLayerEnabled(im))
                        continue;
                    RectangleD r = ToScreenRect(im.Volume.Location.X, im.Volume.Location.Y, im.Volume.Width, im.Volume.Height);
                    double w = ToViewW(ViewWidth);
                    double h = ToViewH(ViewHeight);
                    RectangleF rg = new RectangleF((float)((-Origin.X) - (w / 2)), (float)((-Origin.Y) - (h / 2)), (float)(w), (float)(h));
                    RectangleF rec = new RectangleF((float)im.Volume.Location.X, (float)im.Volume.Location.Y, (float)im.Volume.Width, (float)im.Volume.Height);
                    if (SelectedImage.isPyramidal)
                    {
                        var tr = g.Transform;
                        g.ResetTransform();
                        g.DrawImage(Bitmaps[i], 0, 0);
                        g.Transform = tr;
                    }
                    else
                    if (rg.IntersectsWith(rec))
                    {
                        g.DrawImage(Bitmaps[i], (float)r.X, (float)r.Y, (float)r.W, (float)r.H);
                    }
                    if (im.selected && !im.isPyramidal)
                    {
                        rf[0] = new System.Drawing.RectangleF((float)r.X, (float)r.Y, (float)r.W, (float)r.H);
                        g.DrawRectangles(selectionOutline, rf);
                    }
                }
                if (ShowStage)
                {
                    RectangleD d = Microscope.GetViewRectangle(false);
                    RectangleF[] rfs = new RectangleF[1] { new RectangleF((float)d.X, (float)d.Y, (float)d.W, (float)d.H) };
                    var v = ToScreenSpace(rfs);
                    System.Drawing.Pen red = new System.Drawing.Pen(Brushes.Red, 1 / Scale.Width);
                    g.DrawRectangle(red, v[0].X, v[0].Y, v[0].Width, v[0].Height);
                }
                selectionOutline.Dispose();
                update = false;
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }
            finally
            {
                drawing = false;
            }
        }
        /// It draws the view.
        /// 
        /// @param sender The object that raised the event.
        /// @param PaintEventArgs The PaintEventArgs object that contains the event data.
        private void pictureBox_Paint(object sender, PaintEventArgs e)
        {
            update = true;
            //
            BringRenderSurfacesToFront();
            //Render(gl.CreateGraphics());
            DrawView(gl.CreateGraphics());
            Plugins.Paint(sender, e);
        }

        private void Viewpanel_Paint(object sender, PaintEventArgs e)
        {
            if (StageCanvasMode)
            {
                DrawStageCanvas(e.Graphics);
                return;
            }
            if (SelectedImage == null)
                return;
            if (UsesSlideRenderer(SelectedImage))
            {
                return;
            }
            DrawView(e.Graphics);
            DrawOverlay(e.Graphics);
            Render(e.Graphics);
        }

        /// GetScale() returns the scale of the image in the viewport.
        /// 
        /// @return The scale of the image.
        public double GetScale()
        {
            return GetSelectionBoxHitSize();
        }

        public double GetSelectionBoxHitSize()
        {
            return GetSelectBoxSizeForScreenPixels(MinSelectionHitScreenSize);
        }
        private System.Drawing.Bitmap ToSysBitmap(Bitmap bm)
        {
            if (bm == null)
                return null;
            if (bm.PixelFormat == AForge.PixelFormat.Format16bppGrayScale)
            {
                var grayResult = new System.Drawing.Bitmap(
                    bm.Width,
                    bm.Height,
                    System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                int min = int.MaxValue;
                int max = int.MinValue;
                for (int y = 0; y < bm.Height; y++)
                {
                    for (int x = 0; x < bm.Width; x++)
                    {
                        int value = (int)bm.GetValue(x, y, 0);
                        if (value < min)
                            min = value;
                        if (value > max)
                            max = value;
                    }
                }
                if (max <= min)
                    max = min + 1;

                var grayRect = new System.Drawing.Rectangle(0, 0, bm.Width, bm.Height);
                var grayData = grayResult.LockBits(grayRect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
                try
                {
                    int dstStride = Math.Abs(grayData.Stride);
                    unsafe
                    {
                        for (int y = 0; y < bm.Height; y++)
                        {
                            byte* dstRow = (byte*)grayData.Scan0 + (y * dstStride);
                            for (int x = 0; x < bm.Width; x++)
                            {
                                byte value = (byte)(((int)bm.GetValue(x, y, 0) - min) * 255 / (max - min));
                                int offset = x * 3;
                                dstRow[offset] = value;
                                dstRow[offset + 1] = value;
                                dstRow[offset + 2] = value;
                            }
                        }
                    }
                }
                finally
                {
                    grayResult.UnlockBits(grayData);
                }

                return grayResult;
            }

            var rgba = bm.GetImageRGBA();
            var result = new System.Drawing.Bitmap(
                bm.Width,
                bm.Height,
                System.Drawing.Imaging.PixelFormat.Format32bppArgb);

            var rect = new System.Drawing.Rectangle(0, 0, bm.Width, bm.Height);
            var data = result.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                int bytes = bm.Width * bm.Height * 4;
                byte[] buffer = new byte[bytes];
                Marshal.Copy(rgba.Data, buffer, 0, bytes);
                Marshal.Copy(buffer, 0, data.Scan0, bytes);
            }
            finally
            {
                result.UnlockBits(data);
            }

            return result;
        }

        PointD mouseD = new PointD(0, 0);
        PointD prevMove = new PointD();
        private void UpdateMouseStatus(PointD p, bool sampleColor = true)
        {
            mouseStatusImage = null;
            mousePoint = "";
            mouseColor = "";
            if (SelectedImage is not { } image)
                return;

            PointD samplePoint;
            int level;
            PointD cursorWorld = StageCanvasMode ? StageToImageWorld(image, p) : p;
            double cursorResolution = StageCanvasMode && image.isPyramidal
                ? StageSchemaResolution(image) : Resolution;
            if (ImageCursorGrid.ForDisplay(image, cursorResolution) is { } grid)
            {
                if (grid.CursorPixel(cursorWorld) is not { } pixel)
                    return;
                samplePoint = pixel;
                level = grid.Level;
                mousePoint = grid.DescribePosition(pixel);
            }
            else if (image.Type == BioImage.ImageType.well && image.Resolutions.Count > 0)
            {
                // Well plates have a separate field layout. Keep their existing cursor coordinates.
                var displayPoint = image.isPyramidal && Resolution > 0 ? new PointD(p.X / Resolution, p.Y / Resolution) : p;
                mousePoint = $"({(int)displayPoint.X}, {(int)displayPoint.Y})";
                mouseStatusImage = image;
                level = image.isPyramidal ? Math.Clamp(image.Level, 0, image.Resolutions.Count - 1) : 0;
                samplePoint = image.isPyramidal
                    ? new PointD(displayPoint.X - PyramidalOrigin.X, displayPoint.Y - PyramidalOrigin.Y) : displayPoint;
                var raster = image.Resolutions[level];
                if (!(samplePoint.X >= 0 && samplePoint.X < raster.SizeX && samplePoint.Y >= 0 && samplePoint.Y < raster.SizeY))
                    return;
            }
            else
            {
                return;
            }

            mouseStatusImage = image;
            if (!sampleColor)
                return;
            int sx = (int)samplePoint.X, sy = (int)samplePoint.Y;
            ZCT coordinate = image.Coordinate;
            int zc = coordinate.Z, cc = coordinate.C, tc = coordinate.T;
            if (image.isPyramidal && image.Resolutions[level].PixelFormat == AForge.PixelFormat.Format16bppGrayScale)
            {
                try
                {
                    int frameIndex = image.GetFrameIndex(zc, cc, tc);
                    byte[] raw = image.GetTileBytesRaw(frameIndex, level, sx, sy, 1, 1, coordinate)
                        .GetAwaiter()
                        .GetResult();
                    if (raw != null && raw.Length >= 2)
                    {
                        ushort value = (ushort)(raw[0] | (raw[1] << 8));
                        mouseColor = ", " + value;
                        return;
                    }
                }
                catch
                {
                    // Fall back to the generic tile reader below.
                }
            }
            if (image.isPyramidal)
            {
                try
                {
                    int frameIndex = image.GetFrameIndex(zc, cc, tc);
                    using Bitmap rawTile = image.GetTile(frameIndex, level, sx, sy, 1, 1, coordinate, true)
                        .GetAwaiter()
                        .GetResult();
                    if (rawTile != null)
                    {
                        switch (rawTile.PixelFormat)
                        {
                            case AForge.PixelFormat.Format8bppIndexed:
                                mouseColor = ", " + (int)rawTile.GetValue(0, 0, 0);
                                return;
                            case AForge.PixelFormat.Format16bppGrayScale:
                                mouseColor = ", " + (int)rawTile.GetValue(0, 0, 0);
                                return;
                            case AForge.PixelFormat.Format24bppRgb:
                            case AForge.PixelFormat.Format32bppArgb:
                            case AForge.PixelFormat.Format32bppRgb:
                            case AForge.PixelFormat.Format32bppPArgb:
                                {
                                    int b = (int)rawTile.GetValue(0, 0, 0);
                                    int g = (int)rawTile.GetValue(0, 0, 1);
                                    int r = (int)rawTile.GetValue(0, 0, 2);
                                    mouseColor = ", " + r + "," + g + "," + b;
                                    return;
                                }
                            case AForge.PixelFormat.Format48bppRgb:
                                {
                                    int b = (int)rawTile.GetValue(0, 0, 0);
                                    int g = (int)rawTile.GetValue(0, 0, 1);
                                    int r = (int)rawTile.GetValue(0, 0, 2);
                                    mouseColor = ", " + r + "," + g + "," + b;
                                    return;
                                }
                        }
                    }
                }
                catch
                {
                    // The view can still show the cursor coordinates while tiles load.
                }
                return;
            }
            if (image.isRGB)
            {
                int r = (int)image.GetValueRGB(zc, RChannel.Index, tc, sx, sy, 0);
                int g = (int)image.GetValueRGB(zc, GChannel.Index, tc, sx, sy, 1);
                int b = (int)image.GetValueRGB(zc, BChannel.Index, tc, sx, sy, 2);
                mouseColor = ", " + r + "," + g + "," + b;
            }
            else
            {
                int r = (int)image.GetValueRGB(zc, cc, tc, sx, sy, 0);
                mouseColor = ", " + r;
            }
        }
        /// The function is called when the mouse is moved over the image. It updates the mouse
        /// position, and if the mouse is clicked, it updates the image
        /// 
        /// @param sender The object that raised the event.
        /// @param MouseEventArgs e.Location.X, e.Location.Y
        /// 
        /// @return The point in the image space.
        private void rgbPictureBox_MouseMove(object sender, MouseEventArgs e)
        {
            App.viewer = this;
            PointD stagePoint = ImageToViewSpace(e.Location.X, e.Location.Y);
            // Measure the drag in one coordinate system before ToolMove changes the origin.
            PointD previous = ImageToViewSpace(MouseMoveInt.X, MouseMoveInt.Y);
            PointD p = StageCanvasMode && SelectedImage != null
                ? StageToImageWorld(SelectedImage, stagePoint) : stagePoint;
            tools.ToolMove(p, e.Button, new PointD(stagePoint.X - previous.X,
                stagePoint.Y - previous.Y));
            bool draggingPan = Tools.IsPanDrag(this, e.Button);
            if (draggingPan)
            {
                stagePoint = ImageToViewSpace(e.Location.X, e.Location.Y);
                p = StageCanvasMode && SelectedImage != null
                    ? StageToImageWorld(SelectedImage, stagePoint) : stagePoint;
            }
            mouseMove = p;
            MouseMoveInt = new PointD(e.X, e.Y);
            if (SelectedImage == null)
                return;
            UpdateMouseStatus(stagePoint, sampleColor: !draggingPan);
            if (e.Button == MouseButtons.XButton1 && !x1State && !Ctrl && Mode != ViewMode.RGBImage)
            {
                if (cBar.Value < cBar.Maximum)
                    cBar.Value++;
                x1State = true;
            }
            else if (e.Button == MouseButtons.XButton1 && !x1State && Ctrl)
            {
                if (tBar.Value < tBar.Maximum)
                    tBar.Value++;
                x1State = true;
            }
            if (e.Button != MouseButtons.XButton1)
                x1State = false;

            if (e.Button == MouseButtons.XButton2 && !x2State && !Ctrl && Mode != ViewMode.RGBImage)
            {
                if (cBar.Value > cBar.Minimum)
                    cBar.Value--;
                x2State = true;
            }
            else if (e.Button == MouseButtons.XButton2 && !x2State && Ctrl)
            {
                if (tBar.Value > tBar.Minimum)
                    tBar.Value--;
                x2State = true;
            }
            if (e.Button != MouseButtons.XButton2)
                x2State = false;

            if (Tools.currentTool.type == Tools.Tool.Type.move && e.Button == MouseButtons.Left)
            {
                foreach (ROI an in selectedAnnotations)
                {
                    if (an.selectedPoints.Count > 0 && an.selectedPoints.Count < an.GetPointCount())
                    {
                        if (an.type == ROI.Type.Rectangle || an.type == ROI.Type.Ellipse)
                        {
                            RectangleD d = an.BoundingBox;
                            if (an.selectedPoints[0] == 0)
                            {
                                double dw = d.X - p.X;
                                double dh = d.Y - p.Y;
                                d.X = p.X;
                                d.Y = p.Y;
                                d.W += dw;
                                d.H += dh;
                            }
                            else
                            if (an.selectedPoints[0] == 1)
                            {
                                double dw = p.X - (d.W + d.X);
                                double dh = d.Y - p.Y;
                                d.W += dw;
                                d.H += dh;
                                d.Y -= dh;
                            }
                            else
                            if (an.selectedPoints[0] == 2)
                            {
                                double dw = d.X - p.X;
                                double dh = p.Y - (d.Y + d.H);
                                d.W += dw;
                                d.H += dh;
                                d.X -= dw;
                            }
                            else
                            if (an.selectedPoints[0] == 3)
                            {
                                double dw = d.X - p.X;
                                double dh = d.Y - p.Y;
                                d.W = p.X - an.X;
                                d.H = p.Y - an.Y;
                            }
                            an.BoundingBox = d;
                            an.Validate();
                        }
                        else
                        {
                            PointD pod = new PointD(p.X - pd.X, p.Y - pd.Y);
                            for (int i = 0; i < an.selectedPoints.Count; i++)
                            {
                                PointD poid = an.GetPoint(an.selectedPoints[i]);
                                an.UpdatePoint(new PointD(poid.X + pod.X, poid.Y + pod.Y), an.selectedPoints[i]);
                            }
                            an.UpdateBoundingBox();
                        }
                    }
                    else
                    {
                        PointD pod = new PointD(p.X - pd.X, p.Y - pd.Y);
                        for (int i = 0; i < an.GetPointCount(); i++)
                        {
                            PointD poid = an.Points[i];
                            an.UpdatePoint(new PointD(poid.X + pod.X, poid.Y + pod.Y), i);
                        }
                        an.UpdateBoundingBox();
                    }
                }
                UpdateOverlay();
            }

            if (Tools.currentTool != null)
            if (Tools.currentTool.type == Tools.Tool.Type.pencil && e.Button == MouseButtons.Left)
            {
                    PointD pencilIp = SelectedImage.ToImageSpace(p);
                    Tools.Tool tool = Tools.currentTool;
                    Graphics.Graphics g = Graphics.Graphics.FromImage(SelectedBuffer);
                    Graphics.Pen pen = new Graphics.Pen(Tools.DrawColor, (int)Tools.StrokeWidth, ImageView.SelectedImage.bitsPerPixel);
                    g.FillEllipse(new Rectangle((int)pencilIp.X, (int)pencilIp.Y, (int)Tools.StrokeWidth, (int)Tools.StrokeWidth), pen.color);
                    UpdateImage();
                }

            UpdateStatus();
            prevMove = p;
            pd = p;
        }
        /// The function is called when the mouse is released
        /// 
        /// @param sender The object that raised the event.
        /// @param MouseEventArgs e.Location.X, e.Location.Y
        /// 
        /// @return The mouse location in the picture box.
        private void pictureBox_MouseUp(object sender, MouseEventArgs e)
        {
            PointD stagePoint = ImageToViewSpace(e.Location.X, e.Location.Y);
            PointD p = StageCanvasMode && SelectedImage != null
                ? StageToImageWorld(SelectedImage, stagePoint) : stagePoint;
            mouseUpButtons = e.Button;
            mouseDownButtons = MouseButtons.None;
            MouseUpInt = new PointD(e.X, e.Y);
            mouseUp = p;
            down = false;
            up = true;
            if (SelectedImage == null)
                return;
            App.viewer = this;
            tools.ToolUp(p, e.Button);
        }
        /// The function is called when the mouse is pressed down on the picturebox
        /// 
        /// @param sender the object that raised the event
        /// @param MouseEventArgs e
        /// 
        /// @return The mouseDownButtons is being returned.
        private void pictureBox_MouseDown(object sender, MouseEventArgs e)
        {
            App.viewer = this;
            MouseDownInt = new PointD(e.X, e.Y);
            MouseMoveInt = MouseDownInt;
            mouseDownButtons = e.Button;
            mouseUpButtons = MouseButtons.None;
            PointD p = ImageToViewSpace(e.Location.X, e.Location.Y);
            pd = new PointD(p.X, p.Y);
            mouseDown = pd;
            mouseD = new PointD(e.Location.X, e.Location.Y);
            down = true;
            up = false;
            if (SelectedImage == null)
                return;
            tools.BringToFront();
            if (e.Button == MouseButtons.Left)
            {
                BioImage? hit = StageCanvasMode
                    ? StageImagesForDisplay().LastOrDefault(b => StageBounds(b).IntersectsWith(p))
                    : Images.LastOrDefault(b => new RectangleD(b.Volume.Location.X, b.Volume.Location.Y,
                        b.Volume.Width, b.Volume.Height).IntersectsWith(p));
                if (hit != null)
                {
                    selectingImagesByMouse = true;
                    try { SelectedIndex = Images.IndexOf(hit); }
                    finally { selectingImagesByMouse = false; }
                }
                if (Ctrl)
                {
                    if (hit != null)
                    {
                        hit.selected = !hit.selected;
                        if (!hit.selected)
                        {
                            int remaining = Images.FindLastIndex(image => image.selected);
                            if (remaining >= 0)
                            {
                                selectingImagesByMouse = true;
                                try { SelectedIndex = remaining; }
                                finally { selectingImagesByMouse = false; }
                            }
                        }
                    }
                }
                else
                    foreach (BioImage image in Images)
                        image.selected = ReferenceEquals(image, hit);
                UpdateView(false);
            }
            PointD toolPoint = StageCanvasMode && SelectedImage != null
                ? StageToImageWorld(SelectedImage, p) : p;
            pd = toolPoint;
            mouseDown = toolPoint;
            if (!Ctrl && e.Button == MouseButtons.Left && Tools.currentTool.type != Tools.Tool.Type.rectSel)
            {
                foreach (ROI item in selectedAnnotations)
                {
                    if (item.Selected)
                        item.selectedPoints.Clear();
                }
                selectedAnnotations.Clear();
            }

            if (Tools.currentTool.type == Tools.Tool.Type.move && e.Button == MouseButtons.Left)
            {
                float width = (float)GetSelectionBoxHitSize();
                float height = (float)GetSelectionBoxHitSize();
                IEnumerable<BioImage> selectableImages = StageCanvasMode
                    ? new[] { SelectedImage } : Images;
                foreach (BioImage bi in selectableImages)
                {
                    foreach (ROI an in bi.Annotations)
                    {
                        if (an.GetSelectBound(width, height).IntersectsWith(new RectangleD(toolPoint.X, toolPoint.Y, 1, 1)))
                        {
                            selectedAnnotations.Add(an);
                            an.Selected = true;
                            RectangleD[] sels = an.GetSelectBoxes(Tools.selectBoxSize);
                            double hitSize = GetSelectionBoxHitSize();
                            RectangleD r = new RectangleD(toolPoint.X - hitSize / 2, toolPoint.Y - hitSize / 2, hitSize, hitSize);
                            for (int i = 0; i < sels.Length; i++)
                            {
                                if (sels[i].IntersectsWith(r))
                                {
                                    an.selectedPoints.Add(i);
                                }
                            }
                        }
                        else
                            if (!Ctrl)
                            an.Selected = false;
                    }
                }
                UpdateOverlay();
            }

            if (e.Button == MouseButtons.Left)
            {
                UpdateMouseStatus(p);
            }
            UpdateStatus();
            tools.ToolDown(mouseDown, e.Button);
        }
        /// > If the user double clicks on the picture box, then the selected image is set to the image
        /// that the user double clicked on
        /// 
        /// @param sender The object that raised the event.
        /// @param MouseEventArgs e.Location.X, e.Location.Y
        /// 
        /// @return The return value is a PointD object.
        private void pictureBox_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            if (SelectedImage == null)
                return;
            App.viewer = this;
            PointD p = ToViewSpace(e.Location.X, e.Location.Y);
            PointD toolPoint = StageCanvasMode
                ? StageToImageWorld(SelectedImage, p) : p;
            tools.ToolDown(toolPoint, e.Button);
            if (e.Button != MouseButtons.XButton1 && e.Button != MouseButtons.XButton2)
            {
                if (StageCanvasMode)
                {
                    stageCenter = p;
                    UpdateView(false);
                }
                else Origin = new PointD(-p.X, -p.Y);
            }
        }
        /// If the user has selected a ROI, then delete it
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        /// 
        /// @return The selected ROI is being returned.
        private void deleteROIToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedImage == null)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(SelectedImage, "delete ROIs");
            foreach (ROI item in AnnotationsRGB)
            {
                if (item.Selected && (item.selectedPoints.Count == 0 || item.selectedPoints.Count == item.GetPointCount() || item.type == ROI.Type.Ellipse || item.type == ROI.Type.Rectangle))
                {
                    SelectedImage.Annotations.Remove(item);
                }
                else
                {
                    if ((item.type == ROI.Type.Polygon || item.type == ROI.Type.Freeform || item.type == ROI.Type.Polyline) && item.selectedPoints.Count > 0)
                    {
                        item.RemovePoints(item.selectedPoints.ToArray());

                    }
                    item.selectedPoints.Clear();
                }
            }
            UpdateOverlay();
        }
        /// This function is used to set the text of the selected ROI
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        /// 
        /// @return The DialogResult.OK is being returned.
        private void setTextSelectionToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedImage == null)
                return;
            foreach (ROI item in AnnotationsRGB)
            {
                if (item.Selected)
                {
                    TextInput input = new TextInput(item.Text);
                    if (input.ShowDialog() != DialogResult.OK)
                        return;
                    App.tools?.FinishAnnotationGesture();
                    using var edit = AnnotationHistory.Begin(SelectedImage, "edit ROI text");
                    item.Text = input.TextValue;
                    item.family = input.font.FontFamily.Name;
                    item.fontSize = input.font.Size;
                    item.strokeColor = AForge.Color.FromArgb(input.color.R, input.color.G, input.color.B);
                    UpdateOverlay();
                }
            }
        }

        /// It creates a bitmap, draws the view and overlay to it, and then copies it to the clipboard
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void copyViewToClipboardToolStripMenuItem_Click(object sender, EventArgs e)
        {
            System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(ViewWidth, ViewHeight);
            using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
            {
                DrawView(g);
                DrawOverlay(g);
            }
            System.Windows.Forms.Clipboard.SetImage(bmp);
        }
        List<ROI> copys = new List<ROI>();

        /// It takes the selected ROIs and copies them to the clipboard
        public void CopySelection()
        {
            copys.Clear();
            string s = "";
            foreach (ROI item in AnnotationsRGB)
            {
                if (item.Selected)
                {
                    copys.Add(item);
                    s += BioImage.ROIToString(item);
                }
            }
            System.Windows.Forms.Clipboard.SetText(s);
        }
        /// We get the text from the clipboard, split it into lines, and then for each line, if it's
        /// longer than 8 characters, we convert it to an ROI and add it to the image
        public void PasteSelection()
        {
            if (SelectedImage == null)
                return;
            App.tools?.FinishAnnotationGesture();
            using var edit = AnnotationHistory.Begin(SelectedImage, "paste ROIs");
            string[] sts = System.Windows.Forms.Clipboard.GetText().Split(BioImage.NewLine);
            foreach (string line in sts)
            {
                if (line.Length > 8)
                {
                    ROI an = BioImage.StringToROI(line);
                    //We set the coordinates of the ROI's we are pasting
                    an.coord = GetCoordinate();
                    SelectedImage.Annotations.Add(an);
                }
            }
            UpdateOverlay();
        }
        /// CopySelection() copies the selected region of the image to the clipboard
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        private void copyROIToolStripMenuItem_Click(object sender, EventArgs e)
        {
            CopySelection();
        }

        /// PasteSelection() is a function that takes the current selection and pastes it into the
        /// current image
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event data.
        private void pasteROIToolStripMenuItem_Click(object sender, EventArgs e)
        {
            PasteSelection();
        }

        /// If the ShowControls variable is true, set it to false. Otherwise, set it to true
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        private void hideControlsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (ShowControls)
                ShowControls = false;
            else
                ShowControls = true;
        }

        /// If the ShowControls variable is true, set it to false. Otherwise, set it to true
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void showControlToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (ShowControls)
                ShowControls = false;
            else
                ShowControls = true;
        }

        /// It sets the value of the ShowStatus variable to false
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void HideStatusMenuItem_Click(object sender, EventArgs e)
        {
            ShowStatus = !ShowStatus;
        }
        /// When the user clicks on the RGB menu item, set the mode to RGB.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void rGBToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Mode = ViewMode.RGBImage;
        }

        /// The function is called when the user clicks on the "Filtered" menu item
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes containing event data.
        private void filteredToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Mode = ViewMode.Filtered;
        }

        /// If the user clicks on the "Raw" menu item, then set the Mode property to ViewMode.Raw
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The EventArgs class is the base class for classes that contain event data.
        private void rawToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Mode = ViewMode.Raw;
        }
        /// It takes a point in the image space and returns the point in the view space
        /// 
        /// @param x the x coordinate of the point in the image
        /// @param y the y coordinate of the point in the image
        /// 
        /// @return The point in the image space that corresponds to the point in the view space.
        public PointD ImageToViewSpace(double x, double y)
        {
            if (StageCanvasMode)
                return StageFromScreen(x, y);
            if (SelectedImage == null)
                return ToViewSpace(x, y);
            if (SelectedImage.isPyramidal)
            {
                return new PointD(PyramidalOrigin.X + (x * Resolution), PyramidalOrigin.Y + (y * Resolution));
            }
            else
                return ToViewSpace(x, y);
        }
        /// Convert a point from world space to view space
        /// 
        /// @param PointF The point to convert
        /// 
        /// @return A PointD object.
        public PointF ToViewSpace(PointF p)
        {
            PointD d = ToViewSpace(p.X, p.Y);
            return new PointF((float)d.X, (float)d.Y);
        }
        /// > Converts a point from world space to view space
        /// 
        /// @param PointD A class that contains an X and Y value.
        /// 
        /// @return A PointD object.
        public PointD ToViewSpace(PointD p)
        {
            return ToViewSpace(p.X, p.Y); ;
        }
        /// > ToViewSpace(x, y) = (ToViewSizeW(x - (ViewWidth / 2)) / Scale.Width) - Origin.X;
        /// 
        /// @param x The x coordinate of the point to convert
        /// @param y The y coordinate of the point to convert.
        /// 
        /// @return A PointD object.
        public PointD ToViewSpace(double x, double y)
        {
            if (StageCanvasMode)
                return StageFromScreen(x, y);
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return new PointD((x - PyramidalOrigin.X) / Resolution, (y - PyramidalOrigin.Y) / Resolution);
                }
            double dx, dy;
            dx = (ToViewSizeW(x - (ViewWidth / 2)) / Scale.Width) - Origin.X;
            dy = (ToViewSizeH(y - (ViewHeight / 2)) / Scale.Height) - Origin.Y;
            return new PointD(dx, dy);
        }
        /// Convert a value in microns to a value in pixels
        /// 
        /// @param d the size in microns
        /// 
        /// @return The return value is the size of the object in pixels.
        private double ToViewSizeW(double d)
        {
            if (StageCanvasMode)
            {
                if (stageOverlayImage?.isPyramidal == true &&
                    (stageOverlayImage.OpenSlideBase?.Schema ?? stageOverlayImage.SlideBase?.Schema) is { } schema)
                    d *= StageBounds(stageOverlayImage).W / schema.Extent.Width;
                return d / stageUnitsPerPixel;
            }
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double x = (double)(d / PxWmicron);
            return x;
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param d the size in microns
        /// 
        /// @return The return value is the size of the object in pixels.
        public double ToViewSizeH(double d)
        {
            if (StageCanvasMode)
            {
                if (stageOverlayImage?.isPyramidal == true &&
                    (stageOverlayImage.OpenSlideBase?.Schema ?? stageOverlayImage.SlideBase?.Schema) is { } schema)
                    d *= StageBounds(stageOverlayImage).H / schema.Extent.Height;
                return d / stageUnitsPerPixel;
            }
            if (SelectedImage != null)
                if (SelectedImage.isPyramidal)
                {
                    return d / Resolution;
                }
            double y = (double)(d / PxHmicron);
            return y;
        }
        /// Convert a distance in microns to a distance in pixels on the screen
        /// 
        /// @param d the distance in microns
        /// 
        /// @return The width of the image in pixels.
        public double ToViewW(double d)
        {
            double x = (double)(d / PxWmicron) / scale.Width;
            return x;
        }
        /// > Convert a distance in microns to a distance in pixels
        /// 
        /// @param d the distance in microns
        /// 
        /// @return The return value is the y-coordinate of the point in the view.
        public double ToViewH(double d)
        {
            double y = (double)(d / PxHmicron) / scale.Height;
            return y;
        }
        /// > It converts a point in world space to a point in screen space
        /// 
        /// @param x The x coordinate of the point to convert.
        /// @param y The y coordinate of the point to transform.
        /// 
        /// @return A PointD object.
        public PointD ToScreenSpace(double x, double y)
        {
            if (StageCanvasMode)
            {
                if (stageOverlayImage != null)
                {
                    PointD stage = ImageToStageWorld(stageOverlayImage, new PointD(x, y));
                    return StageToScreen(stage.X, stage.Y);
                }
                return StageToScreen(x, y);
            }
            if (SelectedImage != null && SelectedImage.isPyramidal)
            {
                return new PointD((x - PyramidalOrigin.X) / Resolution, (y - PyramidalOrigin.Y) / Resolution);
            }
            double fx = ToScreenScaleW(Origin.X + x);
            double fy = ToScreenScaleH(Origin.Y + y);
            return new PointD(fx, fy);
        }
        /// > Converts a point from world space to screen space
        /// 
        /// @param PointD A class that contains an X and Y value.
        /// 
        /// @return A PointD object.
        public PointD ToScreenSpace(PointD p)
        {
            return ToScreenSpace(p.X, p.Y);
        }
        /// Convert a point in the world coordinate system to the screen coordinate system
        /// 
        /// @param PointF The point you want to convert to screen space.
        /// 
        /// @return A PointD object.
        public PointF ToScreenSpace(PointF p)
        {
            PointD pd = ToScreenSpace(p.X, p.Y);
            return new PointF((float)pd.X, (float)pd.Y);
        }
        /// > It takes an array of points and returns an array of points
        /// 
        /// @param p The point to convert
        /// 
        /// @return A PointF array.
        public PointF[] ToScreenSpace(PointF[] p)
        {
            PointF[] pf = new PointF[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                pf[i] = ToScreenSpace(p[i]);
            }
            return pf;
        }
        private Font GetLabelFont(ROI an)
        {
            string family = string.IsNullOrWhiteSpace(an?.family) ? SystemFonts.DefaultFont.FontFamily.Name : an.family;
            float size = an != null && an.fontSize > 0 ? an.fontSize : SystemFonts.DefaultFont.Size;
            try
            {
                return new Font(family, size);
            }
            catch
            {
                return new Font(SystemFonts.DefaultFont.FontFamily, SystemFonts.DefaultFont.Size);
            }
        }
        private Font GetScaledLabelFont(ROI an, float zoomScale)
        {
            string family = string.IsNullOrWhiteSpace(an?.family) ? SystemFonts.DefaultFont.FontFamily.Name : an.family;
            float baseSize = an != null && an.fontSize > 0 ? an.fontSize : SystemFonts.DefaultFont.Size;
            float scale = Math.Max(0.0001f, zoomScale);
            try
            {
                return new Font(family, baseSize / scale);
            }
            catch
            {
                return new Font(SystemFonts.DefaultFont.FontFamily, SystemFonts.DefaultFont.Size / scale);
            }
        }
        private System.Drawing.RectangleF GetLabelScreenRect(ROI an)
        {
            if (an == null)
                return System.Drawing.RectangleF.Empty;
            AForge.RectangleD rect = ToScreenSpace(an.BoundingBox);
            return new System.Drawing.RectangleF((float)rect.X, (float)rect.Y, (float)rect.W, (float)rect.H);
        }
        /// > It converts a 3D point to a 2D point
        /// 
        /// @param Point3D 
        /// 
        /// @return A PointF object.
        public PointF ToScreenSpace(Point3D p)
        {
            PointD pd = ToScreenSpace(p.X, p.Y);
            return new PointF((float)pd.X, (float)pd.Y);
        }
        /// ToScreenScaleW() returns the number of pixels that correspond to the given number of microns
        /// 
        /// @param x the x coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenScaleW(double x)
        {
            if (StageCanvasMode) return (float)(x / stageUnitsPerPixel);
            return (float)(x * PxWmicron);
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param y the y coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenScaleH(double y)
        {
            if (StageCanvasMode) return (float)(y / stageUnitsPerPixel);
            return (float)(y * PxHmicron);
        }
        /// > Convert a point in the world coordinate system to a point in the screen coordinate system
        /// 
        /// @param PointD 
        /// 
        /// @return A PointF object.
        public PointF ToScreenScale(PointD p)
        {
            float x = ToScreenScaleW((float)p.X);
            float y = ToScreenScaleH((float)p.Y);
            return new PointF(x, y);
        }
        /// It converts a rectangle in microns to a rectangle in pixels
        /// 
        /// @param x The x coordinate of the rectangle
        /// @param y -0.0015
        /// @param w width of the image in microns
        /// @param h height of the rectangle
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenRect(double x, double y, double w, double h)
        {
            if (StageCanvasMode)
            {
                PointD topLeft = ToScreenSpace(x, y);
                return new RectangleD(topLeft.X, topLeft.Y, ToViewSizeW(w), ToViewSizeH(h));
            }
            if (SelectedImage == null)
            {
                PointD pf;
                pf = ToScreenSpace(x, y);
                return new RectangleD(pf.X, pf.Y, ToScreenScaleW(w), ToScreenScaleH(h));
            }
            if (SelectedImage.isPyramidal)
            {
                PointD d = ToScreenSpace(x, y);
                double dw = ToViewSizeW(w);
                double dh = ToViewSizeH(h);
                return new RectangleD(d.X, d.Y, dw, dh);
            }
            else
            {
                PointD pf = ToScreenSpace(x, y);
                return new RectangleD(pf.X, pf.Y, ToScreenScaleW(w), ToScreenScaleH(h));
            }
        }
        /// > It takes a rectangle in the coordinate system of the stage and returns a rectangle in the
        /// coordinate system of the picturebox
        /// 
        /// @param x The x coordinate of the upper-left corner of the rectangle.
        /// @param y The y-coordinate of the upper-left corner of the rectangle.
        /// @param w width of the rectangle
        /// @param h height of the rectangle
        /// 
        /// @return A SKRect object.
        public SKRect ToSKRect(double x, double y, double w, double h)
        {
            double xd = gl.Width / 2;
            double yd = gl.Height / 2;
            return new SKRect((float)(xd - x), (float)(yd - y), (float)(xd - (x + w)), (float)(yd - (y + h)));
        }
        /// > It converts a rectangle from world space to screen space
        /// 
        /// @param RectangleD The rectangle to convert.
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenSpace(RectangleD p)
        {
            return ToScreenRect(p.X, p.Y, p.W, p.H);
        }
        /// > It converts a rectangle from world space to screen space
        /// 
        /// @param RectangleF The rectangle to convert.
        /// 
        /// @return A RectangleF object.
        public RectangleD ToScreenSpace(RectangleF p)
        {
            return ToScreenRect(p.X, p.Y, p.Width, p.Height);
        }
        /// It takes an array of RectangleD objects and returns an array of RectangleF objects
        /// 
        /// @param p The rectangle to convert
        /// 
        /// @return A RectangleF[]
        public RectangleD[] ToScreenSpace(RectangleD[] p)
        {
            RectangleD[] rs = new RectangleD[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                rs[i] = ToScreenSpace(p[i]);
            }
            return rs;
        }
        /// It takes an array of RectangleF objects and returns an array of RectangleF objects
        /// 
        /// @param p The rectangle to convert
        /// 
        /// @return A RectangleF[]
        public RectangleF[] ToScreenSpace(RectangleF[] p)
        {
            RectangleF[] rs = new RectangleF[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                rs[i] = ToScreenSpace(p[i]).ToRectangleF();
            }
            return rs;
        }
        /// > Convert a list of points from world space to screen space
        /// 
        /// @param p The point to convert
        /// 
        /// @return A PointF[] array of points.
        public PointF[] ToScreenSpace(PointD[] p)
        {
            PointF[] rs = new PointF[p.Length];
            for (int i = 0; i < p.Length; i++)
            {
                PointD pd = ToScreenSpace(p[i]);
                rs[i] = new PointF((float)pd.X, (float)pd.Y);
            }
            return rs;
        }
        /// ToScreenW(x) = x * PxWmicron
        /// 
        /// @param x the x coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenW(double x)
        {
            return (float)(x * PxWmicron);
        }
        /// > Convert a value in microns to a value in pixels
        /// 
        /// @param y the y coordinate of the point to be converted
        /// 
        /// @return The return value is a float.
        public float ToScreenH(double y)
        {
            return (float)(y * PxHmicron);
        }
        /// If the user presses the "C" key while holding down the "Control" key, then the function
        /// "CopySelection" is called
        /// 
        /// @param sender The object that raised the event.
        /// @param KeyEventArgs The event arguments for the key press.
        /// 
        /// @return The return value is a PointD object.
        public void ImageView_KeyDown(object sender, KeyEventArgs e)
        {
            double moveAmount = 5 * Scale.Width;
            Plugins.KeyDownEvent(sender, e);
            if (e.KeyCode == Keys.C && e.Control)
            {
                CopySelection();
                return;
            }
            if (e.KeyCode == Keys.V && e.Control)
            {
                PasteSelection();
                return;
            }
            if (StageCanvasMode)
            {
                double step = 20 * stageUnitsPerPixel;
                if (e.KeyCode is Keys.Subtract or Keys.NumPad7)
                    ZoomStageCanvas(ViewWidth / 2, ViewHeight / 2, 1 / 1.2);
                else if (e.KeyCode is Keys.Add or Keys.NumPad9)
                    ZoomStageCanvas(ViewWidth / 2, ViewHeight / 2, 1.2);
                else if (e.KeyCode is Keys.W or Keys.NumPad8)
                    PanStageCanvas(new PointD(0, step));
                else if (e.KeyCode is Keys.S or Keys.NumPad2)
                    PanStageCanvas(new PointD(0, -step));
                else if (e.KeyCode is Keys.A or Keys.NumPad4)
                    PanStageCanvas(new PointD(step, 0));
                else if (e.KeyCode is Keys.D or Keys.NumPad6)
                    PanStageCanvas(new PointD(-step, 0));
                else
                    return;
                return;
            }
            if (e.KeyCode == Keys.Subtract || e.KeyCode == Keys.NumPad7)
            {
                if (SelectedImage.isPyramidal)
                    ZoomPyramidalAt(new System.Drawing.Point(ViewWidth / 2, ViewHeight / 2), 0.9);
                else
                    Scale = new SizeF(Scale.Width - 0.1f, Scale.Height - 0.1f);
                if (!SelectedImage.isPyramidal)
                    UpdateView();
            }
            if (e.KeyCode == Keys.Add || e.KeyCode == Keys.NumPad9)
            {
                if (SelectedImage.isPyramidal)
                    ZoomPyramidalAt(new System.Drawing.Point(ViewWidth / 2, ViewHeight / 2), 1.1);
                else
                    Scale = new SizeF(Scale.Width + 0.1f, Scale.Height + 0.1f);
                if (!SelectedImage.isPyramidal)
                    UpdateView();
            }
            if (e.KeyCode == Keys.W || e.KeyCode == Keys.NumPad8)
            {
                if (SelectedImage.isPyramidal)
                    PyramidalOrigin = new PointD(PyramidalOrigin.X, PyramidalOrigin.Y - moveAmount);
                else
                    Origin = new PointD(Origin.X, Origin.Y + moveAmount);
                UpdateView();
            }
            if (e.KeyCode == Keys.S || e.KeyCode == Keys.NumPad2)
            {
                if (SelectedImage.isPyramidal)
                    PyramidalOrigin = new PointD(PyramidalOrigin.X, PyramidalOrigin.Y + moveAmount);
                else
                    Origin = new PointD(Origin.X, Origin.Y - moveAmount);
                UpdateView();
            }
            if (e.KeyCode == Keys.A || e.KeyCode == Keys.NumPad4)
            {
                if (SelectedImage.isPyramidal)
                    PyramidalOrigin = new PointD(PyramidalOrigin.X - moveAmount, PyramidalOrigin.Y);
                else
                    Origin = new PointD(Origin.X + moveAmount, Origin.Y);
                UpdateView();
            }
            if (e.KeyCode == Keys.D || e.KeyCode == Keys.NumPad6)
            {
                if (SelectedImage.isPyramidal)
                    PyramidalOrigin = new PointD(PyramidalOrigin.X + moveAmount, PyramidalOrigin.Y);
                else
                    Origin = new PointD(Origin.X - moveAmount, Origin.Y);
                UpdateView();
            }
        }
        private void ImageView_KeyUp(object sender, KeyEventArgs e)
        {
            Plugins.KeyUpEvent(sender, e);
        }
        private void ImageView_KeyPress(object sender, System.Windows.Forms.KeyPressEventArgs e)
        {
            Plugins.KeyPressEvent(sender, e);
        }
        /// If the selected image is not null, set the origin to the center of the image, and set the
        /// scale to the height of the image.
        /// 
        /// @return The method is returning the value of the variable "Scale"
        public void GoToImage()
        {
            GoToImage(SelectedIndex);
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD PyramidalOriginTransformed
        {
            get { return new PointD(PyramidalOrigin.X * Resolution, PyramidalOrigin.Y * Resolution); }
            set { PyramidalOrigin = new PointD(value.X / Resolution, value.Y / Resolution); }
        }
        PointD mouseDownInt = new PointD(0, 0);
        PointD mouseUpInt = new PointD(0, 0);
        PointD mouseMoveInt = new PointD(0, 0);
        PointD mouseMove = new PointD(0, 0);
        /* A property that returns the value of the mouseDownInt variable. */
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD MouseDownInt
        {
            get { return mouseDownInt; }
            set { mouseDownInt = value; }
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD MouseUpInt
        {
            get { return mouseUpInt; }
            set { mouseUpInt = value; }
        }
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public PointD MouseMoveInt
        {
            get { return mouseMoveInt; }
            set { mouseMoveInt = value; }
        }

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool ShowMasks { get; set; } = true;

        /// It takes an image index and centers the image in the viewport
        /// 
        /// @param i the index of the image to go to
        /// 
        /// @return The method is returning the value of the variable "i"
        public void GoToImage(int i)
        {
            if (i < 0 || Images.Count <= i)
                return;
            App.viewer = this;
            if (SelectedIndex != i)
                SelectedIndex = i;
            BioImage image = Images[i];
            foreach (BioImage candidate in Images)
                candidate.selected = ReferenceEquals(candidate, image);
            if (StageCanvasMode)
            {
                FitStageImage(image);
                return;
            }
            int viewportWidth = GetEffectiveViewWidth();
            int viewportHeight = GetEffectiveViewHeight();
            if (UsesSlideRenderer(image))
            {
                CenterPyramidalImage(image, viewportWidth, viewportHeight);
                UpdateView();
                return;
            }

            double dx = image.Volume.Width / 2;
            double dy = image.Volume.Height / 2;
            origin = new PointD(-(image.Volume.Location.X + dx), -(image.Volume.Location.Y + dy));
            double screenWidth = Math.Abs(ToScreenScaleW(image.Volume.Width));
            double screenHeight = Math.Abs(ToScreenScaleH(image.Volume.Height));
            double wx = screenWidth > 0 ? viewportWidth / screenWidth : 1;
            double wy = screenHeight > 0 ? viewportHeight / screenHeight : 1;
            double fitScale = Math.Min(wx, wy);
            if (fitScale <= 0 || double.IsNaN(fitScale) || double.IsInfinity(fitScale))
                fitScale = 1;
            scale = new SizeF((float)fitScale, (float)fitScale);
            update = true;
            UpdateView();
        }

        private int GetEffectiveViewWidth()
        {
            int width = ViewWidth;
            if (width <= 1)
                width = viewpanel?.ClientSize.Width ?? Width;
            if (width <= 1)
                width = Width;
            return Math.Max(1, width);
        }

        private int GetEffectiveViewHeight()
        {
            int height = ViewHeight;
            if (height <= 1)
                height = viewpanel?.ClientSize.Height ?? Height;
            if (height <= 1)
                height = Height;
            return Math.Max(1, height);
        }

        private void CenterPyramidalImage(BioImage image, int viewportWidth, int viewportHeight)
        {
            if (!TryGetPyramidalWorldBounds(image, out double minX, out double minY, out double maxX, out double maxY))
                return;

            double worldWidth = maxX - minX;
            double worldHeight = maxY - minY;
            if (worldWidth <= 0 || worldHeight <= 0)
                return;

            double fitResolution = Math.Max(worldWidth / viewportWidth, worldHeight / viewportHeight) * 1.02;
            if (fitResolution <= 0 || double.IsNaN(fitResolution) || double.IsInfinity(fitResolution))
                fitResolution = image.Resolution > 0 ? image.Resolution : 1;

            image.Resolution = fitResolution;
            double viewportWorldWidth = viewportWidth * fitResolution;
            double viewportWorldHeight = viewportHeight * fitResolution;
            double centerX = minX + (worldWidth / 2);
            double centerY = minY + (worldHeight / 2);

            image.PyramidalOrigin = new PointD(
                centerX - (viewportWorldWidth / 2),
                -(centerY + (viewportWorldHeight / 2)));
        }

        private void CenterPyramidalOrigin(BioImage image, int viewportWidth, int viewportHeight)
        {
            if (viewportWidth <= 1 || viewportHeight <= 1)
                return;
            if (!TryGetPyramidalWorldBounds(image, out double minX, out double minY, out double maxX, out double maxY))
                return;

            double worldWidth = maxX - minX;
            double worldHeight = maxY - minY;
            if (worldWidth <= 0 || worldHeight <= 0)
                return;

            double visibleWidth = viewportWidth * Math.Max(image.Resolution, 1e-9);
            double visibleHeight = viewportHeight * Math.Max(image.Resolution, 1e-9);
            double centerX = minX + (worldWidth / 2.0);
            double centerY = minY + (worldHeight / 2.0);

            image.PyramidalOrigin = new PointD(
                centerX - (visibleWidth / 2.0),
                -(centerY + (visibleHeight / 2.0)));
        }

        private bool TryGetPyramidalWorldBounds(BioImage image, out double minX, out double minY, out double maxX, out double maxY)
        {
            minX = minY = maxX = maxY = 0;
            if (image.IsZarrSource)
            {
                RectangleD bounds = OverviewWorldBounds(image);
                minX = bounds.X;
                maxX = bounds.X + bounds.W;
                maxY = -bounds.Y;
                minY = -(bounds.Y + bounds.H);
                return maxX > minX && maxY > minY;
            }
            BruTile.ITileSchema schema = null;
            if (image.OpenSlideBase != null)
                schema = image.OpenSlideBase.Schema;
            else if (image.SlideBase != null)
                schema = image.SlideBase.Schema;

            if (schema != null)
            {
                minX = schema.Extent.MinX;
                minY = schema.Extent.MinY;
                maxX = schema.Extent.MaxX;
                maxY = schema.Extent.MaxY;
                return maxX > minX && maxY > minY;
            }

            if (image.Resolutions.Count == 0)
                return false;

            double unitsPerPixel = image.GetUnitPerPixel(0);
            if (unitsPerPixel <= 0 || double.IsNaN(unitsPerPixel) || double.IsInfinity(unitsPerPixel))
                unitsPerPixel = 1;

            minX = 0;
            maxX = image.Resolutions[0].SizeX * unitsPerPixel;
            maxY = 0;
            minY = -(image.Resolutions[0].SizeY * unitsPerPixel);
            return maxX > minX && maxY > minY;
        }

        /// It opens a new form, and then it opens a new image in that form.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void goToImageToolStripMenuItem_Click(object sender, EventArgs e)
        {
            GoToImage();
        }
        /// The function is called when the user clicks on the "Go To" menu item. It sets the origin to
        /// the point where the user clicked
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void goToToolStripMenuItem1_Click(object sender, EventArgs e)
        {
            Origin = new PointD(mouseDown.X, mouseDown.Y);
        }
        /// > When the user clicks on the "Go to Image" menu item, the program will clear the menu
        /// item's drop down menu and then add a menu item for each image in the Images list
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        private void goToImageToolStripMenuItem_DropDownOpening(object sender, EventArgs e)
        {
            ToolStripMenuItem item = (ToolStripMenuItem)sender;
            item.DropDownItems.Clear();
            for (int i = 0; i < Images.Count; i++)
            {
                BioImage im = Images[i];
                ToolStripMenuItem it = new ToolStripMenuItem();
                it.Text = $"{i}: {im.filename}";
                it.Tag = i;
                item.DropDownItems.Add(it);
            }
        }
        /// When the user clicks on an item in the dropdown menu, the function finds the index of the
        /// image in the list of images and then calls the GoToImage function with that index
        /// 
        /// @param sender System.Object
        /// @param ToolStripItemClickedEventArgs 
        /// 
        /// @return The filename of the image that was clicked on.
        private void goToImageToolStripMenuItem_DropDownItemClicked(object sender, ToolStripItemClickedEventArgs e)
        {
            if (e.ClickedItem.Tag is int index && index >= 0 && index < Images.Count)
            {
                GoToImage(index);
                return;
            }
        }
        public new void Dispose()
        {
            DisposeStageCanvas();
            foreach (var bitmap in Bitmaps)
                bitmap?.Dispose();
            Bitmaps.Clear();
            base.Dispose();
        }

        /// The function is called when the user clicks on the "Go To" menu item in the context menu.
        /// The function sets the stage position to the position of the mouse click
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs e
        private void goToToolStripMenuItem_Click_1(object sender, EventArgs e)
        {
            Microscope.Stage.SetPosition(mouseDown.X, mouseDown.Y);
        }

        /// It draws the selected ROI's on the image
        /// 
        /// @param sender
        /// @param EventArgs e
        private void drawToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Graphics.Graphics g = Graphics.Graphics.FromImage(SelectedBuffer);
            foreach (ROI item in AnnotationsRGB)
            {
                Graphics.Pen p = new Graphics.Pen(Tools.DrawColor, (int)Tools.StrokeWidth, SelectedBuffer.BitsPerPixel);
                g.pen = p;
                if (item.Selected)
                {
                    if (item.type == ROI.Type.Point)
                    {
                        PointD pt = SelectedImage.ToImageSpace(item.Points[0]);
                        g.FillEllipse(new RectangleF((float)pt.X - 2f, (float)pt.Y - 2f, 4f, 4f), p.color);
                    }
                    else
                    if (item.type == ROI.Type.Line)
                    {
                        g.DrawLine(new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(0)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(0)).Y), new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(1)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(1)).Y));
                    }
                    else
                    if (item.type == ROI.Type.Rectangle)
                    {
                        g.DrawRectangle(SelectedImage.ToImageSpace(item.BoundingBox));
                    }
                    else
                    if (item.type == ROI.Type.Ellipse)
                    {
                        g.DrawEllipse(SelectedImage.ToImageSpace(item.BoundingBox));
                    }
                    else
                    if (item.type == ROI.Type.Freeform || item.type == ROI.Type.Polygon || item.type == ROI.Type.Polyline)
                    {
                        if (item.closed)
                        {
                            for (int i = 0; i < item.GetPointCount() - 1; i++)
                            {
                                g.DrawLine(new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(i)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(i)).Y), new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(i + 1)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(i + 1)).Y));
                            }
                            g.DrawLine(new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(0)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(0)).Y), new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(item.GetPointCount() - 1)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(item.GetPointCount() - 1)).Y));

                        }
                        else
                        {
                            for (int i = 0; i < item.GetPointCount() - 1; i++)
                            {
                                g.DrawLine(new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(i)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(i)).Y), new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(i + 1)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(i + 1)).Y));
                            }
                        }
                    }
                }
            }
            update = true;
            UpdateImage();
        }

        /// It takes the selected ROI's and draws them on the image
        /// 
        /// @param sender
        /// @param EventArgs e
        private void fillToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Graphics.Graphics g = Graphics.Graphics.FromImage(SelectedBuffer);
            foreach (ROI item in AnnotationsRGB)
            {
                Graphics.Pen p = new Graphics.Pen(Tools.DrawColor, (int)Tools.StrokeWidth, SelectedBuffer.BitsPerPixel);
                if (item.Selected)
                {
                    if (item.type == ROI.Type.Point)
                    {
                        PointD pt = SelectedImage.ToImageSpace(item.Points[0]);
                        g.FillEllipse(new RectangleF((float)pt.X - 2f, (float)pt.Y - 2f, 4f, 4f), p.color);
                    }
                    else
                    if (item.type == ROI.Type.Line)
                    {
                        g.DrawLine(new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(0)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(0)).Y), new PointF((float)SelectedImage.ToImageSpace(item.GetPoint(1)).X, (float)SelectedImage.ToImageSpace(item.GetPoint(1)).Y));
                    }
                    else
                    if (item.type == ROI.Type.Rectangle)
                    {
                        g.FillRectangle(SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                    }
                    else
                    if (item.type == ROI.Type.Ellipse)
                    {
                        g.FillEllipse(SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                    }
                    else
                    if (item.type == ROI.Type.Freeform || item.type == ROI.Type.Polygon || item.type == ROI.Type.Polyline)
                    {
                        g.FillPolygon(SelectedImage.ToImageSpace(item.GetPointsF()), SelectedImage.ToImageSpace(item.BoundingBox), p.color);
                    }
                }
            }
            update = true;
            UpdateImage();
        }

        public void GoToStage()
        {
            RectangleD d = Microscope.GetViewRectangle(false);
            if (StageCanvasMode)
            {
                if (ValidStageView(d))
                {
                    FitStageViewport(d);
                    UpdateView(false);
                }
                return;
            }
            double dx = d.W / 2;
            double dy = d.H / 2;
            Origin = new PointD(-(d.X + dx), -(d.Y + dy));
            double wx, wy;
            wx = Math.Abs(ViewWidth / ToScreenScaleW(d.W));
            wy = Math.Abs(ViewHeight / ToScreenScaleH(d.H));
            scale.Width = (float)wy;
            scale.Height = (float)wy;
            update = true;
            UpdateView();
        }
        /// Move the stage to the location of the selected image
        public void MoveStageToImage()
        {
            MoveStageToImage(SelectedIndex);
        }
        /// Move the stage to the location of the image at index i
        /// 
        /// @param i the index of the image in the list of images
        public void MoveStageToImage(int i)
        {
            if ((uint)i >= (uint)Images.Count)
                return;
            App.viewer = this;
            PointD target = StageOrigin(Images[i]);
            if (!double.IsFinite(target.X) || !double.IsFinite(target.Y))
                throw new InvalidOperationException("The image has no valid stage position.");
            if (!Microscope.Stage.TrySetPosition(target.X, target.Y))
                throw new InvalidOperationException("The stage did not move to the image.");
            update = true;
            UpdateView();
        }
        /// It's a function that is called when the user clicks on the "Go To Stage" button in the menu
        /// bar.
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void goToStageToolStripMenuItem_Click(object sender, EventArgs e)
        {
            update = true;
            GoToStage();
        }
        /// It moves the stage to the image that was clicked on in the drop down menu
        /// 
        /// @param sender System.Windows.Forms.ToolStripMenuItem
        /// @param ToolStripItemClickedEventArgs 
        /// 
        /// @return The index of the image in the list.
        private void moveStageToImageToolStripMenuItem_DropDownItemClicked(object sender, ToolStripItemClickedEventArgs e)
        {
            if (e.ClickedItem.Tag is int index && (uint)index < (uint)Images.Count)
                MoveStageToImageFromMenu(index);
        }

        private void MoveStageToImageFromMenu(int index)
        {
            try { MoveStageToImage(index); }
            catch (Exception error)
            {
                MessageBox.Show(this, error.Message, "Move Stage To Image",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        /// Move the stage to the selected image
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs The event arguments.
        private void moveStageToImageToolStripMenuItem_Click(object sender, EventArgs e)
        {
            MoveStageToImageFromMenu(SelectedIndex);
        }
        private void layersToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (layersTool == null || layersTool.IsDisposed)
                layersTool = new Layers(this);
            layersTool.Show();
            layersTool.BringToFront();
        }
        /// If the image is pyramidal, update the image and update the view
        /// 
        /// @param sender The object that raised the event.
        /// @param EventArgs 
        private void pictureBox_SizeChanged(object sender, EventArgs e)
        {
            if (ViewWidth < 2 || ViewHeight < 2) return;
            if (SelectedImage.isPyramidal)
            {
                if (SelectedImage.isPyramidal)
                    UpdateImages();
            }
        }
        private void contextMenuStrip_Opening(object sender, CancelEventArgs e)
        {
            App.viewer = this;
            openInNewTabToolStripMenuItem.Enabled = StageCanvasMode && OverviewSelectedImage != null && FindForm() is TabsView;
            if (App.tabsView != null)
                Function.Initialize();
        }
        private void openInNewTabToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (FindForm() is TabsView tabs && OverviewSelectedImage is { } image)
                tabs.OpenViewerImageInTab(this, image);
        }
        private void hideOverviewToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (hideOverViewToolStripMenuItem.Text == "Hide Overview")
            {
                ShowOverview = false;
                hideOverViewToolStripMenuItem.Text = "Show Overview";
            }
            else
            {
                ShowOverview = true;
                hideOverViewToolStripMenuItem.Text = "Hide Overview";
            }
            UpdateOverviewVisibility();
        }
        private async void removeImageToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (SelectedIndex < 0 || SelectedIndex >= Images.Count) return;
            var image = Images[SelectedIndex];
            var tabs = FindForm() as TabsView ?? App.tabsView;
            if (tabs != null && !await tabs.PrepareCloseDocumentsAsync([image])) return;
            ImageView owner = tabs?.FindOpenedImageOwner(this, image) ?? this;
            int index = owner.Images.IndexOf(image);
            if (index >= 0) owner.RemoveImage(index);
        }

        private async void removeImagesToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var tabs = FindForm() as TabsView ?? App.tabsView;
            var images = Images.ToArray();
            if (tabs != null)
            {
                var confirmed = new HashSet<BioImage>();
                while (!IsDisposed && !Disposing)
                {
                    var closing = images.Where(image => Images.Contains(image) && !confirmed.Contains(image) &&
                        !tabs.IsImageOpenInAnotherTab(this, image)).ToArray();
                    if (closing.Length == 0)
                        break;
                    if (!await tabs.PrepareCloseDocumentsAsync(closing))
                        return;
                    confirmed.UnionWith(closing);
                }
            }
            if (!IsDisposed && !Disposing)
                RemoveImages(images, tabs);
        }
        #region OpenSlide
        private OpenSlideBase _openSlideBase;
        private SlideBase _slideBase;

        /// <summary>
        /// Open slide file
        /// </summary>
        private void Initialize(string file, BioImage bm)
        {
            if (bm.Type != BioImage.ImageType.pyramidal)
                return;
            if (bm.OpenSlideBase == null)
            {
                _slideBase = bm.SlideBase;
                slideRenderer = new SlideRenderer(gl);
                slideRenderer.SetSource(_slideBase);
            }
            else
            {
                _openSlideBase = bm.OpenSlideBase;
                slideRenderer = new SlideRenderer(gl);
                slideRenderer.SetSource(_openSlideBase);
            }
        }

        #endregion

        private sealed class BufferedViewPanel : Panel
        {
            public BufferedViewPanel()
            {
                SetStyle(ControlStyles.UserPaint |
                         ControlStyles.AllPaintingInWmPaint |
                         ControlStyles.OptimizedDoubleBuffer |
                         ControlStyles.ResizeRedraw, true);
            }
        }

    }
}
