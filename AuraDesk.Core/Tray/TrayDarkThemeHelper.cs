using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Tray;

internal static unsafe class TrayDarkThemeHelper
{
    private static int s_initialized;

    public static void EnsureWin11DarkPopupMenus()
    {
        if (Interlocked.Exchange(ref s_initialized, 1) != 0)
            return;

        nint hUxTheme = Win32Native.LoadLibraryW("uxtheme.dll");
        if (hUxTheme == 0) return;

        // Ordinal 135: SetPreferredAppMode(2 = ForceDark), Ordinal 136: FlushMenuThemes()
        nint fnSetMode = Win32Native.GetProcAddress(hUxTheme, (byte*)135);
        if (fnSetMode != 0)
            _ = ((delegate* unmanaged[Stdcall]<int, int>)fnSetMode)(2);

        nint fnFlush = Win32Native.GetProcAddress(hUxTheme, (byte*)136);
        if (fnFlush != 0)
            ((delegate* unmanaged[Stdcall]<void>)fnFlush)();
    }
}