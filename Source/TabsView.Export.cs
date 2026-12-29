using System.Text.Json;
using System.Text.Json.Nodes;
using AForge;
using BioLib;
using BioImage = BioLib.BioImage;

namespace BioImager;

public partial class TabsView
{
    private void savePyramidalToolStripMenuItem_Click(object sender, EventArgs e)
    {
        BioImage[] images = Viewer?.Images.ToArray() ?? [];
        if (images.Length == 0)
            return;

        using var dialog = new SaveFileDialog
        {
            Title = "Save Pyramidal OME-TIFF",
            Filter = "OME-TIFF (*.ome.tif;*.ome.tiff)|*.ome.tif;*.ome.tiff",
            DefaultExt = "ome.tif",
            AddExtension = true,
            SupportMultiDottedExtensions = true,
            FileName = Path.GetFileNameWithoutExtension(images[0].Filename)
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        string destination = Path.GetFullPath(dialog.FileName);
        if (!IsOmeTiffPath(destination))
        {
            MessageBox.Show(this, "Choose an .ome.tif or .ome.tiff filename.", "Save Pyramidal OME-TIFF",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        string staging = Path.Combine(Path.GetDirectoryName(destination)!,
            ".bioimager-save-" + Guid.NewGuid().ToString("N") + ".ome.tif");
        StartProgress("Saving pyramidal OME-TIFF", "Saving");
        try
        {
            // A single, fully loaded flat image can be reduced into a TIFF pyramid.
            // The series writer preserves native camera pyramid levels for saved captures.
            if (images.Length == 1 && images[0].Resolutions.Count <= 1 &&
                HasCompleteImagePlanes(images[0]) &&
                CameraTiff.GetReducedSizes(images[0].SizeX, images[0].SizeY).Any())
                CameraTiff.Save(images[0], staging, pyramidal: true);
            else
                BioImage.SaveOMESeries(images, staging, BioImage.Planes);

            File.Move(staging, destination, overwrite: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Save Pyramidal OME-TIFF", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            try { File.Delete(staging); }
            finally { StopProgress(); }
        }
    }

    private async void saveZarrToolStripMenuItem_Click(object sender, EventArgs e)
    {
        var viewer = Viewer;
        (BioImage[] images, ZarrStageLayout? stageLayout) = viewer is { StageCanvasMode: true }
            ? viewer.CaptureZarrStageLayout() : (viewer?.Images.ToArray() ?? [], null);
        if (images.Length == 0)
            return;

        const string title = "Save Tab as OME-Zarr";
        string stem = Path.GetFileNameWithoutExtension(images[0].Filename);
        if (stem.EndsWith(".ome", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^4];
        using var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "OME-Zarr folders (*.ome.zarr)|*.ome.zarr",
            DefaultExt = "ome.zarr",
            AddExtension = true,
            SupportMultiDottedExtensions = true,
            OverwritePrompt = false,
            FileName = stem + ".ome.zarr"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        saveZarrToolStripMenuItem.Enabled = false;
        StartProgress("Saving tab as OME-Zarr", "Saving");
        try
        {
            await SaveZarrTabAsync(images, dialog.FileName, stageLayout);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            StopProgress();
            saveZarrToolStripMenuItem.Enabled = true;
        }
    }

    internal static async Task SaveZarrTabAsync(IReadOnlyList<BioImage> images, string destination, ZarrStageLayout? stageLayout = null)
    {
        if (images.Count == 0)
            throw new ArgumentException("The tab has no images to save.", nameof(images));
        stageLayout?.Validate(images.Count);

        destination = Path.GetFullPath(destination);
        if (!destination.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an .ome.zarr folder name.");
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The destination already exists. Choose a new OME-Zarr folder.");

        string staging = Path.Combine(Path.GetDirectoryName(destination)!,
            ".bioimager-save-" + Guid.NewGuid().ToString("N") + ".ome.zarr");
        try
        {
            if (images.Count == 1 && stageLayout == null)
            {
                await SaveZarrImageAsync(images[0], staging);
            }
            else
            {
                Directory.CreateDirectory(staging);
                string[] series = new string[images.Count];
                for (int i = 0; i < images.Count; i++)
                {
                    BioImage.Status = $"Saving image {i + 1} of {images.Count}";
                    series[i] = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    await SaveZarrImageAsync(images[i], Path.Combine(staging, series[i]), stageLayout?.Layers[i]);
                }

                var attributes = new Dictionary<string, object>
                {
                    ["ome"] = new Dictionary<string, object> { ["version"] = "0.5", ["bioformats2raw.layout"] = 3 }
                };
                await File.WriteAllTextAsync(Path.Combine(staging, "zarr.json"),
                    JsonSerializer.Serialize(new
                    {
                        zarr_format = 3,
                        node_type = "group",
                        attributes
                    }, ZarrStageLayout.JsonOptions));
                string omeGroup = Path.Combine(staging, "OME");
                Directory.CreateDirectory(omeGroup);
                var seriesAttributes = new Dictionary<string, object> { ["ome"] = new { version = "0.5", series } };
                if (stageLayout != null)
                    seriesAttributes["bioimager"] = new { stageLayout };
                await File.WriteAllTextAsync(Path.Combine(omeGroup, "zarr.json"),
                    JsonSerializer.Serialize(new
                    {
                        zarr_format = 3,
                        node_type = "group",
                        attributes = seriesAttributes
                    }, ZarrStageLayout.JsonOptions));
            }

            // Publish only after every image and collection metadata has been written.
            if (Directory.Exists(destination) || File.Exists(destination))
                throw new IOException("The destination was created during export. Choose a new OME-Zarr folder.");
            Directory.Move(staging, destination);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task SaveZarrImageAsync(BioImage image, string destination, ZarrStageLayer? placement = null)
    {
        string source = image.SourceFile;
        bool pixelsDirty = DocumentChanges.PixelsDirty(image);
        if (image.IsZarrSource && !pixelsDirty && Directory.Exists(source) && TryReadZarrGroupKind(source, out bool isCollection))
        {
            if (isCollection)
                throw new InvalidOperationException($"{image.Filename} belongs to a multi-image Zarr collection. Open its image group before exporting it separately.");
            await Task.Run(() => CopyZarrGroup(source, destination));
            return;
        }

        bool completePlanes = HasCompleteImagePlanes(image);
        bool needsSource = image.Resolutions.Count > 1 || !completePlanes;
        if (needsSource)
        {
            if (pixelsDirty)
                throw new InvalidOperationException($"{image.Filename} has edited pixels that cannot be read from its source pyramid.");

            if (File.Exists(source) && (image.openSlideImage != null || image.OpenSlideBase != null))
            {
                await Task.Run(() => ZarrWholeSlideExport.SaveAsync(image, destination, placement));
                await WriteGeneratedZarrMetadataAsync(destination, placement, (3, [Path.GetFileNameWithoutExtension(image.Filename)]));
                return;
            }
            if (Directory.Exists(source) || (File.Exists(source) && IsOmeTiffPath(source)))
            {
                // The camera exporter reads the full saved pixels and preserves native levels.
                var preview = await CameraSeriesPreview.OpenAsync(source);
                string exportPath = destination + ".ome.zarr";
                try
                {
                    await preview.ExportAsync(exportPath, null, CancellationToken.None,
                        preservePyramid: preview.CanPreserveExportPyramid);
                    await WriteGeneratedZarrMetadataAsync(exportPath, placement);
                    Directory.Move(exportPath, destination);
                }
                finally
                {
                    if (Directory.Exists(exportPath))
                        Directory.Delete(exportPath, recursive: true);
                }
                return;
            }

            throw new InvalidOperationException($"{image.Filename} has no complete in-memory pixels or supported saved pyramid to export.");
        }

        await BioImage.SaveOMEZarr([image], destination);
        string[] names = Enumerable.Range(0, image.SizeC).Select(c =>
            c < image.Channels.Count && !string.IsNullOrWhiteSpace(image.Channels[c].Name)
                ? image.Channels[c].Name : $"Channel {c + 1}").ToArray();
        PixelFormat format = image.Resolutions.Count > 0 ? image.Resolutions[0].PixelFormat : image.Buffers[0].PixelFormat;
        bool packed = format is PixelFormat.Format24bppRgb or PixelFormat.Format32bppRgb or PixelFormat.Format32bppArgb or
            PixelFormat.Format32bppPArgb or PixelFormat.Format48bppRgb or PixelFormat.Format64bppArgb or PixelFormat.Format64bppPArgb;
        await WriteGeneratedZarrMetadataAsync(destination, placement, (packed ? 3 : 1, names));
    }

    private static async Task WriteGeneratedZarrMetadataAsync(string destination, ZarrStageLayer? placement,
        (int Samples, string[] Names)? channelLayout = null)
    {
        var position = placement is { Positioned: true } or { Background: true } ? placement : null;
        if (position == null && channelLayout == null)
            return;

        string path = Path.Combine(destination, "zarr.json");
        var metadata = JsonNode.Parse(await File.ReadAllTextAsync(path));
        if (metadata?["attributes"] is not JsonObject attributes)
            throw new InvalidDataException("The exported OME-Zarr image has no attributes.");
        if (channelLayout is { } channels)
        {
            if (attributes["bioimager"] is not JsonObject imageAttributes)
            {
                imageAttributes = new JsonObject();
                attributes["bioimager"] = imageAttributes;
            }
            imageAttributes["samplesPerChannel"] = channels.Samples;
            imageAttributes["cameraChannelNames"] = JsonSerializer.SerializeToNode(channels.Names);
        }
        if (position != null)
        {
            // All image writers used here emit TCZYX arrays. Keep any existing time and Z translation.
            if (attributes["ome"]?["multiscales"]?[0]?["datasets"] is not JsonArray datasets)
                throw new InvalidDataException("The exported OME-Zarr image has no multiscale datasets.");
            foreach (var dataset in datasets)
            {
                if (dataset?["coordinateTransformations"] is not JsonArray transforms)
                    throw new InvalidDataException("The exported OME-Zarr image has no coordinate transformations.");
                var translation = transforms.FirstOrDefault(transform => (string?)transform?["type"] == "translation");
                if (translation == null)
                {
                    transforms.Add(new JsonObject { ["type"] = "translation", ["translation"] = new JsonArray(0, 0, 0, position.Y, position.X) });
                }
                else if (translation["translation"] is JsonArray values && values.Count == 5)
                {
                    values[3] = position.Y;
                    values[4] = position.X;
                }
            }
        }
        await File.WriteAllTextAsync(path, metadata.ToJsonString());
    }

    private static bool TryReadZarrGroupKind(string path, out bool isCollection)
    {
        isCollection = false;
        string metadata = Path.Combine(path, "zarr.json");
        if (!File.Exists(metadata))
            return false;
        using var document = JsonDocument.Parse(File.ReadAllText(metadata));
        if (!document.RootElement.TryGetProperty("attributes", out var attributes))
            return false;
        if (attributes.TryGetProperty("ome", out var ome))
            attributes = ome;
        isCollection = attributes.TryGetProperty("bioformats2raw.layout", out _);
        return isCollection || attributes.TryGetProperty("multiscales", out _);
    }

    private static void CopyZarrGroup(string source, string destination)
    {
        string relative = Path.GetRelativePath(Path.GetFullPath(source), Path.GetFullPath(destination));
        if (relative == "." || (!relative.StartsWith(".." + Path.DirectorySeparatorChar) &&
            relative != ".." && !Path.IsPathRooted(relative)))
            throw new InvalidOperationException("Choose a destination outside the source OME-Zarr folder.");

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (string directory in Directory.EnumerateDirectories(source, "*", options))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source, "*", options))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private static bool HasCompleteImagePlanes(BioImage image)
    {
        if (image.Buffers.Count == 0 || (long)image.SizeZ * image.SizeC * image.SizeT != image.Buffers.Count)
            return false;
        int width = image.Resolutions.Count > 0 ? image.Resolutions[0].SizeX : image.SizeX;
        int height = image.Resolutions.Count > 0 ? image.Resolutions[0].SizeY : image.SizeY;
        return image.Buffers.All(buffer => buffer.Width == width && buffer.Height == height);
    }

    private static bool IsOmeTiffPath(string path) =>
        path.EndsWith(".ome.tif", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".ome.tiff", StringComparison.OrdinalIgnoreCase);
}
