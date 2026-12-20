namespace BioImager
{
    internal sealed class CameraExposureInput : FlowLayoutPanel
    {
        private readonly NumericUpDown exposure = new()
        {
            Minimum = 0.000001m,
            Maximum = decimal.MaxValue,
            DecimalPlaces = 6,
            Increment = 0.1m,
            Width = 120,
            AccessibleName = "Exposure (ms)",
            Visible = false
        };
        private readonly Label status = new()
        {
            Text = "Reading camera exposure…",
            AccessibleName = "Current camera exposure",
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 5, 3, 5)
        };
        private decimal? initialExposure;

        internal double? RequestedMilliseconds => initialExposure is decimal current && exposure.Value != current
            ? (double)exposure.Value : null;

        internal CameraExposureInput()
        {
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            WrapContents = false;
            Controls.AddRange([exposure, status]);
        }

        internal void ShowReading()
        {
            initialExposure = null;
            exposure.Visible = false;
            status.Text = "Reading camera exposure…";
            status.Visible = true;
        }

        internal void SetCurrentExposure(double? milliseconds)
        {
            if (milliseconds is > 0 and < (double)decimal.MaxValue)
            {
                decimal displayed = Math.Max(exposure.Minimum, Math.Round((decimal)milliseconds.Value, exposure.DecimalPlaces));
                initialExposure = displayed;
                exposure.Value = displayed;
                status.Visible = false;
                exposure.Visible = true;
            }
            else
            {
                initialExposure = null;
                exposure.Visible = false;
                status.Text = "Unavailable";
                status.Visible = true;
            }
        }
    }

    internal sealed class CameraExposureFeedback : Label
    {
        internal CameraExposureFeedback()
        {
            AutoEllipsis = true;
            AccessibleName = "Camera exposure adjustment";
            Visible = false;
        }

        internal static string? DescribeAdjustment(double requested, double applied) =>
            double.IsFinite(applied) && applied > 0 && Math.Abs(applied - requested) >= 0.000001
                ? $"Applied exposure {applied:G12} ms (requested {requested:G12} ms)" : null;

        internal void Report(double requested, double applied) => SetMessage(DescribeAdjustment(requested, applied));

        internal void Clear() => SetMessage(null);

        private void SetMessage(string? message)
        {
            if (IsDisposed || Disposing)
                return;
            if (InvokeRequired)
            {
                Invoke(() => SetMessage(message));
                return;
            }

            Text = message;
            Visible = message != null;
        }
    }
}
