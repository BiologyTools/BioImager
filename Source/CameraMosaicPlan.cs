using System.Text.Json;
using AForge;

namespace BioImager
{
    internal sealed record CameraMosaicPlan(int Columns, int Rows, double OriginX, double OriginY,
        double FieldWidth, double FieldHeight, double? AreaWidth, double? AreaHeight,
        int ObjectiveIndex, string ObjectiveName, double? Focus, bool Pyramidal)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public int Version { get; init; } = 1;
        public int FrameWidth { get; init; }
        public int FrameHeight { get; init; }
        public PixelFormat FrameFormat { get; init; }
        public double? PixelSizeZ { get; init; }
        public string? PixelChecksumAlgorithm { get; init; }

        internal PointD Origin => new(OriginX, OriginY);
        internal PointD FieldSize => new(FieldWidth, FieldHeight);
        internal CameraScanGrid Grid => new(Columns, Rows)
        {
            PhysicalSize = AreaWidth is double width && AreaHeight is double height ? new PointD(width, height) : null
        };

        internal string ToJson() => JsonSerializer.Serialize(this, Json);

        internal static CameraMosaicPlan? Read(string? data)
        {
            if (string.IsNullOrEmpty(data))
                return null;
            try
            {
                return JsonSerializer.Deserialize<CameraMosaicPlan>(data, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
