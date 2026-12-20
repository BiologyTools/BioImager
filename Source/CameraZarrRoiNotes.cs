using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace BioImager
{
    internal sealed class CameraZarrRoiNotes
    {
        internal const string RelativePath = "bioimager/roi-annotations.xml";
        private static readonly XNamespace Notes = "https://biologytools.org/metadata/camera/roi-annotations/1";
        private readonly XElement document;
        private readonly XNamespace sourceOme;
        private readonly Dictionary<string, XElement> definitions;
        private readonly Dictionary<string, string> outputIds;
        private readonly ILookup<(string Group, string Shape), XElement> vectors;
        private readonly ILookup<LabelKey, XElement> masks;

        internal sealed record ReviewMask(string? Layer, int? Multiscale, decimal? Value, string? RoiId, string? ShapeId,
            int? Z, int? C, int? T, int? LabelChannel, IReadOnlyList<XElement> Annotations);

        private readonly record struct LabelKey(string? Layer, int? Multiscale, decimal? Value, string? RoiId, string? ShapeId)
        {
            internal static LabelKey Stored(XElement target) => new((string?)target.Attribute("Layer"),
                (int?)target.Attribute("Multiscale"), (decimal?)target.Attribute("Value"),
                (string?)target.Attribute("RoiId"), (string?)target.Attribute("ShapeId"));

            internal static LabelKey FromLabel(CameraZarrMaskLabel label) => new(label.Layer, label.Multiscale, label.Value, null, null);
        }

        private CameraZarrRoiNotes(XElement document)
        {
            this.document = document;
            sourceOme = XNamespace.Get((string?)document.Attribute("Ome") ?? "");
            if (document.Name != Notes + "LinkedRoiAnnotations" || sourceOme == XNamespace.None ||
                document.Element(Notes + "Targets") is not { } targets || document.Element(Notes + "Annotations") is not { } annotations)
                throw new InvalidDataException("The Zarr ROI annotations are invalid.");
            definitions = annotations.Elements().Where(element => element.Name.Namespace == sourceOme &&
                element.Name.LocalName.EndsWith("Annotation", StringComparison.Ordinal) && Id(element) != null)
                .ToDictionary(element => Id(element)!, StringComparer.Ordinal);
            outputIds = definitions.Keys.Select((id, i) => (id, output: $"Annotation:BioImager:RoiNote:{i}"))
                .ToDictionary(pair => pair.id, pair => pair.output, StringComparer.Ordinal);
            vectors = targets.Elements(Notes + "Vector").ToLookup(
                node => ((string?)node.Attribute("Group") ?? "", (string?)node.Attribute("ShapeId") ?? ""));
            masks = targets.Elements(Notes + "Mask").ToLookup(LabelKey.Stored);
        }

        internal static CameraMosaicRoiData? PrepareForZarr(CameraMosaicRoiData? data, CancellationToken token)
        {
            if (data?.Native is not { } native || data.LinkedNotes != null)
                return data;
            var definitions = native.Annotations.Where(element => (string?)element.Attribute("Namespace") is not
                (CameraZarrLabelMasks.AnnotationNamespace or CameraZarrLabelMasks.LayerNamespace))
                .ToDictionary(element => Id(element)!, StringComparer.Ordinal);
            if (definitions.Count == 0)
                return data;

            var rows = CameraMosaicRois.ReadSidecar(data.Sidecar);
            var byNativeId = (rows ?? []).Select((node, index) => (Row: node as JsonObject, Index: index))
                .Where(entry => entry.Row != null).ToLookup(entry =>
                    native.UsesNativeShapeIds ? (string?)entry.Row!["Id"] ?? "" : $"Shape:{entry.Index}", entry => entry.Row!);
            var sidecarIds = byNativeId.SelectMany(group => group).ToLookup(row => (string?)row["Id"] ?? "", StringComparer.Ordinal);
            var usedShapeIds = sidecarIds.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
            var targets = new List<XElement>();
            bool edited = false;
            int nextShapeId = 0;
            foreach (var region in native.Regions)
            foreach (var shape in region.Element(native.Ome + "Union")?.Elements() ?? [])
            {
                token.ThrowIfCancellationRequested();
                if (shape.Name == native.Ome + "Mask" || Id(shape) is not string nativeId ||
                    (!References(region).Any() && !References(shape).Any()))
                    continue;
                var candidates = byNativeId[nativeId];
                if (candidates.Count() != 1)
                    continue;
                var row = candidates.First();
                string group = (string?)row["RoiId"] ?? "";
                string? shapeId = (string?)row["Id"];
                if (string.IsNullOrEmpty(shapeId) || sidecarIds[shapeId].Count() > 1)
                {
                    do { shapeId = $"Shape:BioImager:RoiNote:{nextShapeId++}"; } while (!usedShapeIds.Add(shapeId));
                    row["Id"] = shapeId;
                    edited = true;
                }
                AddTargets(region, shape, "Vector", () => [new("Group", group), new("ShapeId", shapeId)]);
            }

            foreach (var (region, shape, label) in CameraTiffMask.EnumerateShapes(native, token))
            {
                AddTargets(region, shape, "Mask", () =>
                [
                    .. (label == null ? new XAttribute[] { new("RoiId", Id(region) ?? ""), new("ShapeId", Id(shape) ?? "") } :
                        [new("Layer", label.Layer), new("Multiscale", label.Multiscale), new("Value", label.Value)]),
                    .. PlaneSelectors(shape, label?.Channel)
                ]);
            }
            if (targets.Count == 0)
                return data;

            var notes = new XElement(Notes + "LinkedRoiAnnotations", new XAttribute("Ome", native.Ome.NamespaceName),
                new XElement(Notes + "Targets", targets),
                new XElement(Notes + "Annotations", Reachable(targets.SelectMany(target => target.Elements(Notes + "Ref"))
                    .Select(Id), native.Ome, definitions, token)));
            return data with
            {
                Sidecar = edited ? JsonSerializer.SerializeToUtf8Bytes(rows) : data.Sidecar,
                LinkedNotes = new(notes)
            };

            IEnumerable<string> References(XElement target) => target.Elements(native.Ome + "AnnotationRef").Select(Id)
                .OfType<string>().Where(definitions.ContainsKey).Distinct(StringComparer.Ordinal);

            void AddTargets(XElement region, XElement shape, string kind, Func<XAttribute[]> identity)
            {
                AddTarget(region, "roi");
                AddTarget(shape, "shape");

                void AddTarget(XElement source, string scope)
                {
                    var refs = References(source).Select(id => new XElement(Notes + "Ref", new XAttribute("ID", id))).ToArray();
                    if (refs.Length != 0)
                        targets.Add(new XElement(Notes + kind, new XAttribute("Scope", scope), identity(), refs));
                }
            }
        }

        internal static async Task<CameraZarrRoiNotes?> ReadAsync(string path, CancellationToken token)
        {
            if (!File.Exists(path))
                return null;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("The Zarr ROI annotation file is a linked file.");
            try
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
                return new(await XElement.LoadAsync(reader, LoadOptions.PreserveWhitespace, token).ConfigureAwait(false));
            }
            catch (XmlException ex)
            {
                throw new InvalidDataException("The Zarr ROI annotation file is invalid.", ex);
            }
        }

        internal async Task WriteAsync(string path, CancellationToken token)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await document.SaveAsync(file, SaveOptions.DisableFormatting, token).ConfigureAwait(false);
        }

        internal Task<long> MeasureAsync(CancellationToken token) => CameraStorageEstimate.MeasureXmlBytesAsync(document, token);

        internal static async Task<decimal> MeasureZarrRoisAsync(CameraMosaicRoiData? data, CancellationToken token, int? reverseSizeZ = null)
        {
            var prepared = PrepareForZarr(data, token);
            if (reverseSizeZ is int sizeZ)
                prepared = CameraMosaicRois.ReverseEditableSlices(prepared, sizeZ, token);
            return (prepared?.Sidecar?.LongLength ?? 0) +
                (prepared?.LinkedNotes is { } notes ? await notes.MeasureAsync(token).ConfigureAwait(false) : 0);
        }

        internal CameraZarrRoiNotes ReverseSlices(int sizeZ, CancellationToken token)
        {
            if (!masks.SelectMany(group => group).Any(target => target.Attribute("TheZ") != null))
                return this;

            var copy = new XElement(document);
            foreach (var target in copy.Element(Notes + "Targets")!.Elements(Notes + "Mask"))
            {
                token.ThrowIfCancellationRequested();
                if ((int?)target.Attribute("TheZ") is int z)
                    target.SetAttributeValue("TheZ", CameraMosaicRois.ReverseSlice(z, sizeZ));
            }
            return new(copy);
        }

        internal CameraZarrRoiNotes CropTimepoints(CameraExportTimeRange range, CancellationToken token)
        {
            if (!range.IsSubset)
                return this;
            var copy = new XElement(document);
            foreach (var target in copy.Element(Notes + "Targets")!.Elements().ToArray())
            {
                token.ThrowIfCancellationRequested();
                if ((int?)target.Attribute("TheT") is not int t)
                    continue;
                if (!range.Contains(t))
                    target.Remove();
                else
                    target.SetAttributeValue("TheT", t - range.Start);
            }
            return new(copy);
        }

        internal static string PathInStore(string root) => CameraZarrLabelReplay.LocalPath(root, RelativePath);

        internal IEnumerable<XElement> ReadVectorAnnotations(string? group, string? id, bool roiScope, CancellationToken token) =>
            string.IsNullOrEmpty(id) ? [] : ReadBoundAnnotations(vectors[(group ?? "", id)]
                .Where(binding => ((string?)binding.Attribute("Scope") == "roi") == roiScope), token);

        internal IEnumerable<ReviewMask> ReadMaskAnnotations(CancellationToken token)
        {
            foreach (var group in masks)
            foreach (var binding in group)
            {
                token.ThrowIfCancellationRequested();
                var key = group.Key;
                yield return new(key.Layer, key.Multiscale, key.Value, key.RoiId, key.ShapeId,
                    (int?)binding.Attribute("TheZ"), (int?)binding.Attribute("TheC"), (int?)binding.Attribute("TheT"),
                    (int?)binding.Attribute("ZarrChannel"), ReadBoundAnnotations([binding], token).ToArray());
            }
        }

        private IEnumerable<XElement> ReadBoundAnnotations(IEnumerable<XElement> bindings, CancellationToken token) =>
            Reachable(bindings.SelectMany(binding => binding.Elements(Notes + "Ref")).Select(Id), sourceOme, definitions, token);

        internal void AttachVector(XElement roi, XElement shape, string? group, string? id)
        {
            if (!string.IsNullOrEmpty(id))
                foreach (var binding in vectors[(group ?? "", id)])
                    AddReferences(binding, roi, shape);
        }

        internal void AttachMasks(XNamespace ome, IReadOnlyList<XElement> regions, IReadOnlyList<XElement> annotations,
            CancellationToken token)
        {
            if (masks.Count == 0)
                return;
            var labelDefinitions = new CameraNativeMosaicRois(ome, regions, annotations, null, false);
            foreach (var (region, shape, label) in CameraTiffMask.EnumerateShapes(labelDefinitions, token))
            {
                if (label == null)
                    continue;
                Apply(masks[LabelKey.FromLabel(label)]);
                if (label.Properties?["roi-id"] is JsonValue roiValue && roiValue.TryGetValue<string>(out string? roiId) &&
                    label.Properties["shape-id"] is JsonValue shapeValue && shapeValue.TryGetValue<string>(out string? shapeId))
                    Apply(masks[new(null, null, null, roiId, shapeId)]);

                void Apply(IEnumerable<XElement> bindings)
                {
                    foreach (var binding in bindings)
                        if (Matches(binding, "TheZ", (int?)shape.Attribute("TheZ") ?? 0) &&
                            Matches(binding, "TheC", (int?)shape.Attribute("TheC")) &&
                            Matches(binding, "TheT", (int?)shape.Attribute("TheT") ?? 0) &&
                            Matches(binding, "ZarrChannel", label.Channel))
                            AddReferences(binding, region, shape);
                }
            }

            static bool Matches(XElement binding, string attribute, int? value) =>
                (int?)binding.Attribute(attribute) is not int expected || value == expected;
        }

        private void AddReferences(XElement binding, XElement roi, XElement shape)
        {
            var destination = (string?)binding.Attribute("Scope") == "roi" ? roi : shape;
            XName elementName = destination.Name.Namespace + "AnnotationRef";
            foreach (var reference in binding.Elements(Notes + "Ref"))
                if (Id(reference) is string id && outputIds.TryGetValue(id, out string? outputId) &&
                    !destination.Elements(elementName).Any(existing => Id(existing) == outputId))
                    destination.Add(new XElement(elementName, new XAttribute("ID", outputId)));
        }

        internal IReadOnlyList<XElement> CopyAttachedAnnotations(XNamespace ome, IEnumerable<XElement> regions, CancellationToken token)
        {
            var byOutput = outputIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
            var used = regions.SelectMany(roi => roi.Descendants(ome + "AnnotationRef")).Select(Id)
                .Select(id => id == null ? null : byOutput.GetValueOrDefault(id));
            var result = new List<XElement>();
            foreach (var original in Reachable(used, sourceOme, definitions, token))
            {
                var copy = new XElement(original);
                copy.SetAttributeValue("ID", outputIds[Id(original)!]);
                foreach (var reference in copy.Elements(sourceOme + "AnnotationRef").ToArray())
                {
                    if (Id(reference) is { } id && outputIds.TryGetValue(id, out string? output))
                        reference.SetAttributeValue("ID", output);
                    else
                        reference.Remove();
                }
                if (sourceOme != ome)
                    foreach (var element in copy.DescendantsAndSelf().Where(element => element.Name.Namespace == sourceOme))
                        if (copy.Name.LocalName != "XMLAnnotation" ||
                            !element.Ancestors().Any(parent => parent.Name.LocalName == "Value"))
                            element.Name = ome + element.Name.LocalName;
                result.Add(copy);
            }
            return result;
        }

        private static IEnumerable<XAttribute> PlaneSelectors(XElement shape, int? channel)
        {
            foreach (string key in new[] { "TheZ", "TheC", "TheT" })
                if (shape.Attribute(key) is { } attribute)
                    yield return new(attribute);
            if (channel is int value)
                yield return new("ZarrChannel", value);
        }

        internal static IEnumerable<XElement> Reachable(IEnumerable<string?> roots, XNamespace ome,
            IReadOnlyDictionary<string, XElement> definitions, CancellationToken token)
        {
            var pending = new Queue<string>(roots.OfType<string>());
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryDequeue(out string? id))
            {
                token.ThrowIfCancellationRequested();
                if (!seen.Add(id) || !definitions.TryGetValue(id, out var item))
                    continue;
                yield return item;
                foreach (string linked in item.Elements(ome + "AnnotationRef").Select(Id).OfType<string>())
                    pending.Enqueue(linked);
            }
        }

        private static string? Id(XElement node) => CameraNativeMosaicRois.Id(node);
    }
}
