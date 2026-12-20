using System.Text;
using System.Text.Json;
using AForge;
using ZarrNET.Core;

namespace BioImager
{
    internal static partial class CameraZarr
    {
        internal static async Task<long> WriteMosaicRecoverySourceAsync(CameraMosaicRecovery recovery, string? path,
            CameraWriteProgress progress, CancellationToken token)
        {
            var capture = recovery.Capture;
            var plan = capture.Plan;
            var layout = CameraPixelLayout.For(plan.FrameFormat);
            bool calibratedZ = plan.PixelSizeZ is > 0 and < double.PositiveInfinity;
            var descriptor = new BioImageDescriptor(capture.Width, capture.Height,
                new ZarrNET.Core.ZCT(1, checked(capture.Channels.Length * layout.OutputSamples), 1))
            {
                Name = Path.GetFileNameWithoutExtension(capture.Name),
                DataType = layout.SampleBytes == 1 ? "uint8" : "uint16",
                PhysicalSizeX = plan.FieldWidth / plan.FrameWidth,
                PhysicalSizeY = plan.FieldHeight / plan.FrameHeight,
                PhysicalSizeZ = calibratedZ ? plan.PixelSizeZ!.Value : 1,
                ChunkX = ChunkSize,
                ChunkY = ChunkSize
            };
            long fieldBytes = 0;
            await using (var fields = path == null ? null : OpenMosaicFieldLog(path))
            {
                foreach (var field in recovery.Fields)
                {
                    token.ThrowIfCancellationRequested();
                    string record = JsonSerializer.Serialize(field, MetadataOptions);
                    if (fields == null)
                        fieldBytes = checked(fieldBytes + Encoding.UTF8.GetByteCount(record) + Environment.NewLine.Length);
                    else
                        await fields.WriteLineAsync(record.AsMemory(), token).ConfigureAwait(false);
                }
            }
            var origin = new Point3D(capture.X, capture.Y, capture.Z ?? double.NaN);
            long rootBytes = await WriteMetadataAsync(path, descriptor, GetLevels(capture.Width, capture.Height, pyramidal: false).ToList(),
                layout, capture.Channels, origin, origin, calibratedX: true, calibratedY: true, calibratedZ,
                capture.Started, TimeSpan.Zero, null, PlaneMetadata.FromTimepoints([]), (plan, recovery.Fields.Count), null,
                progress, token).ConfigureAwait(false);
            return checked(fieldBytes + rootBytes);
        }
    }
}
