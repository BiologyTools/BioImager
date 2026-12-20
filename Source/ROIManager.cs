using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using AForge;
using BioLib;
using Color = AForge.Color;
namespace BioImager
{
    public partial class ROIManager : Form
    {
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (msg.Msg == 0x0100 && ActiveControl is not TextBoxBase && ActiveControl is not ComboBox &&
                App.tabsView?.HandleHistoryShortcut(keyData) == true)
                return true;
            return base.ProcessCmdKey(ref msg, keyData);
        }
        public ROIManager()
        {
            InitializeComponent();
            foreach (ROI.Type item in Enum.GetValues(typeof(ROI.Type)))
            {
                typeBox.Items.Add(item);
            }
            // Treat a typing or spinner session as one edit.
            foreach (Control control in new Control[] { xBox, yBox, wBox, hBox, zBox, cBox, tBox,
                rBox, gBox, bBox, strokeWBox, pointXBox, pointYBox, typeBox, idBox, textBox })
            {
                control.Enter += (_, _) =>
                {
                    roiFieldEdit?.Dispose();
                    roiFieldEdit = BeginRoiEdit("edit ROI properties");
                };
                control.Leave += (_, _) => FinishRoiFieldEdit();
            }
        }
        public ROI anno = new ROI();
        private bool updatingSelection;
        private IDisposable? roiFieldEdit;
        private void FinishRoiFieldEdit()
        {
            roiFieldEdit?.Dispose();
            roiFieldEdit = null;
        }
        private IDisposable BeginRoiEdit(string name)
        {
            App.tools?.FinishAnnotationGesture();
            return AnnotationHistory.Begin(Images.images.FirstOrDefault(image => image.Annotations.Contains(anno))
                ?? ImageView.SelectedImage, name);
        }
        public void UpdateAnnotationList()
        {
            if (ImageView.SelectedImage == null)
                return;
            roiView.Items.Clear();
            foreach (ROI an in ImageView.SelectedImage.Annotations)
            {
                ListViewItem it = new ListViewItem();
                it.Tag = an;
                it.Text = an.ToString();
                roiView.Items.Add(it);
            }
        }
        public void UpdateOverlay()
        {
            if(App.viewer != null)
                App.viewer.UpdateOverlay();
        }
        public void updateROI(int index, ROI an)
        {
            if (ImageView.SelectedImage == null)
                return;
            using var edit = BeginRoiEdit("update ROI");
            ImageView.SelectedImage.Annotations[index] = an;
            UpdateOverlay();
        }
        private void xBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI position");
            anno.BoundingBox = new RectangleD((double)xBox.Value, anno.BoundingBox.Y, anno.BoundingBox.W, anno.BoundingBox.H);
            if (anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
                anno.Validate();
           
            UpdateOverlay();
        }
        private void yBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI position");
            anno.BoundingBox = new RectangleD(anno.BoundingBox.X, (double)yBox.Value, anno.BoundingBox.W, anno.BoundingBox.H);
            if (anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
                anno.Validate();
            UpdateOverlay();
        }
        private void wBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI size");
            if(anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
            {
                anno.BoundingBox = new RectangleD(anno.BoundingBox.X, anno.BoundingBox.Y,(double)wBox.Value, anno.BoundingBox.H);
                anno.Validate();
            }
            UpdateOverlay();
        }
        private void hBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI size");
            anno.BoundingBox = new RectangleD(anno.BoundingBox.X, anno.BoundingBox.Y, anno.BoundingBox.W, (double)hBox.Value);
            if (anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
                anno.Validate();
            UpdateOverlay();
        }
        private void sBox_ValueChanged(object sender, EventArgs e)
        {
            if (roiView.SelectedItems.Count == 0)
                return;
            //anno.serie = (int)sBox.Value;
            UpdateOverlay();
        }

