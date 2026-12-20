using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using ZarrNET.Core;
using RectangleD = AForge.RectangleD;

namespace BioImager
{
    internal sealed partial class CameraSeriesPreviewForm : Form
    {
        private sealed record SavedCopy(string Path, bool ReverseZ = false, bool IsField = false,
            CameraExportTimeRange? TimeRange = null);
        private readonly record struct ReviewSelection(int Z, int Channel, int T, (int Row, int Column)? Field, int? Level = null);

        private const int PreviewEdge = 1024;
        private readonly CameraSeriesPreview series;
        private readonly PictureBox picture = new()
        {
            Dock = DockStyle.Fill,
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Black,
            AccessibleName = "Camera frame preview"
        };
        private readonly NumericUpDown z;
        private readonly ComboBox channel;
        private readonly NumericUpDown time;
        private readonly CheckBox showLabels = new() { AutoSize = true, Text = "Show labels", Margin = new Padding(3, 7, 3, 0) };
        private readonly Button labelLayersButton = new() { AutoSize = true, Text = "Layers ▾", AccessibleName = "Label layers" };
        private readonly ContextMenuStrip labelLayersMenu = new();
        private readonly HashSet<string> hiddenLabelLayers = new(StringComparer.Ordinal);
        private readonly NumericUpDown? fieldRow;
        private readonly NumericUpDown? fieldColumn;
        private readonly Button? fieldViewButton;
        private readonly Button? exportButton;
        private readonly ComboBox? fieldExportFormat;
        private readonly CheckBox? fieldPyramid;
        private readonly Button? exportImageButton;
        private readonly Button? convertZarrButton;
        private readonly Button metadataExportButton = new() { AutoSize = true, Text = "Export metadata CSV…" };
        private readonly Button? verifyScanButton;
        private readonly Button? resumeScanButton;
        private readonly Button? rebuildPyramidButton;
        private readonly CheckBox? includeFieldCheckBox;
        private readonly CheckBox? batchIndexCheckBox;
        private readonly CheckBox? resumeBatchCheckBox;
        private readonly Button? resumeSavedBatchButton;
        private readonly Button? clearBatchButton;
        private readonly HashSet<(int Row, int Column)> batchFields = [];
        private readonly TableLayoutPanel viewport = new() { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        private readonly HScrollBar horizontal = new()
        {
            Dock = DockStyle.Fill, Visible = false, AccessibleName = "Horizontal field position"
        };
        private readonly VScrollBar vertical = new()
        {
            Dock = DockStyle.Fill, Visible = false, AccessibleName = "Vertical field position"
        };
        private readonly TrackBar timeline;
        private readonly ContextMenuStrip playbackMenu = new();
        private readonly ToolStripMenuItem play = new("Play");
        private readonly ToolStripMenuItem stop = new("Stop") { Checked = true };
        private readonly ToolStripMenuItem loop = new("Loop") { CheckOnClick = true };
        private readonly CameraPlaybackClock playbackClock = new();
        private readonly System.Windows.Forms.Timer playbackTimer = new();
        private readonly Label details = new() { AutoSize = true, Padding = new Padding(6), Dock = DockStyle.Fill };
        private readonly Label pixelDetails = new()
        {
            AutoEllipsis = true, Height = 22, Padding = new Padding(6, 0, 6, 0), Dock = DockStyle.Fill,
            AccessibleName = "Pixel and label values", Visible = false
        };
        private readonly LinkLabel exportStatus = new()
        {
            AutoSize = true, Padding = new Padding(6), Dock = DockStyle.Fill, Visible = false, LinkArea = new LinkArea(0, 0)
        };
        private readonly Button resolutionButton = new()
        {
            Text = "Resolution ▾", AutoSize = true, Visible = false, AccessibleName = "Preview resolution"
        };
        private readonly ContextMenuStrip resolutionMenu = new();
        private readonly Button saveVerificationReportButton = new() { Text = "Save verification report…", AutoSize = true };
        private readonly Label verificationReportStatus = new() { AutoSize = true, Padding = new Padding(6), Dock = DockStyle.Fill };
        private readonly TableLayoutPanel verificationReportActions = new()
        {
            ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill, Visible = false
        };
        private readonly ProgressBar operationProgressBar = new()
        {
            Dock = DockStyle.Fill, Height = 12, Margin = new Padding(6, 2, 6, 0), Visible = false, AccessibleName = "Current operation progress"
        };
        private CancellationTokenSource? activeRead;
        private CancellationTokenSource? activeLabelCatalogue;
        private CancellationTokenSource? activeExport;
        private Button? activeExportButton;
        private CancellationTokenSource? activeVerification;
        private CancellationTokenSource? activeRebuild;
        private CancellationTokenSource? activeReportSave;
        private CameraVerificationReport? verificationReport;
        private bool previewPending;
        private bool advancingPlayback;
        private bool selectingFailure;
        private int? inspectedLevel;
        private (int Z, int Channel, int T)? resolutionLabelPlane;
        private double playbackSpeed = 1;
        private RectangleD sourceBounds;
        private bool viewingField;
        private bool updatingViewport;
        private bool updatingBatchSelection;
        private CameraRegionPreview? displayedRegion;
        private CameraReviewLabelOverlay.PixelLabels? displayedLabels;
        private Point? pointerScreenPosition;

        internal static Task ShowAsync(Form owner, string path) => ShowAsync(owner, path, null);

        private static async Task ShowAsync(Form owner, string path, ReviewSelection? selection,
            (CameraSeriesPreview Source, int Z, int Level)? inspected = null)
        {
            try
            {
                var series = await CameraSeriesPreview.OpenAsync(path);
                if (selection is { } current && inspected is { } original && !owner.IsDisposed && !owner.Disposing)
                {
                    int? level = await original.Source.MatchCopyResolutionAsync(series, original.Level, original.Z,
                        current.Z, current.Channel, current.T);
                    selection = current with { Level = level };
                }
                if (!owner.IsDisposed && !owner.Disposing)
                    new CameraSeriesPreviewForm(path, series, selection).Show(owner);
            }
            catch (Exception ex)
            {
                if (!owner.IsDisposed && !owner.Disposing)
                    MessageBox.Show(owner, $"{path}{Environment.NewLine}{Environment.NewLine}{ex.Message}",
                        "Acquisition Preview", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        internal CameraSeriesPreviewForm(string path, CameraSeriesPreview series)
            : this(path, series, null)
        {
        }

        private CameraSeriesPreviewForm(string path, CameraSeriesPreview series, ReviewSelection? selection)
        {
            this.series = series;
            Text = Path.GetFileName(path);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(800, 600);
            MinimumSize = new Size(360, 300);
            StartPosition = FormStartPosition.CenterParent;

            var selectors = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(4) };
            static FlowLayoutPanel Labeled(string text, Control control)
            {
                var group = new FlowLayoutPanel
                {
                    AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty
                };
                group.Controls.Add(new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 3, 0) });
                group.Controls.Add(control);
                return group;
            }
            z = CoordinateSelector("Z slice", series.SizeZ);
            z.Value = Math.Clamp(selection?.Z ?? series.InitialZ, 0, series.SizeZ - 1) + 1;
            channel = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 150,
                AccessibleName = "Channel",
                Enabled = series.Channels.Count > 1
            };
            channel.Items.AddRange(series.Channels.Cast<object>().ToArray());
            int initialChannel = Math.Clamp(selection?.Channel ?? 0, 0, series.Channels.Count - 1);
            channel.SelectedIndex = initialChannel;
            time = CoordinateSelector("Time point", series.SizeT);
            time.Value = Math.Clamp(selection?.T ?? 0, 0, series.SizeT - 1) + 1;
            if (series.Mosaic is { } mosaic)
            {
                fieldRow = CoordinateSelector("Field row", mosaic.Rows);
                fieldColumn = CoordinateSelector("Field column", mosaic.Columns);
                if (selection?.Field is { } field)
                {
                    fieldRow.Value = Math.Clamp(field.Row, 0, mosaic.Rows - 1) + 1;
                    fieldColumn.Value = Math.Clamp(field.Column, 0, mosaic.Columns - 1) + 1;
                }
                fieldViewButton = new Button { AutoSize = true, Text = "Full resolution" };
                exportButton = new Button { AutoSize = true, Text = "Export field…" };
                fieldExportFormat = new ComboBox
                {
                    DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Field export format", Width = 108
                };
                fieldExportFormat.Items.AddRange(["OME-TIFF", "OME-Zarr"]);
                fieldExportFormat.SelectedIndex = 0;
                fieldPyramid = new CheckBox { AutoSize = true, Text = "Build pyramid", Margin = new Padding(3, 7, 3, 0) };
                includeFieldCheckBox = new CheckBox { AutoSize = true, Text = "Include in batch", Margin = new Padding(3, 7, 3, 0) };
                batchIndexCheckBox = new CheckBox
                {
                    AutoSize = true, Text = "Write CSV index", Visible = false, Margin = new Padding(3, 7, 3, 0)
                };
                resumeBatchCheckBox = new CheckBox
                {
                    AutoSize = true, Text = "Resume from CSV", Visible = false, Margin = new Padding(3, 7, 3, 0)
                };
                resumeSavedBatchButton = new Button { AutoSize = true, Text = "Resume saved batch…" };
                batchIndexCheckBox.CheckedChanged += (_, _) => UpdateExportControls();
                resumeBatchCheckBox.CheckedChanged += (_, _) => UpdateExportControls();
                clearBatchButton = new Button { AutoSize = true, Text = "Clear batch", Visible = false };
                selectors.Controls.AddRange([Labeled("Field row", fieldRow), Labeled("Column", fieldColumn),
                    Labeled("Export format", fieldExportFormat), fieldPyramid, exportButton]);
                fieldRow.ValueChanged += (_, _) => FieldSelectionChanged();
                fieldColumn.ValueChanged += (_, _) => FieldSelectionChanged();
                fieldViewButton.Click += (_, _) => ToggleFieldView();
                exportButton.Click += async (_, _) => await ChooseFieldExportAsync();
                resumeSavedBatchButton.Click += async (_, _) => await ChooseSavedBatchAsync();
                includeFieldCheckBox.CheckedChanged += (_, _) =>
                {
                    if (!updatingBatchSelection && activeExport == null && SelectedField is { } field)
                        SetBatchField(field, includeFieldCheckBox.Checked);
                };
                clearBatchButton.Click += (_, _) =>
                {
                    batchFields.Clear();
                    UpdateExportControls();
                    picture.Invalidate();
                };
                picture.AccessibleName = "Mosaic preview. Ctrl-click a field to include it in the batch.";
                picture.Cursor = Cursors.Cross;
                picture.Paint += (_, e) => OutlineMosaicField(e.Graphics);
                picture.Resize += (_, _) =>
                {
                    if (viewingField && !updatingViewport)
                        RefreshFieldViewport();
                    else
                        picture.Invalidate();
                };
                horizontal.ValueChanged += (_, _) => FieldScrolled();
                vertical.ValueChanged += (_, _) => FieldScrolled();
            }
            picture.MouseClick += (_, e) =>
            {
                if (e.Button != MouseButtons.Left)
                    return;
                if (viewingField)
                    SetPixelPointer(e.Location);
                bool toggleBatch = (ModifierKeys & Keys.Control) != 0;
                if (!toggleBatch && TryInspectMaskNotes(e.Location))
                    return;
                if (series.Mosaic != null && !viewingField)
                    SelectMosaicField(e.Location, toggleBatch);
            };
            picture.MouseMove += (_, e) => SetPixelPointer(e.Location);
            picture.MouseLeave += (_, _) => SetPixelPointer(null);
            picture.Resize += (_, _) => UpdatePixelReadout();
            if (series.Mosaic == null || series.SizeZ > 1)
                selectors.Controls.Add(Labeled("Z slice", z));
            selectors.Controls.Add(Labeled("Channel", channel));
            if (CameraReviewLabelOverlay.IsAvailable(series))
            {
                showLabels.CheckedChanged += (_, _) =>
                {
                    if (!showLabels.Checked)
                        ClearMaskSelection();
                    pixelDetails.Visible = viewingField || showLabels.Checked;
                    RequestPreview();
                };
                labelLayersButton.Click += async (_, _) => await ShowLabelLayersMenuAsync();
                labelLayersMenu.Closing += (_, e) => e.Cancel = e.CloseReason == ToolStripDropDownCloseReason.ItemClicked;
                selectors.Controls.AddRange([showLabels, labelLayersButton]);
            }
            if (CameraReviewNotes.IsAvailable(series))
            {
                selectors.Controls.Add(showNotes);
                showNotes.CheckedChanged += async (_, _) => await TogglePlaneNotesAsync();
            }
            if (fieldViewButton != null)
                selectors.Controls.AddRange([fieldViewButton, includeFieldCheckBox!, clearBatchButton!, batchIndexCheckBox!, resumeBatchCheckBox!,
                    resumeSavedBatchButton!]);
            if (series.HasPartialSlideScan)
            {
                resumeScanButton = new Button
                {
                    AutoSize = true,
                    Text = "Resume slide scan…",
                    Enabled = App.slideImager?.CanResumeScan == true
                };
                resumeScanButton.Click += async (_, _) => await ResumeReviewedScanAsync();
                Activated += (_, _) => UpdateExportControls();
                if (App.slideImager is { } slideImager)
                {
                    EventHandler refreshResume = (_, _) => UpdateExportControls();
                    slideImager.ResumeStateChanged += refreshResume;
                    Disposed += (_, _) => slideImager.ResumeStateChanged -= refreshResume;
                }
                selectors.Controls.Add(resumeScanButton);
            }
            if (series.IsMosaicScan || series.PlaneChecksums != null || series.PyramidChecksums != null
                || series.ReducedLevels > 0 || series.SizeT > 1 || series.SizeZ > 1)
            {
                verifyScanButton = new Button { AutoSize = true, Text = VerifyButtonText };
                verifyScanButton.Click += async (_, _) => await VerifySavedScanAsync();
                selectors.Controls.Add(verifyScanButton);
            }
            if (series.CanRebuildPyramid)
            {
                rebuildPyramidButton = new Button { AutoSize = true, Text = "Rebuild pyramid…" };
                rebuildPyramidButton.Click += async (_, _) => await ChoosePyramidCopyAsync();
                selectors.Controls.Add(rebuildPyramidButton);
            }
            if (series.CanExportImage)
            {
                exportImageButton = new Button { AutoSize = true, Text = $"{ImageExportTitle}…" };
                exportImageButton.Click += async (_, _) => await ChooseImageExportAsync();
                selectors.Controls.Add(exportImageButton);
            }
            if (series is CameraZarrPreview source && (source.CanConvertToV3 || source.CanRewriteV3))
            {
                convertZarrButton = new Button { AutoSize = true, Text = ZarrCopyTitle };
                convertZarrButton.Click += async (_, _) => await ChooseZarrCopyAsync(source);
                selectors.Controls.Add(convertZarrButton);
            }
            metadataExportButton.Click += async (_, _) => await ChooseMetadataExportAsync();
            selectors.Controls.Add(metadataExportButton);
            if (series.Mosaic == null || series.SizeT > 1)
                selectors.Controls.Add(Labeled("Time point", time));
            if (series.ReducedLevels > 0)
            {
                AddResolutionChoice(null);
                for (int level = 0; level <= series.ReducedLevels; level++)
                    AddResolutionChoice(level);
                resolutionButton.Click += async (_, _) => await ShowResolutionMenuAsync();
            }
            timeline = new TrackBar
            {
                TickStyle = TickStyle.None,
                Minimum = 1,
                Maximum = series.SizeT,
                Value = (int)time.Value,
                Dock = DockStyle.Fill,
                AutoSize = false,
                Height = 28,
                AccessibleName = "Time point",
                Visible = series.SizeT > 1
            };

            var layout = new TableLayoutPanel { ColumnCount = 1, RowCount = 8, Dock = DockStyle.Fill };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(selectors, 0, 0);
            viewport.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            viewport.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            viewport.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            viewport.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            picture.Margin = Padding.Empty;
            horizontal.Margin = vertical.Margin = Padding.Empty;
            viewport.Controls.Add(picture, 0, 0);
            viewport.Controls.Add(horizontal, 0, 1);
            viewport.Controls.Add(vertical, 1, 0);
            layout.Controls.Add(CreatePreviewPane(), 0, 1);
            layout.Controls.Add(timeline, 0, 2);
            var frameDetails = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, Dock = DockStyle.Fill };
            frameDetails.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            frameDetails.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            frameDetails.Controls.Add(details, 0, 0);
            frameDetails.Controls.Add(resolutionButton, 1, 0);
            frameDetails.SizeChanged += (_, _) => LimitDetailsWidth();
            resolutionButton.VisibleChanged += (_, _) => LimitDetailsWidth();
            layout.Controls.Add(frameDetails, 0, 3);
            layout.Controls.Add(pixelDetails, 0, 4);
            layout.Controls.Add(operationProgressBar, 0, 5);
            layout.Controls.Add(exportStatus, 0, 6);
            exportStatus.TextChanged += (_, _) => exportStatus.Links.Clear();
            exportStatus.LinkClicked += async (_, args) =>
            {
                if (args.Link is not { Enabled: true } link)
                    return;
                switch (link.LinkData)
                {
                    case CameraVerificationLocation location:
                        InspectVerificationFailure(location);
                        break;
                    case SavedCopy copy:
                        var copySelection = GetCopySelection(copy);
                        (CameraSeriesPreview Source, int Z, int Level)? inspected = !copy.IsField && inspectedLevel is int level
                            ? (series, (int)z.Value - 1, level) : null;
                        link.Enabled = false;
                        try
                        {
                            await ShowAsync(this, copy.Path, copySelection, inspected);
                        }
                        finally
                        {
                            if (!IsDisposed && !Disposing && exportStatus.Links.Contains(link))
                                link.Enabled = true;
                        }
                        break;
                }
            };
            verificationReportActions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            verificationReportActions.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            verificationReportActions.Controls.Add(verificationReportStatus, 0, 0);
            verificationReportActions.Controls.Add(saveVerificationReportButton, 1, 0);
            verificationReportActions.SizeChanged += (_, _) => LimitReportStatusWidth();
            saveVerificationReportButton.SizeChanged += (_, _) => LimitReportStatusWidth();
            saveVerificationReportButton.Click += async (_, _) => await ChooseVerificationReportAsync();
            layout.Controls.Add(verificationReportActions, 0, 7);
            layout.SizeChanged += (_, _) => exportStatus.MaximumSize = new Size(layout.ClientSize.Width, 0);
            Controls.Add(layout);
            SetInspectedLevel(selection?.Level);
            UpdateResolutionButton();

