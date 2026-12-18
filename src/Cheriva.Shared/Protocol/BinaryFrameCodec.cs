using System.Buffers.Binary;

namespace Cheriva.Shared.Protocol;

public enum BinaryFrameKind : byte
{
    ScreenFrame = 0x01,
    InputEvent = 0x02,
    AudioFrame = 0x03,
    ParentVoiceFrame = 0x04,
    ChildMicFrame = 0x05,
    ChildCameraFrame = 0x06
}

/// <summary>
/// Compact binary envelope for high-frequency screen frames, audio chunks, and input events:
/// [0..1)   FrameKind (1 byte)
/// [1..17)  SessionId (16-byte GUID)
/// [17..21) SequenceNumber (4-byte uint32 little-endian)
/// [21..25) PayloadLength (4-byte int32 little-endian)
/// [25..N)  Payload bytes
/// </summary>
public static class BinaryFrameCodec
{
    public const int HeaderSize = 25;
    public const int MaxPayloadBytes = 8 * 1024 * 1024; // 8 MiB safety cap

    public static byte[] Encode(BinaryFrameKind kind, Guid sessionId, uint sequenceNumber, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadBytes)
            throw new ArgumentOutOfRangeException(nameof(payload), "Payload exceeds maximum frame size.");

        byte[] buffer = new byte[HeaderSize + payload.Length];
        buffer[0] = (byte)kind;
        sessionId.TryWriteBytes(buffer.AsSpan(1, 16));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(17, 4), sequenceNumber);
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(21, 4), payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static bool TryDecode(
        ReadOnlySpan<byte> frame,
        out BinaryFrameKind kind,
        out Guid sessionId,
        out uint sequenceNumber,
        out ReadOnlySpan<byte> payload)
    {
        kind = default;
        sessionId = default;
        sequenceNumber = 0;
        payload = default;

        if (frame.Length < HeaderSize)
            return false;

        byte rawKind = frame[0];
        if (!Enum.IsDefined(typeof(BinaryFrameKind), rawKind))
            return false;

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(frame.Slice(21, 4));
        if (payloadLength < 0 || payloadLength > MaxPayloadBytes || frame.Length != HeaderSize + payloadLength)
            return false;

        kind = (BinaryFrameKind)rawKind;
        sessionId = new Guid(frame.Slice(1, 16));
        sequenceNumber = BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(17, 4));
        payload = frame.Slice(HeaderSize, payloadLength);
        return true;
    }
}
