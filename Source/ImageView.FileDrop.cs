using BioLib;

namespace BioImager
{
    public partial class ImageView
    {
        private void InitializeFileDrop()
        {
            // The image canvas has child controls (including the GL slide surface),
            // so each visible surface must accept the drop itself.
            foreach (Control surface in new Control[]
            {
                this, viewpanel, gl, overviewPanel, statusPanel, trackBarPanel
            })
            {
                surface.AllowDrop = true;
                surface.DragEnter += ImageViewFile_DragEnter;
                surface.DragDrop += ImageViewFile_DragDrop;
            }
        }

        private void ImageViewFile_DragEnter(object? sender, DragEventArgs e)
        {
            string[]? paths = e.Data?.GetData(DataFormats.FileDrop) as string[];
            e.Effect = paths?.Any(File.Exists) == true &&
                (e.AllowedEffect & DragDropEffects.Copy) != 0
                ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private async void ImageViewFile_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is not string[] paths)
                return;

            List<string> failures = new();
            foreach (string path in paths.Where(File.Exists))
            {
                BioImage? image = null;
                try
                {
                    image = await BioImage.OpenFile(path, false);
                    if (image == null)
                        throw new InvalidDataException("The file did not contain an image.");
                    if (IsDisposed || Disposing)
                    {
                        BioLib.Images.images.Remove(image);
                        image.Dispose();
                        return;
                    }

                    AddImage(image);
                    if (App.tabsView?.Viewer is { } active && !ReferenceEquals(active, this))
                        App.viewer = active;
                    if (!App.recent.Contains(image.ID))
                        App.recent.Add(image.ID);
                }
                catch (Exception error)
                {
                    if (image != null && !Images.Contains(image))
                    {
                        BioLib.Images.images.Remove(image);
                        image.Dispose();
                    }
                    failures.Add($"{System.IO.Path.GetFileName(path)}: {error.Message}");
                }
            }

            if (failures.Count > 0 && !IsDisposed && !Disposing)
                MessageBox.Show(this, string.Join(Environment.NewLine, failures),
                    "Could not open dropped image", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
