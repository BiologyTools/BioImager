using System.Text.Json;
using System.Text.Json.Serialization;
using AForge;

namespace BioImager;

internal sealed record ZarrStageLayer(bool Background, bool Positioned, double X, double Y, double Width, double Height,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CaptureId = null)
{
    [JsonIgnore]
    internal RectangleD Bounds => new(X, Y, Width, Height);
}

internal sealed record ZarrStageLayout(int Version, ZarrStageLayer[] Layers)
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static ZarrStageLayout? Read(JsonElement? attributes, int imageCount)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } root ||
            !root.TryGetProperty("bioimager", out var app) || app.ValueKind != JsonValueKind.Object ||
            !app.TryGetProperty("stageLayout", out var metadata))
            return null;

        var layout = metadata.Deserialize<ZarrStageLayout>(JsonOptions)
            ?? throw new InvalidDataException("The OME-Zarr stage layout is empty.");
        layout.Validate(imageCount);
        return layout;
    }

    internal void Validate(int imageCount)
    {
        if (Version != 1 || Layers == null || Layers.Length != imageCount ||
            Layers.Any(layer => layer == null || !double.IsFinite(layer.X) || !double.IsFinite(layer.Y) ||
                !double.IsFinite(layer.Width) || !double.IsFinite(layer.Height) || layer.Width <= 0 || layer.Height <= 0))
            throw new InvalidDataException("The OME-Zarr stage layout does not match its saved images.");
        GetCaptureIndices();
    }

    internal Dictionary<Guid, int> GetCaptureIndices()
    {
        var indices = new Dictionary<Guid, int>();
        for (int i = 0; i < Layers.Length; i++)
        {
            if (Layers[i].CaptureId is { } id && (id == Guid.Empty || !indices.TryAdd(id, i)))
                throw new InvalidDataException("The OME-Zarr stage layout contains an invalid or repeated capture ID.");
        }
        return indices;
    }

    internal static string[]? ReadSeries(JsonElement? attributes)
    {
        if (attributes is not { ValueKind: JsonValueKind.Object } root)
            return null;
        if (root.TryGetProperty("ome", out var ome) && ome.ValueKind == JsonValueKind.Object)
            root = ome;
        if (!root.TryGetProperty("series", out var series) || series.ValueKind != JsonValueKind.Array)
            return null;
        return series.EnumerateArray().Select(entry => entry.ValueKind == JsonValueKind.String
            ? entry.GetString()! : throw new InvalidDataException("Invalid OME-Zarr series path.")).ToArray();
    }
}
