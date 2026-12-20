namespace BioImager
{
    /// <summary>A slide scan was interrupted and the acquired fields were saved as a partial mosaic.</summary>
    public sealed class CameraSlideScanInterruptedException : IOException
    {
        public string FilePath { get; }
        public int CapturedTiles { get; }
        public int PlannedTiles { get; }
        public int FailedRow { get; }
        public int FailedColumn { get; }

        internal CameraSlideScanInterruptedException(string filePath, int capturedTiles, int plannedTiles,
            int failedRow, int failedColumn, Exception cause)
            : base($"The slide scan stopped at field row {failedRow}, column {failedColumn}. "
                + $"Saved {capturedTiles} of {plannedTiles} fields. {cause.Message}", cause)
        {
            FilePath = filePath;
            CapturedTiles = capturedTiles;
            PlannedTiles = plannedTiles;
            FailedRow = failedRow;
            FailedColumn = failedColumn;
        }
    }
}
