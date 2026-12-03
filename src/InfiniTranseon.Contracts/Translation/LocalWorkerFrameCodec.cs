using System.Buffers.Binary;
using System.Text.Json;

namespace InfiniTranseon.Contracts.Translation;

/// <summary>
/// The local worker's wire frame, used by both ends: a little-endian length, then that many bytes
/// of JSON, at most <see cref="LocalWorkerProtocol.MaximumFrameBytes"/>.
/// </summary>
public static class LocalWorkerFrameCodec
{
    public static async ValueTask WriteAsync<T>(
        Stream stream,
        T value,
        CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length is < 2 or > LocalWorkerProtocol.MaximumFrameBytes)
            throw new InvalidDataException("Local worker frame length is invalid.");
        byte[] header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<T> ReadAsync<T>(
        Stream stream,
        CancellationToken cancellationToken)
    {
        byte[] header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 2 or > LocalWorkerProtocol.MaximumFrameBytes)
            throw new InvalidDataException("Local worker frame length is invalid.");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(payload) ??
                throw new InvalidDataException("Local worker frame is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Local worker frame is malformed.", exception);
        }
    }
}
