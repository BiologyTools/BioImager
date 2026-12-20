using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ZarrNET.Core.Zarr;
using ZarrNET.Core.Zarr.Store;
using LabelHit = BioImager.CameraReviewLabelOverlay.LabelHit;
using MaskTarget = BioImager.CameraReviewLabelOverlay.MaskTarget;

namespace BioImager
{
    internal sealed class CameraReviewNotes
    {
        private sealed record Entry(string Subject, Plane AppliesTo, string[] Lines, int? LabelChannel);
        private readonly record struct Plane(int? Z, int? C, int? T)
        {
            internal bool Matches(int z, int c, int t) =>
                (Z == null || Z == z) && (C == null || C == c) && (T == null || T == t);

            internal static Plane FromTiff(XElement shape) =>
                new((int?)shape.Attribute("TheZ"), (int?)shape.Attribute("TheC"), (int?)shape.Attribute("TheT"));

            internal static Plane FromZarr(JsonObject shape) => new(Index(shape["Z"]), Index(shape["C"]), Index(shape["T"]));

            private static int? Index(JsonNode? value) =>
                value == null ? 0 : value is JsonValue json && json.TryGetValue<int>(out int index) && index >= 0 ? index : null;

        }

        private readonly List<Entry> entries = [];
        private readonly Dictionary<MaskTarget, List<Entry>> maskEntries = [];

        internal static bool IsAvailable(CameraSeriesPreview source) => source switch
        {
            CameraTiffPreview { EditableRois: { } rois } => rois.Sidecar != null ||
                rois.Native is { } native && (native.Annotations.Any(IsUserAnnotation) || native.Regions.Any(HasText)),
            CameraZarrPreview => File.Exists(CameraZarrRoiNotes.PathInStore(source.SourcePath)) ||
                File.Exists(Path.Combine(source.SourcePath, BioLib.Zarr.RoiFileName)),
            _ => false
        };

        internal static async Task<CameraReviewNotes> LoadAsync(CameraSeriesPreview source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = new CameraReviewNotes();
            if (source is CameraTiffPreview { EditableRois: { } tiff })
            {
                if (tiff.Native is { Regions.Count: > 0 } native)
                    result.AddTiffNotes(native, token);
                else
                    result.AddZarrVectors(tiff, token);
            }
            else if (source is CameraZarrPreview &&
                await CameraZarr.ReadEditableRoisAsync(source.SourcePath, token).ConfigureAwait(false) is { } zarr)
            {
                result.AddZarrVectors(zarr, token);
                if (zarr.LinkedNotes is { } notes && zarr.LabelSourcePath is string labels)
                    await result.AddZarrMasksAsync(notes, labels, token).ConfigureAwait(false);
            }
            return result;
        }

        internal string? DescribePlane(int z, int c, int t)
        {
            var groups = entries.Where(note => note.AppliesTo.Matches(z, c, t)).GroupBy(note => note.Subject)
                .Select(group => group.Key + Environment.NewLine +
                    string.Join(Environment.NewLine, group.SelectMany(note => note.Lines).Distinct(StringComparer.Ordinal))).ToArray();
            return groups.Length == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, groups);
        }

        internal string DescribeMasks(int z, int c, int t, IReadOnlyList<LabelHit> masks)
        {
            var groups = masks.Select(hit =>
            {
                var matching = maskEntries.GetValueOrDefault(hit.Target);
                var lines = (matching ?? []).Where(note => note.AppliesTo.Matches(z, c, t) &&
                    (note.LabelChannel == null || note.LabelChannel == hit.Channel))
                    .SelectMany(note => note.Lines).Distinct(StringComparer.Ordinal).ToArray();
                return hit.Describe() + Environment.NewLine +
                    (lines.Length == 0 ? "No saved notes for this mask." : string.Join(Environment.NewLine, lines));
            });
            return string.Join(Environment.NewLine + Environment.NewLine, groups);
        }

