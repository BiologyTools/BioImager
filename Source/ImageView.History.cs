using BioLib;

namespace BioImager;

public partial class ImageView
{
    internal static void RefreshAnnotationHistory(BioImage? image, bool pixelsChanged = false)
    {
        if (image is null || !ReferenceEquals(SelectedImage, image))
            return;
        selectedAnnotations.Clear();
        selectedAnnotations.AddRange(image.Annotations.Where(annotation => annotation.Selected));
        var viewer = App.viewer;
        if (viewer is not null)
        {
            if (pixelsChanged)
            {
                viewer.InitGUI();
                viewer.UpdateImages();
            }
            else
                viewer.UpdateOverlay();
        }
        App.manager?.UpdateAnnotationList();
    }
}
