using System.Diagnostics;

namespace BioImager
{
    internal sealed class CameraPlaybackClock
    {
        private readonly Stopwatch clock = new();
        private double deadline;

        internal bool IsRunning => clock.IsRunning;
        internal bool IsDue => clock.Elapsed.TotalSeconds >= deadline;
        internal int WaitMilliseconds =>
            (int)Math.Clamp(Math.Ceiling((deadline - clock.Elapsed.TotalSeconds) * 1000), 1, 60_000);

        internal void Restart()
        {
            deadline = 0;
            clock.Restart();
        }

        internal void Reset()
        {
            deadline = 0;
            clock.Reset();
        }

        internal void Queue(double seconds)
        {
            // Compare against a monotonic deadline so decoding time and timer jitter do not build up.
            if (deadline == 0)
                deadline = clock.Elapsed.TotalSeconds;
            deadline += seconds;
        }
    }
}
