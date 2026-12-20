namespace BioImager
{
    internal sealed class CameraTimeLapseDialog : CameraSeriesSetupDialog
    {
        private readonly NumericUpDown timepoints;
        private readonly NumericUpDown interval;
        private readonly CheckBox zStack = new()
        {
            AutoSize = true,
            Text = "Use current Z-stack settings at each time point"
        };
        private readonly (double UpperLimit, double LowerLimit, double Step) bounds;

        internal int Timepoints => (int)timepoints.Value;
        internal TimeSpan Interval => TimeSpan.FromTicks((long)(interval.Value * TimeSpan.TicksPerSecond));
        internal bool UseZStack => zStack.Checked;

        protected override int FrameCount => UseZStack
            ? checked(Timepoints * Microscope.GetStackPlaneCount(bounds.UpperLimit, bounds.LowerLimit, bounds.Step))
            : Timepoints;
        protected override string ScheduleSummary => $"Planned first to last time point   {FormatPlannedSpan()}";
        protected override string? FocusSummary => UseZStack ? FormatFocusBounds(bounds) : null;

        internal CameraTimeLapseDialog(string destination, string prefix, bool zarr, bool pyramidal,
            (double UpperLimit, double LowerLimit, double Step) bounds)
            : base("Time-Lapse Acquisition", destination, prefix, zarr, pyramidal, "frames")
        {
            this.bounds = bounds;
            timepoints = AddNumber("Time points", 10, 2, int.MaxValue);
            interval = AddNumber("Interval (seconds)", 5, 0.001m,
                TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerSecond, decimals: 3, step: 0.1m);
            AddAcquisitionSettings();
            AddFullWidth(zStack);
            timepoints.ValueChanged += (_, _) => RefreshEstimate();
            interval.ValueChanged += (_, _) => RefreshEstimate();
            zStack.CheckedChanged += (_, _) => RefreshEstimate();
            AddStorageEstimate();
        }

        private string FormatPlannedSpan()
        {
            decimal ticks = (decimal)Interval.Ticks * (Timepoints - 1);
            long ticksWithinDay = (long)(ticks % TimeSpan.TicksPerDay);
            decimal days = (ticks - ticksWithinDay) / TimeSpan.TicksPerDay;
            var time = TimeSpan.FromTicks(ticksWithinDay);
            string clock = time.ToString(time.Milliseconds == 0 ? @"hh\:mm\:ss" : @"hh\:mm\:ss\.fff");
            return days == 0 ? clock : $"{days:N0} d {clock}";
        }
    }
}
