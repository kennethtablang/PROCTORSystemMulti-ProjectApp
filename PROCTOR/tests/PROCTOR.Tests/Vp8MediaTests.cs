using PROCTOR.Media;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;

namespace PROCTOR.Tests;

/// <summary>
/// Only complete VP8 frames reach the decoder. A frame missing a lost packet made the managed decoder
/// read outside its buffers (AccessViolationException: the teacher app closed), so these pin that
/// gaps, stray continuations and everything after a loss are held back until a keyframe.
/// </summary>
public class Vp8FrameAssemblerTests
{
    private const uint Ts1 = 3000, Ts2 = 6000, Ts3 = 9000;

    // VP8 frame tag: bit 0 clear on a keyframe, set on an inter frame.
    private static byte[] Keyframe(int size) => Frame(size, 0x00);
    private static byte[] InterFrame(int size) => Frame(size, 0x01);

    private static byte[] Frame(int size, byte tag)
    {
        var f = new byte[size];
        new Random(size).NextBytes(f);
        f[0] = (byte)((f[0] & ~1) | tag);
        return f;
    }

    /// <summary>Split like SIPSorcery: 1-byte descriptor (S bit on the first packet), marker on the last.</summary>
    private static List<(ushort Seq, uint Ts, bool Marker, byte[] Payload)> Packetize(byte[] frame, ref ushort seq, uint ts, int chunk = 100)
    {
        var packets = new List<(ushort, uint, bool, byte[])>();
        for (var off = 0; off < frame.Length; off += chunk)
        {
            var len = Math.Min(chunk, frame.Length - off);
            var p = new byte[len + 1];
            p[0] = (byte)(off == 0 ? 0x10 : 0x00);
            Buffer.BlockCopy(frame, off, p, 1, len);
            packets.Add((seq++, ts, off + len >= frame.Length, p));
        }
        return packets;
    }

    private static List<byte[]> Feed(Vp8FrameAssembler asm, IEnumerable<(ushort Seq, uint Ts, bool Marker, byte[] Payload)> packets)
    {
        var frames = new List<byte[]>();
        foreach (var (seq, ts, marker, payload) in packets)
            if (asm.Add(seq, ts, marker, payload) is { } f) frames.Add(f);
        return frames;
    }

    [Fact]
    public void Complete_frames_come_out_intact()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 65530;   // also crosses the 16-bit wrap
        var key = Keyframe(450);
        var inter = InterFrame(250);

        var frames = Feed(asm, Packetize(key, ref seq, Ts1).Concat(Packetize(inter, ref seq, Ts2)));