            void LimitDetailsWidth()
            {
                int buttonWidth = resolutionButton.Visible
                    ? resolutionButton.GetPreferredSize(Size.Empty).Width + resolutionButton.Margin.Horizontal : 0;
                details.MaximumSize = new Size(Math.Max(1, frameDetails.ClientSize.Width - buttonWidth - details.Margin.Horizontal), 0);
            }

            void LimitReportStatusWidth()
            {
                verificationReportStatus.MaximumSize = new Size(Math.Max(1, verificationReportActions.ClientSize.Width
                    - saveVerificationReportButton.Width - saveVerificationReportButton.Margin.Horizontal - verificationReportStatus.Margin.Horizontal), 0);
            }

            if (series.SizeT > 1)
            {
                var speedMenu = new ToolStripMenuItem("Play Speed")
                {
                    ToolTipText = "Recorded intervals are used when available. Choose 1 frame/s for a fixed rate."
                };
                AddSpeed("1×", 1, selected: true);
                AddSpeed("10×", 10);
                AddSpeed("60×", 60);
                AddSpeed("1 frame/s", 0);
                playbackMenu.Items.AddRange([play, stop, speedMenu, loop]);
                timeline.ContextMenuStrip = playbackMenu;

                void AddSpeed(string text, double multiplier, bool selected = false)
                {
                    var item = new ToolStripMenuItem(text) { Checked = selected };
                    item.Click += (_, _) =>
                    {
                        foreach (ToolStripMenuItem mode in speedMenu.DropDownItems)
                            mode.Checked = mode == item;
                        bool resume = playbackClock.IsRunning;
                        if (resume)
                            StopPlayback();
                        playbackSpeed = multiplier;
                        if (resume)
                            TogglePlayback();
                    };
                    speedMenu.DropDownItems.Add(item);
                }
            }

