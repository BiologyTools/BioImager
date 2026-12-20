using System;
using mmcorej;

namespace BioImager
{
    internal sealed class MicroManagerStage(CMMCore core)
    {
        private readonly string xyDevice = core.getXYStageDevice();
        private readonly string focusDevice = core.getFocusDevice();

        internal bool HasXY => !string.IsNullOrEmpty(xyDevice);
        internal bool HasFocus => !string.IsNullOrEmpty(focusDevice);

        internal (double X, double Y) ReadXY()
        {
            if (!HasXY)
                throw new InvalidOperationException("The configuration does not assign an XY stage.");

            var position = core.getXYStagePosition(xyDevice);
            return (position.x, position.y);
        }

        internal double ReadFocus()
        {
            if (!HasFocus)
                throw new InvalidOperationException("The configuration does not assign a focus stage.");

            return core.getPosition(focusDevice);
        }

        internal (double X, double Y) MoveXY(double x, double y)
        {
            RequireFinitePosition(x, nameof(x));
            RequireFinitePosition(y, nameof(y));
            if (!HasXY)
                throw new InvalidOperationException("The configuration does not assign an XY stage.");

            core.setXYPosition(xyDevice, x, y);
            core.waitForDevice(xyDevice);
            return ReadXY();
        }

        internal double MoveFocus(double z)
        {
            RequireFinitePosition(z, nameof(z));
            if (!HasFocus)
                throw new InvalidOperationException("The configuration does not assign a focus stage.");

            core.setPosition(focusDevice, z);
            core.waitForDevice(focusDevice);
            return ReadFocus();
        }

        private static void RequireFinitePosition(double position, string parameter)
        {
            if (!double.IsFinite(position))
                throw new ArgumentOutOfRangeException(parameter, position, "Enter a finite position in micrometres.");
        }
    }
}
