using System.Globalization;
using System.Text.Json;
using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv;

/// <summary>
/// Turns raw mpv property strings into the typed overlay contract. Kept independent of libmpv so
/// the mapping can be tested without a native player.
/// </summary>
public static class MpvStreamInfo
{
    public static StreamInfo Empty { get; } = new();

    public static StreamInfo FromProperties(
        IReadOnlyDictionary<string, string> values,
        string? sourceUrl = null,
        bool passthrough = false,
        string? liveBuffer = null)
    {
        var format = Get(values, "file-format") ?? Get(values, "demuxer-format");
        var videoCodec = Get(values, "video-codec") ?? Get(values, "video-format");
        var width = ParseLong(Get(values, "video-params/w"));
        var height = ParseLong(Get(values, "video-params/h"));
        var fps = ParseDouble(Get(values, "container-fps")) ?? ParseDouble(Get(values, "estimated-vf-fps"));
        var video = BuildVideo(width, height, videoCodec, fps);
        var hdr = DetectHdr(
            Get(values, "video-params/color-trc"),
            Get(values, "video-params/colorspace"),
            Get(values, "video-params/color-primaries"));
        var interlacing = DetectInterlacing(Get(values, "video-params/interlaced"));
        var decoderName = Get(values, "hwdec-current");
        var decoder = ClassifyDecoder(decoderName);
        var bitrate = BuildBitrate(
            ParseDouble(Get(values, "video-bitrate")),
            ParseDouble(Get(values, "audio-bitrate")));

        var audioCodec = Get(values, "audio-codec");
        var channels = ParseLong(Get(values, "audio-params/channel-count"));
        var sampleRate = ParseDouble(Get(values, "audio-params/sample-rate"));
        var audio = BuildAudio(audioCodec, channels, sampleRate);
        var audioName = Get(values, "audio-out") ?? Get(values, "current-ao");
        var audioOutput = ClassifyAudioOutput(audioCodec, passthrough);
        var buffer = ReadBuffer(Get(values, "demuxer-cache-state"));

        return new StreamInfo(
            Format: format,
            Source: RedactSource(sourceUrl),
            Video: video,
            Hdr: hdr,
            Interlacing: interlacing,
            Bitrate: bitrate,
            Decoder: decoder,
            DecoderName: decoder == StreamDecoderKind.Named ? decoderName : null,
            Audio: audio,
            AudioOutput: audioOutput,
            AudioOutputName: audioName,
            Buffer: buffer,
            LiveBuffer: liveBuffer);
    }

    private static string? Get(IReadOnlyDictionary<string, string> values, string name) =>
        values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0
            ? parsed
            : null;

    private static bool? ParseFlag(string? value) => value?.ToLowerInvariant() switch
    {
        "yes" or "true" or "1" => true,
        "no" or "false" or "0" => false,
        _ => null,
    };

    private static string? BuildVideo(long? width, long? height, string? codec, double? fps)
    {
        var parts = new List<string>();
        if (width is > 0 && height is > 0)
        {
            parts.Add($"{width}×{height}");
        }

        if (!string.IsNullOrWhiteSpace(codec))
        {
            parts.Add(codec);
        }

        if (fps is > 0)
        {
            parts.Add(fps.Value.ToString("0.##", CultureInfo.InvariantCulture) + " fps");
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static StreamHdrMode DetectHdr(params string?[] values)
    {
        var text = string.Join(" ", values.Where(value => !string.IsNullOrWhiteSpace(value)))
            .ToLowerInvariant();
        if (text.Contains("smpte2084", StringComparison.Ordinal) || text.Contains("pq", StringComparison.Ordinal))
        {
            return StreamHdrMode.Hdr10Pq;
        }

        if (text.Contains("arib-std-b67", StringComparison.Ordinal) || text.Contains("hlg", StringComparison.Ordinal))
        {
            return StreamHdrMode.Hlg;
        }

        return string.IsNullOrWhiteSpace(text) ? StreamHdrMode.Unknown : StreamHdrMode.Sdr;
    }

    private static StreamInterlacing DetectInterlacing(string? value) => ParseFlag(value) switch
    {
        false => StreamInterlacing.Progressive,
        true => StreamInterlacing.NotDeinterlaced,
        _ => StreamInterlacing.Unknown,
    };

    private static StreamDecoderKind ClassifyDecoder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return StreamDecoderKind.Unknown;
        }

        if (name.Equals("no", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return StreamDecoderKind.Software;
        }

        var lower = name.ToLowerInvariant();
        return lower.Contains("dxva") || lower.Contains("d3d11") || lower.Contains("vaapi") ||
               lower.Contains("videotoolbox") || lower.Contains("mediacodec") || lower.Contains("cuda")
            ? StreamDecoderKind.Hardware
            : StreamDecoderKind.Named;
    }

    private static string? BuildBitrate(double? video, double? audio)
    {
        var parts = new List<string>();
        if (video is > 0)
        {
            parts.Add("V " + (video.Value / 1000d).ToString("0", CultureInfo.InvariantCulture) + " kb/s");
        }

        if (audio is > 0)
        {
            parts.Add("A " + (audio.Value / 1000d).ToString("0", CultureInfo.InvariantCulture) + " kb/s");
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static string? BuildAudio(string? codec, long? channels, double? sampleRate)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(codec))
        {
            parts.Add(codec);
        }

        if (channels is > 0)
        {
            parts.Add(channels.Value.ToString(CultureInfo.InvariantCulture) + " ch");
        }

        if (sampleRate is > 0)
        {
            parts.Add((sampleRate.Value / 1000d).ToString("0.#", CultureInfo.InvariantCulture) + " kHz");
        }

        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    private static StreamAudioOutputKind ClassifyAudioOutput(string? codec, bool passthrough)
    {
        if (string.IsNullOrWhiteSpace(codec))
        {
            return StreamAudioOutputKind.Unknown;
        }

        var value = codec.ToLowerInvariant();
        var canPassThrough = value is "ac3" or "eac3" or "dts" or "dts-hd" or "truehd" ||
                             value.Contains("ac3", StringComparison.Ordinal) ||
                             value.Contains("dts", StringComparison.Ordinal);
        return passthrough && canPassThrough
            ? StreamAudioOutputKind.Passthrough
            : StreamAudioOutputKind.Pcm;
    }

    private static string? ReadBuffer(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("cache-duration", out var duration) &&
                duration.TryGetDouble(out var seconds) && seconds >= 0)
            {
                return seconds.ToString("0.#", CultureInfo.InvariantCulture) + "s";
            }

            if (root.TryGetProperty("cache-bytes", out var bytes) && bytes.TryGetInt64(out var count) && count > 0)
            {
                return (count / (1024d * 1024d)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            }
        }
        catch (JsonException)
        {
            // A property update can arrive while mpv is still assembling the object.
        }

        return null;
    }

    private static string? RedactSource(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = string.IsNullOrEmpty(uri.Host)
            ? string.Empty
            : uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var path = string.IsNullOrWhiteSpace(uri.AbsolutePath) ? string.Empty : uri.AbsolutePath;
        return $"{uri.Scheme}://{host}{path}";
    }
}
