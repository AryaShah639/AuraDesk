using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using AuraDesk.Shared.Models;

namespace AuraDesk.Shared.Ipc;

public sealed unsafe class TelemetryMmfStore : IDisposable
{
    public const string MapName = @"Local\AuraDesk_TelemetryMmf";
    public const int CapacityBytes = 4096;
    private const uint MagicHeader = 0x41555241; // 'AURA'
    private const int LayoutVersion = 2;
    private const int PayloadOffset = 16;

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private bool _disposed;

    public TelemetryMmfStore()
    {
        _mmf = MemoryMappedFile.CreateOrOpen(MapName, CapacityBytes, MemoryMappedFileAccess.ReadWrite);
        _accessor = _mmf.CreateViewAccessor(0, CapacityBytes, MemoryMappedFileAccess.ReadWrite);
    }

    public void Publish(in RuntimeStatusSnapshot snapshot)
    {
        if (_disposed) return;

        byte* basePtr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            uint* magicPtr = (uint*)basePtr;
            int* verPtr = (int*)(basePtr + 4);
            long* seqPtr = (long*)(basePtr + 8);
            RuntimeStatusSnapshot* dataPtr = (RuntimeStatusSnapshot*)(basePtr + PayloadOffset);

            // SeqLock begin: increment sequence to ODD
            long nextOdd = Interlocked.Increment(ref *seqPtr);
            if ((nextOdd & 1) == 0)
                Interlocked.Increment(ref *seqPtr);

            *magicPtr = MagicHeader;
            *verPtr = LayoutVersion;
            Unsafe.WriteUnaligned(dataPtr, snapshot);

            // SeqLock commit: memory barrier + increment sequence to EVEN
            Interlocked.MemoryBarrier();
            Interlocked.Increment(ref *seqPtr);
        }
        finally
        {
            if (basePtr != null)
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public bool TryRead(out RuntimeStatusSnapshot snapshot)
    {
        snapshot = default;
        if (_disposed) return false;

        byte* basePtr = null;
        _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
        try
        {
            uint* magicPtr = (uint*)basePtr;
            int* verPtr = (int*)(basePtr + 4);
            long* seqPtr = (long*)(basePtr + 8);
            RuntimeStatusSnapshot* dataPtr = (RuntimeStatusSnapshot*)(basePtr + PayloadOffset);

            for (int spin = 0; spin < 8; spin++)
            {
                long seqStart = Volatile.Read(ref *seqPtr);
                if (seqStart == 0 || (seqStart & 1) != 0)
                {
                    Thread.SpinWait(16);
                    continue;
                }

                if (*magicPtr != MagicHeader || *verPtr != LayoutVersion)
                    return false;

                RuntimeStatusSnapshot candidate = Unsafe.ReadUnaligned<RuntimeStatusSnapshot>(dataPtr);
                Interlocked.MemoryBarrier();

                long seqEnd = Volatile.Read(ref *seqPtr);
                if (seqStart == seqEnd)
                {
                    snapshot = candidate;
                    return true;
                }
            }

            return false;
        }
        finally
        {
            if (basePtr != null)
                _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _accessor.Dispose();
        _mmf.Dispose();
    }
}