            z.ValueChanged += (_, _) => SelectPlane();
            time.ValueChanged += (_, _) =>
            {
                timeline.Value = (int)time.Value;
                SelectPlane();
            };
            timeline.ValueChanged += (_, _) => time.Value = timeline.Value;
            Shown += (_, _) =>
            {
                channel.SelectedIndex = initialChannel;
                channel.SelectedIndexChanged += (_, _) => SelectPlane();
                RequestPreview();
            };
            play.Click += (_, _) => TogglePlayback();
            stop.Click += (_, _) => StopPlayback();
            playbackTimer.Tick += (_, _) =>
            {
                playbackTimer.Stop();
                if (!playbackClock.IsRunning)
                    return;
                if (!playbackClock.IsDue)
                    SchedulePlaybackTimer();
                else
                    AdvancePlayback(time.Value == time.Maximum ? 1 : (int)time.Value + 1);
            };
        }

        private static NumericUpDown CoordinateSelector(string name, int maximum) => new()
        {
            AccessibleName = name,
            Minimum = 1,
            Maximum = maximum,
            Value = 1,
            Width = 67,
            Enabled = maximum > 1
        };

        private void SelectPlane()
        {
            if (selectingFailure)
                return;
            if (!advancingPlayback)
                StopPlayback();
            RequestPreview();
        }

        private void TogglePlayback()
        {
            if (playbackClock.IsRunning)
            {
                StopPlayback();
                return;
            }

            playbackClock.Restart();
            play.Checked = true;
            stop.Checked = false;
            if (time.Value == time.Maximum)
                AdvancePlayback(1);
            else if (activeRead == null && picture.Image != null)
                QueuePlaybackFrame((int)z.Value - 1, channel.SelectedIndex, (int)time.Value - 1);
            else if (activeRead == null)
                RequestPreview();
        }

        private void StopPlayback()
        {
            playbackTimer.Stop();
            playbackClock.Reset();
            play.Checked = false;
            stop.Checked = true;
        }

        private void AdvancePlayback(int point)
        {
            advancingPlayback = true;
            try
            {
                time.Value = point;
            }
            finally
            {
                advancingPlayback = false;
            }
        }

        private void QueuePlaybackFrame(int z, int c, int t)
        {
            if (!playbackClock.IsRunning)
                return;
            if (t + 1 == series.SizeT && !loop.Checked)
            {
                StopPlayback();
                return;
            }
            playbackClock.Queue(series.GetPlaybackDelay(z, c, Math.Min(t, series.SizeT - 2), playbackSpeed, 1));
            SchedulePlaybackTimer();
        }

        private void SchedulePlaybackTimer()
        {
            playbackTimer.Interval = playbackClock.WaitMilliseconds;
            playbackTimer.Start();
        }

        private async void RequestPreview()
        {
            UpdatePlaneNotes();
            displayedRegion = null;
            displayedLabels = null;
            UpdatePixelReadout();
            previewPending = true;
            if (activeRead != null)
            {
                activeRead.Cancel();
                return;
            }

            while (previewPending && !IsDisposed && !Disposing)
            {
                previewPending = false;
                using var read = new CancellationTokenSource();
                activeRead = read;
                int slice = (int)z.Value - 1;
                int selected = channel.SelectedIndex;
                int point = (int)time.Value - 1;
                bool fieldView = viewingField;
                bool includeLabels = showLabels.Checked;
                var hiddenLayers = includeLabels && hiddenLabelLayers.Count > 0
                    ? new HashSet<string>(hiddenLabelLayers, StringComparer.Ordinal) : null;
                int? level = fieldView ? null : inspectedLevel;
                details.Text = fieldView ? DescribeSelectedField() : "Loading frame…";
                Rectangle region = fieldView ? RequestedViewport() : Rectangle.Empty;
                try
                {
                    if (fieldView && region.IsEmpty)
                    {
                        ReplaceImage(null);
                        continue;
                    }
                    var frame = await Task.Run(async () =>
                    {
                        CameraRegionPreview? detail = null;
                        Bitmap image;
                        RectangleD covered;
                        if (fieldView)
                        {
                            detail = await series.RenderRegionAsync(slice, selected, point, region, read.Token);
                            (image, covered) = (detail.Image, new RectangleD(region.X, region.Y, region.Width, region.Height));
                        }
                        else
                            (image, covered) = await series.RenderAsync(slice, selected, point, PreviewEdge, read.Token, level);

                        try
                        {
                            var labels = includeLabels ? await CameraReviewLabelOverlay.CompositeAsync(series, image, covered,
                                slice, selected, point, read.Token, hiddenLayers) : null;
                            return (Image: image, SourceBounds: covered, Region: detail, Labels: labels);
                        }
                        catch
                        {
                            image.Dispose();
                            throw;
                        }
                    }, read.Token);
                    if (read.IsCancellationRequested || IsDisposed || Disposing)
                    {
                        frame.Image.Dispose();
                        continue;
                    }
                    sourceBounds = frame.SourceBounds;
                    ReplaceImage(frame.Image, frame.Region, frame.Labels);
                    string description = series.Mosaic == null ? series.DescribePlane(slice, selected, point) : DescribeSelectedField();
                    if (includeLabels && frame.Labels == null)
                        description += $"{Environment.NewLine}Labels could not be displayed.";
                    details.Text = DescribeResolution(level, description);
                    QueuePlaybackFrame(slice, selected, point);
                }
                catch (OperationCanceledException) when (read.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    if (!read.IsCancellationRequested && !IsDisposed && !Disposing)
                    {
                        StopPlayback();
                        ReplaceImage(null);
                        updatingViewport = true;
                        details.Text = DescribeResolution(level, ex.Message);
                        updatingViewport = false;
                    }
                }
                finally
                {
                    activeRead = null;
                }
            }
        }

        private CameraMosaicField? SelectedField => fieldRow == null || fieldColumn == null ? null
            : series.Mosaic!.FieldAt((int)fieldRow.Value - 1, (int)fieldColumn.Value - 1);

        private async Task ResumeReviewedScanAsync()
        {
            if (resumeScanButton?.Enabled != true || App.slideImager is not { CanResumeScan: true } slideImager)
                return;

            resumeScanButton.Enabled = false;
            try
            {
                await slideImager.ConfirmResumeScanAsync(series.SourcePath, series is CameraZarrPreview, this);
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                    UpdateExportControls();
            }
        }

