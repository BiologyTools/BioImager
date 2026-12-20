namespace BioImager;

internal readonly record struct CameraSeries(int SizeZ, int SizeT, double ZSpacing, TimeSpan TimeInterval)
{
    internal int CaptureCount => checked(SizeZ * SizeT);
    internal (int Z, int T) GetCoordinates(int index) => (index % SizeZ, index / SizeZ);
}
