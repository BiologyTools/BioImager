namespace BioImager
{
    partial class SlideImager
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        /// <param name="disposing">true if managed resources should be disposed; otherwise, false.</param>
        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();
            System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(SlideImager));
            xBox = new NumericUpDown();
            label2 = new Label();
            label3 = new Label();
            label4 = new Label();
            yBox = new NumericUpDown();
            label5 = new Label();
            hBox = new NumericUpDown();
            label6 = new Label();
            wBox = new NumericUpDown();
            setToStageBut = new Button();
            setSizeBut = new Button();
            addBut = new Button();
            label1 = new Label();
            focBox = new NumericUpDown();
            objBox = new ComboBox();
            label7 = new Label();
            label8 = new Label();
            listBox = new ListBox();
            statusStrip = new StatusStrip();
            toolStripStatusLabel = new ToolStripStatusLabel();
            toolStripProgressBar = new ToolStripProgressBar();
            startBut = new Button();
            resumeBut = new Button();
            stopAndSaveBut = new Button();
            cancelBut = new Button();
            reviewBut = new Button();
            revealScanBut = new Button();
            chooseOutputBut = new Button();
            destinationBox = new TextBox();
            exposureLabel = new Label();
            exposureInput = new CameraExposureInput();
            storageLabel = new Label();
            saveFileDialog = new SaveFileDialog();
            pyramidBox = new CheckBox();
            focBut = new Button();
            remBut = new Button();
            lastSavedScanLabel = new Label();
            lastSavedScanPath = new TextBox();
            exposureFeedback = new CameraExposureFeedback();
            ((System.ComponentModel.ISupportInitialize)xBox).BeginInit();
            ((System.ComponentModel.ISupportInitialize)yBox).BeginInit();
            ((System.ComponentModel.ISupportInitialize)hBox).BeginInit();
            ((System.ComponentModel.ISupportInitialize)wBox).BeginInit();
            ((System.ComponentModel.ISupportInitialize)focBox).BeginInit();
            statusStrip.SuspendLayout();
            SuspendLayout();
            // 
            // xBox
            // 
            xBox.BackColor = Color.FromArgb(49, 91, 138);
            xBox.DecimalPlaces = 3;
            xBox.ForeColor = SystemColors.Window;
            xBox.Location = new Point(42, 31);
            xBox.Maximum = new decimal(new int[] { 100000000, 0, 0, 0 });
            xBox.Minimum = new decimal(new int[] { 1000000000, 0, 0, int.MinValue });
            xBox.Name = "xBox";
            xBox.Size = new Size(120, 23);
            xBox.TabIndex = 2;
            // 
            // label2
            // 
            label2.AutoSize = true;
            label2.Location = new Point(21, 33);
            label2.Name = "label2";
            label2.Size = new Size(14, 15);
            label2.TabIndex = 3;
            label2.Text = "X";
            // 
            // label3
            // 
            label3.AutoSize = true;
            label3.Location = new Point(12, 9);
            label3.Name = "label3";
            label3.Size = new Size(209, 15);
            label3.TabIndex = 4;
            label3.Text = "Scan region (µm)";
            // 
            // label4
            // 
            label4.AutoSize = true;
            label4.Location = new Point(166, 33);
            label4.Name = "label4";
            label4.Size = new Size(14, 15);
            label4.TabIndex = 6;
            label4.Text = "Y";
            // 
            // yBox
            // 
            yBox.BackColor = Color.FromArgb(49, 91, 138);
            yBox.DecimalPlaces = 3;
            yBox.ForeColor = SystemColors.Window;
            yBox.Location = new Point(187, 31);
            yBox.Maximum = new decimal(new int[] { 100000000, 0, 0, 0 });
            yBox.Minimum = new decimal(new int[] { 1000000000, 0, 0, int.MinValue });
            yBox.Name = "yBox";
            yBox.Size = new Size(120, 23);
            yBox.TabIndex = 5;
            // 
            // label5
            // 
            label5.AutoSize = true;
            label5.Location = new Point(457, 33);
            label5.Name = "label5";
            label5.Size = new Size(16, 15);
            label5.TabIndex = 10;
            label5.Text = "H";
            // 
            // hBox
            // 
            hBox.BackColor = Color.FromArgb(49, 91, 138);
            hBox.DecimalPlaces = 3;
            hBox.ForeColor = SystemColors.Window;
            hBox.Location = new Point(478, 31);
            hBox.Maximum = new decimal(new int[] { 100000000, 0, 0, 0 });
            hBox.Name = "hBox";
            hBox.Size = new Size(120, 23);
            hBox.TabIndex = 9;
            // 
            // label6
            // 
            label6.AutoSize = true;
            label6.Location = new Point(312, 33);
            label6.Name = "label6";
            label6.Size = new Size(18, 15);
            label6.TabIndex = 8;
            label6.Text = "W";
            // 
            // wBox
            // 
            wBox.BackColor = Color.FromArgb(49, 91, 138);
            wBox.DecimalPlaces = 3;
            wBox.ForeColor = SystemColors.Window;
            wBox.Location = new Point(333, 31);
            wBox.Maximum = new decimal(new int[] { 100000000, 0, 0, 0 });
            wBox.Name = "wBox";
            wBox.Size = new Size(120, 23);
            wBox.TabIndex = 7;
            // 
            // setToStageBut
            // 
            setToStageBut.ForeColor = Color.Black;
            setToStageBut.Location = new Point(42, 60);
            setToStageBut.Name = "setToStageBut";
            setToStageBut.Size = new Size(265, 23);
            setToStageBut.TabIndex = 11;
            setToStageBut.Text = "Use stage position as first corner";
            setToStageBut.UseVisualStyleBackColor = true;
            setToStageBut.Click += setToStageBut_Click;
            // 
            // setSizeBut
            // 
            setSizeBut.ForeColor = Color.Black;
            setSizeBut.Location = new Point(333, 60);
            setSizeBut.Name = "setSizeBut";
            setSizeBut.Size = new Size(265, 23);
            setSizeBut.TabIndex = 12;
            setSizeBut.Text = "Use stage position as opposite corner";
            setSizeBut.UseVisualStyleBackColor = true;
            setSizeBut.Click += setSizeBut_Click;
            // 
            // addBut
            // 
            addBut.ForeColor = Color.Black;
            addBut.Location = new Point(523, 114);
            addBut.Name = "addBut";
            addBut.Size = new Size(75, 23);
            addBut.TabIndex = 13;
            addBut.Text = "Add Scan";
            addBut.UseVisualStyleBackColor = true;
            addBut.Click += addBut_Click;
            // 
            // label1
            // 
            label1.AutoSize = true;
            label1.Location = new Point(353, 118);
            label1.Name = "label1";
            label1.Size = new Size(65, 15);
            label1.TabIndex = 15;
            label1.Text = "Focus (µm)";
            // 
            // focBox
            // 
            focBox.AccessibleName = "Focus (µm)";
            focBox.BackColor = Color.FromArgb(49, 91, 138);
            focBox.DecimalPlaces = 3;
            focBox.ForeColor = SystemColors.Window;
            focBox.Location = new Point(424, 114);
            focBox.Maximum = new decimal(new int[] { 100000000, 0, 0, 0 });
            focBox.Minimum = new decimal(new int[] { 1000000000, 0, 0, int.MinValue });
            focBox.Name = "focBox";
            focBox.Size = new Size(93, 23);
            focBox.TabIndex = 14;
            focBox.ValueChanged += focBox_ValueChanged;
            // 
            // objBox
            // 
            objBox.BackColor = Color.FromArgb(49, 91, 138);
            objBox.DropDownStyle = ComboBoxStyle.DropDownList;
            objBox.FormattingEnabled = true;
            objBox.Location = new Point(255, 115);
            objBox.Name = "objBox";
            objBox.Size = new Size(92, 23);
            objBox.TabIndex = 16;
            objBox.SelectedIndexChanged += objBox_SelectedIndexChanged;
            // 
            // label7
            // 
            label7.AutoSize = true;
            label7.Location = new Point(192, 118);
            label7.Name = "label7";
            label7.Size = new Size(57, 15);
            label7.TabIndex = 17;
            label7.Text = "Objective";
            // 
            // label8
            // 
            label8.AutoSize = true;
            label8.Location = new Point(12, 92);
            label8.Name = "label8";
            label8.Size = new Size(407, 15);
            label8.TabIndex = 18;
            label8.Text = "Each objective and focus entry saves a separate scan.";
            // 
            // listBox
            // 
            listBox.BackColor = Color.FromArgb(49, 91, 138);
            listBox.ForeColor = Color.White;
            listBox.FormattingEnabled = true;
            listBox.ItemHeight = 15;
            listBox.Location = new Point(12, 142);
            listBox.Name = "listBox";
            listBox.Size = new Size(586, 94);
            listBox.TabIndex = 19;
            listBox.SelectedIndexChanged += listBox_SelectedIndexChanged;
            // 
            // statusStrip
            // 
            statusStrip.Items.AddRange(new ToolStripItem[] { toolStripStatusLabel, toolStripProgressBar });
            statusStrip.Location = new Point(0, 449);
            statusStrip.Name = "statusStrip";
            statusStrip.Size = new Size(609, 22);
            statusStrip.TabIndex = 20;
            statusStrip.Text = "statusStrip1";
            // 
            // toolStripStatusLabel
            // 
            toolStripStatusLabel.Name = "toolStripStatusLabel";
            toolStripStatusLabel.Size = new Size(71, 17);
            toolStripStatusLabel.Text = "Ready";
            // 
            // toolStripProgressBar
            // 
            toolStripProgressBar.Name = "toolStripProgressBar";
            toolStripProgressBar.Size = new Size(100, 16);
            // 
            // startBut
            // 
            startBut.Enabled = false;
            startBut.ForeColor = Color.Black;
            startBut.Location = new Point(523, 366);
            startBut.Name = "startBut";
            startBut.Size = new Size(75, 23);
            startBut.TabIndex = 35;
            startBut.Text = "Start";
            startBut.UseVisualStyleBackColor = true;
            startBut.Click += startBut_Click;
            //
            // stopAndSaveBut
            //
            stopAndSaveBut.Enabled = false;
            stopAndSaveBut.ForeColor = Color.Black;
            stopAndSaveBut.Location = new Point(338, 366);
            stopAndSaveBut.Name = "stopAndSaveBut";
            stopAndSaveBut.Size = new Size(104, 23);
            stopAndSaveBut.TabIndex = 33;
            stopAndSaveBut.Text = "Stop and save";
            stopAndSaveBut.UseVisualStyleBackColor = true;
            stopAndSaveBut.Click += stopAndSaveBut_Click;
            //
            // cancelBut
            //
            cancelBut.Enabled = false;
            cancelBut.ForeColor = Color.Black;
            cancelBut.Location = new Point(448, 366);
            cancelBut.Name = "cancelBut";
            cancelBut.Size = new Size(69, 23);
            cancelBut.TabIndex = 34;
            cancelBut.Text = "Cancel";
            cancelBut.UseVisualStyleBackColor = true;
            cancelBut.Click += cancelBut_Click;
            //
            // reviewBut
            //
            reviewBut.Enabled = false;
            reviewBut.ForeColor = Color.Black;
            reviewBut.Location = new Point(12, 366);
            reviewBut.Name = "reviewBut";
            reviewBut.Size = new Size(126, 23);
            reviewBut.TabIndex = 30;
            reviewBut.Text = "Review last scan";
            reviewBut.UseVisualStyleBackColor = true;
            reviewBut.Click += reviewBut_Click;
            //
            // revealScanBut
            //
            revealScanBut.AccessibleName = "Show last scan in File Explorer";
            revealScanBut.Enabled = false;
            revealScanBut.ForeColor = Color.Black;
            revealScanBut.Location = new Point(144, 366);
            revealScanBut.Name = "revealScanBut";
            revealScanBut.Size = new Size(94, 23);
            revealScanBut.TabIndex = 31;
            revealScanBut.Text = "File Explorer";
            revealScanBut.UseVisualStyleBackColor = true;
            revealScanBut.Click += revealScanBut_Click;
            //
            // resumeBut
            //
            resumeBut.ForeColor = Color.Black;
            resumeBut.Location = new Point(244, 366);
            resumeBut.Name = "resumeBut";
            resumeBut.Size = new Size(88, 23);
            resumeBut.TabIndex = 32;
            resumeBut.Text = "Resume scan…";
            resumeBut.UseVisualStyleBackColor = true;
            //
            // chooseOutputBut
            //
            chooseOutputBut.ForeColor = Color.Black;
            chooseOutputBut.Location = new Point(12, 246);
            chooseOutputBut.Name = "chooseOutputBut";
            chooseOutputBut.Size = new Size(126, 23);
            chooseOutputBut.TabIndex = 27;
            chooseOutputBut.Text = "Choose output…";
            chooseOutputBut.UseVisualStyleBackColor = true;
            chooseOutputBut.Click += chooseOutputBut_Click;
            //
            // destinationBox
            //
            destinationBox.AccessibleName = "Slide scan output path";
            destinationBox.Location = new Point(144, 246);
            destinationBox.Name = "destinationBox";
            destinationBox.ReadOnly = true;
            destinationBox.Size = new Size(454, 23);
            destinationBox.TabIndex = 28;
            // 
            // exposureLabel
            // 
            exposureLabel.AutoSize = true;
            exposureLabel.Location = new Point(12, 279);
            exposureLabel.Name = "exposureLabel";
            exposureLabel.Text = "Exposure (ms)";
            // 
            // exposureInput
            // 
            exposureInput.Location = new Point(141, 272);
            exposureInput.Name = "exposureInput";
            exposureInput.TabIndex = 29;
            //
            // storageLabel
            //
            storageLabel.Location = new Point(12, 309);
            storageLabel.Name = "storageLabel";
            storageLabel.Size = new Size(586, 50);
            storageLabel.Text = "Choose an output path to estimate storage.";
            // 
            // saveFileDialog
            // 
            saveFileDialog.AddExtension = false;
            saveFileDialog.Filter = "OME-TIFF (*.ome.tif)|*.ome.tif|OME-Zarr (*.ome.zarr)|*.ome.zarr";
            saveFileDialog.OverwritePrompt = false;
            saveFileDialog.SupportMultiDottedExtensions = true;
            saveFileDialog.Title = "Save slide scan";
            // 
            // pyramidBox
            // 
            pyramidBox.AutoSize = true;
            pyramidBox.Checked = true;
            pyramidBox.Location = new Point(12, 117);
            pyramidBox.Name = "pyramidBox";
            pyramidBox.Size = new Size(103, 19);
            pyramidBox.TabIndex = 22;
            pyramidBox.Text = "Build pyramid";
            pyramidBox.UseVisualStyleBackColor = true;
            // 
            // focBut
            // 
            focBut.ForeColor = Color.Black;
            focBut.Location = new Point(429, 88);
            focBut.Name = "focBut";
            focBut.Size = new Size(75, 23);
            focBut.TabIndex = 24;
            focBut.Text = "Set Focus";
            focBut.UseVisualStyleBackColor = true;
            focBut.Click += focBut_Click;
            // 
            // remBut
            // 
            remBut.ForeColor = Color.Black;
            remBut.Location = new Point(510, 88);
            remBut.Name = "remBut";
            remBut.Size = new Size(88, 23);
            remBut.TabIndex = 21;
            remBut.Text = "Remove Scan";
            remBut.UseVisualStyleBackColor = true;
            remBut.Click += remBut_Click;
            // 
            // lastSavedScanLabel
            // 
            lastSavedScanLabel.AutoSize = true;
            lastSavedScanLabel.Location = new Point(12, 402);
            lastSavedScanLabel.Name = "lastSavedScanLabel";
            lastSavedScanLabel.Text = "Last saved scan";
            // 
            // lastSavedScanPath
            // 
            lastSavedScanPath.AccessibleName = "Last saved scan path";
            lastSavedScanPath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lastSavedScanPath.Location = new Point(144, 399);
            lastSavedScanPath.Name = "lastSavedScanPath";
            lastSavedScanPath.ReadOnly = true;
            lastSavedScanPath.Size = new Size(454, 23);
            lastSavedScanPath.TabIndex = 36;
            // 
            // exposureFeedback
            // 
            exposureFeedback.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            exposureFeedback.Location = new Point(12, 426);
            exposureFeedback.Name = "exposureFeedback";
            exposureFeedback.Size = new Size(586, 19);
            // 
            // SlideImager
            // 
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            BackColor = Color.FromArgb(95, 122, 156);
            ClientSize = new Size(609, 471);
            Controls.Add(chooseOutputBut);
            Controls.Add(destinationBox);
            Controls.Add(exposureLabel);
            Controls.Add(exposureInput);
            Controls.Add(storageLabel);
            Controls.Add(remBut);
            Controls.Add(focBut);
            Controls.Add(pyramidBox);
            Controls.Add(stopAndSaveBut);
            Controls.Add(cancelBut);
            Controls.Add(reviewBut);
            Controls.Add(revealScanBut);
            Controls.Add(resumeBut);
            Controls.Add(startBut);
            Controls.Add(lastSavedScanLabel);
            Controls.Add(lastSavedScanPath);
            Controls.Add(exposureFeedback);
            Controls.Add(statusStrip);
            Controls.Add(listBox);
            Controls.Add(label8);
            Controls.Add(label7);
            Controls.Add(objBox);
            Controls.Add(label1);
            Controls.Add(focBox);
            Controls.Add(addBut);
            Controls.Add(setSizeBut);
            Controls.Add(setToStageBut);
            Controls.Add(label5);
            Controls.Add(hBox);
            Controls.Add(label6);
            Controls.Add(wBox);
            Controls.Add(label4);
            Controls.Add(yBox);
            Controls.Add(label3);
            Controls.Add(label2);
            Controls.Add(xBox);
            ForeColor = Color.White;
            Icon = (Icon)resources.GetObject("$this.Icon");
            Name = "SlideImager";
            Text = "Slide Imager";
            FormClosing += SlideImager_FormClosing;
            ((System.ComponentModel.ISupportInitialize)xBox).EndInit();
            ((System.ComponentModel.ISupportInitialize)yBox).EndInit();
            ((System.ComponentModel.ISupportInitialize)hBox).EndInit();
            ((System.ComponentModel.ISupportInitialize)wBox).EndInit();
            ((System.ComponentModel.ISupportInitialize)focBox).EndInit();
            statusStrip.ResumeLayout(false);
            statusStrip.PerformLayout();
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion
        private NumericUpDown xBox;
        private Label label2;
        private Label label3;
        private Label label4;
        private NumericUpDown yBox;
        private Label label5;
        private NumericUpDown hBox;
        private Label label6;
        private NumericUpDown wBox;
        private Button setToStageBut;
        private Button setSizeBut;
        private Button addBut;
        private Label label1;
        private NumericUpDown focBox;
        private ComboBox objBox;
        private Label label7;
        private Label label8;
        private ListBox listBox;
        private StatusStrip statusStrip;
        private ToolStripStatusLabel toolStripStatusLabel;
        private ToolStripProgressBar toolStripProgressBar;
        private Button startBut;
        private Button stopAndSaveBut;
        private Button cancelBut;
        private Button reviewBut;
        private Button revealScanBut;
        private Button resumeBut;
        private Button chooseOutputBut;
        private TextBox destinationBox;
        private Label storageLabel;
        private SaveFileDialog saveFileDialog;
        private CheckBox pyramidBox;
        private Button focBut;
        private Button remBut;
        private Label lastSavedScanLabel;
        private TextBox lastSavedScanPath;
        private CameraExposureFeedback exposureFeedback;
        private Label exposureLabel;
        private CameraExposureInput exposureInput;
    }
}