        private async Task ChooseFieldExportAsync()
        {
            if (activeVerification != null || activeRebuild != null || activeReportSave != null)
                return;
            if (activeExport != null)
            {
                CancelExport(exportButton!);
                return;
            }
            int slice = (int)z.Value - 1;
            int point = (int)time.Value - 1;
            bool omeZarr = fieldExportFormat!.SelectedIndex == 1;
            bool pyramidal = fieldPyramid!.Checked;
            if (batchFields.Count > 0)
            {
                var selection = batchFields.ToArray();
                bool includeIndex = batchIndexCheckBox!.Checked;
                bool resume = includeIndex && resumeBatchCheckBox!.Checked;
                using var batchDialog = new CameraFieldExportDialog(FieldExportDirectory(), batch: true, resume, omeZarr,
                    (path, token) => series.EstimateFieldBatchAsync(path, selection, slice, point, includeIndex, resume, omeZarr, pyramidal, token));
                if (batchDialog.Confirm(this))
                    await ExportBatchAsync(batchDialog.Destination, selection, slice, point, omeZarr, pyramidal);
                return;
            }
            if (SelectedField is not { } field)
                return;

            string destination = Path.Combine(FieldExportDirectory(), series.FieldExportFileName(field.Row, field.Column, omeZarr));
            using var dialog = new CameraFieldExportDialog(destination, batch: false, resume: false, omeZarr,
                (path, token) => series.EstimateFieldExportAsync(path, field.Row, field.Column, slice, point, pyramidal, token));
            if (dialog.Confirm(this))
                await ExportFieldAsync(dialog.Destination, field.Row, field.Column, slice, point, pyramidal);
        }

        private async Task ChooseSavedBatchAsync()
        {
            if (activeVerification != null || activeRebuild != null || activeReportSave != null)
                return;
            using var dialog = new CameraFieldExportDialog(FieldExportDirectory(), batch: true, resume: true, omeZarr: false,
                (path, token) => series.EstimateFieldBatchAsync(path, null, 0, 0, includeIndex: true, resume: true,
                    omeZarr: false, pyramidal: false, token));
            if (dialog.Confirm(this))
                await ResumeSavedBatchAsync(dialog.Destination);
        }

        private string FieldExportDirectory()
        {
            string source = Path.GetFullPath(Path.TrimEndingDirectorySeparator(series.SourcePath));
            return Path.GetDirectoryName(source) ?? source;
        }

        private Task ExportFieldAsync(string path, int row, int column, int slice, int point, bool pyramidal) =>
            RunExportAsync((_, phase, token) => series.ExportFieldAsync(path, row, column, slice, point, token, pyramidal, phase),
                $"Exporting field {row + 1}, {column + 1}…", () => $"Saved {Path.GetFileName(path)}", openSavedCopy: new(path, IsField: true));

        private string ImageExportTitle => series.IsMosaicScan ? "Export mosaic"
            : series.SizeZ > 1 || series.SizeT > 1 ? "Export series" : "Export image";

        private async Task ChooseImageExportAsync()
        {
            if (exportImageButton == null || activeVerification != null || activeRebuild != null || activeReportSave != null)
                return;
            if (activeExport != null)
            {
                CancelExport(exportImageButton);
                return;
            }

            using var dialog = new CameraImageExportDialog(series, ImageExportTitle);
            if (dialog.Confirm(this))
                await ExportImageAsync(dialog.Destination, dialog.Pyramidal, dialog.PreservePyramid, dialog.TimeRange);
        }

        private Task ExportImageAsync(string path, bool pyramidal, bool preservePyramid, CameraExportTimeRange? range) =>
            RunExportAsync((_, phase, token) => series.ExportTimeRangeAsync(path, phase, token, pyramidal, preservePyramid, range),
                "Exporting saved image…", () => $"Saved {Path.GetFileName(path)}", actionButton: exportImageButton,
                openSavedCopy: new(path, series.ExportReversesZ(path, preservePyramid), TimeRange: range));

        private string ZarrCopyTitle => series is CameraZarrPreview { CanRewriteV3: true } ? "Save portable Zarr copy…" : "Save Zarr v3 copy…";

        private async Task ChooseZarrCopyAsync(CameraZarrPreview source)
        {
            if (convertZarrButton == null || activeVerification != null || activeRebuild != null || activeReportSave != null)
                return;
            if (activeExport != null)
            {
                CancelExport(convertZarrButton);
                return;
            }

            using var dialog = CameraCopyDialog.ForZarrConversion(source);
            if (dialog.Confirm(this))
                await ExportZarrCopyAsync(source, dialog.Destination, dialog.Compression);
        }

        private Task ExportZarrCopyAsync(CameraZarrPreview source, string path, ZarrCompression compression) =>
            RunExportAsync((_, phase, token) => CameraZarrConversion.SaveCopyAsync(source, path, phase, token, compression),
                source.CanRewriteV3 ? "Re-encoding OME-Zarr…" : "Converting OME-Zarr…", () => $"Saved {Path.GetFileName(path)}", actionButton: convertZarrButton,
                openSavedCopy: new(path));

        private ReviewSelection GetCopySelection(SavedCopy copy)
        {
            int slice = (int)z.Value - 1;
            (int Row, int Column)? field = fieldRow != null && fieldColumn != null
                ? ((int)fieldRow.Value - 1, (int)fieldColumn.Value - 1) : null;
            int selectedTime = (int)time.Value - 1;
            if (copy.TimeRange is { } range)
                selectedTime = Math.Clamp(selectedTime - range.Start, 0, range.Count - 1);
            return new(copy.ReverseZ ? series.SizeZ - 1 - slice : slice, channel.SelectedIndex, selectedTime, field);
        }

        private async Task ChooseMetadataExportAsync()
        {
            if (activeVerification != null || activeRebuild != null || activeReportSave != null)
                return;
            if (activeExport != null)
            {
                CancelExport(metadataExportButton);
                return;
            }

            string source = Path.TrimEndingDirectorySeparator(series.SourcePath);
            string stem = Path.GetFileNameWithoutExtension(source);
            if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            using var dialog = new SaveFileDialog
            {
                Title = "Export acquisition metadata",
                Filter = "CSV file (*.csv)|*.csv",
                DefaultExt = "csv",
                FileName = $"{stem}-metadata.csv",
                InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(source)),
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            await RunMetadataExportAsync(dialog.FileName);
        }

        private async Task RunMetadataExportAsync(string path)
        {
            var progressLock = new object();
            (long Rows, long Total, bool Publishing)? latest = null;
            using var timer = new System.Windows.Forms.Timer { Interval = 150 };
            timer.Tick += (_, _) =>
            {
                if (IsDisposed || Disposing || activeExportButton != metadataExportButton || activeExport?.IsCancellationRequested != false)
                    return;

                (long Rows, long Total, bool Publishing)? progress;
                lock (progressLock)
                    progress = latest;
                if (progress is not { } current)
                    return;

                string unit = current.Total == 1 ? "row" : "rows";
                exportStatus.Text = current.Publishing
                    ? $"Saving CSV · {current.Rows:N0} {unit}"
                    : $"Writing CSV · {current.Rows:N0} of {current.Total:N0} {unit}";
            };

            timer.Start();
            await RunExportAsync((_, _, token) => series.ExportAcquisitionMetadataAsync(path, token, update =>
            {
                lock (progressLock)
                    latest = update;
            }),
                "Exporting acquisition metadata…", () => $"Saved {Path.GetFileName(path)}", actionButton: metadataExportButton);
        }

        private void CancelExport(Button button)
        {
            if (activeExport == null || activeExportButton != button)
                return;
            activeExport.Cancel();
            operationProgressBar.Visible = false;
            UpdateExportControls();
            exportStatus.Text = "Canceling export…";
        }

        private async Task ChoosePyramidCopyAsync()
        {
            if (activeRebuild is { } active)
            {
                active.Cancel();
                rebuildPyramidButton!.Enabled = false;
                exportStatus.Text = "Canceling pyramid rebuild…";
                return;
            }
            if (activeVerification != null || activeExport != null || activeReportSave != null)
                return;

            using var dialog = new CameraCopyDialog(series);
            if (dialog.Confirm(this))
                await RebuildPyramidAsync(dialog.Destination);
        }

        private async Task RebuildPyramidAsync(string path)
        {
            using var cancellation = new CancellationTokenSource();
            activeRebuild = cancellation;
            exportStatus.Text = "Preparing pyramid copy…";
            exportStatus.Visible = true;
            ShowOperationProgress(0, null);
            UpdateExportControls();
            var progress = ReviewProgress<(string Message, long Completed, long? Total)>(status =>
            {
                if (activeRebuild != cancellation || cancellation.IsCancellationRequested || IsDisposed || Disposing)
                    return;
                ShowOperationProgress(status.Completed, status.Total);
                exportStatus.Text = status.Message;
            });
            string status;
            SavedCopy? savedCopy = null;
            try
            {
                await Task.Run(() => series.RebuildPyramidAsync(path, progress, cancellation.Token), cancellation.Token).ConfigureAwait(false);
                status = $"Saved rebuilt pyramid as {Path.GetFileName(path)}.";
                savedCopy = new(path);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                status = "Pyramid rebuild canceled.";
            }
            catch (Exception ex)
            {
                status = $"Pyramid rebuild failed. {ex.Message}";
            }
            await CompleteReviewUpdateAsync(() =>
            {
                activeRebuild = null;
                operationProgressBar.Visible = false;
                SetExportResult(status, savedCopy);
                UpdateExportControls();
            });
        }

