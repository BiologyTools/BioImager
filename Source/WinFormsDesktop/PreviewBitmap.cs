using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace BioImager.Desktop;

internal static class PreviewBitmap
{
    internal static Bitmap FromRgb(byte[] rgb, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgb.Length != checked(width * height * 3))
            throw new ArgumentException("The preview has an invalid RGB buffer.", nameof(rgb));

        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        var area = new Rectangle(0, 0, width, height);
        try
        {
            BitmapData data = bitmap.LockBits(area, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                var row = new byte[Math.Abs(data.Stride)];
                for (int y = 0; y < height; y++)
                {
                    Array.Clear(row);
                    for (int x = 0; x < width; x++)
                    {
                        int source = (y * width + x) * 3;
                        int target = x * 3;
                        row[target] = rgb[source + 2];
                        row[target + 1] = rgb[source + 1];
                        row[target + 2] = rgb[source];
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
                }
            }
            finally { bitmap.UnlockBits(data); }
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }
}
