namespace AuraDesk.Core.Rendering;

internal static class OledOrbitShifter
{
    private const double PeriodSeconds = 600.0; // 10-minute full Lissajous cycle
    private const double MaxShiftPixels = 8.0;

    public static (float Dx, float Dy) GetOffset(DateTime localTime, bool enabled)
    {
        if (!enabled) return (0f, 0f);

        double t = (localTime.Minute * 60.0 + localTime.Second) % PeriodSeconds;
        double phase = (2.0 * Math.PI * t) / PeriodSeconds;

        float dx = (float)Math.Round(MaxShiftPixels * Math.Sin(phase));
        float dy = (float)Math.Round(MaxShiftPixels * Math.Sin(2.0 * phase));
        return (dx, dy);
    }
}