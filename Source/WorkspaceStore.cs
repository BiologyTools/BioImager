#nullable enable

using System.Text.Json;
using BioLib;

namespace BioImager;

internal sealed record WorkspaceView(int Z, int C, int T, double OriginX, double OriginY,
    double ScaleX, double ScaleY, double PyramidX, double PyramidY, double Resolution,
    int Mode, bool Masks, bool Red, bool Green, bool Blue, int[] Rgb, WorkspaceChannel[] Channels);
internal sealed record WorkspaceChannel(int[] Min, int[] Max, string? Name = null, int? Emission = null,
    int? Excitation = null, bool? HasColor = null, uint Color = 0);
internal sealed record WorkspaceZarrStageImage(string StorePath, ZarrStageLayer Placement, string? StoredImagePath,
    bool PendingCapture);
internal sealed record WorkspaceImage(string Id, AnnotationArchive.Source Source, string? AnnotationFile,
    string? PixelFile, bool DirtyAnnotations, bool DirtyPixels, WorkspaceView View,
    int Group = 0, int Index = 0, bool Selected = true, string? SavedAnnotations = null, string? Name = null, bool Generated = false,
    WorkspaceZarrStageImage? ZarrStage = null);
internal sealed record WorkspaceSession(int Version, DateTime SavedUtc, bool CleanExit,
    WorkspaceImage[] Images, string? ActiveImage);

internal static class WorkspaceViewSettings
{
    internal static WorkspaceChannel CaptureChannel(AForge.Channel channel)
    {
        uint color = channel.Color is { } c ? ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B : 0;
        return new(channel.range.Select(r => r.Min).ToArray(), channel.range.Select(r => r.Max).ToArray(),
            channel.Name, channel.Emission, channel.Excitation, channel.Color.HasValue, color);
    }
    internal static void Apply(BioImage image, WorkspaceView state)
    {
        image.Coordinate = new AForge.ZCT(Math.Clamp(state.Z, 0, Math.Max(0, image.SizeZ - 1)),
            Math.Clamp(state.C, 0, Math.Max(0, image.SizeC - 1)), Math.Clamp(state.T, 0, Math.Max(0, image.SizeT - 1)));
        int channels = Math.Max(image.SizeC, Math.Max(image.Channels.Count, image.Buffers.FirstOrDefault()?.RGBChannelsCount ?? 0));
        if (state.Rgb is { Length: 3 }) image.rgbChannels = state.Rgb.Select(c => Math.Clamp(c, 0, Math.Max(0, channels - 1))).ToArray();
        for (int c = 0; c < Math.Min(image.Channels.Count, state.Channels?.Length ?? 0); c++)
        {
            var saved = state.Channels![c];
            if (saved == null) continue;
            if (saved.Name != null) image.Channels[c].Name = saved.Name;
            if (saved.Emission is >= 0) image.Channels[c].Emission = saved.Emission.Value;
            if (saved.Excitation is >= 0) image.Channels[c].Excitation = saved.Excitation.Value;
            if (saved.HasColor == false) image.Channels[c].Color = null;
            if (saved.HasColor == true) image.Channels[c].Color = new AForge.Color
            { A = (byte)(saved.Color >> 24), R = (byte)(saved.Color >> 16), G = (byte)(saved.Color >> 8), B = (byte)saved.Color };
            if (saved?.Min == null || saved.Max == null) continue;
            for (int r = 0; r < Math.Min(image.Channels[c].range.Length, Math.Min(saved.Min.Length, saved.Max.Length)); r++)
                if (saved.Min[r] <= saved.Max[r]) image.Channels[c].range[r] = new AForge.IntRange(saved.Min[r], saved.Max[r]);
        }
    }
}