        Assert.Equal(2, frames.Count);
        Assert.Equal(key, frames[0]);
        Assert.Equal(inter, frames[1]);
        Assert.False(asm.WaitingForKeyframe);
    }

    [Fact]
    public void Inter_frames_wait_for_the_first_keyframe()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 1;
        Assert.Empty(Feed(asm, Packetize(InterFrame(300), ref seq, Ts1)));
        Assert.True(asm.WaitingForKeyframe);
    }

    [Fact]
    public void A_lost_packet_drops_the_frame_and_everything_until_the_next_keyframe()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 100;
        Feed(asm, Packetize(Keyframe(300), ref seq, Ts1));

        var damaged = Packetize(InterFrame(450), ref seq, Ts2);
        damaged.RemoveAt(2);                                   // a packet lost in the middle
        Assert.Empty(Feed(asm, damaged));
        Assert.True(asm.WaitingForKeyframe);

        Assert.Empty(Feed(asm, Packetize(InterFrame(250), ref seq, Ts3)));   // intact, but refers to the lost frame

        var key = Keyframe(350);
        var frames = Feed(asm, Packetize(key, ref seq, Ts3 + 3000));
        Assert.Equal(key, Assert.Single(frames));
        Assert.False(asm.WaitingForKeyframe);
    }

    [Fact]
    public void A_lost_last_packet_never_emits_the_frame()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 7;
        Feed(asm, Packetize(Keyframe(300), ref seq, Ts1));

        var damaged = Packetize(InterFrame(450), ref seq, Ts2);
        damaged.RemoveAt(damaged.Count - 1);                   // the marker packet is gone
        var next = Packetize(InterFrame(250), ref seq, Ts3);

        Assert.Empty(Feed(asm, damaged.Concat(next)));
        Assert.True(asm.WaitingForKeyframe);
    }

    [Fact]
    public void A_lost_keyframe_is_never_half_decoded()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 40;
        var damaged = Packetize(Keyframe(500), ref seq, Ts1);
        damaged.RemoveAt(1);
        Assert.Empty(Feed(asm, damaged));
        Assert.True(asm.WaitingForKeyframe);
    }

    [Fact]
    public void Duplicate_and_late_packets_are_ignored()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 10;
        var key = Keyframe(350);                               // 4 packets
        var packets = Packetize(key, ref seq, Ts1);
        var noisy = new List<(ushort, uint, bool, byte[])> { packets[0], packets[0], packets[1], packets[0], packets[2], packets[3] };

        Assert.Equal(key, Assert.Single(Feed(asm, noisy)));
        Assert.False(asm.WaitingForKeyframe);
    }

    [Fact]
    public void Joining_mid_frame_waits_for_a_clean_start()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 500;
        var first = Packetize(Keyframe(300), ref seq, Ts1);
        var key = Keyframe(320);
        var frames = Feed(asm, first.Skip(1).Concat(Packetize(key, ref seq, Ts2)));
        Assert.Equal(key, Assert.Single(frames));
    }

    [Fact]
    public void Oversized_frames_are_refused()
    {
        var asm = new Vp8FrameAssembler(1_000);
        ushort seq = 1;
        Assert.Empty(Feed(asm, Packetize(Keyframe(5_000), ref seq, Ts1)));
        Assert.True(asm.WaitingForKeyframe);

        var key = Keyframe(900);
        Assert.Equal(key, Assert.Single(Feed(asm, Packetize(key, ref seq, Ts2))));
    }

    [Fact]
    public void Discard_waits_for_the_next_keyframe()
    {
        var asm = new Vp8FrameAssembler(1_000_000);
        ushort seq = 1;
        Feed(asm, Packetize(Keyframe(300), ref seq, Ts1));
        asm.Discard();
        Assert.Empty(Feed(asm, Packetize(InterFrame(200), ref seq, Ts2)));
    }

    [Theory]
    [InlineData(new byte[] { 0x10, 0xAA }, 1, true)]                          // S, PID 0
    [InlineData(new byte[] { 0x00, 0xAA }, 1, false)]                         // continuation
    [InlineData(new byte[] { 0x11, 0xAA }, 1, false)]                         // S on partition 1: not a frame start
    [InlineData(new byte[] { 0x90, 0x80, 0x05, 0xAA }, 3, true)]              // X, I with 7-bit PictureID
    [InlineData(new byte[] { 0x90, 0x80, 0x85, 0x01, 0xAA }, 4, true)]        // X, I with 15-bit PictureID
    [InlineData(new byte[] { 0x90, 0xF0, 0x05, 0x01, 0x02, 0xAA }, 5, true)]  // X, I, L, T/K
    public void Payload_descriptor_is_parsed(byte[] payload, int length, bool start)
    {
        Assert.True(Vp8FrameAssembler.TryParseDescriptor(payload, out var len, out var s));
        Assert.Equal(length, len);
        Assert.Equal(start, s);
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x10 })]                // descriptor without data
    [InlineData(new byte[] { 0x90 })]                // X set, extension byte missing
    [InlineData(new byte[] { 0x90, 0x80 })]          // I set, PictureID missing
    public void Truncated_descriptors_are_rejected(byte[] payload) =>
        Assert.False(Vp8FrameAssembler.TryParseDescriptor(payload, out _, out _));
}

/// <summary>
/// SIPSorcery.VP8's own Dispose doesn't free a decoder (≈7 MB per 1280×720 stream leaked on every
/// switch or restart). These pin that <see cref="Vp8Decoder"/> still reaches the frame buffers in
/// the pinned library version, so an upgrade that moves them fails here instead of leaking quietly.
/// </summary>
public class Vp8DecoderTests
{
    private static byte[] EncodedKeyframe(int w, int h)
    {
        using var enc = new VP8Codec();
        enc.ForceKeyFrame();
        return enc.EncodeVideo(w, h, new byte[w * h * 4], VideoPixelFormatsEnum.Bgra, VideoCodecsEnum.VP8);
    }

    [Fact]
    public void Frees_the_frame_buffers()
    {
        using var codec = new VP8Codec();
        Assert.NotEmpty(codec.DecodeVideo(EncodedKeyframe(320, 240), VideoPixelFormatsEnum.Bgr, VideoCodecsEnum.VP8));

        Assert.True(Vp8Decoder.FreeFrameBuffers(codec));
        Assert.False(Vp8Decoder.FreeFrameBuffers(codec));   // already released: nothing left to free
    }

    [Fact]
    public void Decodes_until_disposed_then_returns_nothing()
    {
        var key = EncodedKeyframe(320, 240);
        var decoder = new Vp8Decoder();
        var sample = Assert.Single(decoder.Decode(key));
        Assert.Equal(320u, sample.Width);
        Assert.Equal(240u, sample.Height);

        decoder.Dispose();
        decoder.Dispose();   // idempotent
        Assert.Empty(decoder.Decode(key));
    }
}
