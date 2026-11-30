namespace OwnTV.Application.Ports;

/// <summary>Stream qualities that can be reported by mpv.</summary>
public enum StreamHdrMode
{
    Unknown,
    Sdr,
    Hdr10Pq,
    Hlg,
}

/// <summary>Whether the picture is interlaced and who removes the combing.</summary>
public enum StreamInterlacing
{
    Unknown,
    Progressive,
    DeinterlacedByPlayer,
    DeinterlacedByDevice,
    NotDeinterlaced,
}

public enum StreamDecoderKind
{
    Unknown,
    Hardware,
    Software,
    Named,
}

public enum StreamAudioOutputKind
{
    Unknown,
    Passthrough,
    DecodedInApp,
    Pcm,
}

/// <summary>
/// Typed values for the technical stream overlay. Empty fields stay empty until mpv reports the
/// property: the UI must never invent a value for a stream it cannot inspect.
/// </summary>
public sealed record StreamInfo(
    string Engine = "mpv",
    string? Format = null,
    string? Source = null,
    string? Video = null,
    StreamHdrMode Hdr = StreamHdrMode.Unknown,
    StreamInterlacing Interlacing = StreamInterlacing.Unknown,
    string? Bitrate = null,
    StreamDecoderKind Decoder = StreamDecoderKind.Unknown,
    string? DecoderName = null,
    string? Audio = null,
    StreamAudioOutputKind AudioOutput = StreamAudioOutputKind.Unknown,
    string? AudioOutputName = null,
    string? Buffer = null,
    string? LiveBuffer = null);
