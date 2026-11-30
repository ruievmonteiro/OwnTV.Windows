using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv.Tests;

public class MpvStreamInfoTests
{
    [Fact]
    public void EmptyPropertiesLeaveEveryValueUnknown()
    {
        var info = MpvStreamInfo.FromProperties(new Dictionary<string, string>());
        Assert.Equal(StreamHdrMode.Unknown, info.Hdr);
        Assert.Equal(StreamInterlacing.Unknown, info.Interlacing);
        Assert.Equal(StreamDecoderKind.Unknown, info.Decoder);
        Assert.Equal(StreamAudioOutputKind.Unknown, info.AudioOutput);
        Assert.Null(info.Video);
        Assert.Null(info.Buffer);
    }

    [Fact]
    public void RealPropertiesDescribeTheStreamWithoutInventingGaps()
    {
        var values = new Dictionary<string, string>
        {
            ["file-format"] = "hls",
            ["video-codec"] = "h264",
            ["video-params/w"] = "1920",
            ["video-params/h"] = "1080",
            ["video-params/color-trc"] = "smpte2084",
            ["video-params/interlaced"] = "no",
            ["container-fps"] = "25",
            ["video-bitrate"] = "4500000",
            ["audio-codec"] = "eac3",
            ["audio-params/channel-count"] = "6",
            ["audio-params/sample-rate"] = "48000",
            ["hwdec-current"] = "d3d11va",
            ["audio-out"] = "wasapi",
            ["demuxer-cache-state"] = """{"cache-duration": 12.5, "cache-bytes": 4096}""",
        };

        var info = MpvStreamInfo.FromProperties(
            values,
            "https://user:secret@cdn.example/live.m3u8?token=abc",
            passthrough: true,
            liveBuffer: "balanced · 2/8s");

        Assert.Equal("hls", info.Format);
        Assert.Equal("https://cdn.example/live.m3u8", info.Source);
        Assert.Equal("1920×1080 · h264 · 25 fps", info.Video);
        Assert.Equal(StreamHdrMode.Hdr10Pq, info.Hdr);
        Assert.Equal(StreamInterlacing.Progressive, info.Interlacing);
        Assert.Equal(StreamDecoderKind.Hardware, info.Decoder);
        Assert.Equal("V 4500 kb/s", info.Bitrate);
        Assert.Equal("eac3 · 6 ch · 48 kHz", info.Audio);
        Assert.Equal(StreamAudioOutputKind.Passthrough, info.AudioOutput);
        Assert.Equal("12.5s", info.Buffer);
        Assert.Equal("balanced · 2/8s", info.LiveBuffer);
        Assert.Null(info.DecoderName);
    }

    [Fact]
    public void SoftwareFallbackAndHlgAreReported()
    {
        var info = MpvStreamInfo.FromProperties(new Dictionary<string, string>
        {
            ["video-format"] = "yuv420p",
            ["hwdec-current"] = "no",
            ["video-params/colorspace"] = "arib-std-b67",
            ["video-params/interlaced"] = "yes",
            ["audio-codec"] = "aac",
        });

        Assert.Equal(StreamDecoderKind.Software, info.Decoder);
        Assert.Equal(StreamHdrMode.Hlg, info.Hdr);
        Assert.Equal(StreamInterlacing.NotDeinterlaced, info.Interlacing);
        Assert.Equal(StreamAudioOutputKind.Pcm, info.AudioOutput);
        Assert.Equal("yuv420p", info.Video);
    }

    [Fact]
    public void NamedDecoderKeepsOnlyItsName()
    {
        var info = MpvStreamInfo.FromProperties(new Dictionary<string, string>
        {
            ["video-codec"] = "hevc",
            ["hwdec-current"] = "custom-vulkan",
        });

        Assert.Equal(StreamDecoderKind.Named, info.Decoder);
        Assert.Equal("custom-vulkan", info.DecoderName);
    }
}
