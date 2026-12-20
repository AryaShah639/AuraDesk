using System.Runtime.InteropServices;
using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.System;

internal sealed unsafe class JobObjectManager : IDisposable
{
    private readonly BoundedLogWriter _log;
    private nint _hActiveJob;

    public JobObjectManager(BoundedLogWriter log)
    {
        _log = log;
    }

    public bool SpawnProcessInNewSessionJob(string exePath, string arguments, out nint hProcess, out int processId)
    {
        hProcess = 0;
        processId = 0;

        TerminateActiveSessionJob();
        if (!File.Exists(exePath)) return false;

        nint hJob = Win32Native.CreateJobObjectW(null, null);
        if (hJob == 0)
        {
            _log.Error($"CreateJobObjectW failed: {Marshal.GetLastWin32Error()}");
            return false;
        }

        Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = default;
        limits.BasicLimitInformation.LimitFlags = Win32Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

        if (Win32Native.SetInformationJobObject(
            hJob,
            Win32Native.JobObjectExtendedLimitInformation,
            &limits,
            (uint)sizeof(Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION)) == 0)
        {
            _log.Error($"SetInformationJobObject failed: {Marshal.GetLastWin32Error()}");
            _ = Win32Native.CloseHandle(hJob);
            return false;
        }

        nuint attrSize = 0;
        _ = Win32Native.InitializeProcThreadAttributeList(null, 1, 0, ref attrSize);
        if (attrSize == 0)
        {
            _ = Win32Native.CloseHandle(hJob);
            return false;
        }

        void* attrList = NativeMemory.Alloc(attrSize);
        try
        {
            if (Win32Native.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize) == 0)
            {
                _ = Win32Native.CloseHandle(hJob);
                return false;
            }

            try
            {
                nint jobLocal = hJob;
                if (Win32Native.UpdateProcThreadAttribute(
                    attrList, 0, Win32Native.PROC_THREAD_ATTRIBUTE_JOB_LIST,
                    &jobLocal, (nuint)sizeof(nint), null, null) == 0)
                {
                    _log.Error($"UpdateProcThreadAttribute(JOB_LIST) failed: {Marshal.GetLastWin32Error()}");
                    _ = Win32Native.CloseHandle(hJob);
                    return false;
                }

                string cmdLine = $"\"{exePath}\" {arguments}\0";
                char[] mutableCmd = cmdLine.ToCharArray();
                string workDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

                fixed (char* appPtr = exePath)
                fixed (char* cmdPtr = mutableCmd)
                fixed (char* dirPtr = workDir)
                {
                    Win32Native.STARTUPINFOEXW siEx = default;
                    siEx.StartupInfo.cb = (uint)sizeof(Win32Native.STARTUPINFOEXW);
                    siEx.lpAttributeList = attrList;

                    int ok = Win32Native.CreateProcessW(
                        appPtr, cmdPtr, null, null, 0,
                        Win32Native.EXTENDED_STARTUPINFO_PRESENT | Win32Native.CREATE_UNICODE_ENVIRONMENT | Win32Native.CREATE_NO_WINDOW,
                        null, dirPtr, &siEx, out Win32Native.PROCESS_INFORMATION pi);

                    if (ok == 0)
                    {
                        _log.Error($"CreateProcessW(JOB_LIST) failed: {Marshal.GetLastWin32Error()}");
                        _ = Win32Native.CloseHandle(hJob);
                        return false;
                    }

                    _ = Win32Native.CloseHandle(pi.hThread);
                    _hActiveJob = hJob;
                    _ = Win32Native.IsProcessInJob(pi.hProcess, _hActiveJob, out int inJob);

                    hProcess = pi.hProcess;
                    processId = (int)pi.dwProcessId;
                    _log.Info($"Spawned Worker.Web PID={processId} in dedicated session Job 0x{_hActiveJob:X} (InJob={inJob != 0}).");
                    return true;
                }
            }
            finally
            {
                Win32Native.DeleteProcThreadAttributeList(attrList);
            }
        }
        finally
        {
            NativeMemory.Free(attrList);
        }
    }

    public void TerminateActiveSessionJob()
    {
        if (_hActiveJob == 0) return;
        nint job = _hActiveJob;
        _hActiveJob = 0;

        // Atomically kills Worker.Web.exe AND all msedgewebview2.exe child processes in kernel space!
        _ = Win32Native.TerminateJobObject(job, 0);
        _ = Win32Native.CloseHandle(job);
    }

    public bool IsPidInJob(int pid)
    {
        if (_hActiveJob == 0 || pid <= 0) return false;
        nint hProc = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, 0, (uint)pid);
        if (hProc == 0) return false;
        try
        {
            return Win32Native.IsProcessInJob(hProc, _hActiveJob, out int inJob) != 0 && inJob != 0;
        }
        finally
        {
            _ = Win32Native.CloseHandle(hProc);
        }
    }

    public void Dispose()
    {
        TerminateActiveSessionJob();
    }
}