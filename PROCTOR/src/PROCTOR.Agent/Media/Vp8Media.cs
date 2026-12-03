using System.Diagnostics;
using System.Reflection;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;
using Vpx.Net;

// Compiled into the agent and, as a linked file, into the teacher app: both receive VP8 over
// WebRTC (the teacher watches students; a student watches the teacher's broadcast) and both send it.
namespace PROCTOR.Media;

/// <summary>
/// Rebuilds VP8 frames from RTP packets and hands out only frames that are safe to decode.
///
/// SIPSorcery's own framer appends payloads until the marker bit without looking at sequence
/// numbers, so one lost UDP packet becomes a short, corrupt frame. The managed VP8 decoder
/// (SIPSorcery.VP8) then reads outside its buffers: an AccessViolationException that no
/// <c>catch</c> can stop, which closed the teacher app (crash reports from 0.5.0, reproduced with a
/// 1280×720 stream missing one packet). Here a frame with any gap is dropped, and after a gap every
/// inter frame is dropped too until a complete keyframe resets the decoder.
/// </summary>
internal sealed class Vp8FrameAssembler
{
    private readonly int _maxFrameSize;
    private byte[] _buffer = new byte[64 * 1024];
    private int _length;
    private bool _inFrame, _intact, _haveSeq;
    private ushort _lastSeq;
    private uint _timestamp;

    public Vp8FrameAssembler(int maxFrameSize) => _maxFrameSize = maxFrameSize;

    /// <summary>True until the first complete keyframe, and again after any loss.</summary>
    public bool WaitingForKeyframe { get; private set; } = true;

    /// <summary>The caller dropped or failed to decode a frame: wait for a keyframe again.</summary>
    public void Discard() => WaitingForKeyframe = true;

    /// <summary>Add one RTP packet; returns a complete, decodable frame when this packet ends one.</summary>
    public byte[]? Add(ushort sequenceNumber, uint timestamp, bool marker, ReadOnlySpan<byte> payload)
    {
        if (_haveSeq)
        {
            var delta = (ushort)(sequenceNumber - _lastSeq);
            if (delta == 0 || delta >= 0x8000) return null;   // duplicate or late (reordered) packet
            if (delta != 1) Lost();                            // packets went missing
        }
        _haveSeq = true;
        _lastSeq = sequenceNumber;

        if (!TryParseDescriptor(payload, out var headerLength, out var startOfFrame))
        {
            Lost();
            _inFrame = false;
            return null;
        }

        if (startOfFrame)
        {
            if (_inFrame) Lost();   // the previous frame never ended: its last packet is missing
            _inFrame = true;
            _intact = true;
            _length = 0;
            _timestamp = timestamp;
        }
        else if (!_inFrame || timestamp != _timestamp)
        {
            Lost();                 // a continuation whose start we never saw
            _inFrame = false;
            return null;
        }

        if (_intact)
        {
            var data = payload[headerLength..];
            if (_length + data.Length > _maxFrameSize)
            {
                Lost();             // oversized: refuse rather than grow without bound
            }
            else
            {
                if (_length + data.Length > _buffer.Length)
                    Array.Resize(ref _buffer, Math.Min(_maxFrameSize, Math.Max(_buffer.Length * 2, _length + data.Length)));
                data.CopyTo(_buffer.AsSpan(_length));
                _length += data.Length;
            }
        }

        if (!marker) return null;
        _inFrame = false;
        if (!_intact || _length == 0) return null;

        var keyframe = (_buffer[0] & 0x01) == 0;   // VP8 frame tag: bit 0 clear on a keyframe
        if (keyframe) WaitingForKeyframe = false;
        else if (WaitingForKeyframe) return null;
        return _buffer.AsSpan(0, _length).ToArray();
    }

    private void Lost()
    {
        _intact = false;
        WaitingForKeyframe = true;
    }

    /// <summary>
    /// VP8 RTP payload descriptor (RFC 7741 §4.2). A frame starts where S is set on partition 0.
    /// </summary>
    internal static bool TryParseDescriptor(ReadOnlySpan<byte> payload, out int length, out bool startOfFrame)
    {
        length = 0;
        startOfFrame = false;
        if (payload.Length < 1) return false;

        var b0 = payload[0];
        var i = 1;
        if ((b0 & 0x80) != 0)                      // X: an extension byte follows
        {
            if (payload.Length < 2) return false;
            var x = payload[1];
            i = 2;
            if ((x & 0x80) != 0)                   // I: PictureID, 7 or 15 bits
            {
                if (payload.Length <= i) return false;
                i += (payload[i] & 0x80) != 0 ? 2 : 1;
            }
            if ((x & 0x40) != 0) i++;              // L: TL0PICIDX
            if ((x & 0x30) != 0) i++;              // T or K: TID / Y / KEYIDX
        }
        if (payload.Length <= i) return false;     // no VP8 data after the descriptor

        length = i;
        startOfFrame = (b0 & 0x10) != 0 && (b0 & 0x07) == 0;
        return true;
    }
}

