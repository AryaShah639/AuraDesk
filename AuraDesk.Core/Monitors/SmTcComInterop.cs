using AuraDesk.Core.Interop;

namespace AuraDesk.Core.Monitors;

internal static unsafe class SmTcComInterop
{
    private static readonly Guid IidSmtcStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");
    private static readonly Guid IidAsyncInfo   = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidClosable    = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");

    private static readonly Lock s_sync = new();
    private static nint s_sessionManager;
    private static volatile string? s_cachedLabel;
    private static long s_lastPollTick;
    private static int s_refreshInFlight;

    public static string? TryQueryAmbientMediaLabel(bool enabled)
    {
        if (!enabled) return null;

        long now = Environment.TickCount64;
        if ((now - Volatile.Read(ref s_lastPollTick)) >= 5_000 &&
            Interlocked.CompareExchange(ref s_refreshInFlight, 1, 0) == 0)
        {
            Volatile.Write(ref s_lastPollTick, now);
            _ = ThreadPool.UnsafeQueueUserWorkItem(static _ =>
            {
                try { s_cachedLabel = QuerySmtcSynchronouslyOnMta(out bool _); }
                catch { s_cachedLabel = null; }
                finally { Volatile.Write(ref s_refreshInFlight, 0); }
            }, null);
        }

        return s_cachedLabel;
    }

    public static (bool ManagerAcquired, string? TrackLabel) ProbeNowSynchronously()
    {
        string? track = QuerySmtcSynchronouslyOnMta(out bool managerOk);
        s_cachedLabel = track;
        return (managerOk, track);
    }

    private static string? QuerySmtcSynchronouslyOnMta(out bool managerAcquired)
    {
        managerAcquired = false;
        _ = Win32Native.RoInitialize(1 /* RO_INIT_MULTITHREADED */);

        nint pManager = EnsureSessionManager();
        if (pManager == 0) return null;
        managerAcquired = true;

        nint pSession = 0;
        nint pAsyncProps = 0;
        nint pProps = 0;
        try
        {
            nint* mgrVtbl = *(nint**)pManager;
            var getCurrentSession = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(mgrVtbl + 6));
            if (getCurrentSession(pManager, &pSession) != 0 || pSession == 0)
                return null;

            nint* sessVtbl = *(nint**)pSession;
            var tryGetPropsAsync = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(sessVtbl + 7));
            if (tryGetPropsAsync(pSession, &pAsyncProps) != 0 || pAsyncProps == 0)
                return null;

            if (!AwaitWinRtAsyncOperation(pAsyncProps, out pProps) || pProps == 0)
                return null;
            pAsyncProps = 0;

            nint* propsVtbl = *(nint**)pProps;
            var getTitle  = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(propsVtbl + 6));
            var getArtist = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(propsVtbl + 9));

            nint hTitle = 0, hArtist = 0;
            _ = getTitle(pProps, &hTitle);
            _ = getArtist(pProps, &hArtist);

            string title = ConsumeHString(hTitle);
            string artist = ConsumeHString(hArtist);
            if (string.IsNullOrWhiteSpace(title))
                return null;

            string formatted = string.IsNullOrWhiteSpace(artist) ? $"♪ {title}" : $"♪ {title} — {artist}";
            return formatted.Length > 56 ? string.Concat(formatted.AsSpan(0, 55), "…") : formatted;
        }
        finally
        {
            if (pProps != 0) ReleaseCom(pProps);
            if (pAsyncProps != 0) CloseAndReleaseCom(pAsyncProps);
            if (pSession != 0) ReleaseCom(pSession);
        }
    }

    private static nint EnsureSessionManager()
    {
        lock (s_sync)
        {
            if (s_sessionManager != 0) return s_sessionManager;

            nint hClassId = 0;
            nint pFactory = 0;
            try
            {
                const string runtimeClass = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
                if (Win32Native.WindowsCreateString(runtimeClass, (uint)runtimeClass.Length, out hClassId) != 0 || hClassId == 0)
                    return 0;

                Guid iid = IidSmtcStatics;
                if (Win32Native.RoGetActivationFactory(hClassId, &iid, out pFactory) != 0 || pFactory == 0)
                    return 0;

                nint* factoryVtbl = *(nint**)pFactory;
                var requestAsync = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(factoryVtbl + 6));
                nint pAsyncMgr = 0;
                if (requestAsync(pFactory, &pAsyncMgr) != 0 || pAsyncMgr == 0)
                    return 0;

                if (AwaitWinRtAsyncOperation(pAsyncMgr, out nint pMgr) && pMgr != 0)
                    s_sessionManager = pMgr;

                return s_sessionManager;
            }
            finally
            {
                if (pFactory != 0) ReleaseCom(pFactory);
                if (hClassId != 0) _ = Win32Native.WindowsDeleteString(hClassId);
            }
        }
    }

    private static bool AwaitWinRtAsyncOperation(nint pAsyncOp, out nint pResult)
    {
        pResult = 0;
        nint pAsyncInfo = 0;
        try
        {
            nint* opVtbl = *(nint**)pAsyncOp;
            var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*opVtbl);
            Guid iidInfo = IidAsyncInfo;
            if (qi(pAsyncOp, &iidInfo, &pAsyncInfo) != 0 || pAsyncInfo == 0)
                return false;

            nint* infoVtbl = *(nint**)pAsyncInfo;
            var getStatus = (delegate* unmanaged[Stdcall]<nint, uint*, int>)(*(infoVtbl + 7));

            uint status = 0;
            for (int spin = 0; spin < 40; spin++)
            {
                if (getStatus(pAsyncInfo, &status) != 0) return false;
                if (status != 0) break;
                Thread.Sleep(15);
            }

            if (status != 1) return false;

            var getResults = (delegate* unmanaged[Stdcall]<nint, nint*, int>)(*(opVtbl + 8));
            nint localRes = 0;
            if (getResults(pAsyncOp, &localRes) == 0 && localRes != 0)
            {
                pResult = localRes;
                return true;
            }
            return false;
        }
        finally
        {
            if (pAsyncInfo != 0) ReleaseCom(pAsyncInfo);
            CloseAndReleaseCom(pAsyncOp);
        }
    }

    private static string ConsumeHString(nint hstr)
    {
        if (hstr == 0) return string.Empty;
        try
        {
            char* raw = Win32Native.WindowsGetStringRawBuffer(hstr, out uint len);
            return (raw != null && len > 0) ? new string(raw, 0, (int)len).Trim() : string.Empty;
        }
        finally
        {
            _ = Win32Native.WindowsDeleteString(hstr);
        }
    }

    private static void CloseAndReleaseCom(nint ptr)
    {
        if (ptr == 0) return;
        nint* vtbl = *(nint**)ptr;
        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*vtbl);
        Guid iidClosable = IidClosable;
        nint pClosable = 0;
        if (qi(ptr, &iidClosable, &pClosable) == 0 && pClosable != 0)
        {
            nint* closeVtbl = *(nint**)pClosable;
            var closeFn = (delegate* unmanaged[Stdcall]<nint, int>)(*(closeVtbl + 6));
            _ = closeFn(pClosable);
            ReleaseCom(pClosable);
        }
        ReleaseCom(ptr);
    }

    private static void ReleaseCom(nint ptr)
    {
        if (ptr == 0) return;
        nint* vtbl = *(nint**)ptr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)(*(vtbl + 2));
        _ = release(ptr);
    }
}