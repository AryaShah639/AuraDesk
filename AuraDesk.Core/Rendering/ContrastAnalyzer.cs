using AuraDesk.Shared.Models;

namespace AuraDesk.Core.Rendering;

internal static unsafe class ContrastAnalyzer
{
    public static double SampleBottomLeftLuminance(byte* bgraBase, int width, int height, int rowBytes) =>
        SampleAnchorRegion(bgraBase, width, height, rowBytes, DesktopHudAnchor.BottomLeft);

    public static double[] SampleAllAnchors(byte* bgraBase, int width, int height, int rowBytes)
    {
        double[] result = new double[6];
        for (int i = 0; i < 6; i++)
            result[i] = SampleAnchorRegion(bgraBase, width, height, rowBytes, (DesktopHudAnchor)i);
        return result;
    }

    public static double SampleAnchorRegion(byte* bgraBase, int width, int height, int rowBytes, DesktopHudAnchor anchor)
    {
        if (bgraBase == null || width <= 0 || height <= 0) return 0.15;

        (double fx0, double fx1, double fy0, double fy1) = anchor switch
        {
            DesktopHudAnchor.BottomCenter => (0.34, 0.66, 0.72, 0.95),
            DesktopHudAnchor.BottomRight  => (0.65, 0.97, 0.72, 0.95),
            DesktopHudAnchor.TopLeft      => (0.03, 0.35, 0.04, 0.25),
            DesktopHudAnchor.TopCenter    => (0.34, 0.66, 0.04, 0.25),
            DesktopHudAnchor.TopRight     => (0.65, 0.97, 0.04, 0.25),
            _                             => (0.03, 0.35, 0.72, 0.95)
        };

        int x0 = Math.Clamp((int)(width * fx0), 0, width - 1);
        int x1 = Math.Clamp((int)(width * fx1), x0 + 1, width);
        int y0 = Math.Clamp((int)(height * fy0), 0, height - 1);
        int y1 = Math.Clamp((int)(height * fy1), y0 + 1, height);

        double sum = 0;
        long samples = 0;
        int stepX = Math.Max(1, (x1 - x0) / 24);
        int stepY = Math.Max(1, (y1 - y0) / 16);

        for (int y = y0; y < y1; y += stepY)
        {
            byte* row = bgraBase + (long)y * rowBytes;
            for (int x = x0; x < x1; x += stepX)
            {
                byte b = row[x * 4 + 0];
                byte g = row[x * 4 + 1];
                byte r = row[x * 4 + 2];
                double rl = SrgbToLinear(r / 255.0);
                double gl = SrgbToLinear(g / 255.0);
                double bl = SrgbToLinear(b / 255.0);
                sum += 0.2126 * rl + 0.7152 * gl + 0.0722 * bl;
                samples++;
            }
        }

        return samples > 0 ? sum / samples : 0.15;
    }

    private static double SrgbToLinear(double c) =>
        c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
}