        private Task ExportBatchAsync(string directory, (int Row, int Column)[] selection, int slice, int point, bool omeZarr, bool pyramidal)
        {
            bool includeIndex = batchIndexCheckBox!.Checked;
            bool resume = includeIndex && resumeBatchCheckBox!.Checked;
            return RunBatchExportAsync(directory, (progress, phase, token) =>
                series.ExportFieldsAsync(directory, selection, slice, point, progress, token, includeIndex, resume, omeZarr, pyramidal, phase),
                resume, selection.Length, includeIndex);
        }

        private Task ResumeSavedBatchAsync(string directory) => RunBatchExportAsync(directory,
            (progress, phase, token) => series.ResumeSavedBatchAsync(directory, progress, token, phase), resume: true);

        private Task RunBatchExportAsync(string directory,
            Func<IProgress<(int Completed, int Total, bool Verifying)>, IProgress<(string Message, long Completed, long? Total)>,
                CancellationToken, Task<(int Written, int AlreadySaved)>> export,
            bool resume, int? batchSize = null, bool includeIndex = false)
        {
            string fields = batchSize == 1 ? "field" : "fields";
            string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
            if (folder.Length == 0)
                folder = directory;
            (int Written, int AlreadySaved) result = default;
            return RunExportAsync(async (progress, phase, token) =>
            {
                result = await export(progress, phase, token);
            }, resume ? "Checking the files in this batch…" : $"Exporting {batchSize} {fields}…", DescribeCompletion, resume);

            string DescribeCompletion()
            {
                if (!resume)
                {
                    string saved = $"Saved {result.Written} {fields} in {folder}.";
                    return includeIndex ? $"{saved} CSV index saved as {series.BatchIndexFileName}." : saved;
                }
                if (result.Written == 0)
                    return $"All selected fields are already saved in {folder}.";
                string newFields = result.Written == 1 ? "field" : "fields";
                return $"Saved {result.Written} new {newFields} in {folder}. {result.AlreadySaved} already saved.";
            }
        }

        private async Task RunExportAsync(Func<IProgress<(int Completed, int Total, bool Verifying)>,
            IProgress<(string Message, long Completed, long? Total)>, CancellationToken, Task> export,
            string starting, Func<string> completion, bool resume = false, Button? actionButton = null, SavedCopy? openSavedCopy = null)
        {
            using var cancellation = new CancellationTokenSource();
            activeExport = cancellation;
            activeExportButton = actionButton ?? exportButton;
            UpdateExportControls();
            exportStatus.Text = starting;
            exportStatus.Visible = true;
            int written = 0;
            int toWrite = 0;
            (int Completed, int Total, bool Verifying)? batch = null;
            var progress = ReviewProgress<(int Completed, int Total, bool Verifying)>(status =>
            {
                if (activeExport != cancellation || IsDisposed || Disposing)
                    return;
                if (!status.Verifying)
                    (written, toWrite) = (status.Completed, status.Total);
                if (cancellation.IsCancellationRequested)
                    return;
                batch = status;
                if (operationProgressBar.Visible)
                    ShowOperationProgress(0, null);
                string fields = status.Total == 1 ? "field" : "fields";
                string newFields = resume ? $"new {fields}" : fields;
                exportStatus.Text = status.Verifying
                    ? $"Verified {status.Completed} of {status.Total} existing {fields}…"
                    : $"Exported {written} of {toWrite} {newFields}…";
            });
            var phases = ReviewProgress<(string Message, long Completed, long? Total)>(status =>
            {
                if (activeExport != cancellation || cancellation.IsCancellationRequested || IsDisposed || Disposing)
                    return;
                ShowOperationProgress(status.Completed, status.Total);
                exportStatus.Text = batch is { } count && count.Completed < count.Total
                    ? $"{(count.Verifying ? "Checking" : "Exporting")} {count.Completed + 1} of {count.Total} · {status.Message}"
                    : status.Message;
            });
            string result;
            bool succeeded = false;
            try
            {
                await Task.Run(() => export(progress, phases, cancellation.Token), cancellation.Token).ConfigureAwait(false);
                result = completion();
                succeeded = true;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                result = "Export canceled.";
            }
            catch (Exception ex)
            {
                result = ex.Message;
            }
            await CompleteReviewUpdateAsync(() =>
            {
                activeExport = null;
                activeExportButton = null;
                operationProgressBar.Visible = false;
                SetExportResult(succeeded ? result : DescribePartialExport(result), succeeded ? openSavedCopy : null);
                UpdateExportControls();
            });

            string DescribePartialExport(string message)
            {
                if (written == 0)
                    return message;
                string fields = toWrite == 1 ? "field" : "fields";
                return $"Saved {written} of {toWrite} {(resume ? "new " : "")}{fields}. {message}";
            }
        }

