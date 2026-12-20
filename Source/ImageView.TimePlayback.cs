using System.Diagnostics;

namespace BioImager
{
    public partial class ImageView
    {
        private readonly ToolStripMenuItem recordedTime = new("Use recorded timing")
        {
            CheckOnClick = true,
            Checked = true,
            ToolTipText = "Use saved frame times when available. Play Speed sets a fixed interval."
        };
        private readonly CameraPlaybackClock recordedTimeClock = new();
        private BioLib.BioImage? timePlaybackImage;
        private CameraSeriesPreview? timePlaybackSeries;
        private string? timingPath;
        private Task<CameraSeriesPreview?>? timingLoad;
        private int timePlaybackRequest;
        private int fixedTimeInterval = 1000 / 60;
        private bool advancingTimePlayback;

        private void InitializeTimePlayback()
        {
            SetFixedTimeInterval(fixedTimeInterval);
            timePlayMenuStrip.Items.Insert(2, recordedTime);
            recordedTime.Click += (_, _) =>
            {
                if (!playTimeToolStripMenu.Checked)
                    return;
                StopTimePlayback();
                StartTimePlayback();
            };
        }

        private async void StartTimePlayback()
        {
            if (SelectedImage is not { } image || tBar.Maximum <= tBar.Minimum)
                return;
            if (tBar.Value == tBar.Maximum && !loopT)
                tBar.Value = tBar.Minimum;
            timePlaybackImage = image;
            int request = ++timePlaybackRequest;
            playTimeToolStripMenu.Checked = true;
            stopTimeToolStripMenu.Checked = false;
            if (recordedTime.Checked)
            {
                string path = image.SourceFile;
                if (timingLoad == null || !string.Equals(path, timingPath, StringComparison.OrdinalIgnoreCase))
                {
                    timingPath = path;
                    timingLoad = ReadTimePlaybackSeriesAsync(path);
                }
                var series = await timingLoad;
                if (IsDisposed || request != timePlaybackRequest)
                    return;
                if (App.viewer != this || !ReferenceEquals(image, SelectedImage))
                {
                    StopTimePlayback();
                    return;
                }
                if (series?.SizeT == image.SizeT)
                    timePlaybackSeries = series;
            }

            if (timePlaybackSeries == null)
            {
                double milliseconds = recordedTime.Checked && image.frameInterval is > 0 and < double.PositiveInfinity
                    ? image.frameInterval * 1000 : fixedTimeInterval;
                timelineTimer.Interval = (int)Math.Clamp(Math.Round(milliseconds), 1, int.MaxValue);
                timelineTimer.Start();
            }
            else
            {
                RestartRecordedTime();
            }
        }

        private static async Task<CameraSeriesPreview?> ReadTimePlaybackSeriesAsync(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            bool localZarr = Directory.Exists(path);
            bool localTiff = (path.EndsWith(".tif", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".tiff", StringComparison.OrdinalIgnoreCase)) && File.Exists(path);
            if (!localZarr && !localTiff)
                return null;
            try
            {
                var series = await CameraSeriesPreview.OpenAsync(path).ConfigureAwait(false);
                return series.HasTiming ? series : null;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Could not read playback times for {path}: {ex.Message}");
                return null;
            }
        }

        private void StopTimePlayback()
        {
            timelineTimer.Stop();
            playTimeToolStripMenu.Checked = false;
            stopTimeToolStripMenu.Checked = true;
            timePlaybackRequest++;
            recordedTimeClock.Reset();
            timePlaybackSeries = null;
            timePlaybackImage = null;
        }

        private void SetFixedTimeInterval(int milliseconds, bool useFixedPlayback = false)
        {
            fixedTimeInterval = Math.Max(1, milliseconds);
            if (useFixedPlayback && recordedTime.Checked)
            {
                recordedTime.Checked = false;
                if (playTimeToolStripMenu.Checked)
                {
                    StopTimePlayback();
                    StartTimePlayback();
                }
            }
            if (timePlaybackSeries == null)
                timelineTimer.Interval = fixedTimeInterval;
        }

        private void RestartRecordedTime()
        {
            if (timePlaybackSeries == null || advancingTimePlayback)
                return;
            recordedTimeClock.Restart();
            QueueRecordedTime();
        }

        private void QueueRecordedTime()
        {
            var series = timePlaybackSeries!;
            var coordinate = GetCoordinate();
            int z = Math.Clamp(coordinate.Z, 0, series.SizeZ - 1);
            int c = Math.Clamp(coordinate.C, 0, series.Channels.Count - 1);
            int t = Math.Clamp(tBar.Value, 0, series.SizeT - 2);
            recordedTimeClock.Queue(series.GetPlaybackDelay(z, c, t, 1, fixedTimeInterval / 1000.0));
            ScheduleRecordedTime();
        }

        private void ScheduleRecordedTime()
        {
            timelineTimer.Interval = recordedTimeClock.WaitMilliseconds;
            timelineTimer.Start();
        }

        private void AdvanceTimePlayback()
        {
            if (!playTimeToolStripMenu.Checked)
                return;
            if (App.viewer != this || !ReferenceEquals(timePlaybackImage, SelectedImage) || tBar.Maximum <= tBar.Minimum)
            {
                StopTimePlayback();
                return;
            }
            if (timePlaybackSeries != null)
            {
                timelineTimer.Stop();
                if (!recordedTimeClock.IsDue)
                {
                    ScheduleRecordedTime();
                    return;
                }
            }
            if (tBar.Value == tBar.Maximum && !loopT)
            {
                StopTimePlayback();
                return;
            }
            advancingTimePlayback = true;
            try
            {
                tBar.Value = tBar.Value < tBar.Maximum ? tBar.Value + 1 : tBar.Minimum;
            }
            finally
            {
                advancingTimePlayback = false;
            }
            if (tBar.Value == tBar.Maximum && !loopT)
                StopTimePlayback();
            else if (timePlaybackSeries != null)
                QueueRecordedTime();
        }
    }
}