/// <summary>One lease and manifest per process. Other running processes are never recovered.</summary>
internal sealed class WorkspaceStore : IDisposable
{
    internal string DirectoryPath { get; }
    private readonly FileStream lease;
    internal WorkspaceStore(string root)
    {
        DirectoryPath = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DirectoryPath);
        lease = File.Open(Path.Combine(DirectoryPath, ".lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
    }
    internal void Write(WorkspaceSession session) => AtomicFile.Write(Path.Combine(DirectoryPath, "session.json"),
        stream => JsonSerializer.Serialize(stream, session));
    internal static WorkspaceSession Read(string path)
    {
        using var stream = File.OpenRead(path);
        var session = JsonSerializer.Deserialize<WorkspaceSession>(stream);
        return session is { Version: 1, Images: not null } && session.Images.All(i => i != null &&
            i.Source != null && !string.IsNullOrWhiteSpace(i.Source.Path) && i.View != null) ? session
            : throw new InvalidDataException("Unsupported workspace session.");
    }
    internal string Resolve(string relative) => ResolveUnder(DirectoryPath, relative);
    internal static string ResolveUnder(string directory, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(directory, relative));
        if (!full.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Invalid recovery file path.");
        return full;
    }
    internal void Prune(WorkspaceSession session, IEnumerable<string>? liveSources = null)
    {
        var keep = session.Images.SelectMany(i => new[] { i.AnnotationFile, i.PixelFile })
            .Where(p => p != null).Select(p => Resolve(p!)).ToHashSet(StringComparer.Ordinal);
        foreach (string source in session.Images.Select(i => i.Source.Path).Concat(liveSources ?? []))
            if (Path.IsPathFullyQualified(source) && Path.GetFullPath(source).StartsWith(Path.GetFullPath(DirectoryPath) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                keep.Add(Path.GetFullPath(source));
        // Only files created by this store, never arbitrary paths from the manifest.
        foreach (var file in Directory.EnumerateFiles(DirectoryPath))
            if ((Path.GetFileName(file).StartsWith("annotations-") || Path.GetFileName(file).StartsWith("pixels-")) && !keep.Contains(file))
                File.Delete(file);
        foreach (var directory in Directory.EnumerateDirectories(DirectoryPath))
            if (Path.GetFileName(directory).StartsWith("pixels-") && !keep.Any(path => path == directory ||
                    path.StartsWith(directory + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) &&
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(directory, recursive: true);
    }
    internal static void CopyDataset(string source, string destination)
    {
        string temporary = destination + ".partial-" + Guid.NewGuid().ToString("N");
        try
        {
            if (Directory.Exists(source))
            {
                CopyDirectory(source, temporary);
                Directory.Move(temporary, destination);
            }
            else
            {
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A recovery dataset cannot contain symbolic links.");
                File.Copy(source, temporary);
                File.SetAttributes(temporary, FileAttributes.Normal);
                File.Move(temporary, destination);
            }
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            if (Directory.Exists(temporary)) Directory.Delete(temporary, true);
        }
    }
    private static void CopyDirectory(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A recovery dataset cannot contain symbolic links.");
        Directory.CreateDirectory(destination);
        foreach (string entry in Directory.EnumerateFileSystemEntries(source))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A recovery dataset cannot contain symbolic links.");
            string target = Path.Combine(destination, Path.GetFileName(entry));
            if (Directory.Exists(entry)) CopyDirectory(entry, target);
            else { File.Copy(entry, target); File.SetAttributes(target, FileAttributes.Normal); }
        }
    }
    internal static IEnumerable<string> Candidates(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var directory in Directory.EnumerateDirectories(root))
        {
            string path = Path.Combine(directory, "session.json");
            if (!File.Exists(path) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
            FileStream? check = null;
            try { check = File.Open(Path.Combine(directory, ".lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (check == null) continue;
            check.Dispose();
            yield return path;
        }
    }
    internal static (string Path, WorkspaceSession? Session) SelectCandidate(IEnumerable<(string Path, WorkspaceSession Session)> candidates) =>
        candidates.Where(c => c.Session.Images.Length > 0)
            .OrderByDescending(c => !c.Session.CleanExit)
            .ThenByDescending(c => File.Exists(c.Path + ".pending"))
            .ThenByDescending(c => c.Session.SavedUtc).FirstOrDefault();
    public void Dispose() => lease.Dispose();
}

