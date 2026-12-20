using System.Xml;
using System.Xml.Linq;

namespace BioImager
{
    internal sealed partial class CameraMosaicRecovery
    {
        private const string AnnotationDirectory = "camera-mosaic-annotations";
        private const string SidecarName = "editable-rois.json";
        private const string NativeName = "native-rois.xml";
        private const string LinkedNotesName = "roi-annotations.xml";
        private const string LabelGroup = "label-snapshot.ome.zarr";
        private const string LabelGroupMetadata = """{"zarr_format":3,"node_type":"group"}""";

        internal sealed record AnnotationSnapshot(bool Sidecar, bool NativeRois, bool ZarrLabels, bool LinkedNotes = false);

        internal static async Task<decimal> EstimateAnnotationSnapshotBytesAsync(CameraMosaicRoiData? data, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (data == null)
                return 0;

            decimal bytes = data.Sidecar?.LongLength ?? 0;
            if (data.Native is { } native)
                bytes += await CameraStorageEstimate.MeasureXmlBytesAsync(NativeRoiXml(native), token).ConfigureAwait(false);
            if (data.LinkedNotes is { } notes)
                bytes += await notes.MeasureAsync(token).ConfigureAwait(false);
            if (data.LabelSourcePath is string labelSource)
            {
                bytes += LabelGroupMetadata.Length;
                bytes += await CameraZarrLabelReplay.EstimateSnapshotBytesAsync(labelSource, token).ConfigureAwait(false);
            }
            return bytes;
        }

        private static XElement NativeRoiXml(CameraNativeMosaicRois native) => new(native.Ome + "NativeRois",
            new XAttribute("UsesNativeShapeIds", native.UsesNativeShapeIds),
            native.SynchronizedHash is string hash ? new XAttribute("SynchronizedHash", hash) : null,
            new XElement(native.Ome + "Regions", native.Regions), new XElement(native.Ome + "Annotations", native.Annotations));

        internal sealed partial class Recorder
        {
            private AnnotationSnapshot? annotations;

            internal async Task<CameraMosaicRoiData?> SnapshotAnnotationsAsync(CameraMosaicRoiData? source,
                CameraWriteProgress progress, CancellationToken token)
            {
                if (source == null)
                    return null;

                string path = Directory.CreateDirectory(Path.Combine(stage, AnnotationDirectory)).FullName;
                if (source.Sidecar is { } sidecar)
                    await File.WriteAllBytesAsync(Path.Combine(path, SidecarName), sidecar, token).ConfigureAwait(false);
                if (source.Native is { } native)
                {
                    await using var file = new FileStream(Path.Combine(path, NativeName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await NativeRoiXml(native).SaveAsync(file, SaveOptions.DisableFormatting, token).ConfigureAwait(false);
                }
                if (source.LinkedNotes is { } notes)
                    await notes.WriteAsync(Path.Combine(path, LinkedNotesName), token).ConfigureAwait(false);

                string? snapshotLabels = null;
                if (source.LabelSourcePath is string labelSource)
                {
                    snapshotLabels = Directory.CreateDirectory(Path.Combine(path, LabelGroup)).FullName;
                    await File.WriteAllTextAsync(Path.Combine(snapshotLabels, "zarr.json"), LabelGroupMetadata,
                        token).ConfigureAwait(false);
                    await CameraZarrLabelReplay.CopyAsync(labelSource, snapshotLabels, [], progress, token, preserveLevels: true)
                        .ConfigureAwait(false);
                }

                // The header can refer to these files only after all of them have been written.
                annotations = new(source.Sidecar != null, source.Native != null, snapshotLabels != null, source.LinkedNotes != null);
                return source with { LabelSourcePath = snapshotLabels };
            }
        }

        private async Task<CameraMosaicRoiData?> ReadAnnotationsAsync(CancellationToken token)
        {
            if (Capture.Annotations is not { } expected)
                return null;

            string path = Path.Combine(StagingPath, AnnotationDirectory);
            CheckUnlinked(path);
            byte[]? sidecar = null;
            if (expected.Sidecar)
            {
                string file = Path.Combine(path, SidecarName);
                CheckUnlinked(file);
                sidecar = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
            }

            CameraNativeMosaicRois? native = null;
            if (expected.NativeRois)
            {
                string file = Path.Combine(path, NativeName);
                CheckUnlinked(file);
                XElement root;
                try
                {
                    using var reader = XmlReader.Create(file, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit });
                    root = await XElement.LoadAsync(reader, LoadOptions.PreserveWhitespace, token).ConfigureAwait(false);
                }
                catch (XmlException ex)
                {
                    throw new InvalidDataException("The saved native ROI checkpoint is invalid.", ex);
                }
                var ome = root.Name.Namespace;
                if (root.Name.LocalName != "NativeRois" || ome == XNamespace.None ||
                    root.Element(ome + "Regions") is not { } regions || root.Element(ome + "Annotations") is not { } structured)
                    throw new InvalidDataException("The saved native ROI checkpoint is invalid.");
                native = new(ome, regions.Elements().ToArray(), structured.Elements().ToArray(),
                    (string?)root.Attribute("SynchronizedHash"), (bool?)root.Attribute("UsesNativeShapeIds") == true);
            }

            string? labels = expected.ZarrLabels ? Path.Combine(path, LabelGroup) : null;
            if (labels != null)
            {
                CheckUnlinked(labels);
                CheckUnlinked(Path.Combine(labels, "zarr.json"));
                CheckUnlinked(Path.Combine(labels, "labels"));
            }
            CameraZarrRoiNotes? notes = null;
            if (expected.LinkedNotes)
            {
                string file = Path.Combine(path, LinkedNotesName);
                CheckUnlinked(file);
                notes = await CameraZarrRoiNotes.ReadAsync(file, token).ConfigureAwait(false)
                    ?? throw new InvalidDataException("The saved ROI annotation checkpoint is missing.");
            }
            return new(sidecar, native, labels, notes);
        }
    }
}
