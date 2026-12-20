namespace BioImager
{
    internal sealed class CameraZStackDialog : CameraSeriesSetupDialog
    {
        protected override int FrameCount { get; }
        protected override string FocusSummary { get; }

        internal CameraZStackDialog(string destination, string prefix, bool zarr, bool pyramidal, int slices,
            (double UpperLimit, double LowerLimit, double Step) bounds)
            : base("Z-stack Acquisition", destination, prefix, zarr, pyramidal, "slices")
        {
            FrameCount = slices;
            FocusSummary = FormatFocusBounds(bounds);
            AddAcquisitionSettings();
            AddStorageEstimate();
        }
    }
}
