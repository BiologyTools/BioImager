using mmcorej;

namespace BioImager.Desktop;

internal readonly record struct FocusStackPlan
{
    internal double Start { get; }
    internal double End { get; }
    internal double Step { get; }
    internal int PlaneCount { get; }

    internal FocusStackPlan(double start, double end, double step)
    {
        if (!double.IsFinite(start) || !double.IsFinite(end) || !double.IsFinite(step) || step <= 0)
            throw new ArgumentException("Enter finite focus limits and a positive Z step.");

        double steps = Math.Abs(end - start) / step;
        if (!double.IsFinite(steps) || steps >= int.MaxValue)
            throw new ArgumentException("The Z step produces too many planes.");

        // Match the Windows stack grid and tolerate rounding near an exact step.
        double nearest = Math.Round(steps);
        double tolerance = 4 * (Math.BitIncrement(steps) - steps);
        double wholeSteps = Math.Abs(steps - nearest) <= tolerance ? nearest : Math.Floor(steps);
        if (wholeSteps >= int.MaxValue)
            throw new ArgumentException("The Z step produces too many planes.");
        if (wholeSteps > 0 && start + Math.CopySign(step, end - start) == start)
            throw new ArgumentException("The Z step is too small to change the start position.");

        Start = start;
        End = end;
        Step = step;
        PlaneCount = 1 + (int)wholeSteps;
    }

    internal double GetPosition(int index) =>
        Math.Clamp(Math.FusedMultiplyAdd(index, Math.CopySign(Step, End - Start), Start),
            Math.Min(Start, End), Math.Max(Start, End));
}

internal static class ZStackAcquisition
{
    internal static MicroManagerImage Capture(CMMCore core, MicroManagerStage stage, FocusStackPlan plan,
        double exposure, string path, Action<int>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!stage.HasFocus)
            throw new InvalidOperationException("The configuration does not assign a focus stage.");
        core.setExposure(exposure);
        var series = new CameraSeries(plan.PlaneCount, 1, plan.Step, TimeSpan.Zero);
        return CaptureTiff.SaveSeries(path, series, CapturePlanes(core, stage, plan, cancellationToken),
            core.getPixelSizeUm(), core.getExposure(), progress, cancellationToken);
    }

    private static IEnumerable<CapturedFrame> CapturePlanes(
        CMMCore core, MicroManagerStage stage, FocusStackPlan plan, CancellationToken cancellationToken)
    {
        double initialZ = stage.ReadFocus();
        try
        {
            for (int plane = 0; plane < plan.PlaneCount; plane++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double measuredZ = stage.MoveFocus(plan.GetPosition(plane));
                cancellationToken.ThrowIfCancellationRequested();
                yield return new CapturedFrame(MicroManagerImage.Capture(core), measuredZ, null);
            }
        }
        finally
        {
            try
            {
                stage.MoveFocus(initialZ);
            }
            catch (Exception error)
            {
                throw new InvalidOperationException(
                    $"The focus stage could not return to its starting position ({initialZ:g} µm).", error);
            }
        }
    }
}
