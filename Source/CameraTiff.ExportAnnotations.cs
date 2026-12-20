using System.Xml.Linq;
using AForge;

namespace BioImager
{
    internal static partial class CameraTiff
    {
        private static void AddRoiReferences(XElement image, IReadOnlyList<XElement> regions, IReadOnlyList<XElement> annotations)
        {
            var firstAnnotation = image.Element(Ome + "AnnotationRef");
            foreach (var region in regions)
            {
                var reference = new XElement(Ome + "ROIRef", new XAttribute("ID", CameraNativeMosaicRois.Id(region)!));
                if (firstAnnotation != null)
                    firstAnnotation.AddBeforeSelf(reference);
                else
                    image.Add(reference);
            }
            foreach (var annotation in annotations)
                if ((string?)annotation.Attribute("Namespace") == CameraZarrLabelMasks.LayerNamespace)
                    image.Add(new XElement(Ome + "AnnotationRef", new XAttribute("ID", CameraNativeMosaicRois.Id(annotation)!)));
        }

        private static (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations) CombineRoisAndMasks(
            CameraMosaicRoiData? editable, (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations) masks,
            (double X, double Y) spacing, PointD origin, CancellationToken token, int? reverseSizeZ = null)
        {
            if (editable?.Native is { } native)
            {
                var (regions, annotations) = native.CopyForWrite(Ome);
                if (reverseSizeZ is int sizeZ)
                    foreach (var shape in regions.SelectMany(region => region.Element(Ome + "Union")?.Elements() ?? []))
                    {
                        token.ThrowIfCancellationRequested();
                        if ((int?)shape.Attribute("TheZ") is int z)
                            shape.SetAttributeValue("TheZ", CameraMosaicRois.ReverseSlice(z, sizeZ));
                    }
                return ([.. regions, .. masks.Regions], [.. annotations, .. masks.Annotations]);
            }
            var notes = editable?.LinkedNotes;
            var vectors = editable?.Sidecar is byte[] sidecar ? CameraMosaicRois.CreateOmeRois(Ome, spacing, origin, sidecar, token, notes) : [];
            IReadOnlyList<XElement> regionsWithMasks = [.. vectors, .. masks.Regions];
            if (notes == null)
                return (regionsWithMasks, masks.Annotations);

            notes.AttachMasks(Ome, masks.Regions, masks.Annotations, token);
            return (regionsWithMasks, [.. masks.Annotations, .. notes.CopyAttachedAnnotations(Ome, regionsWithMasks, token)]);
        }

        private static XElement? EditableRoiAnnotation(XElement image, CameraMosaicRoiData? editable, IReadOnlyList<XElement> regions)
        {
            if (editable?.Sidecar is not byte[] sidecar)
                return null;

            var annotation = CreateXmlAnnotation(image, CameraMosaicRois.AnnotationName, CameraMosaicRois.AnnotationNamespace,
                Convert.ToBase64String(sidecar));
            var payload = annotation.Element(Ome + "Value")!.Elements().Single();
            payload.SetAttributeValue("nativeRoiSha256", CameraNativeMosaicRois.Hash(regions));
            if (editable.Native?.UsesNativeShapeIds == true)
                payload.SetAttributeValue("nativeShapeIds", true);
            return annotation;
        }

        private static async Task<(CameraMosaicRoiData? Editable, IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations)>
            ReadTiffOutputAnnotationsAsync(CameraMosaicRoiData? editable, CameraZarrLabelMasks.ImageGrid grid,
                bool reverseZ, CancellationToken token, bool fromSnapshot = false, CameraExportTimeRange? timeRange = null)
        {
            if (reverseZ)
                editable = CameraMosaicRois.ReverseEditableSlices(editable, grid.SizeZ, token);
            (IReadOnlyList<XElement> Regions, IReadOnlyList<XElement> Annotations) masks = editable?.LabelSourcePath is string path
                ? await CameraZarrLabelMasks.ReadAsync(path, Ome, grid, reverseZ, token, fromSnapshot, timeRange).ConfigureAwait(false) : ([], []);
            var (regions, annotations) = CombineRoisAndMasks(editable, masks, (grid.PixelX, grid.PixelY),
                new(grid.Origin.X, grid.Origin.Y), token, reverseSizeZ: reverseZ ? grid.SizeZ : null);
            return (editable, regions, annotations);
        }

        internal static async Task<decimal> EstimateAnnotationBytesAsync(CameraMosaicRoiData? rois,
            CameraZarrLabelMasks.ImageGrid grid, bool reverseZ, CancellationToken token, bool fromSnapshot = false,
            CameraExportTimeRange? timeRange = null)
        {
            var image = new XElement(Ome + "Image");
            var (mapped, regions, annotations) = await ReadTiffOutputAnnotationsAsync(rois, grid, reverseZ, token, fromSnapshot, timeRange)
                .ConfigureAwait(false);
            AddRoiReferences(image, regions, annotations);
            var editable = EditableRoiAnnotation(image, mapped, regions);
            if (regions.Count == 0 && annotations.Count == 0 && editable == null)
                return 0;

            var metadata = new XElement(Ome + "OME", image, annotations.Count > 0 || editable != null
                ? new XElement(Ome + "StructuredAnnotations", editable, annotations) : null, regions);
            var empty = new XElement(Ome + "OME", new XElement(Ome + "Image"));
            long total = await CameraStorageEstimate.MeasureXmlBytesAsync(metadata, token).ConfigureAwait(false);
            return total - await CameraStorageEstimate.MeasureXmlBytesAsync(empty, token).ConfigureAwait(false);
        }
    }
}
