using System.Drawing;
using System.Windows.Forms;

namespace BioImager.Desktop;

internal abstract class SeriesDialog : Form
{
    private readonly TableLayoutPanel fields = new()
    {
        Dock = DockStyle.Fill,
        AutoSize = true,
        ColumnCount = 2,
        Padding = new Padding(12)
    };

    protected SeriesDialog(string title)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Bottom,
            AutoSize = true,
            Padding = new Padding(12, 0, 12, 12)
        };
        var accept = new Button { Text = "Start", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
        buttons.Controls.Add(accept);
        buttons.Controls.Add(cancel);
        AcceptButton = accept;
        CancelButton = cancel;
        Controls.Add(fields);
        Controls.Add(buttons);
    }

    protected NumericUpDown AddNumber(string label, decimal value, decimal minimum, decimal maximum,
        int places, decimal increment)
    {
        var input = new NumericUpDown
        {
            Minimum = minimum,
            Maximum = maximum,
            DecimalPlaces = places,
            Increment = increment,
            Value = Math.Clamp(value, minimum, maximum),
            Width = 150
        };
        int row = fields.RowCount++;
        fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        fields.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(0, 8, 12, 8)
        }, 0, row);
        fields.Controls.Add(input, 1, row);
        return input;
    }
}

internal sealed class StackSettingsDialog : SeriesDialog
{
    private readonly NumericUpDown start;
    private readonly NumericUpDown end;
    private readonly NumericUpDown step;

    internal double StartZ => (double)start.Value;
    internal double EndZ => (double)end.Value;
    internal double StepZ => (double)step.Value;

    internal StackSettingsDialog(double currentZ) : base("Capture Z stack")
    {
        decimal current = (decimal)Math.Clamp(currentZ, -1_000_000, 1_000_000);
        start = AddNumber("Start Z (µm)", current, -1_000_000, 1_000_000, 3, 0.1m);
        end = AddNumber("End Z (µm)", Math.Min(current + 10, 1_000_000), -1_000_000, 1_000_000, 3, 0.1m);
        step = AddNumber("Step (µm)", 1, 0.001m, 1_000_000, 3, 0.1m);
    }
}

internal sealed class TimeLapseSettingsDialog : SeriesDialog
{
    private readonly NumericUpDown frames;
    private readonly NumericUpDown interval;

    internal int Frames => (int)frames.Value;
    internal TimeSpan Interval => TimeSpan.FromSeconds((double)interval.Value);

    internal TimeLapseSettingsDialog() : base("Capture time lapse")
    {
        frames = AddNumber("Frames", 10, 2, 100_000, 0, 1);
        interval = AddNumber("Interval (seconds)", 1, 0.001m, 86_400, 3, 0.1m);
    }
}
