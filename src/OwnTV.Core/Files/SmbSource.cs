namespace OwnTV.Core.Files;

/// <summary>
/// An SMB server folder as configured by the user (Core 1.0.73 <c>SmbAddress</c> over a
/// <c>DownloadServerProfile</c> root): <c>smb://host/share/base/...</c>, or <c>smb3://</c> when the
/// share must be encrypted. Deliberately carries **no password**: credentials travel separately in
/// <see cref="SmbCredentials"/> and live in memory only (Core seals them in the Android Keystore;
/// Windows has no equivalent vault in this codebase, so nothing secret is persisted here).
/// </summary>
public sealed record SmbSource(
    string Host,
    string Share,
    IReadOnlyList<string> BaseSegments,
    string? Username = null,
    bool Encrypted = false)
{
    /// <summary>The share root as a UNC path (<c>\\host\share[\base...]</c>).</summary>
    public string RootUncPath => ToUncPath([]);

    /// <summary>
    /// Builds the UNC path for <paramref name="segments"/> below this source's base folder,
    /// validating every segment with Core's SMB rules.
    /// </summary>
    public string ToUncPath(IReadOnlyList<string> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var all = BaseSegments.Concat(segments).ToList();
        if (all.Any(segment => !IsValidSegment(segment)))
        {
            throw new ArgumentException("Invalid SMB path segment.", nameof(segments));
        }

        var path = $"\\\\{Host}\\{Share}";
        return all.Count == 0 ? path : path + "\\" + string.Join("\\", all);
    }

    /// <summary>
    /// Core segment rule (<c>SmbAddress.valid</c> over <c>DownloadServer.validSegment</c>): non-blank,
    /// not "." or "..", no <c>/</c>, <c>\</c> or control characters, none of <c>:*?"&lt;&gt;|</c>, and
    /// not ending in a dot or space.
    /// </summary>
    public static bool IsValidSegment(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value is not ("." or "..")
        && !value.Any(ch => ch is '/' or '\\' || ch < 32 || ":*?\"<>|".Contains(ch))
        && !value.EndsWith('.')
        && !value.EndsWith(' ');

    /// <summary>
    /// Parses an <c>smb://</c>/<c>smb3://</c> root (Core <c>SmbAddress.parse</c>): credentials embedded
    /// in the authority, backslashes, queries and fragments are refused rather than guessed at.
    /// </summary>
    public static SmbSource Parse(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var schemeEnd = root.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            throw new ArgumentException("SMB root must start with smb:// or smb3://.", nameof(root));
        }

        var prefix = root[..schemeEnd].ToLowerInvariant();
        if (prefix is not ("smb" or "smb3"))
        {
            throw new ArgumentException("SMB root must start with smb:// or smb3://.", nameof(root));
        }

        var raw = root[(schemeEnd + 3)..];
        var authority = raw.Split('/')[0];
        if (raw.Contains('\\') || authority.Contains('@') || authority.Contains(':')
            || raw.Contains('?') || raw.Contains('#'))
        {
            throw new ArgumentException("SMB root is malformed.", nameof(root));
        }

        var parts = raw.TrimEnd('/').Split('/');
        if (parts.Length < 2 || parts.Any(string.IsNullOrWhiteSpace) || !IsValidSegment(parts[0]))
        {
            // parts[0] is the host: validSegment's character rules apply to it the same way.
            throw new ArgumentException("SMB root needs a host and a share.", nameof(root));
        }

        if (!IsValidSegment(parts[1]) || parts.Skip(2).Any(segment => !IsValidSegment(segment)))
        {
            throw new ArgumentException("SMB root contains an invalid path segment.", nameof(root));
        }

        return new SmbSource(parts[0], parts[1], parts.Skip(2).ToList(), Encrypted: prefix == "smb3");
    }
}

/// <summary>
/// Optional sign-in for an SMB share, held in memory only for the duration of an operation.
/// Never persisted and never logged (Core <c>AuthenticationContext</c> over the sealed password).
/// The username may carry a domain as <c>DOMAIN\user</c>.
/// </summary>
public sealed record SmbCredentials(string? Username, string? Password)
{
    /// <summary>
    /// Safe by construction: the password is always redacted, so interpolating or logging this
    /// record can never leak it (the username is kept — it is not a secret in the Core model).
    /// </summary>
    public override string ToString() =>
        $"SmbCredentials {{ Username = {Username ?? ""}, Password = *** }}";
}

/// <summary>
/// The share refused the sign-in. The message names the server and share only — never the
/// username or password that were tried.
/// </summary>
public sealed class SmbAuthenticationException(string host, string share)
    : Exception($"SMB authentication failed for \\\\{host}\\{share}.");
