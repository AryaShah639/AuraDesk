using System.Runtime.InteropServices;

namespace AuraDesk.Core.Interop;

internal static unsafe partial class Win32Native
{
    public const uint SWP_ASYNCWINDOWPOS = 0x4000;
    public const int JobObjectExtendedLimitInformation = 9;
    public const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;
    public const nuint PROC_THREAD_ATTRIBUTE_JOB_LIST = 0x0002000D;
    public const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    public const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    public const uint CREATE_NO_WINDOW = 0x08000000;
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    public const uint SYNCHRONIZE = 0x00100000;
    public const uint PROCESS_TERMINATE = 0x0001;
    public const uint STILL_ACTIVE = 259;

    public const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
    public const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    [StructLayout(LayoutKind.Sequential)]
    public struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOW
    {
        public uint cb;
        public char* lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public byte* lpReserved2;
        public nint hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct STARTUPINFOEXW
    {
        public STARTUPINFOW StartupInfo;
        public void* lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PROCESS_INFORMATION
    {
        public nint hProcess, hThread;
        public uint dwProcessId, dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [LibraryImport("kernel32.dll")] public static partial uint GetCurrentThreadId();
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial nint CreateJobObjectW(void* lpJobAttributes, char* lpName);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int SetInformationJobObject(nint hJob, int JobObjectInformationClass, void* lpJobObjectInformation, uint cbJobObjectInformationLength);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int IsProcessInJob(nint ProcessHandle, nint JobHandle, out int Result);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int TerminateJobObject(nint hJob, uint uExitCode);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int InitializeProcThreadAttributeList(void* lpAttributeList, uint dwAttributeCount, uint dwFlags, ref nuint lpSize);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int UpdateProcThreadAttribute(void* lpAttributeList, uint dwFlags, nuint Attribute, void* lpValue, nuint cbSize, void* lpPreviousValue, nuint* lpReturnSize);
    [LibraryImport("kernel32.dll")] public static partial void DeleteProcThreadAttributeList(void* lpAttributeList);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int CreateProcessW(char* lpApplicationName, char* lpCommandLine, void* lpProcessAttributes, void* lpThreadAttributes, int bInheritHandles, uint dwCreationFlags, void* lpEnvironment, char* lpCurrentDirectory, STARTUPINFOEXW* lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial nint OpenProcess(uint dwDesiredAccess, int bInheritHandle, uint dwProcessId);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int TerminateProcess(nint hProcess, uint uExitCode);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int GetExitCodeProcess(nint hProcess, out uint lpExitCode);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);
    [LibraryImport("kernel32.dll", SetLastError = true)] public static partial int CloseHandle(nint hObject);
    [LibraryImport("user32.dll", SetLastError = true)] public static partial int AttachThreadInput(uint idAttach, uint idAttachTo, int fAttach);
    [LibraryImport("dxgi.dll")] public static partial int CreateDXGIFactory1(Guid* riid, out nint ppFactory);
}