using Microsoft.Win32;
using AuraDesk.Core.Interop;
using AuraDesk.Shared.Diagnostics;

namespace AuraDesk.Core.System;

internal static unsafe class GpuAdapterGuard
{
    private static readonly Guid IidDxgiFactory1 = new("770AAE78-F26F-4DBA-A829-253C83D1B387");

    public static bool EnforceLowPowerGpuAndCheckMux(string coreExePath, string workerExePath, BoundedLogWriter log)
    {
        // 1. Kernel DXGI iGPU Pinning (GpuPreference=1; = Power Saving GPU) prior to launching WebView2
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences", writable: true);
            if (key is not null)
            {
                EnsureGpuPrefValue(key, Path.GetFullPath(coreExePath));
                EnsureGpuPrefValue(key, Path.GetFullPath(workerExePath));
            }
        }
        catch (Exception ex)
        {
            log.Warn($"GpuAdapterGuard registry write skipped: {ex.Message}");
        }

        // 2. One-shot non-device-opening DXGI adapter descriptor query (never wakes D3cold dGPUs!)
        Guid iid = IidDxgiFactory1;
        if (Win32Native.CreateDXGIFactory1(&iid, out nint pFactory) != 0 || pFactory == 0)
            return false;

        try
        {
            nint* factoryVtbl = *(nint**)pFactory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryVtbl[12];

            int hwAdapters = 0;
            bool hasIntegratedVendor = false;
            bool singleHighVramDiscrete = false;

            for (uint idx = 0; idx < 8; idx++)
            {
                nint pAdapter = 0;
                int hr = enumAdapters1(pFactory, idx, &pAdapter);
                if (hr == Win32Native.DXGI_ERROR_NOT_FOUND || pAdapter == 0)
                    break;

                try
                {
                    nint* adapterVtbl = *(nint**)pAdapter;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, Win32Native.DXGI_ADAPTER_DESC1*, int>)adapterVtbl[10];

                    Win32Native.DXGI_ADAPTER_DESC1 desc = default;
                    if (getDesc1(pAdapter, &desc) == 0 && (desc.Flags & Win32Native.DXGI_ADAPTER_FLAG_SOFTWARE) == 0)
                    {
                        hwAdapters++;
                        string name = new(desc.Description);
                        double vramGb = desc.DedicatedVideoMemory / (1024.0 * 1024.0 * 1024.0);
                        log.Info($"DXGI Adapter[{idx}]: '{name}' (Vendor=0x{desc.VendorId:X4}, DedicatedVRAM={vramGb:F2} GB)");

                        // Intel (0x8086) or AMD APU/Radeon (0x1002 with <= 4GB UMA carveout)
                        if (desc.VendorId == 0x8086 || (desc.VendorId == 0x1002 && vramGb <= 4.1))
                            hasIntegratedVendor = true;

                        if (desc.VendorId == 0x10DE && vramGb > 3.5)
                            singleHighVramDiscrete = true;
                    }
                }
                finally
                {
                    ReleaseComPtr(pAdapter);
                }
            }

            bool isDgpuMuxOnly = hwAdapters == 1 && !hasIntegratedVendor && singleHighVramDiscrete;
            log.Info($"DXGI Topology Check: HwAdapters={hwAdapters}, DgpuMuxOnly={isDgpuMuxOnly}");
            return isDgpuMuxOnly;
        }
        finally
        {
            ReleaseComPtr(pFactory);
        }
    }

    private static void EnsureGpuPrefValue(RegistryKey key, string exeFullPath)
    {
        const string desired = "GpuPreference=1;";
        if (key.GetValue(exeFullPath) is not string existing || !existing.Contains("GpuPreference=1;", StringComparison.OrdinalIgnoreCase))
        {
            key.SetValue(exeFullPath, desired, RegistryValueKind.String);
        }
    }

    private static void ReleaseComPtr(nint ptr)
    {
        if (ptr == 0) return;
        nint* vtbl = *(nint**)ptr;
        var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2];
        _ = release(ptr);
    }
}