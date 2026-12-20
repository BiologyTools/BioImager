using System.Diagnostics;

namespace BioImager
{
    internal sealed class CameraWriteProgress(IProgress<(string Message, long Completed, long? Total)>? output, string prefix = "")
    {
        internal sealed class Reporter<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }

        private string phase = "";
        private bool bytes;
        private long? total;
        private long completed;
        private long lastReported;
        private long lastReportTime;

        internal void Begin(string phase, long? total = null, bool bytes = false)
        {
            this.phase = phase;
            this.total = total;
            this.bytes = bytes;
            completed = 0;
            Report();
        }

        internal void Advance(long count)
        {
            if (output == null)
                return;
            completed += count;
            // Report the first and last blocks immediately and limit updates during sustained work.
            if (completed != lastReported && (lastReported == 0 || completed == total || Stopwatch.GetElapsedTime(lastReportTime).TotalMilliseconds >= 150))
                Report();
        }

        internal void FinishCopy()
        {
            // A Zarr source can change between measuring and copying. Finish with the bytes actually copied.
            if (completed != total || completed != lastReported)
            {
                total = completed;
                Report();
            }
        }

        private void Report()
        {
            if (output == null)
                return;
            lastReported = completed;
            lastReportTime = Stopwatch.GetTimestamp();
            long? expected = total is long planned && completed <= planned ? planned : null;
            string message = expected is long size
                ? $"{phase} · {Format(completed)} of {Format(size)}"
                : completed == 0 ? $"{phase}…" : $"{phase} · {Format(completed)}";
            output.Report((prefix + message, completed, expected));
        }

        private string Format(long count) => bytes ? CameraStorageEstimate.FormatBytes(count) : $"{count:N0}";
    }
}
