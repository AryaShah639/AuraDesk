using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using AuraDesk.Shared.Models;

namespace AuraDesk.Shared.Ipc;

public static class ControlPipeNames
{
    public const string ManagerToCore = "AuraDesk_Ctrl_MgrToCore";
    public const string CoreToWorker  = "AuraDesk_Ctrl_CoreToWeb";
    public const string WorkerToCore  = "AuraDesk_Ctrl_WebToCore";
}

public static class ControlPipeChannel
{
    private const int MaxFrameBytes = 256 * 1024;

    public static async Task SendOnceAsync(string pipeName, PipeEnvelope message, int connectTimeoutMs = 250, CancellationToken ct = default)
    {
        await using NamedPipeClientStream client = new(
            serverName: ".",
            pipeName: pipeName,
            direction: PipeDirection.Out,
            options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        await client.ConnectAsync(connectTimeoutMs, ct).ConfigureAwait(false);
        await WriteFrameAsync(client, message, ct).ConfigureAwait(false);
    }

    public static Task RunServerLoopAsync(string pipeName, Func<PipeEnvelope, ValueTask> onMessage, CancellationToken ct)
    {
        // Keep two overlapped pipe instances listening so back-to-back clients do not block on reconnect.
        return Task.WhenAll(
            RunSingleAcceptorAsync(pipeName, onMessage, ct),
            RunSingleAcceptorAsync(pipeName, onMessage, ct));
    }

    private static async Task RunSingleAcceptorAsync(string pipeName, Func<PipeEnvelope, ValueTask> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await using NamedPipeServerStream server = new(
                pipeName: pipeName,
                direction: PipeDirection.In,
                maxNumberOfServerInstances: NamedPipeServerStream.MaxAllowedServerInstances,
                transmissionMode: PipeTransmissionMode.Byte,
                options: PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

            while (server.IsConnected && !ct.IsCancellationRequested)
            {
                PipeEnvelope? msg = await ReadFrameAsync(server, ct).ConfigureAwait(false);
                if (msg is null) break;
                await onMessage(msg).ConfigureAwait(false);
            }
        }
    }

    public static async ValueTask WriteFrameAsync(Stream stream, PipeEnvelope message, CancellationToken ct = default)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, AuraDeskPipeJsonContext.Default.PipeEnvelope);
        if (payload.Length > MaxFrameBytes)
            throw new InvalidOperationException($"IPC frame exceeds {MaxFrameBytes} bytes.");

        byte[] header = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), payload.Length);
            await stream.WriteAsync(header.AsMemory(0, 4), ct).ConfigureAwait(false);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    public static async ValueTask<PipeEnvelope?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        byte[] header = ArrayPool<byte>.Shared.Rent(4);
        try
        {
            if (!await TryReadExactAsync(stream, header.AsMemory(0, 4), ct).ConfigureAwait(false))
                return null;

            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            if (length <= 0 || length > MaxFrameBytes)
                return null;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                if (!await TryReadExactAsync(stream, buffer.AsMemory(0, length), ct).ConfigureAwait(false))
                    return null;

                return JsonSerializer.Deserialize(
                    buffer.AsSpan(0, length),
                    AuraDeskPipeJsonContext.Default.PipeEnvelope);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }
    }

    private static async ValueTask<bool> TryReadExactAsync(Stream stream, Memory<byte> target, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < target.Length)
        {
            int n = await stream.ReadAsync(target[totalRead..], ct).ConfigureAwait(false);
            if (n == 0) return false;
            totalRead += n;
        }
        return true;
    }
}

public sealed class PropertyDeltaConflator : IAsyncDisposable
{
    private readonly string _pipeName;
    private readonly ConcurrentDictionary<(string WallpaperId, string Key), string> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pumpTask;

    public PropertyDeltaConflator(string pipeName)
    {
        _pipeName = pipeName;
        _pumpTask = Task.Run(PumpLoopAsync);
    }

    public void EnqueueLatest(string wallpaperId, string key, string value)
    {
        _pending[(wallpaperId, key)] = value;
    }

    private async Task PumpLoopAsync()
    {
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(16)); // Strict 60 Hz ceiling
        try
        {
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                if (_pending.IsEmpty) continue;
                foreach (var kvp in _pending)
                {
                    if (_pending.TryRemove(kvp.Key, out string? latestVal))
                    {
                        try
                        {
                            await ControlPipeChannel.SendOnceAsync(_pipeName, new PipeEnvelope
                            {
                                Command = PipeCommandKind.UpdatePropertyDelta,
                                WallpaperId = kvp.Key.WallpaperId,
                                PropertyKey = kvp.Key.Key,
                                PropertyValue = latestVal
                            }, connectTimeoutMs: 50, _cts.Token).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Drop transient frame if listener is restarting; zero disk wear.
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        await _pumpTask.ConfigureAwait(false);
        _cts.Dispose();
    }
}
