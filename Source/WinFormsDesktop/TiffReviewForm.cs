using System.Drawing;
using System.Windows.Forms;

namespace BioImager.Desktop;

internal sealed class TiffReviewForm : Form
{
    private readonly TiffReview review;
    private readonly NumericUpDown z;
    private readonly ComboBox channel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
    private readonly NumericUpDown time;
    private readonly Button play = new() { Text = "Play", AutoSize = true };
    private readonly Label details = new() { AutoSize = true };
    private readonly PictureBox preview = new()
    {
        Dock = DockStyle.Fill, BackColor = Color.Black, SizeMode = PictureBoxSizeMode.Zoom
    };
    private readonly System.Windows.Forms.Timer playbackTimer = new();
    private readonly CameraPlaybackClock playbackClock = new();
    private CancellationTokenSource? renderCancellation;
    private int renderVersion;
    private bool playing;
    private bool advancing;

    internal TiffReviewForm(string path)
    {
        review = new TiffReview(path);
        Text = $"BioImager Review — {Path.GetFileName(path)}";
        Size = new Size(950, 710);
        MinimumSize = new Size(600, 450);
        StartPosition = FormStartPosition.CenterParent;

        z = new NumericUpDown { Minimum = 1, Maximum = review.SizeZ, Value = 1, Width = 75 };
        time = new NumericUpDown { Minimum = 1, Maximum = review.SizeT, Value = 1, Width = 75 };
        foreach (string name in review.Channels) channel.Items.Add(name);
        channel.SelectedIndex = 0;

        var controls = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8) };
        controls.Controls.Add(new Label { Text = review.PlaneLabel, AutoSize = true, Margin = new Padding(4, 9, 4, 4) });
        controls.Controls.Add(z);
        controls.Controls.Add(new Label { Text = "Channel", AutoSize = true, Margin = new Padding(12, 9, 4, 4) });
        controls.Controls.Add(channel);
        controls.Controls.Add(new Label { Text = "Time", AutoSize = true, Margin = new Padding(12, 9, 4, 4) });
        controls.Controls.Add(time);
        controls.Controls.Add(play);

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 38, Padding = new Padding(12, 8, 8, 8) };
        footer.Controls.Add(details);
        Controls.Add(preview);
        Controls.Add(controls);
        Controls.Add(footer);

        z.ValueChanged += (_, _) => SelectionChanged();
        channel.SelectedIndexChanged += (_, _) => SelectionChanged();
        time.ValueChanged += (_, _) => SelectionChanged();
        play.Click += (_, _) =>
        {
            if (playing) StopPlayback();
            else StartPlayback();
        };
        playbackTimer.Tick += async (_, _) => await AdvancePlaybackAsync();
        Shown += async (_, _) => await RenderAsync();
        FormClosed += (_, _) =>
        {
            StopPlayback();
            renderCancellation?.Cancel();
            preview.Image?.Dispose();
        };
        play.Enabled = review.SizeT > 1;
    }

    private void SelectionChanged()
    {
        if (advancing) return;
        if (playing)
        {
            playbackClock.Restart();
            ScheduleNextFrame();
        }
        _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        int version = ++renderVersion;
        renderCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        renderCancellation = cancellation;
        int selectedZ = (int)z.Value - 1;
        int selectedC = channel.SelectedIndex;
        int selectedT = (int)time.Value - 1;
        if (selectedC < 0)
        {
            renderCancellation = null;
            cancellation.Dispose();
            return;
        }
        details.Text = "Loading image…";
        try
        {
            var result = await Task.Run(() => review.Render(selectedZ, selectedC, selectedT, cancellation.Token));
            if (cancellation.IsCancellationRequested || version != renderVersion || IsDisposed) return;
            var bitmap = PreviewBitmap.FromRgb(result.Rgb, result.Width, result.Height);
            Image? previous = preview.Image;
            preview.Image = bitmap;
            previous?.Dispose();
            details.Text = review.Describe(selectedZ, selectedC, selectedT);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!IsDisposed && version == renderVersion)
            {
                StopPlayback();
                details.Text = error.Message;
                MessageBox.Show(this, error.Message, "TIFF Review", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        finally
        {
            if (ReferenceEquals(renderCancellation, cancellation))
                renderCancellation = null;
            cancellation.Dispose();
        }
    }

    private void StartPlayback()
    {
        if (review.SizeT <= 1) return;
        playing = true;
        play.Text = "Pause";
        playbackClock.Restart();
        ScheduleNextFrame();
    }

    private void StopPlayback()
    {
        playing = false;
        play.Text = "Play";
        playbackTimer.Stop();
        playbackClock.Reset();
    }

    private void ScheduleNextFrame()
    {
        if (!playing) return;
        playbackTimer.Stop();
        double delay = review.PlaybackDelay((int)z.Value - 1, channel.SelectedIndex, (int)time.Value - 1);
        playbackClock.Queue(double.IsFinite(delay) && delay > 0 ? delay : 1);
        playbackTimer.Interval = playbackClock.WaitMilliseconds;
        playbackTimer.Start();
    }

    private async Task AdvancePlaybackAsync()
    {
        playbackTimer.Stop();
        if (!playing) return;
        if (!playbackClock.IsDue)
        {
            playbackTimer.Interval = playbackClock.WaitMilliseconds;
            playbackTimer.Start();
            return;
        }
        advancing = true;
        try { time.Value = time.Value == time.Maximum ? time.Minimum : time.Value + 1; }
        finally { advancing = false; }
        await RenderAsync();
        if (playing) ScheduleNextFrame();
    }
}
