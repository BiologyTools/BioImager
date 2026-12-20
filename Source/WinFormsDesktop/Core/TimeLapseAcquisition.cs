using System.Diagnostics;
using mmcorej;

namespace BioImager.Desktop;

internal static class TimeLapseAcquisition
{
    internal static MicroManagerImage Capture(CMMCore core, int frames, TimeSpan interval, double exposure,
        string path, Action<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(frames, 2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);

        cancellationToken.ThrowIfCancellationRequested();
        core.setExposure(exposure);
        var series = new CameraSeries(1, frames, 0, interval);
        return CaptureTiff.SaveSeries(path, series, CaptureFrames(core, series, cancellationToken),
            core.getPixelSizeUm(), core.getExposure(), progress, cancellationToken);
    }

    private static IEnumerable<CapturedFrame> CaptureFrames(
        CMMCore core, CameraSeries series, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan firstStart = TimeSpan.Zero;
        TimeSpan previousStart = TimeSpan.Zero;
        for (int index = 0; index < series.SizeT; index++)
        {
            if (index > 0)
                WaitForInterval(clock, previousStart, series.TimeInterval, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            previousStart = clock.Elapsed;
            if (index == 0)
                firstStart = previousStart;

            yield return new CapturedFrame(MicroManagerImage.Capture(core), null, previousStart - firstStart);
        }
    }

    private static void WaitForInterval(Stopwatch clock, TimeSpan previousStart, TimeSpan interval,
        CancellationToken cancellationToken)
    {
        // Anchor to the previous exposure start so an overrun never schedules a burst of catch-up frames.
        TimeSpan remaining = interval - (clock.Elapsed - previousStart);
        while (remaining > TimeSpan.Zero)
        {
            int waitMilliseconds = (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, int.MaxValue);
            if (cancellationToken.WaitHandle.WaitOne(waitMilliseconds))
                cancellationToken.ThrowIfCancellationRequested();
            remaining = interval - (clock.Elapsed - previousStart);
        }
    }
}
