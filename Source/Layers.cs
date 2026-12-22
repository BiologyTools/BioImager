using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using static BioImager.ImageView;

namespace BioImager
{
    public partial class Layers : Form
    {
        private readonly ImageView? viewer;
        private bool populating;

        public Layers()
        {
            InitializeComponent();
        }

        public Layers(ImageView viewer) : this()
        {
            this.viewer = viewer;
        }

        private void Layers_Activated(object sender, EventArgs e)
        {
            if (viewer == null || viewer.IsDisposed) return;
            populating = true;
            try
            {
                layersBox.Items.Clear();
                for (int i = 0; i < viewer.Layers.Count; i++)
                {
                    var layer = viewer.Layers[i];
                    var item = new ListViewItem(layer.Resolution.ToString())
                    {
                        Tag = i,
                        Checked = layer.Enabled
                    };
                    layersBox.Items.Add(item);
                }
            }
            finally { populating = false; }
        }

        private void layersBox_ItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (populating || viewer == null || viewer.IsDisposed ||
                e.Item.Tag is not int index || index < 0 || index >= viewer.Layers.Count)
                return;
            var layer = viewer.Layers[index];
            if (layer.Enabled == e.Item.Checked) return;
            layer.Enabled = e.Item.Checked;
            viewer.Layers[index] = layer;
            viewer.UpdateView();
        }
    }
}