        private void AddTiffNotes(CameraNativeMosaicRois native, CancellationToken token)
        {
            XNamespace ome = native.Ome;
            var definitions = native.Annotations.Where(item => CameraNativeMosaicRois.Id(item) != null)
                .ToDictionary(item => CameraNativeMosaicRois.Id(item)!, StringComparer.Ordinal);
            foreach (var roi in native.Regions)
            {
                token.ThrowIfCancellationRequested();
                string subject = FirstText([(string?)roi.Attribute("Name"), CameraNativeMosaicRois.Id(roi)], "ROI");
                var regionNotes = TextLines([(string?)roi.Element(ome + "Description")], Linked(roi));
                foreach (var shape in roi.Element(ome + "Union")?.Elements() ?? [])
                {
                    token.ThrowIfCancellationRequested();
                    var plane = Plane.FromTiff(shape);
                    string kind = shape.Name.LocalName;
                    bool isMask = kind == "Mask";
                    MaskTarget? mask = isMask ? MaskTarget.Tiff(CameraNativeMosaicRois.Id(roi) ?? "", CameraNativeMosaicRois.Id(shape) ?? "") : null;
                    Add(subject, plane, regionNotes, mask);
                    string? text = isMask ? null : (string?)shape.Attribute("Text");
                    Add($"{subject} · {kind}", plane, TextLines([text], Linked(shape)), mask);
                }
            }

            IEnumerable<XElement> Linked(XElement node) => CameraZarrRoiNotes.Reachable(
                node.Elements(ome + "AnnotationRef").Select(CameraNativeMosaicRois.Id), ome, definitions, token);
        }

        private void AddZarrVectors(CameraMosaicRoiData data, CancellationToken token)
        {
            foreach (var row in CameraMosaicRois.ReadSidecar(data.Sidecar)?.OfType<JsonObject>() ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (row["Serie"] is { } sourceSeries &&
                    (sourceSeries is not JsonValue scene || !scene.TryGetValue<int>(out int series) || series != 0))
                    continue;
                string? group = JsonText(row["RoiId"]), id = JsonText(row["Id"]);
                string subject = FirstText([JsonText(row["RoiName"]), group, id], "ROI");
                string kind = FirstText([JsonText(row["Type"])], "Shape");
                var plane = Plane.FromZarr(row);
                var regionNotes = data.LinkedNotes?.ReadVectorAnnotations(group, id, roiScope: true, token) ?? [];
                var shapeNotes = data.LinkedNotes?.ReadVectorAnnotations(group, id, roiScope: false, token) ?? [];
                Add(subject, plane, TextLines([], regionNotes));
                Add($"{subject} · {kind}", plane, TextLines([JsonText(row["Text"])], shapeNotes));
            }
        }

        private async Task AddZarrMasksAsync(CameraZarrRoiNotes notes, string path, CancellationToken token)
        {
            var saved = notes.ReadMaskAnnotations(token).ToArray();
            if (saved.Length == 0)
                return;
            using var store = new LocalFileSystemStore(path);
            var root = await ZarrGroup.OpenRootAsync(store, token).ConfigureAwait(false);
            var (_, names) = await CameraZarrLabelReplay.OpenCatalogueAsync(root, path, token).ConfigureAwait(false);
            var layers = names.ToHashSet(StringComparer.Ordinal);
            var byShape = await ReadMaskTargetsAsync(root, path, names, saved, token).ConfigureAwait(false);
            foreach (var mask in saved)
            {
                token.ThrowIfCancellationRequested();
                var plane = new Plane(mask.Z, mask.C, mask.T);
                var lines = TextLines([], mask.Annotations);
                if (mask.Layer is { } layer && layers.Contains(layer) && mask.Value is decimal value)
                    Add(DescribeLabel(layer, value), plane, lines, MaskTarget.Zarr(layer, value, mask.Multiscale ?? 0), mask.LabelChannel);
                else if (mask.RoiId is { } roi && mask.ShapeId is { } shape && byShape.TryGetValue((roi, shape), out var target))
                    Add(target.Name, plane, lines, target.Mask);
            }
        }

