using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using mmcorej;

namespace BioImager.Desktop;

internal sealed class AcquisitionForm : Form
{
    private readonly Button open = new() { Text = "Open Configuration…", AutoSize = true };
    private readonly Button demo = new() { Text = "Open Demo", AutoSize = true };
    private readonly Button snap = new() { Text = "Snap", AutoSize = true };
    private readonly Button save = new() { Text = "Save TIFF…", AutoSize = true };
    private readonly Button review = new() { Text = "Review TIFF…", AutoSize = true };
    private readonly Button stack = new() { Text = "Z Stack…", AutoSize = true };
    private readonly Button timeLapse = new() { Text = "Time Lapse…", AutoSize = true };
    private readonly Button cancelCapture = new() { Text = "Cancel Capture", AutoSize = true };
    private readonly Button readPosition = new() { Text = "Read Position", AutoSize = true };
    private readonly Button moveXY = new() { Text = "Move XY", AutoSize = true };
    private readonly Button moveFocus = new() { Text = "Move Focus", AutoSize = true };
    private readonly NumericUpDown exposure = new()
    {
        Minimum = 0.001m, Maximum = 1_000_000, DecimalPlaces = 3, Increment = 0.1m,
        Value = 20, Width = 90
    };
    private readonly TextBox xTarget = new() { Width = 90 };
    private readonly TextBox yTarget = new() { Width = 90 };
    private readonly TextBox zTarget = new() { Width = 90 };
    private readonly Label position = new() { Text = "No stage connected", AutoSize = true };
    private readonly Label camera = new() { Text = "Camera", AutoSize = true };
    private readonly Label status = new() { Text = "Open a Micro-Manager configuration to begin.", AutoSize = true };
    private readonly ComboBox channels = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    private readonly PictureBox preview = new()
    {
        Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Black
    };

    private CMMCore? core;
    private MicroManagerStage? stage;
    private MicroManagerImage? image;
    private CancellationTokenSource? acquisitionCancellation;
    private bool busy;

    private readonly record struct StagePosition(double? X, double? Y, double? Z);

    internal AcquisitionForm()
    {
        Text = "BioImager Acquisition";
        MinimumSize = new Size(800, 580);
        Size = new Size(1050, 760);
        StartPosition = FormStartPosition.CenterScreen;

        var toolbar = Flow([open, demo, camera, new Label { Text = "Exposure (ms)", AutoSize = true },
            exposure, snap, stack, timeLapse, cancelCapture, save, review]);
        toolbar.Dock = DockStyle.Top;
        toolbar.Padding = new Padding(8);
        toolbar.AutoSize = true;

        var stageControls = Flow([
            new Label { Text = "Target X (µm)", AutoSize = true }, xTarget,
            new Label { Text = "Y (µm)", AutoSize = true }, yTarget, moveXY,
            new Label { Text = "Target Z (µm)", AutoSize = true }, zTarget, moveFocus,
            readPosition, position]);
        stageControls.Dock = DockStyle.Fill;
        stageControls.Padding = new Padding(8);
        var stageGroup = new GroupBox { Text = "Stage", Dock = DockStyle.Top, Height = 88 };
        stageGroup.Controls.Add(stageControls);

        var footer = Flow([status, new Label { Text = "Channel", AutoSize = true }, channels]);
        footer.Dock = DockStyle.Bottom;
        footer.Padding = new Padding(8);
        footer.AutoSize = true;
        Controls.Add(preview);
        Controls.Add(stageGroup);
        Controls.Add(toolbar);
        Controls.Add(footer);

        open.Click += async (_, _) => await SelectConfigurationAsync();
        demo.Click += async (_, _) => await ConnectAsync(null);
        snap.Click += async (_, _) => await SnapAsync();
        save.Click += async (_, _) => await SaveAsync();
        review.Click += (_, _) => OpenReview();
        stack.Click += async (_, _) => await CaptureStackAsync();
        timeLapse.Click += async (_, _) => await CaptureTimeLapseAsync();
        cancelCapture.Click += (_, _) =>
        {
            acquisitionCancellation?.Cancel();
            status.Text = "Cancelling capture…";
        };
        readPosition.Click += async (_, _) => await ReadPositionAsync();
        moveXY.Click += async (_, _) => await MoveXYAsync();
        moveFocus.Click += async (_, _) => await MoveFocusAsync();
        channels.SelectedIndexChanged += (_, _) => ShowPreview();
        FormClosing += (_, e) =>
        {
            if (busy)
            {
                e.Cancel = true;
                acquisitionCancellation?.Cancel();
                status.Text = "Waiting for the current operation to finish…";
                return;
            }
            core?.delete();
            preview.Image?.Dispose();
        };
        UpdateControls();
    }