        private void zBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI coordinate");
            anno.coord.Z = (int)zBox.Value;
            UpdateOverlay();
        }
        private void cBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI coordinate");
            anno.coord.C = (int)cBox.Value;
            UpdateOverlay();
        }
        private void tBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI coordinate");
            anno.coord.T = (int)tBox.Value;
            UpdateOverlay();
        }
        private void rBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI color");
            anno.strokeColor = Color.FromArgb((byte)rBox.Value, anno.strokeColor.G, anno.strokeColor.B);
            UpdateOverlay();
        }
        private void gBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI color");
            anno.strokeColor = Color.FromArgb(anno.strokeColor.R, (byte)gBox.Value, anno.strokeColor.B);
            UpdateOverlay();
        }
        private void bBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI color");
            anno.strokeColor = Color.FromArgb(anno.strokeColor.R, anno.strokeColor.G, (byte)bBox.Value);
            UpdateOverlay();
        }
        private void typeBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI type");
            anno.type = (ROI.Type)typeBox.SelectedItem;
            UpdateOverlay();
        }
        private void textBox_TextChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI text");
            anno.Text = textBox.Text;
            UpdateOverlay();
        }
        private void idBox_TextChanged(object sender, EventArgs e)
        {
            if (updatingSelection || roiView.SelectedItems.Count == 0)
                return;
            using var edit = BeginRoiEdit("edit ROI ID");
            anno.id = idBox.Text;
            UpdateOverlay();
        }
        private void ROIManager_Activated(object sender, EventArgs e)
        {
            if (ImageView.SelectedImage == null)
                return;
            string n = System.IO.Path.GetFileName(ImageView.SelectedImage.ID);
            if (imageNameLabel.Text != n)
                imageNameLabel.Text = n;
            UpdateAnnotationList();
        }
        
        private void roiView_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (roiView.SelectedItems.Count == 0)
                return;
            updatingSelection = true;
            try
            {
            ListViewItem it = roiView.SelectedItems[0];
            anno = (ROI)it.Tag;
            if(App.viewer!=null)
            App.viewer.SetCoordinate(anno.coord.Z, anno.coord.C, anno.coord.T);
            if(anno.type == ROI.Type.Line || anno.type == ROI.Type.Polygon ||
               anno.type == ROI.Type.Polyline)
            {
                xBox.Enabled = false;
                yBox.Enabled = false;
                wBox.Enabled = false;
                hBox.Enabled = false;
            }
            else
            {
                xBox.Enabled = true;
                yBox.Enabled = true;
                wBox.Enabled = true;
                hBox.Enabled = true;
            }
            if(anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
            {
                pointIndexBox.Enabled = false;
                pointXBox.Enabled = false;
                pointYBox.Enabled = false;
            }
            else
            {
                pointIndexBox.Enabled = true;
                pointXBox.Enabled = true;
                pointYBox.Enabled = true;
            }
            xBox.Value = (decimal)anno.X;
            yBox.Value = (decimal)anno.Y;
            wBox.Value = (decimal)anno.W;
            hBox.Value = (decimal)anno.H;
            zBox.Value = anno.coord.Z;
            cBox.Value = anno.coord.C;
            tBox.Value = anno.coord.T;
            rBox.Value = anno.strokeColor.R;
            gBox.Value = anno.strokeColor.G;
            bBox.Value = anno.strokeColor.B;
            strokeWBox.Value = (decimal)anno.strokeWidth;
            idBox.Text = anno.id;
            textBox.Text = anno.Text;
            typeBox.SelectedIndex = (int)anno.type;
            UpdatePointBox();
            }
            finally { updatingSelection = false; }
        }
        private void updateBut_Click(object sender, EventArgs e)
        {
            if (roiView.SelectedItems.Count == 0)
                return;
            if (ImageView.SelectedImage == null)
                return;
            using var edit = BeginRoiEdit("update ROI");
            ImageView.SelectedImage.Annotations[roiView.SelectedIndices[0]] = anno;
            UpdateOverlay();
        }
        private void addButton_Click(object sender, EventArgs e)
        {
            if (ImageView.SelectedImage == null)
                return;
            using var edit = BeginRoiEdit("add ROI");
            ImageView.SelectedImage.Annotations.Add(anno);
            UpdateOverlay();
        }
        private void showBoundsBox_CheckedChanged(object sender, EventArgs e)
        {
            ImageView.showBounds = showBoundsBox.Checked;
            UpdateOverlay();
        }
        private void showTextBox_CheckedChanged(object sender, EventArgs e)
        {
            ImageView.showText = showTextBox.Checked;
            UpdateOverlay();
        }
        private void pointXBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || anno == null)
                return;
            if (anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
                return;
            using var edit = BeginRoiEdit("edit ROI point");
            anno.UpdatePoint(new PointD((double)pointXBox.Value, (double)pointYBox.Value),(int)pointIndexBox.Value);
            anno.UpdateBoundingBox();
            UpdateOverlay();
        }
        private void pointYBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || anno == null)
                return;
            if (anno.type == ROI.Type.Rectangle || anno.type == ROI.Type.Ellipse)
                return;
            using var edit = BeginRoiEdit("edit ROI point");
            anno.UpdatePoint(new PointD((double)pointXBox.Value, (double)pointYBox.Value), (int)pointIndexBox.Value);
            anno.UpdateBoundingBox();
            UpdateOverlay();
        }
        public bool autoUpdate = true;
        public void UpdatePointBox()
        {
            if (anno == null)
                return;
            PointD d = anno.GetPoint((int)pointIndexBox.Value);
            bool wasUpdating = updatingSelection;
            updatingSelection = true;
            try
            {
            pointXBox.Value = (int)d.X;
            pointYBox.Value = (int)d.Y;
            }
            finally { updatingSelection = wasUpdating; }
        }
        private void pointIndexBox_ValueChanged(object sender, EventArgs e)
        {
            UpdatePointBox();
        }
        private void fontBut_Click(object sender, EventArgs e)
        {
            if (anno == null)
                return;
            if (fontDialog.ShowDialog() != DialogResult.OK)
                return;
            using var edit = BeginRoiEdit("edit ROI font");
            anno.family = fontDialog.Font.FontFamily.ToString();
            anno.fontSize = fontDialog.Font.Size;
        }
        private void strokeWBox_ValueChanged(object sender, EventArgs e)
        {
            if (updatingSelection || anno == null)
                return;
            using var edit = BeginRoiEdit("edit ROI stroke width");
            anno.strokeWidth = (int)strokeWBox.Value;
            UpdateOverlay();
        }
        private void selectBoxSize_ValueChanged(object sender, EventArgs e)
        {
            App.viewer.UpdateSelectBoxSize((float)selectBoxSize.Value);
            UpdateOverlay();
        }
        private void rChBox_CheckedChanged(object sender, EventArgs e)
        {
            if (App.viewer == null)
                return;
            App.viewer.showRROIs = rChBox.Checked;
            UpdateOverlay();
        }
        private void gChBox_CheckedChanged(object sender, EventArgs e)
        {
            if (App.viewer == null)
                return;
            App.viewer.showGROIs = gChBox.Checked;
            UpdateOverlay();
        }
        private void bChBox_CheckedChanged(object sender, EventArgs e)
        {
            if (App.viewer == null)
                return;
            App.viewer.showBROIs = bChBox.Checked;
            UpdateOverlay();
        }
        private void ROIManager_FormClosing(object sender, FormClosingEventArgs e)
        {
            e.Cancel = true;
            this.WindowState = FormWindowState.Minimized;
        }

        private void deleteToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (ImageView.SelectedImage == null)
                return;
            using var edit = BeginRoiEdit("delete ROIs");
            for (int i = 0; i < roiView.SelectedItems.Count; i++)
            {
                ImageView.SelectedImage.Annotations.Remove((ROI)roiView.SelectedItems[i].Tag);
            }
            UpdateAnnotationList();
            UpdateOverlay();
        }

        private void copyToolStripMenuItem_Click(object sender, EventArgs e)
        {
            List<ROI> annotations = new List<ROI>();
            ROI an = (ROI)roiView.SelectedItems[0].Tag;
            Clipboard.SetText(BioImage.ROIToString(an));
        }

        private void saveToolStripMenuItem_Click(object sender, EventArgs e)
        {

        }

        private void topMostBox_CheckedChanged(object sender, EventArgs e)
        {
            TopMost = topMostBox.Checked;
        }
    }
}