        private IProgress<T> ReviewProgress<T>(Action<T> report) => new CameraWriteProgress.Reporter<T>(status =>
        {
            if (!IsHandleCreated || IsDisposed || Disposing)
                return;
            try
            {
                BeginInvoke((MethodInvoker)(() => report(status)));
            }
            catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed || Disposing)
            {
                // The review window closed while the export was posting progress.
            }
        });

        private async Task CompleteReviewUpdateAsync(System.Action update)
        {
            if (!IsHandleCreated || IsDisposed || Disposing)
                return;
            try
            {
                // Final status follows the queued progress updates on this window's UI thread.
                await InvokeAsync(() =>
                {
                    if (!IsDisposed && !Disposing)
                        update();
                }).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (!IsHandleCreated || IsDisposed || Disposing)
            {
                // The review window closed before the final update.
            }
        }

        private void SetExportResult(string message, SavedCopy? savedCopy)
        {
            exportStatus.Links.Clear();
            if (savedCopy == null)
            {
                exportStatus.Text = message;
                return;
            }
            const string action = "Open saved copy";
            string prefix = $"{message} · ";
            exportStatus.Text = prefix + action;
            // LinkLabel indexes text elements, which may span several UTF-16 code units in a filename.
            exportStatus.Links.Add(new StringInfo(prefix).LengthInTextElements, action.Length, savedCopy);
        }

        private void ShowOperationProgress(long completed, long? total)
        {
            operationProgressBar.Style = total is > 0 ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
            if (total is > 0)
                operationProgressBar.Value = (int)Math.Clamp(100m * completed / total.Value, 0, 100);
            operationProgressBar.Visible = true;
        }

        private void SetBatchField(CameraMosaicField field, bool include)
        {
            if (include)
                batchFields.Add((field.Row, field.Column));
            else
                batchFields.Remove((field.Row, field.Column));
            UpdateExportControls();
            picture.Invalidate();
        }

        private async Task VerifySavedScanAsync()
        {
            if (activeVerification is { } active)
            {
                active.Cancel();
                verifyScanButton!.Enabled = false;
                exportStatus.Text = "Canceling verification…";
                return;
            }
            if (activeExport != null || activeRebuild != null || activeReportSave != null)
                return;

            using var cancellation = new CancellationTokenSource();
            activeVerification = cancellation;
            verificationReport?.Dispose();
            verificationReport = null;
            verificationReportStatus.Text = "";
            UpdateExportControls();
            exportStatus.Text = "Checking saved pixels…";
            exportStatus.Visible = true;
            bool fields = series.IsMosaicScan;
            string unit = fields ? "field" : "plane";
            long planes = (long)series.SizeT * series.SizeZ * series.Channels.Count;
            long total = fields ? series.Mosaic?.CapturedFields ?? 0 : planes;
            string? lastProgress = null;
            IProgress<int> ProgressFor(long countTotal, string label) => new Progress<int>(count =>
            {
                if (activeVerification != cancellation || IsDisposed || Disposing)
                    return;
                lastProgress = $"{count:N0} of {countTotal:N0} saved {(countTotal == 1 ? label : label + "s")}";
                if (!cancellation.IsCancellationRequested)
                    exportStatus.Text = $"Checked {lastProgress}…";
            });
            var progress = ProgressFor(total, unit);
            var pyramidProgress = ProgressFor(planes * series.ReducedLevels, "pyramid plane");
            var message = new StringBuilder();
            var links = new List<(int Start, int Length, CameraVerificationLocation Location)>();
            CameraVerificationReport? completedReport = null;
            try
            {
                completedReport = await Task.Run(() => CameraVerificationReport.VerifyAsync(series, progress, pyramidProgress,
                    cancellation.Token), cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                foreach (var check in completedReport.Checks)
                    AppendCheck(check);
                if (completedReport.StorageError is { } storageError)
                    message.Append($" Verification report unavailable. {storageError}");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                completedReport?.Dispose();
                completedReport = null;
                links.Clear();
                message.Clear().Append(lastProgress == null ? "Verification canceled." : $"Verification canceled after checking {lastProgress}.");
            }
            activeVerification = null;
            if (!IsDisposed && !Disposing)
            {
                if (completedReport?.CanExport == true)
                {
                    verificationReport = completedReport;
                    completedReport = null;
                }
                string text = message.ToString();
                exportStatus.Text = text;
                foreach (var (start, length, location) in links)
                {
                    // WinForms indexes links by text elements, which can span several UTF-16 code units.
                    int linkStart = new StringInfo(text[..start]).LengthInTextElements;
                    int linkLength = new StringInfo(text.Substring(start, length)).LengthInTextElements;
                    exportStatus.Links.Add(linkStart, linkLength, location);
                }
                UpdateExportControls();
            }
            completedReport?.Dispose();

            void AppendCheck(CameraVerificationSummary check)
            {
                if (message.Length > 0)
                    message.Append(' ');
                if (check.Error is { } error)
                {
                    message.Append($"Verification failed. {error}");
                    return;
                }
                if (check.Checked == 0)
                {
                    message.Append(check.Check == CameraVerificationCheck.PyramidPlane ? "Pyramid checksums are unavailable."
                        : $"Pixel checksums are unavailable for this {VerificationSubject}.");
                    return;
                }
                string label = check.Check == CameraVerificationCheck.PyramidPlane ? "pyramid plane" : unit;
                string units = check.Checked == 1 ? label : label + "s";
                if (check.Failed == 0)
                    message.Append($"Verified {check.Checked:N0} saved {units}.");
                else
                {
                    message.Append($"Verification failed for {check.Failed:N0} of {check.Checked:N0} saved {units}.");
                    if (check.FirstFailure is { } failure)
                    {
                        message.Append(' ');
                        links.Add((message.Length, failure.Message.Length, failure.Location));
                        message.Append(failure.Message);
                    }
                }
            }
        }

        private async Task ChooseVerificationReportAsync()
        {
            if (activeReportSave is { } active)
            {
                active.Cancel();
                verificationReportStatus.Text = "Canceling report save…";
                UpdateExportControls();
                return;
            }
            if (verificationReport == null || activeVerification != null || activeExport != null || activeRebuild != null)
                return;

            string source = Path.TrimEndingDirectorySeparator(series.SourcePath);
            string stem = Path.GetFileNameWithoutExtension(source);
            if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
                stem = stem[..^4];
            using var dialog = new SaveFileDialog
            {
                Title = "Save verification report",
                Filter = "CSV report (*.csv)|*.csv",
                DefaultExt = "csv",
                FileName = $"{stem}-verification.csv",
                InitialDirectory = Path.GetDirectoryName(Path.GetFullPath(source)),
                OverwritePrompt = false
            };
            if (dialog.ShowDialog(this) == DialogResult.OK)
                await SaveVerificationReportAsync(dialog.FileName);
        }

        private async Task SaveVerificationReportAsync(string path)
        {
            if (verificationReport is not { } report)
                return;
            using var cancellation = new CancellationTokenSource();
            activeReportSave = cancellation;
            verificationReportStatus.Text = "Saving report…";
            UpdateExportControls();
            string status;
            try
            {
                await Task.Run(() => report.SaveAsync(path, cancellation.Token), cancellation.Token);
                status = $"Saved {Path.GetFileName(path)}.";
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                status = "Report save canceled.";
            }
            catch (Exception ex)
            {
                status = $"Could not save the verification report. {ex.Message}";
            }
            activeReportSave = null;
            if (IsDisposed || Disposing)
                report.Dispose();
            else
            {
                verificationReportStatus.Text = status;
                UpdateExportControls();
            }
        }

        private void InspectVerificationFailure(CameraVerificationLocation location)
        {
            StopPlayback();
            selectingFailure = true;
            try
            {
                z.Value = location.Z + 1;
                channel.SelectedIndex = location.Channel;
                time.Value = location.T + 1;
                if (location.Field is { } field)
                {
                    fieldRow!.Value = field.Row + 1;
                    fieldColumn!.Value = field.Column + 1;
                }
            }
            finally
            {
                selectingFailure = false;
            }

            bool showField = location.Field.HasValue;
            if (!showField)
                SetInspectedLevel(location.Level);
            if (showField != viewingField)
                ToggleFieldView();
            else if (viewingField)
                RefreshFieldViewport(reset: true);
            else
                RequestPreview();
            UpdateExportControls();
        }

        private void SetInspectedLevel(int? level)
        {
            inspectedLevel = level;
            int selected = (level ?? -1) + 1;
            for (int i = 0; i < resolutionMenu.Items.Count; i++)
                ((ToolStripMenuItem)resolutionMenu.Items[i]).Checked = i == selected;
        }

        private void UpdateResolutionButton() => resolutionButton.Visible = series.ReducedLevels > 0 && !viewingField;

        private async Task ShowLabelLayersMenuAsync()
        {
            if (labelLayersMenu.Items.Count == 0)
            {
                using var cancellation = new CancellationTokenSource();
                activeLabelCatalogue = cancellation;
                labelLayersButton.Enabled = false;
                try
                {
                    var layers = await Task.Run(() => CameraReviewLabelOverlay.ReadLayersAsync(series, cancellation.Token), cancellation.Token);
                    if (IsDisposed || Disposing)
                        return;
                    foreach (var layer in layers)
                    {
                        var item = new ToolStripMenuItem(layer.Name.Replace("&", "&&")) { Checked = true, CheckOnClick = true };
                        item.CheckedChanged += (_, _) =>
                        {
                            if (item.Checked)
                                hiddenLabelLayers.Remove(layer.Key);
                            else
                                hiddenLabelLayers.Add(layer.Key);
                            if (showLabels.Checked)
                            {
                                ClearMaskSelection();
                                RequestPreview();
                            }
                        };
                        labelLayersMenu.Items.Add(item);
                    }
                    if (layers.Length == 0)
                        labelLayersMenu.Items.Add(new ToolStripMenuItem("No label layers") { Enabled = false });
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (CameraReviewLabelOverlay.IsLabelReadError(ex))
                {
                    System.Diagnostics.Trace.WriteLine($"Could not list camera label layers: {ex.Message}");
                    if (!IsDisposed && !Disposing)
                        details.Text = "Label layers could not be read.";
                    return;
                }
                finally
                {
                    activeLabelCatalogue = null;
                    if (!IsDisposed && !Disposing)
                        labelLayersButton.Enabled = true;
                }
            }
            labelLayersMenu.Show(labelLayersButton, new Point(0, labelLayersButton.Height));
        }

        private void AddResolutionChoice(int? level)
        {
            var item = new ToolStripMenuItem(ResolutionName(level));
            item.Click += (_, _) =>
            {
                if (viewingField || inspectedLevel == level)
                    return;
                SetInspectedLevel(level);
                RequestPreview();
            };
            resolutionMenu.Items.Add(item);
        }

        private async Task ShowResolutionMenuAsync()
        {
            var selected = (Z: (int)z.Value - 1, Channel: channel.SelectedIndex, T: (int)time.Value - 1);
            bool refresh = resolutionLabelPlane != selected;
            if (refresh)
            {
                resolutionLabelPlane = selected;
                for (int level = 0; level <= series.ReducedLevels; level++)
                    resolutionMenu.Items[level + 1].Text = ResolutionName(level);
            }
            resolutionMenu.Show(resolutionButton, new Point(0, resolutionButton.Height));
            if (!refresh)
                return;

            var labels = new string?[series.ReducedLevels + 1];
            var (pixelX, pixelY) = series.PixelSizeMicrometers;
            for (int level = 0; level < labels.Length; level++)
            {
                if (IsDisposed || Disposing)
                    return;
                if (await series.TryReadPyramidResolutionAsync(level, selected.Z, selected.Channel, selected.T)
                    .ConfigureAwait(false) is not { } resolution)
                    continue;

                labels[level] = DescribePyramidResolution(level, resolution, pixelX, pixelY);
            }

            await CompleteReviewUpdateAsync(() =>
            {
                if (resolutionLabelPlane != selected)
                    return;
                for (int level = 0; level < labels.Length; level++)
                    if (labels[level] is { } label)
                        resolutionMenu.Items[level + 1].Text = label;
            });
        }

        private static string DescribePyramidResolution(int level, CameraPyramidResolution resolution, double pixelX, double pixelY)
        {
            var size = resolution.RasterSize;
            string label = $"{ResolutionName(level)}   ·   {size.Width:N0} × {size.Height:N0} px";
            var (spacingX, spacingY) = resolution.PixelSizeMicrometers(pixelX, pixelY);
            bool hasX = spacingX is > 0 and < double.PositiveInfinity;
            bool hasY = spacingY is > 0 and < double.PositiveInfinity;
            if (hasX && hasY)
                return $"{label}   ·   {spacingX:G6} × {spacingY:G6} µm/px";
            if (hasX)
                return $"{label}   ·   X {spacingX:G6} µm/px";
            if (hasY)
                return $"{label}   ·   Y {spacingY:G6} µm/px";
            return label;
        }

        private static string ResolutionName(int? level) => level switch
        {
            null => "Automatic",
            0 => "Full resolution",
            _ => $"Pyramid level {level}"
        };

        private static string DescribeResolution(int? level, string description)
        {
            if (!level.HasValue)
                return description;
            string resolution = ResolutionName(level);
            return description.Length == 0 ? resolution : $"{resolution}   ·   {description}";
        }

        private string VerificationSubject => series.IsMosaicScan ? "scan" : series.SizeZ > 1 || series.SizeT > 1 ? "series" : "image";

        private string VerifyButtonText => $"Verify saved {VerificationSubject}";

        private void UpdateExportControls()
        {
            bool savingReport = activeReportSave != null;
            bool metadataActive = activeExportButton == metadataExportButton;
            bool exportAvailable = activeExport == null && activeVerification == null && activeRebuild == null && !savingReport;
            if (resumeScanButton != null)
                resumeScanButton.Enabled = exportAvailable && App.slideImager?.CanResumeScan == true;
            if (exportImageButton != null)
            {
                bool imageActive = activeExportButton == exportImageButton;
                exportImageButton.Text = imageActive ? "Cancel export" : $"{ImageExportTitle}…";
                exportImageButton.Enabled = exportAvailable || (imageActive && activeExport?.IsCancellationRequested == false);
            }
            if (convertZarrButton != null)
            {
                bool converting = activeExportButton == convertZarrButton;
                convertZarrButton.Text = converting ? "Cancel Zarr copy" : ZarrCopyTitle;
                convertZarrButton.Enabled = exportAvailable || (converting && activeExport?.IsCancellationRequested == false);
            }
            metadataExportButton.Text = metadataActive ? "Cancel CSV export" : "Export metadata CSV…";
            metadataExportButton.Enabled = exportAvailable || (metadataActive && activeExport?.IsCancellationRequested == false);
            verificationReportActions.Visible = verificationReport != null;
            saveVerificationReportButton.Text = savingReport ? "Cancel report save" : "Save verification report…";
            saveVerificationReportButton.Enabled = activeExport == null && activeVerification == null && activeRebuild == null
                && activeReportSave?.IsCancellationRequested != true;
            if (verifyScanButton != null)
            {
                verifyScanButton.Text = activeVerification == null ? VerifyButtonText : "Cancel verification";
                verifyScanButton.Enabled = !savingReport && activeExport == null && activeRebuild == null && activeVerification?.IsCancellationRequested != true;
            }
            if (rebuildPyramidButton != null)
            {
                rebuildPyramidButton.Text = activeRebuild == null ? "Rebuild pyramid…" : "Cancel rebuild";
                rebuildPyramidButton.Enabled = !savingReport && activeExport == null && activeVerification == null && activeRebuild?.IsCancellationRequested != true;
            }
            if (series.Mosaic == null)
                return;
            var selected = SelectedField;
            updatingBatchSelection = true;
            includeFieldCheckBox!.Checked = selected is { } field && batchFields.Contains((field.Row, field.Column));
            updatingBatchSelection = false;
            includeFieldCheckBox.Enabled = activeExport == null && selected.HasValue;
            clearBatchButton!.Visible = batchFields.Count > 0;
            clearBatchButton.Enabled = activeExport == null;
            batchIndexCheckBox!.Visible = batchFields.Count > 0;
            batchIndexCheckBox.Enabled = activeExport == null;
            resumeSavedBatchButton!.Enabled = !savingReport && activeExport == null && activeVerification == null && activeRebuild == null;
            resumeBatchCheckBox!.Visible = batchFields.Count > 0 && batchIndexCheckBox.Checked;
            resumeBatchCheckBox.Enabled = activeExport == null;
            if (!batchIndexCheckBox.Checked || batchFields.Count == 0)
                resumeBatchCheckBox.Checked = false;
            fieldExportFormat!.Enabled = exportAvailable && !resumeBatchCheckBox.Checked;
            fieldPyramid!.Enabled = fieldExportFormat.Enabled;
            if (activeExport != null)
            {
                bool fieldExportActive = activeExportButton == exportButton;
                exportButton!.Enabled = fieldExportActive && !activeExport.IsCancellationRequested;
                if (fieldExportActive)
                    exportButton.Text = "Cancel export";
                return;
            }
            exportButton!.Text = (batchFields.Count, resumeBatchCheckBox.Checked) switch
            {
                (0, _) => "Export field…",
                (_, true) => "Resume batch…",
                (1, false) => "Export 1 field…",
                _ => $"Export {batchFields.Count} fields…"
            };
            exportButton.Enabled = exportAvailable && (selected.HasValue || batchFields.Count > 0);
        }

        private void FieldSelectionChanged()
        {
            if (selectingFailure)
                return;
            fieldViewButton!.Enabled = viewingField || SelectedField.HasValue;
            UpdateExportControls();
            if (viewingField)
            {
                RefreshFieldViewport(reset: true);
                return;
            }
            picture.Invalidate();
            if (activeRead == null && picture.Image != null)
                details.Text = DescribeResolution(inspectedLevel, DescribeSelectedField());
        }

        private void ToggleFieldView()
        {
            viewingField = !viewingField;
            UpdateResolutionButton();
            fieldViewButton!.Text = viewingField ? "Mosaic overview" : "Full resolution";
            fieldViewButton.Enabled = viewingField || SelectedField.HasValue;
            picture.AccessibleName = viewingField
                ? "Full-resolution camera field. Point at a pixel to read its value."
                : "Mosaic preview. Ctrl-click a field to include it in the batch.";
            pointerScreenPosition = null;
            ReplaceImage(null);
            updatingViewport = true;
            viewport.SuspendLayout();
            picture.SizeMode = viewingField ? PictureBoxSizeMode.CenterImage : PictureBoxSizeMode.Zoom;
            horizontal.Visible = vertical.Visible = viewingField;
            pixelDetails.Visible = viewingField || showLabels.Checked;
            viewport.ColumnStyles[1].Width = viewingField ? SystemInformation.VerticalScrollBarWidth : 0;
            viewport.RowStyles[1].Height = viewingField ? SystemInformation.HorizontalScrollBarHeight : 0;
            viewport.ResumeLayout(performLayout: true);
            updatingViewport = false;
            if (viewingField)
                RefreshFieldViewport(reset: true);
            else
                RequestPreview();
        }

        private void SetPixelPointer(Point? position)
        {
            pointerScreenPosition = position.HasValue ? picture.PointToScreen(position.Value) : null;
            UpdatePixelReadout();
        }

        private void UpdatePixelReadout()
        {
            if (!viewingField && !showLabels.Checked)
                return;
            if (pointerScreenPosition is { } screenPoint && (displayedRegion != null || displayedLabels != null) &&
                DisplayedPixelAt(picture.PointToClient(screenPoint)) is { } displayed)
            {
                string? labels = displayedLabels?.Describe(displayed);
                if (displayedRegion is { } region)
                {
                    var pixel = new Point(region.Bounds.X + displayed.X, region.Bounds.Y + displayed.Y);
                    var (first, green, blue) = region.ReadPixel(pixel);
                    string value = green.HasValue ? $"R {first}, G {green}, B {blue}" : $"Intensity {first}";
                    var (x, y) = series.MosaicOffsetMicrometers(pixel.X, pixel.Y);
                    string text = $"Mosaic X {FormatAxis(x, pixel.X)}, Y {FormatAxis(y, pixel.Y)}   ·   {value}";
                    pixelDetails.Text = labels == null ? text : $"{text}   ·   Labels {labels}";
                }
                else
                    pixelDetails.Text = labels == null ? "No visible label at this pixel." : $"Labels {labels}";
                return;
            }
            pixelDetails.Text = viewingField ? "Point at a pixel to read its value."
                : showNotes.Parent == null ? "Point at a label to read its ID." : "Point at a label for its ID, or click it for notes.";
        }

        private Point? DisplayedPixelAt(Point location)
        {
            if (picture.Image is not { } image || !picture.ClientRectangle.Contains(location))
                return null;
            // CenterImage places each source pixel at its original size within the viewport.
            var bounds = viewingField ? new Rectangle((picture.ClientSize.Width - image.Width) / 2,
                (picture.ClientSize.Height - image.Height) / 2, image.Width, image.Height) : PreviewBounds();
            return bounds.Contains(location) ? new Point((int)((long)(location.X - bounds.X) * image.Width / bounds.Width),
                (int)((long)(location.Y - bounds.Y) * image.Height / bounds.Height)) : null;
        }

        private void RefreshFieldViewport(bool reset = false)
        {
            Size field = SelectedField?.PixelBounds.Size ?? Size.Empty;
            updatingViewport = true;
            ConfigureScrollBar(horizontal, field.Width, picture.ClientSize.Width, reset);
            ConfigureScrollBar(vertical, field.Height, picture.ClientSize.Height, reset);
            updatingViewport = false;
            RequestPreview();
        }

        private static void ConfigureScrollBar(ScrollBar bar, int length, int visibleLength, bool reset)
        {
            bar.Maximum = Math.Max(0, length - 1);
            bar.LargeChange = Math.Max(1, Math.Min(length, visibleLength));
            bar.SmallChange = Math.Min(16, bar.LargeChange);
            bar.Value = reset ? 0 : Math.Min(bar.Value, Math.Max(0, length - bar.LargeChange));
            bar.Enabled = length > bar.LargeChange;
        }

        private void FieldScrolled()
        {
            if (viewingField && !updatingViewport)
                RequestPreview();
        }

        private Rectangle RequestedViewport()
        {
            if (SelectedField is not { } field)
                return Rectangle.Empty;
            Size client = picture.ClientSize;
            int width = Math.Min(client.Width, field.PixelWidth - horizontal.Value);
            int height = Math.Min(client.Height, field.PixelHeight - vertical.Value);
            return width <= 0 || height <= 0 ? Rectangle.Empty
                : new Rectangle(field.PixelX + horizontal.Value, field.PixelY + vertical.Value, width, height);
        }

        private string DescribeSelectedField()
        {
            var mosaic = series.Mosaic!;
            string coverage = mosaic.CapturedFields == mosaic.PlannedFields ? ""
                : $"Partial scan · {mosaic.CapturedFields} of {mosaic.PlannedFields} fields captured{Environment.NewLine}";
            if (SelectedField is not { } field)
                return coverage + $"Field row {fieldRow!.Value}, column {fieldColumn!.Value} was not captured.";
            var parts = new List<string>(3);
            var position = new List<string>(3);
            if (field.StageXMicrometers is double x)
                position.Add($"X {x:G6}");
            if (field.StageYMicrometers is double y)
                position.Add($"Y {y:G6}");
            if (field.StageZMicrometers is double zPosition)
                position.Add($"Z {zPosition:G6}");
            if (position.Count > 0)
                parts.Add($"Stage {string.Join(", ", position)} µm");
            int c = channel.SelectedIndex;
            if (field.ExposureSeconds is { } exposure && (uint)c < exposure.Length && exposure[c] is > 0 and < double.PositiveInfinity)
                parts.Add($"Exposure {exposure[c]!.Value * 1000:G6} ms");
            if (field.RequestedExposureMilliseconds is > 0 and < double.PositiveInfinity)
                parts.Add($"Requested exposure {field.RequestedExposureMilliseconds.Value:G6} ms");
            if (field.AcquisitionStartUtc is { } started)
                parts.Add(CameraPlane.DescribeAcquisitionStart(started));
            if (parts.Count == 0)
                parts.Add("Stage position and exposure unavailable for this field.");
            var (originX, originY) = series.MosaicOffsetMicrometers(field.PixelX, field.PixelY);
            parts.Add($"Mosaic origin X {FormatAxis(originX, field.PixelX)}, Y {FormatAxis(originY, field.PixelY)}");
            if (viewingField)
            {
                var (width, height) = series.MosaicOffsetMicrometers(field.PixelWidth, field.PixelHeight);
                parts.Add($"{FormatAxis(width, field.PixelWidth)} × {FormatAxis(height, field.PixelHeight)} at 100%");
            }
            return coverage + string.Join("   ·   ", parts);
        }

        private static string FormatAxis(double? micrometers, int pixels) =>
            micrometers is double value ? $"{value:G6} µm" : $"{pixels:N0} px";

        private Rectangle PreviewBounds()
        {
            if (picture.Image is not { } image)
                return Rectangle.Empty;
            var client = picture.ClientSize;
            float zoom = Math.Min((float)client.Width / image.Width, (float)client.Height / image.Height);
            int width = (int)(image.Width * zoom);
            int height = (int)(image.Height * zoom);
            return new Rectangle((client.Width - width) / 2, (client.Height - height) / 2, width, height);
        }

        private void SelectMosaicField(Point location, bool toggleBatch)
        {
            if (viewingField)
                return;
            if (PreviewPixelAt(location, PreviewBounds(), sourceBounds, series.ImageSize) is not { } pixel)
                return;
            var mosaic = series.Mosaic!;
            if (mosaic.CellAt(pixel) is { } cell)
            {
                fieldRow!.Value = cell.Row + 1;
                fieldColumn!.Value = cell.Column + 1;
                if (toggleBatch && activeExport == null && mosaic.FieldAt(cell.Row, cell.Column) is { } field)
                    SetBatchField(field, !batchFields.Contains((field.Row, field.Column)));
            }
        }

        private void OutlineMosaicField(System.Drawing.Graphics graphics)
        {
            if (viewingField)
                return;
            Rectangle preview = PreviewBounds();
            if (preview.Width <= 0 || preview.Height <= 0 || sourceBounds.W <= 0 || sourceBounds.H <= 0)
                return;
            var mosaic = series.Mosaic!;
            if (mosaic.UncapturedAreas.Count > 0)
            {
                using var hatch = new HatchBrush(HatchStyle.LightDownwardDiagonal, Color.FromArgb(98, 103, 111), Color.FromArgb(28, 33, 40));
                foreach (var area in mosaic.UncapturedAreas)
                {
                    var displayed = ProjectPreviewRegion(area, preview, sourceBounds);
                    if (!displayed.IsEmpty)
                        graphics.FillRectangle(hatch, displayed);
                }
            }
            if (batchFields.Count > 0)
            {
                using var included = new Pen(Color.DeepSkyBlue, 2);
                foreach (var (row, column) in batchFields)
                {
                    if (mosaic.FieldAt(row, column) is { } field)
                        DrawField(field.PixelBounds, included);
                }
            }
            using var outline = new Pen(Color.Gold, 2);
            DrawField(mosaic.CellBounds((int)fieldRow!.Value - 1, (int)fieldColumn!.Value - 1), outline);

            void DrawField(Rectangle bounds, Pen pen)
            {
                var displayed = ProjectPreviewRegion(bounds, preview, sourceBounds);
                if (!displayed.IsEmpty)
                    graphics.DrawRectangle(pen, displayed.X, displayed.Y, displayed.Width, displayed.Height);
            }
        }

        private static Point? PreviewPixelAt(Point location, Rectangle preview, RectangleD source, Size imageSize)
        {
            if (!preview.Contains(location) || source.W <= 0 || source.H <= 0)
                return null;
            double x = source.X + (location.X - preview.X) * source.W / preview.Width;
            double y = source.Y + (location.Y - preview.Y) * source.H / preview.Height;
            return x >= 0 && x < imageSize.Width && y >= 0 && y < imageSize.Height ? new Point((int)x, (int)y) : null;
        }

        private static RectangleF ProjectPreviewRegion(Rectangle region, Rectangle preview, RectangleD source)
        {
            double left = Math.Max(region.Left, source.X), top = Math.Max(region.Top, source.Y);
            double right = Math.Min(region.Right, source.X + source.W), bottom = Math.Min(region.Bottom, source.Y + source.H);
            return left < right && top < bottom
                ? new RectangleF((float)(preview.X + (left - source.X) * preview.Width / source.W),
                    (float)(preview.Y + (top - source.Y) * preview.Height / source.H),
                    (float)((right - left) * preview.Width / source.W), (float)((bottom - top) * preview.Height / source.H))
                : RectangleF.Empty;
        }

        private void ReplaceImage(Image? image, CameraRegionPreview? region = null, CameraReviewLabelOverlay.PixelLabels? labels = null)
        {
            var previous = picture.Image;
            picture.Image = image;
            if (image == null)
                sourceBounds = default;
            displayedRegion = region;
            displayedLabels = labels;
            UpdatePixelReadout();
            previous?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                playbackTimer.Dispose();
                playbackMenu.Dispose();
                resolutionMenu.Dispose();
                labelLayersMenu.Dispose();
                activeRead?.Cancel();
                activeLabelCatalogue?.Cancel();
                activeNotes?.Cancel();
                activeExport?.Cancel();
                activeVerification?.Cancel();
                activeRebuild?.Cancel();
                if (activeReportSave != null)
                    activeReportSave.Cancel();
                else
                    verificationReport?.Dispose();
                ReplaceImage(null);
                if (z.Parent == null)
                    z.Dispose();
                if (time.Parent == null)
                    time.Dispose();
                if (showLabels.Parent == null)
                    showLabels.Dispose();
                if (labelLayersButton.Parent == null)
                    labelLayersButton.Dispose();
                if (showNotes.Parent == null)
                    showNotes.Dispose();
                if (planeNotes.Parent == null)
                    planeNotes.Dispose();
                if (clearMaskNotes.Parent == null)
                    clearMaskNotes.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
