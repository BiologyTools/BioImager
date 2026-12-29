using System.Text.Json;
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
        BioImage[] images = Viewer?.Images.ToArray() ?? [];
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
            await SaveZarrTabAsync(images, dialog.FileName);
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

    internal static async Task SaveZarrTabAsync(IReadOnlyList<BioImage> images, string destination)
    {
        if (images.Count == 0)
            throw new ArgumentException("The tab has no images to save.", nameof(images));

        destination = Path.GetFullPath(destination);
        if (!destination.EndsWith(".ome.zarr", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose an .ome.zarr folder name.");
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("The destination already exists. Choose a new OME-Zarr folder.");

        string staging = Path.Combine(Path.GetDirectoryName(destination)!,
            ".bioimager-save-" + Guid.NewGuid().ToString("N") + ".ome.zarr");
        try
        {
            if (images.Count == 1)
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
                    await SaveZarrImageAsync(images[i], Path.Combine(staging, series[i]));
                }

                await File.WriteAllTextAsync(Path.Combine(staging, "zarr.json"),
                    JsonSerializer.Serialize(new
                    {
                        zarr_format = 3,
                        node_type = "group",
                        attributes = new
                        {
                            ome = new Dictionary<string, object>
                            {
                                ["version"] = "0.5",
                                ["bioformats2raw.layout"] = 3
                            }
                        }
                    }));
                string omeGroup = Path.Combine(staging, "OME");
                Directory.CreateDirectory(omeGroup);
                await File.WriteAllTextAsync(Path.Combine(omeGroup, "zarr.json"),
                    JsonSerializer.Serialize(new
                    {
                        zarr_format = 3,
                        node_type = "group",
                        attributes = new
                        {
                            ome = new
                            {
                                version = "0.5",
                                series
                            }
                        }
                    }));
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

    private static async Task SaveZarrImageAsync(BioImage image, string destination)
    {
        bool completePlanes = HasCompleteImagePlanes(image);
        bool needsSource = image.Resolutions.Count > 1 || !completePlanes;
        if (needsSource)
        {
            if (DocumentChanges.PixelsDirty(image))
                throw new InvalidOperationException($"{image.Filename} has edited pixels that cannot be read from its source pyramid.");

            string source = image.SourceFile;
            if (Directory.Exists(source) && TryReadZarrGroupKind(source, out bool isCollection))
            {
                if (isCollection)
                    throw new InvalidOperationException($"{image.Filename} belongs to a multi-image Zarr collection. Open its image group before exporting it separately.");
                CopyZarrGroup(source, destination);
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
