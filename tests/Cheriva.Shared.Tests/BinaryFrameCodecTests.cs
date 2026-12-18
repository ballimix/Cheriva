using Cheriva.Shared.Protocol;
using Xunit;

namespace Cheriva.Shared.Tests;

public sealed class BinaryFrameCodecTests
{
    [Fact]
    public void EncodeAndDecode_RoundTripsScreenFrame()
    {
        var sessionId = Guid.NewGuid();
        byte[] payload = [1, 2, 3, 4, 255, 128];

        byte[] encoded = BinaryFrameCodec.Encode(BinaryFrameKind.ScreenFrame, sessionId, 42, payload);

        Assert.True(BinaryFrameCodec.TryDecode(
            encoded,
            out var kind,
            out var decodedSession,
            out uint seq,
            out var decodedPayload));

        Assert.Equal(BinaryFrameKind.ScreenFrame, kind);
        Assert.Equal(sessionId, decodedSession);
        Assert.Equal(42u, seq);
        Assert.Equal(payload, decodedPayload.ToArray());
    }

    [Fact]
    public void TryDecode_RejectsTruncatedOrCorruptFrames()
    {
        Assert.False(BinaryFrameCodec.TryDecode(new byte[10], out _, out _, out _, out _));

        byte[] valid = BinaryFrameCodec.Encode(BinaryFrameKind.InputEvent, Guid.NewGuid(), 1, [9, 8]);
        valid[0] = 0x7F; // invalid frame kind
        Assert.False(BinaryFrameCodec.TryDecode(valid, out _, out _, out _, out _));
    }
}
