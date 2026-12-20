using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Monitors;

internal static unsafe class SmTcComInterop
{
    private static readonly Guid IidSmtcStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");
    private static bool s_probed;
    private static bool s_comAvailable;

    public static string? TryQueryAmbientMediaLabel(bool enabled)
    {
        if (!enabled) return null;

        if (!s_probed)
        {
            s_probed = true;
            nint hClassId = 0;
            try
            {
                _ = Win32Native.RoInitialize(1);
                const string runtimeClass = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
                if (Win32Native.WindowsCreateString(runtimeClass, (uint)runtimeClass.Length, out hClassId) == 0 && hClassId != 0)
                {
                    Guid iid = IidSmtcStatics;
                    if (Win32Native.RoGetActivationFactory(hClassId, &iid, out nint pFactory) == 0 && pFactory != 0)
                    {
                        s_comAvailable = true;
                        nint* vtbl = *(nint**)pFactory;
                        var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(vtbl + 2));
                        _ = release(pFactory);
                    }
                }
            }
            catch { s_comAvailable = false; }
            finally
            {
                if (hClassId != 0) _ = Win32Native.WindowsDeleteString(hClassId);
            }
        }

        return s_comAvailable ? null : null;
    }
}