    private static FlowLayoutPanel Flow(IEnumerable<Control> controls)
    {
        var panel = new FlowLayoutPanel { WrapContents = true, AutoScroll = true };
        foreach (Control control in controls)
        {
            control.Margin = new Padding(4, 6, 4, 6);
            panel.Controls.Add(control);
        }
        return panel;
    }

    private async Task SelectConfigurationAsync()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Open Micro-Manager Configuration", Filter = "Micro-Manager configuration (*.cfg)|*.cfg|All files (*.*)|*.*"
        };
        if (picker.ShowDialog(this) == DialogResult.OK)
            await ConnectAsync(picker.FileName);
    }

    private async Task ConnectAsync(string? configuration)
    {
        stage = null;
        await ExecuteAsync("Opening Micro-Manager…", _ =>
        {
            string installation = MicroManagerRuntime.FindInstallation();
            string path = configuration ?? Path.Combine(installation, "MMConfig_demo.cfg");
            core?.delete();
            core = null;
            return MicroManagerRuntime.OpenCore(path, installation);
        }, result =>
        {
            core = (CMMCore)result!;
            stage = new MicroManagerStage(core);
            image = null;
            ReplacePreview(null);
            channels.Items.Clear();
            camera.Text = core.getCameraDevice();
            exposure.Value = Math.Clamp((decimal)core.getExposure(), exposure.Minimum, exposure.Maximum);
            position.Text = "Stage position not read";
            xTarget.Clear();
            yTarget.Clear();
            zTarget.Clear();
            status.Text = $"Connected: {core.getVersionInfo()}";
        });
    }

    private async Task SnapAsync()
    {
        if (core is not { } connected) return;
        double milliseconds = (double)exposure.Value;
        await ExecuteAsync("Capturing image…", _ =>
        {
            connected.setExposure(milliseconds);
            return MicroManagerImage.Capture(connected);
        }, result => SetImage((MicroManagerImage)result!));
    }

    private async Task SaveAsync()
    {
        if (image is not { } captured) return;
        string? path = ChooseTiffPath("Save captured image");
        if (path is null) return;
        await ExecuteAsync("Saving TIFF…", _ =>
        {
            CaptureTiff.Save(captured, path);
            return null;
        });
    }

    private async Task CaptureStackAsync()
    {
        if (core is not { } connected || stage is not { HasFocus: true } focus) return;
        if (!TryNumber(zTarget.Text, out double initial))
            await ReadPositionAsync();
        if (!TryNumber(zTarget.Text, out initial))
        {
            ShowError(new InvalidOperationException("The current focus position could not be read."));
            return;
        }
        using var settings = new StackSettingsDialog(initial);
        if (settings.ShowDialog(this) != DialogResult.OK) return;
        FocusStackPlan plan;
        try { plan = new FocusStackPlan(settings.StartZ, settings.EndZ, settings.StepZ); }
        catch (Exception error) { ShowError(error); return; }
        string? path = ChooseTiffPath("Save OME-TIFF Z stack");
        if (path is null) return;
        double milliseconds = (double)exposure.Value;
        await ExecuteAsync($"Capturing {plan.PlaneCount} focal planes…", token =>
            ZStackAcquisition.Capture(connected, focus, plan, milliseconds, path,
                count => ReportProgress($"Captured {count} of {plan.PlaneCount} focal planes…"), token),
            result => SetImage((MicroManagerImage)result!), cancellable: true);
        if (!busy) await ReadPositionAsync();
    }

    private async Task CaptureTimeLapseAsync()
    {
        if (core is not { } connected) return;
        using var settings = new TimeLapseSettingsDialog();
        if (settings.ShowDialog(this) != DialogResult.OK) return;
        string? path = ChooseTiffPath("Save OME-TIFF time lapse");
        if (path is null) return;
        int frames = settings.Frames;
        TimeSpan interval = settings.Interval;
        double milliseconds = (double)exposure.Value;
        await ExecuteAsync($"Capturing {frames} frames…", token =>
            TimeLapseAcquisition.Capture(connected, frames, interval, milliseconds, path,
                count => ReportProgress($"Captured {count} of {frames} frames…"), token),
            result => SetImage((MicroManagerImage)result!), cancellable: true);
    }

    private async Task ReadPositionAsync()
    {
        if (stage is not { } connected) return;
        await ExecuteAsync("Reading stage…", _ =>
        {
            (double X, double Y)? xy = connected.HasXY ? connected.ReadXY() : null;
            double? z = connected.HasFocus ? connected.ReadFocus() : null;
            return new StagePosition(xy?.X, xy?.Y, z);
        }, result => ShowPosition((StagePosition)result!));
    }

    private async Task MoveXYAsync()
    {
        if (stage is not { HasXY: true } connected) return;
        if (!TryNumber(xTarget.Text, out double x) || !TryNumber(yTarget.Text, out double y))
        {
            ShowError(new FormatException("Enter finite X and Y coordinates in micrometres."));
            return;
        }
        await ExecuteAsync("Moving XY stage…", _ =>
        {
            var measured = connected.MoveXY(x, y);
            return new StagePosition(measured.X, measured.Y, null);
        }, result => ShowPosition((StagePosition)result!));
    }

    private async Task MoveFocusAsync()
    {
        if (stage is not { HasFocus: true } connected) return;
        if (!TryNumber(zTarget.Text, out double z))
        {
            ShowError(new FormatException("Enter a finite Z coordinate in micrometres."));
            return;
        }
        await ExecuteAsync("Moving focus…", _ => new StagePosition(null, null, connected.MoveFocus(z)),
            result => ShowPosition((StagePosition)result!));
    }

    private void OpenReview()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Review TIFF", Filter = "TIFF images (*.tif;*.tiff)|*.tif;*.tiff|All files (*.*)|*.*"
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try { new TiffReviewForm(picker.FileName).Show(this); }
        catch (Exception error) { ShowError(error); }
    }

    private string? ChooseTiffPath(string title)
    {
        using var picker = new SaveFileDialog
        {
            Title = title, Filter = "OME-TIFF (*.ome.tif)|*.ome.tif|TIFF (*.tif)|*.tif",
            DefaultExt = "ome.tif", AddExtension = true, OverwritePrompt = true
        };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private async Task ExecuteAsync(string activity, Func<CancellationToken, object?> action,
        Action<object?>? complete = null, bool cancellable = false)
    {
        if (busy) return;
        busy = true;
        acquisitionCancellation = cancellable ? new CancellationTokenSource() : null;
        status.Text = activity;
        UpdateControls();
        try
        {
            object? result = await Task.Run(() => action(acquisitionCancellation?.Token ?? default));
            complete?.Invoke(result);
            if (status.Text == activity || status.Text.StartsWith("Captured ", StringComparison.Ordinal))
                status.Text = "Ready.";
        }
        catch (OperationCanceledException) when (acquisitionCancellation?.IsCancellationRequested == true)
        {
            status.Text = "Capture cancelled. The previous destination was preserved.";
        }
        catch (Exception error)
        {
            status.Text = error.Message;
            ShowError(error);
        }
        finally
        {
            acquisitionCancellation?.Dispose();
            acquisitionCancellation = null;
            busy = false;
            UpdateControls();
        }
    }

    private void ReportProgress(string message)
    {
        if (IsHandleCreated && !IsDisposed)
            BeginInvoke(() => status.Text = message);
    }

    private void SetImage(MicroManagerImage captured)
    {
        image = captured;
        channels.Items.Clear();
        for (int index = 0; index < captured.Channels.Length; index++)
            channels.Items.Add($"Channel {index + 1}");
        channels.SelectedIndex = 0;
        status.Text = $"Captured {captured.Width} × {captured.Height} image.";
    }

    private void ShowPreview()
    {
        if (image is null || channels.SelectedIndex < 0) return;
        try
        {
            var (rgb, width, height) = ImagePreview.Create(image, channels.SelectedIndex);
            ReplacePreview(PreviewBitmap.FromRgb(rgb, width, height));
        }
        catch (Exception error) { ShowError(error); }
    }

    private void ReplacePreview(Image? next)
    {
        Image? previous = preview.Image;
        preview.Image = next;
        previous?.Dispose();
    }

    private void ShowPosition(StagePosition measured)
    {
        if (measured.X is { } x) xTarget.Text = x.ToString("G8", CultureInfo.CurrentCulture);
        if (measured.Y is { } y) yTarget.Text = y.ToString("G8", CultureInfo.CurrentCulture);
        if (measured.Z is { } z) zTarget.Text = z.ToString("G8", CultureInfo.CurrentCulture);
        position.Text = $"X {xTarget.Text} · Y {yTarget.Text} · Z {zTarget.Text} µm";
    }

    private static bool TryNumber(string text, out double value) =>
        (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
         double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
        double.IsFinite(value);

    private void UpdateControls()
    {
        bool connected = core is not null;
        open.Enabled = demo.Enabled = review.Enabled = !busy;
        snap.Enabled = exposure.Enabled = timeLapse.Enabled = !busy && connected;
        stack.Enabled = !busy && stage?.HasFocus == true;
        save.Enabled = !busy && image is not null;
        channels.Enabled = !busy && image is not null;
        readPosition.Enabled = !busy && (stage?.HasXY == true || stage?.HasFocus == true);
        moveXY.Enabled = !busy && stage?.HasXY == true;
        moveFocus.Enabled = !busy && stage?.HasFocus == true;
        cancelCapture.Enabled = busy && acquisitionCancellation is not null;
    }

    private void ShowError(Exception error) =>
        MessageBox.Show(this, error.Message, "BioImager", MessageBoxButtons.OK, MessageBoxIcon.Error);
}