/// <summary>
/// One VP8 decoder that can be disposed while packets are still arriving, and that really frees
/// its memory. In SIPSorcery.VP8 10.0.17 <c>VP8Codec.Dispose()</c> does nothing and the codec's
/// teardown is a stub, so every decoder's frame buffers (unmanaged: ≈7 MB at 1280×720, ≈14 MB at
/// 1920 px) stayed allocated for the life of the app; each stream switch or restart added another.
/// Dispose frees them under the same lock as <see cref="Decode"/>, so a free never lands mid-decode.
/// </summary>
internal sealed class Vp8Decoder : IDisposable
{
    private static readonly FieldInfo? ContextField =
        typeof(VP8Codec).GetField("_vp8Decoder", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly VP8Codec _codec = new();
    private readonly object _gate = new();
    private bool _disposed;

    public List<VideoFormat> SupportedFormats => _codec.SupportedFormats;

    /// <summary>Decode to BGR. Nothing comes out before the first keyframe, or after Dispose.</summary>
    public List<VideoSample> Decode(byte[] frame)
    {
        lock (_gate)
        {
            if (_disposed) return [];
            return _codec.DecodeVideo(frame, VideoPixelFormatsEnum.Bgr, VideoCodecsEnum.VP8).ToList();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            FreeFrameBuffers(_codec);
            _codec.Dispose();
        }
    }

    /// <summary>
    /// Release a codec's decoder frame buffers. Returns false (and leaves the memory alone) when the
    /// library's internals aren't the ones this was written against, so an upgrade can only leak,
    /// never crash; the unit tests pin that it still frees.
    /// </summary>
    internal static bool FreeFrameBuffers(VP8Codec codec)
    {
        try
        {
            if (ContextField?.GetValue(codec) is not vpx_codec_ctx_t context) return false;
            // Detach first: a later decode on this codec starts a fresh decoder instead of using freed memory.
            ContextField.SetValue(codec, null);
            if (context.priv?.yv12_frame_buffers?.pbi is { Length: > 0 } instances && instances[0]?.common is { } common)
            {
                alloccommon.vp8_de_alloc_frame_buffers(common);
                return true;
            }
        }
        catch
        {
            // Different internals: leaking is the safe failure.
        }
        return false;
    }
}

/// <summary>
/// The receive side of one VP8 video track: packets in, safe decoded frames out. While it waits for
/// a keyframe (after a loss) it asks the sender for one (RTCP PLI), at most once a second.
/// </summary>
internal sealed class Vp8Receiver : IDisposable
{
    private static readonly long KeyframeRequestInterval = Stopwatch.Frequency;   // 1 s

    private readonly RTCPeerConnection _pc;
    private readonly Vp8FrameAssembler _assembler;
    private readonly Vp8Decoder _decoder = new();
    private readonly Func<byte[], bool> _accept;
    private readonly Action<VideoSample> _onFrame;
    private readonly object _gate = new();
    private long _lastKeyframeRequest;

    /// <param name="accept">Last check before decoding (e.g. refuse an oversized keyframe).</param>
    /// <param name="onFrame">Each decoded BGR frame, on the network thread.</param>
    public Vp8Receiver(RTCPeerConnection pc, int maxFrameSize, Func<byte[], bool> accept, Action<VideoSample> onFrame)
    {
        _pc = pc;
        _assembler = new Vp8FrameAssembler(maxFrameSize);
        _accept = accept;
        _onFrame = onFrame;
    }

    public List<VideoFormat> SupportedFormats => _decoder.SupportedFormats;

    /// <summary>Feed every packet from <c>RTCPeerConnection.OnRtpPacketReceived</c>.</summary>
    public void OnRtpPacket(SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (media != SDPMediaTypesEnum.video) return;

        byte[]? frame;
        bool waiting;
        lock (_gate)
        {
            var h = packet.Header;
            frame = _assembler.Add(h.SequenceNumber, h.Timestamp, h.MarkerBit == 1, packet.GetPayloadBytes());
            if (frame is not null && !_accept(frame))
            {
                _assembler.Discard();
                frame = null;
            }
            waiting = _assembler.WaitingForKeyframe;
        }

        if (waiting) RequestKeyframe(packet.Header.SyncSource);
        if (frame is null) return;

        List<VideoSample> samples;
        try
        {
            samples = _decoder.Decode(frame);
        }
        catch
        {
            // The decoder's state is suspect after a managed failure: resync on a keyframe.
            lock (_gate) _assembler.Discard();
            RequestKeyframe(packet.Header.SyncSource);
            return;
        }
        foreach (var s in samples) _onFrame(s);
    }

    private void RequestKeyframe(uint mediaSsrc)
    {
        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _lastKeyframeRequest);
        if (last != 0 && now - last < KeyframeRequestInterval) return;
        if (Interlocked.CompareExchange(ref _lastKeyframeRequest, now, last) != last) return;
        Vp8Feedback.RequestKeyframe(_pc, mediaSsrc);
    }

    public void Dispose() => _decoder.Dispose();
}

/// <summary>Keyframe requests between a VP8 receiver and its sender (RTCP PLI, RFC 4585 §6.3.1).</summary>
internal static class Vp8Feedback
{
    /// <summary>Senders force a keyframe at most this often, however many viewers ask.</summary>
    public static readonly TimeSpan MinKeyframeGap = TimeSpan.FromSeconds(1);

    public static void RequestKeyframe(RTCPeerConnection pc, uint mediaSsrc)
    {
        try
        {
            var local = pc.VideoLocalTrack?.Ssrc ?? 0;
            pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(local, mediaSsrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch
        {
            // Not connected yet or closing: the next request will go out.
        }
    }

    /// <summary>True when an RTCP report from the receiver asks for a keyframe (PLI or FIR).</summary>
    public static bool IsKeyframeRequest(SDPMediaTypesEnum media, RTCPCompoundPacket report) =>
        media == SDPMediaTypesEnum.video
        && report.Feedback is { } feedback
        && feedback.Header.PacketType == RTCPReportTypesEnum.PSFB
        && feedback.Header.PayloadFeedbackMessageType is PSFBFeedbackTypesEnum.PLI or PSFBFeedbackTypesEnum.FIR;
}