        private static async Task<Dictionary<(string Roi, string Shape), (string Name, MaskTarget Mask)>> ReadMaskTargetsAsync(ZarrGroup root,
            string path, IEnumerable<string> layers, CameraZarrRoiNotes.ReviewMask[] notes, CancellationToken token)
        {
            var names = new Dictionary<(string Roi, string Shape), (string Name, MaskTarget Mask)>();
            if (!notes.Any(note => note.RoiId != null && note.ShapeId != null))
                return names;
            foreach (string layer in layers)
            {
                token.ThrowIfCancellationRequested();
                string key = $"labels/{layer}";
                CameraZarrLabelReplay.CheckLocalPath(path, key);
                var group = await root.OpenGroupAsync(key, token).ConfigureAwait(false);
                var metadata = CameraZarrLabelReplay.NormalizeOme(CameraZarrLabelReplay.ReadAttributes(group.Metadata.RawAttributes),
                    "image-label");
                foreach (var (value, properties) in CameraZarrLabelMasks.ValuesById(metadata["image-label"]?["properties"]))
                    if (JsonText(properties["roi-id"]) is string roi && JsonText(properties["shape-id"]) is string shape)
                        names.TryAdd((roi, shape), (DescribeLabel(JsonText(properties["name"]) ?? layer, value), MaskTarget.Zarr(layer, value, 0)));
            }
            return names;
        }

        private void Add(string subject, Plane plane, string[] lines, MaskTarget? mask = null, int? labelChannel = null)
        {
            if (lines.Length == 0)
                return;
            var entry = new Entry(subject, plane, lines, labelChannel);
            entries.Add(entry);
            if (mask is not { } target)
                return;
            if (!maskEntries.TryGetValue(target, out var matching))
                maskEntries.Add(target, matching = []);
            matching.Add(entry);
        }

        private static string[] TextLines(IEnumerable<string?> text, IEnumerable<XElement> annotations) =>
            text.Concat(annotations.Where(IsUserAnnotation).SelectMany(AnnotationText))
                .Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line!).Distinct(StringComparer.Ordinal).ToArray();

        private static IEnumerable<string?> AnnotationText(XElement annotation)
        {
            XNamespace ome = annotation.Name.Namespace;
            yield return (string?)annotation.Element(ome + "Description");
            if (annotation.Element(ome + "Value") is not { } value || annotation.Name.LocalName == "FileAnnotation")
                yield break;
            if (annotation.Name.LocalName == "MapAnnotation")
            {
                foreach (var item in value.Elements(ome + "M"))
                    yield return (string?)item.Attribute("K") is { Length: > 0 } key ? $"{key} = {item.Value}" : item.Value;
            }
            else
            {
                yield return value.Value;
            }
        }

        private static bool IsUserAnnotation(XElement annotation) =>
            CameraNativeMosaicRois.Id(annotation) is string id &&
            (string?)annotation.Attribute("Namespace") is not
                (CameraZarrLabelMasks.AnnotationNamespace or CameraZarrLabelMasks.LayerNamespace) &&
            id is not ("Annotation:MosaicFields" or "Annotation:PyramidChecksums" or "Annotation:EditableRois" or
                "Annotation:PlaneChecksums" or "Annotation:CaptureTiming" or "Annotation:CaptureExposure" or "Annotation:SourceField" or
                "Annotation:TimeLapseRecovery" or "Annotation:ZStackRecovery" or "Annotation:PyramidCalibration");

        private static bool HasText(XElement roi) =>
            !string.IsNullOrWhiteSpace((string?)roi.Element(roi.Name.Namespace + "Description")) ||
            (roi.Element(roi.Name.Namespace + "Union")?.Elements().Any(shape => shape.Name.LocalName != "Mask" &&
                !string.IsNullOrWhiteSpace((string?)shape.Attribute("Text"))) ?? false);

        private static string? JsonText(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static string FirstText(IEnumerable<string?> values, string fallback) =>
            values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? fallback;

        private static string DescribeLabel(string layer, decimal value) => $"{layer} #{value.ToString(CultureInfo.InvariantCulture)}";
    }
}
