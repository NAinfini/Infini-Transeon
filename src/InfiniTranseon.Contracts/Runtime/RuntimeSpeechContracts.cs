using System.Buffers.Binary;
using System.Text;

namespace InfiniTranseon.Contracts.Runtime;

/// <summary>One line for EngineHost to read aloud. An empty voice id selects the system default voice.</summary>
public sealed record RuntimeSpeechRequest(string Text, string VoiceId);

/// <summary>
/// Control operation 2 on ControlRequest/ControlResponse: EngineHost reads the text aloud with
/// Windows.Media.SpeechSynthesis and answers once playback started (no error) or with a stable
/// error code. Voice ids are <c>Windows.Media.SpeechSynthesis.VoiceInformation.Id</c> values.
/// </summary>
public static class RuntimeSpeechPayloadCodec
{
    public const int SchemaVersion = RuntimeManualOcrPayloadCodec.SchemaVersion;
    public const byte Operation = 2;
    public const int RequestHeaderBytes = 12;
    public const int AcknowledgementFixedBytes = 12;

    public static byte[] EncodeRequest(RuntimeSpeechRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Text);
        ArgumentNullException.ThrowIfNull(request.VoiceId);
        int voiceBytes = Encoding.UTF8.GetByteCount(request.VoiceId);
        int textBytes = Encoding.UTF8.GetByteCount(request.Text);
        byte[] payload = new byte[checked(RequestHeaderBytes + voiceBytes + textBytes)];
        BinaryPrimitives.WriteInt32LittleEndian(payload, SchemaVersion);
        payload[4] = Operation;
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(6), checked((ushort)voiceBytes));
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), textBytes);
        Encoding.UTF8.GetBytes(request.VoiceId, payload.AsSpan(RequestHeaderBytes));
        Encoding.UTF8.GetBytes(request.Text, payload.AsSpan(RequestHeaderBytes + voiceBytes));
        return payload;
    }

    /// <summary>Returns null when playback started, otherwise the host's error code.</summary>
    public static string? DecodeAcknowledgement(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < AcknowledgementFixedBytes ||
            BinaryPrimitives.ReadInt32LittleEndian(payload) != SchemaVersion ||
            payload[4] != Operation ||
            BinaryPrimitives.ReadInt32LittleEndian(payload[8..]) !=
                payload.Length - AcknowledgementFixedBytes)
            throw new InvalidDataException("Speech acknowledgement is invalid.");
        return payload.Length == AcknowledgementFixedBytes
            ? null
            : Encoding.ASCII.GetString(payload[AcknowledgementFixedBytes..]);
    }
}
