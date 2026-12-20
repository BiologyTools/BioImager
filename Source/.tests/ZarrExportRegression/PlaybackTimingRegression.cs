extern alias BioGTKExport;

using System.Reflection;
using AForge;
using BioLib;
using Exporter = BioGTKExport::BioLib.Zarr;

namespace BioImager.ZarrExportRegression;

internal static class PlaybackTimingRegression
{
    private const BindingFlags Internal = BindingFlags.NonPublic;

    internal static async Task CheckFieldSourceAsync(BioImage image, string expected, bool sourceOnly = false)
    {
        var timing = await ReadTimingAsync(image);
        var describe = timing.GetType().GetMethod("DescribePlaneTiming", BindingFlags.Instance | Internal)!;
        var actual = (string)describe.Invoke(timing, [new ZCT(0, 0, 0)])!;
        if (sourceOnly ? actual != expected : !actual.StartsWith(expected + " · Exposure ", StringComparison.Ordinal))
            throw new InvalidDataException($"{image.SourceFile} had unexpected field provenance in its readout: '{actual}'.");
    }

    internal static async Task CheckAsync(BioImage image, double firstZ, double secondZ, double lastInterval,
        double? elapsedSeconds, double? exposureMilliseconds, double? requestedExposureMilliseconds,
        double? requestedIntervalSeconds, ZCT? unmeasuredPlane = null, (ZCT Plane, double Seconds)? unmeasuredTransition = null)
    {
        var gtk = typeof(Exporter).Assembly;
        object timing = await ReadTimingAsync(image);
        var timingType = timing.GetType();
        var view = gtk.GetType("BioGTK.ImageView", throwOnError: true)!;
        var delay = view.GetMethod("GetTimePlaybackIntervalSeconds", BindingFlags.Static | Internal)!;
        double Delay(object? source, int z, int t, int end) =>
            (double)delay.Invoke(null, [source, new ZCT(z, 1, t), end, 1500])!;

        Check(Delay(timing, 0, 0, 2), firstZ, "first frame on the first Z slice");
        Check(Delay(timing, 1, 0, 2), secondZ, "first frame on the second Z slice");
        Check(Delay(timing, 1, 1, 2), lastInterval, "second frame");
        Check(Delay(timing, 1, 2, 2), lastInterval, "last frame before looping");
        Check(Delay(timing, 1, 1, 1), secondZ, "last frame of a selected range");
        Check(Delay(null, 1, 0, 2), 1.5, "fixed playback speed");
        if (unmeasuredTransition is { } transition)
            Check((double)delay.Invoke(null, [timing, transition.Plane, 2, 1500])!, transition.Seconds,
                "transition without recorded timestamps");

        var describe = timingType.GetMethod("DescribePlaneTiming", BindingFlags.Instance | Internal)!;
        var measured = new List<string>();
        if (elapsedSeconds.HasValue)
            measured.Add($"Elapsed {elapsedSeconds.Value:G6} s");
        if (exposureMilliseconds.HasValue)
            measured.Add($"Exposure {exposureMilliseconds.Value:G6} ms");
        var requested = new List<string>();
        if (requestedExposureMilliseconds is double exposure)
            requested.Add($"Requested exposure {exposure:G6} ms");
        if (requestedIntervalSeconds is double interval)
            requested.Add($"Requested interval {interval:G6} s");
        string actualStatus = (string)describe.Invoke(timing, [new ZCT(1, 1, 1)])!;
        if (actualStatus != string.Join(" · ", measured.Concat(requested)))
            throw new InvalidDataException($"{image.SourceFile} showed unexpected timing for the selected plane: '{actualStatus}'.");
        if (unmeasuredPlane is { } coordinate && (string)describe.Invoke(timing, [coordinate])! != string.Join(" · ", requested))
            throw new InvalidDataException($"{image.SourceFile} showed unexpected timing for a plane without measurements.");

        void Check(double actual, double expected, string message)
        {
            if (Math.Abs(actual - expected) > 1e-8 || !double.IsFinite(actual))
                throw new InvalidDataException($"{image.SourceFile} used {actual} s for {message}, expected {expected} s.");
        }
    }

    internal static async Task<object> ReadTimingAsync(BioImage image)
    {
        var timingType = typeof(Exporter).Assembly.GetType("BioGTK.ImagePlaybackTiming", throwOnError: true)!;
        var pending = (Task)timingType.GetMethod("ReadAsync", BindingFlags.Static | Internal)!.Invoke(null, [image])!;
        await pending;
        return pending.GetType().GetProperty("Result")!.GetValue(pending)
            ?? throw new InvalidDataException($"No acquisition readout metadata was found in {image.SourceFile}.");
    }
}
