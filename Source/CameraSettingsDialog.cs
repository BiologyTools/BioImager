namespace BioImager
{
    internal class CameraSettingsDialog : Form
    {
        private readonly TableLayoutPanel fields = new()
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            GrowStyle = TableLayoutPanelGrowStyle.AddRows,
            Padding = new Padding(12)
        };
        private readonly FlowLayoutPanel buttons = new()
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill,
            WrapContents = false
        };

        internal CameraSettingsDialog(string title, string accept, bool showCancel = true)
        {
            Text = title;
            AutoScaleMode = AutoScaleMode.Font;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            ShowInTaskbar = false;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var start = new Button { AutoSize = true, Text = accept, DialogResult = DialogResult.OK };
            if (showCancel)
            {
                var cancel = new Button { AutoSize = true, Text = "Cancel", DialogResult = DialogResult.Cancel };
                buttons.Controls.Add(cancel);
                CancelButton = cancel;
            }
            else
            {
                CancelButton = start;
            }
            buttons.Controls.Add(start);
            AcceptButton = start;
            Controls.Add(fields);
        }

        internal NumericUpDown AddNumber(string label, decimal value, decimal minimum, decimal maximum,
            int decimals = 0, decimal step = 1)
        {
            var number = new NumericUpDown
            {
                Minimum = minimum,
                Maximum = maximum,
                DecimalPlaces = decimals,
                Increment = step,
                Value = Math.Clamp(value, minimum, maximum),
                Width = 120
            };
            AddRow(label, number);
            return number;
        }

        protected void AddRow(string label, Control control)
        {
            int row = fields.RowCount++;
            fields.Controls.Add(new Label { AutoSize = true, Text = label, Anchor = AnchorStyles.Left }, 0, row);
            fields.Controls.Add(control, 1, row);
        }

        internal void AddFullWidth(Control control)
        {
            fields.Controls.Add(control, 0, fields.RowCount++);
            fields.SetColumnSpan(control, 2);
        }

        internal bool Confirm(IWin32Window owner)
        {
            AddFullWidth(buttons);
            return ShowDialog(owner) == DialogResult.OK;
        }
    }
}
