namespace AuraDesk.Core.Rendering;

internal static unsafe class ContrastAnalyzer
{
    // WCAG 2.1 relative luminance over bottom-left overlay anchor region
    public static double SampleBottomLeftLuminance(byte* bgraBase, int width, int height, int rowBytes)
    {
        if (bgraBase == null || width <= 0 || height <= 0) return 0.15;

        int x0 = Math.Clamp((int)(width * 0.03), 0, width - 1);
        int x1 = Math.Clamp((int)(width * 0.35), x0 + 1, width);
        int y0 = Math.Clamp((int)(height * 0.72), 0, height - 1);
        int y1 = Math.Clamp((int)(height * 0.95), y0 + 1, height);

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