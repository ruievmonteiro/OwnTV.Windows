using System.Globalization;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Ports;
using SharpCompress.Compressors.Xz;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>Streaming XMLTV reader for standalone EPG feeds. Channel ids are stored lowercased, as the guide reads them.</summary>
public sealed class XmltvEpgSource(HttpClient http) : IXmltvEpgSource
{
    public async Task<EpgBatch> FetchAsync(
        long sourceId,
        string url,
        string? userAgent,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrWhiteSpace(userAgent)) request.Headers.UserAgent.ParseAdd(userAgent);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var rawStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var stream = MaybeDecompress(rawStream, ct);

        var fetched = DateTimeOffset.UtcNow;
        var programmes = new List<Programme>();
        var dedupe = new FeedDedupe();
        var settings = new XmlReaderSettings
        {
            Async = true,
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(stream, settings);
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element ||
                !string.Equals(reader.LocalName, "programme", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var channel = (reader.GetAttribute("channel") ?? string.Empty).Trim().ToLowerInvariant();
            var start = ParseStamp(reader.GetAttribute("start"));
            var stop = ParseStamp(reader.GetAttribute("stop"));
            if (channel.Length == 0 || start is null || stop is null || stop <= start) continue;

            string? title = null;
            string? description = null;
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                if (reader.NodeType == XmlNodeType.EndElement &&
                    string.Equals(reader.LocalName, "programme", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;
                var name = reader.LocalName.ToLowerInvariant();
                if (name is "title" or "desc")
                {
                    var value = (await ReadElementTextAsync(reader, ct).ConfigureAwait(false)).Trim();
                    if (name == "title") title = value;
                    else description = value;
                }
            }
            if (string.IsNullOrWhiteSpace(title)) continue;
            if (!dedupe.Accept(channel, start.Value.ToUnixTimeMilliseconds(), stop.Value.ToUnixTimeMilliseconds(), title)) continue;
            programmes.Add(new Programme(channel, start.Value, stop.Value, title, description, null, sourceId));
        }

        return new EpgBatch(programmes, fetched);
    }

    /// <summary>
    /// Reads the text content of the current (title/desc) element, leaving the reader on its
    /// end element. ReadElementContentAsStringAsync cannot be used here: it leaves the reader
    /// on the NEXT sibling node, so the following element (usually &lt;desc&gt; after &lt;title&gt;)
    /// would be skipped by the caller's next ReadAsync.
    /// </summary>
    private static async Task<string> ReadElementTextAsync(XmlReader reader, CancellationToken ct)
    {
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        var depth = 1;
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when !reader.IsEmptyElement:
                    depth++;
                    break;
                case XmlNodeType.EndElement:
                    if (--depth == 0)
                    {
                        return text.ToString();
                    }
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    text.Append(reader.Value);
                    break;
            }
        }

