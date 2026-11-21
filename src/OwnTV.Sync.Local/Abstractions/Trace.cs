namespace OwnTV.Sync.Local.Abstractions;

public enum TraceDirection
{
    Request,
    Response
}

/// <summary>
/// Redacted protocol capture used for reverse engineering and maintenance.
/// Implementations must strip secrets, PINs, passwords, nonces and signatures.
/// </summary>
public interface IRedactedTrace
{
    void Write(TraceDirection direction, string path, ReadOnlySpan<byte> body);
}
