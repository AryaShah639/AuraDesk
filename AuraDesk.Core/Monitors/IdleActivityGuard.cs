using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.Monitors;

internal sealed unsafe class IdleActivityGuard : IDisposable
{
    public const nuint IdleDeltaTimerId = 0xD005;
    private const short ThumbDeadzone = 7849;
    private const int MaxXInputSlots = 4;

    private readonly nint _controllerHwnd;
    private readonly BoundedLogWriter _log;
    private bool _timerArmed;

    public IdleActivityGuard(nint controllerHwnd, BoundedLogWriter log)
    {
        _controllerHwnd = controllerHwnd;
        _log = log;
    }

    public void ArmDeltaTimer(int idleMinutes, bool enabled)
    {
        if (!enabled) { Disarm(); return; }

        uint thresholdMs = (uint)Math.Clamp(idleMinutes, 1, 120) * 60_000u;
        uint currentIdleMs = GetCurrentUserIdleMs();
        uint remainingMs = currentIdleMs >= thresholdMs ? 250u : Math.Max(250u, thresholdMs - currentIdleMs);

        _ = Win32Native.SetTimer(_controllerHwnd, IdleDeltaTimerId, remainingMs, 0);
        _timerArmed = true;
    }

    public void Disarm()
    {
        if (_timerArmed)
        {
            _ = Win32Native.KillTimer(_controllerHwnd, IdleDeltaTimerId);
            _timerArmed = false;
        }
    }

    public bool ShouldEnterFocusHub(int idleMinutes, bool isDisplayOn, bool isSessionLocked, bool bypassIdleClockForSim = false)
    {
        if (!isDisplayOn || isSessionLocked) return false;

        if (!bypassIdleClockForSim)
        {
            uint thresholdMs = (uint)Math.Clamp(idleMinutes, 1, 120) * 60_000u;
            if (GetCurrentUserIdleMs() < thresholdMs) return false;
        }

        uint execState = 0;
        if (Win32Native.CallNtPowerInformation(Win32Native.SystemExecutionState, null, 0, &execState, sizeof(uint)) == 0)
        {
            if ((execState & Win32Native.ES_DISPLAY_REQUIRED) != 0)
            {
                _log.Info("Focus Hub suppressed: ES_DISPLAY_REQUIRED active.");
                return false;
            }
        }

        if (!bypassIdleClockForSim && Win32Native.SHQueryUserNotificationState(out int quns) == 0)
        {
            if (quns != Win32Native.QUNS_ACCEPTS_NOTIFICATIONS)
                return false;
        }

        if (IsAnyXInputControllerActive())
        {
            _log.Info("Focus Hub suppressed: XInput controller active.");
            return false;
        }

        return true;
    }

    private static uint GetCurrentUserIdleMs()
    {
        Win32Native.LASTINPUTINFO lii = new() { cbSize = (uint)sizeof(Win32Native.LASTINPUTINFO) };
        return Win32Native.GetLastInputInfo(ref lii) != 0 ? unchecked(Win32Native.GetTickCount() - lii.dwTime) : 0;
    }

    private static bool IsAnyXInputControllerActive()
    {
        nint hMod = Win32Native.LoadLibraryW("xinput1_4.dll");
        if (hMod == 0) return false;

        try
        {
            ReadOnlySpan<byte> procName = "XInputGetState\0"u8;
            nint fnPtr;
            fixed (byte* pName = procName) { fnPtr = Win32Native.GetProcAddress(hMod, pName); }
            if (fnPtr == 0) return false;

            var xinputGetState = (delegate* unmanaged[Stdcall]<uint, Win32Native.XINPUT_STATE*, uint>)fnPtr;
            uint* initialPackets = stackalloc uint[MaxXInputSlots];
            bool anyConnected = false;

            for (uint slot = 0; slot < MaxXInputSlots; slot++)
            {
                Win32Native.XINPUT_STATE st = default;
                if (xinputGetState(slot, &st) == 0)
                {
                    anyConnected = true;
                    *(initialPackets + slot) = st.dwPacketNumber;
                    if (IsGamepadDeflected(in st.Gamepad)) return true;
                }
                else
                {
                    *(initialPackets + slot) = uint.MaxValue;
                }
            }

            if (!anyConnected) return false;

            Thread.Sleep(120);
            for (uint slot = 0; slot < MaxXInputSlots; slot++)
            {
                uint prev = *(initialPackets + slot);
                if (prev == uint.MaxValue) continue;
                Win32Native.XINPUT_STATE st2 = default;
                if (xinputGetState(slot, &st2) == 0 && (st2.dwPacketNumber != prev || IsGamepadDeflected(in st2.Gamepad)))
                    return true;
            }

            return false;
        }
        finally { _ = Win32Native.FreeLibrary(hMod); }
    }

    private static bool IsGamepadDeflected(in Win32Native.XINPUT_GAMEPAD pad) =>
        pad.wButtons != 0 || pad.bLeftTrigger > 30 || pad.bRightTrigger > 30 ||
        Math.Abs((int)pad.sThumbLX) > ThumbDeadzone || Math.Abs((int)pad.sThumbLY) > ThumbDeadzone ||
        Math.Abs((int)pad.sThumbRX) > ThumbDeadzone || Math.Abs((int)pad.sThumbRY) > ThumbDeadzone;

    public void Dispose() => Disarm();
}