        return text.ToString();
    }

    // FD 37 7A 58 5A 00, the start of every XZ file (Core XmltvParser parity).
    private static ReadOnlySpan<byte> XzMagic => [0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00];

    // 128 MiB, twice what the largest standard XZ preset (xz -9) needs to unpack (Core limit).
    private const ulong XzDictionaryLimitBytes = 128UL * 1024 * 1024;

    // Bound for buffering the compressed input before handing it to the XZ decoder.
    private const long XzCompressedLimitBytes = 256L * 1024 * 1024;

    // Bound for the fully decompressed guide held in memory for the XML parser.
    private const long XzDecompressedLimitBytes = 512L * 1024 * 1024;

    /// <summary>
    /// Unpacks gzip/XZ streams detected by magic bytes (read ahead without consuming beyond a
    /// small prefix buffer), or returns the stream unchanged. XZ dictionary size is validated
    /// from the first block header before the decoder allocates it.
    /// </summary>
    internal static Stream MaybeDecompress(Stream input, CancellationToken ct = default)
    {
        var header = new byte[12 + 1024];
        var read = 0;
        while (read < header.Length)
        {
            var r = input.Read(header, read, header.Length - read);
            if (r <= 0)
            {
                break;
            }

            read += r;
        }

        var prefix = header.AsSpan(0, read).ToArray();
        var concatenated = new PrefixStream(prefix, input);
        if (read >= 2 && prefix[0] == 0x1F && prefix[1] == 0x8B)
        {
            return new GZipStream(concatenated, CompressionMode.Decompress);
        }

        if (read >= XzMagic.Length && prefix.AsSpan(0, XzMagic.Length).SequenceEqual(XzMagic))
        {
            ValidateXzDictionaryLimit(prefix);
            // SharpCompress tracks block offsets via the input stream's Position/Length, which a
            // prefix-concat stream cannot report accurately (it can silently lose output). Buffer
            // the compressed input (bounded) and decode from a seekable memory stream instead;
            // the decompressed output still streams into the XML parser.
            var buffered = new MemoryStream();
            var chunk = new byte[81920];
            int copied;
            while ((copied = concatenated.Read(chunk, 0, chunk.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                buffered.Write(chunk, 0, copied);
                if (buffered.Length > XzCompressedLimitBytes)
                {
                    buffered.Dispose();
                    throw new InvalidDataException("XZ guide exceeds the 256 MiB compressed-size limit.");
                }
            }

            concatenated.Dispose();
            buffered.Position = 0;

            // SharpCompress's XZStream loses the element after a ReadElementContentAsString
            // call when fed straight into XmlReader (zero-length reads at block boundaries are
            // treated as element-content EOF). Decompress fully (bounded) first; the XML parser
            // then streams over the already-unpacked bytes, and FetchAsync materializes the
            // programme list either way.
            var decompressed = new MemoryStream();
            using (var xz = new XZStream(buffered))
            {
                var xzChunk = new byte[81920];
                int xzRead;
                while ((xzRead = xz.Read(xzChunk, 0, xzChunk.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    decompressed.Write(xzChunk, 0, xzRead);
                    if (decompressed.Length > XzDecompressedLimitBytes)
                    {
                        decompressed.Dispose();
                        throw new InvalidDataException("XZ guide exceeds the 512 MiB decompressed-size limit.");
                    }
                }
            }

            decompressed.Position = 0;
            return decompressed;
        }

        return concatenated;
    }

    private static void ValidateXzDictionaryLimit(ReadOnlySpan<byte> header)
    {
        // Stream header (12 bytes) then the first block header: indicator byte gives its size
        // in 4-byte units; flags byte encodes filter count and optional size fields.
        if (header.Length < 14)
        {
            throw new InvalidDataException("Truncated XZ stream header.");
        }

        var position = 12 + 1; // skip the block-header size indicator
        var flags = header[position++];
        var filterCount = (flags & 0x03) + 1;
        if ((flags & 0x40) != 0)
        {
            _ = ReadXzVarint(header, ref position);
        }

        if ((flags & 0x80) != 0)
        {
            _ = ReadXzVarint(header, ref position);
        }

        for (var filter = 0; filter < filterCount; filter++)
        {
            var filterId = ReadXzVarint(header, ref position);
            var propertiesSize = ReadXzVarint(header, ref position);
            if (propertiesSize > int.MaxValue || position + (long)propertiesSize > header.Length)
            {
                throw new InvalidDataException("Truncated XZ block header.");
            }

            if (filterId == 0x21 && propertiesSize >= 1) // LZMA2: first property byte encodes dictionary size
            {
                var property = header[position];
                ulong dictionarySize = property == 40
                    ? ulong.MaxValue
                    : (ulong)(2 + (property & 0x01)) << (property / 2 + 11);
                if (dictionarySize > XzDictionaryLimitBytes)
                {
                    throw new InvalidDataException(
                        $"XZ dictionary size {dictionarySize} bytes exceeds the 128 MiB limit.");
                }
            }

            position += (int)propertiesSize;
        }
    }

    private static ulong ReadXzVarint(ReadOnlySpan<byte> buffer, ref int position)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            if (position >= buffer.Length)
            {
                throw new InvalidDataException("Truncated XZ block header.");
            }

            var b = buffer[position++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new InvalidDataException("Invalid XZ variable-length integer.");
            }
        }
    }

    /// <summary>Read-only stream that serves a peeked prefix first, then the inner stream.</summary>
    private sealed class PrefixStream(byte[] prefix, Stream inner) : Stream
    {
        private int _position;
        private long _served;
        private readonly long? _knownLength = ComputeKnownLength(prefix, inner);

        private static long? ComputeKnownLength(byte[] prefix, Stream inner)
        {
            try
            {
                // The peek already consumed prefix.Length bytes from inner.
                return prefix.Length + Math.Max(0, inner.Length - prefix.Length);
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _knownLength ?? _served;

        public override long Position
        {
            get => _served;
            set
            {
                if (value != _served)
                {
                    throw new NotSupportedException();
                }
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position < prefix.Length)
            {
                var copied = Math.Min(buffer.Length, prefix.Length - _position);
                prefix.AsSpan(_position, copied).CopyTo(buffer);
                _position += copied;
                _served += copied;
                return copied;
            }

            var read = inner.Read(buffer);
            _served += read;
            return read;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await ReadAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < prefix.Length)
            {
                var copied = Math.Min(buffer.Length, prefix.Length - _position);
                prefix.AsMemory(_position, copied).CopyTo(buffer);
                _position += copied;
                _served += copied;
                return copied;
            }

            var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            _served += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    internal static DateTimeOffset? ParseStamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        // NOTE: the 14-digit stamp must not go through Int32 parsing (it overflows); digit-check only.
        if (value.Length >= 14 && value.AsSpan(0, 14).ToArray().All(char.IsDigit))
        {
            var date = value[..14];
            var zone = value.Length > 15 ? value[14..].Replace(" ", string.Empty) : "+0000";
            if (DateTimeOffset.TryParseExact(
                    date + zone,
                    "yyyyMMddHHmmsszzz",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed))
            {
                return parsed.ToUniversalTime();
            }
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var fallback)
            ? fallback.ToUniversalTime()
            : null;
    }
}
