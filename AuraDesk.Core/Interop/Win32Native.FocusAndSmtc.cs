using System.Runtime.InteropServices;

namespace AuraDesk.Core.Interop;

internal static unsafe partial class Win32Native
{
    public const uint WM_INPUT = 0x00FF;
    public const uint WS_EX_TOPMOST = 0x00000008;
    public const uint SPI_SETDESKWALLPAPER = 0x0014;
    public const uint SPIF_SENDCHANGE = 0x0002;

    public const int QUNS_ACCEPTS_NOTIFICATIONS = 5;
    public const int SystemExecutionState = 16;
    public const uint ES_CONTINUOUS = 0x80000000;
    public const uint ES_DISPLAY_REQUIRED = 0x00000002;

    public const ushort HID_USAGE_PAGE_GENERIC = 0x01;
    public const ushort HID_USAGE_GENERIC_MOUSE = 0x02;
    public const ushort HID_USAGE_GENERIC_KEYBOARD = 0x06;
    public const uint RIDEV_REMOVE = 0x00000001;
    public const uint RIDEV_INPUTSINK = 0x00000100;
    public const uint RID_INPUT = 0x10000003;
    public const uint RIM_TYPEMOUSE = 0;
    public const uint RIM_TYPEKEYBOARD = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct LASTINPUTINFO { public uint cbSize, dwTime; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTDEVICE
    {
        public ushort usUsagePage, usUsage;
        public uint dwFlags;
        public nint hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTHEADER
    {
        public uint dwType, dwSize;
        public nint hDevice;
        public nuint wParam;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    public struct RAWMOUSE
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(4)] public ushort usButtonFlags;
        [FieldOffset(6)] public ushort usButtonData;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_GAMEPAD
    {
        public ushort wButtons;
        public byte bLeftTrigger, bRightTrigger;
        public short sThumbLX, sThumbLY, sThumbRX, sThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct XINPUT_STATE
    {
        public uint dwPacketNumber;
        public XINPUT_GAMEPAD Gamepad;
    }

    [LibraryImport("kernel32.dll")] public static partial uint GetTickCount();
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial uint SetThreadExecutionState(uint esFlags);
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial nint LoadLibraryW(string lpLibFileName);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial nint GetProcAddress(nint hModule, byte* lpProcName);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int FreeLibrary(nint hLibModule);

    [LibraryImport("user32.dll")] public static partial nint GetForegroundWindow();
    [LibraryImport("user32.dll", SetLastError = true)] public static partial int GetLastInputInfo(ref LASTINPUTINFO plii);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial int RegisterRawInputDevices(RAWINPUTDEVICE* pRawInputDevices, uint uiNumDevices, uint cbSize);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial uint GetRawInputData(nint hRawInput, uint uiCommand, void* pData, ref uint pcbSize, uint cbSizeHeader);
    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)] public static partial int SystemParametersInfoW(uint uiAction, uint uiParam, string? pvParam, uint fWinIni);

    [LibraryImport("shell32.dll")] public static partial int SHQueryUserNotificationState(out int pquns);
    [LibraryImport("powrprof.dll")] public static partial int CallNtPowerInformation(int InformationLevel, void* InputBuffer, uint InputBufferLength, void* OutputBuffer, uint OutputBufferLength);

    [LibraryImport("combase.dll")] public static partial int RoInitialize(int initType);
    [LibraryImport("combase.dll")] public static partial int RoGetActivationFactory(nint activatableClassId, Guid* iid, out nint factory);
    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)] public static partial int WindowsCreateString(string sourceString, uint length, out nint hstring);
    [LibraryImport("combase.dll")] public static partial int WindowsDeleteString(nint hstring);
    [LibraryImport("combase.dll")] public static partial char* WindowsGetStringRawBuffer(nint hstring, out uint length);
}