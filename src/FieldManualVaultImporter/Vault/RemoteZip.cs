using System.IO.Compression;
using System.Net;
using System.Text;

namespace FieldManualVaultImporter.Vault;

/// <summary>
/// Single Markdown files out of the Vault's Markdown archive (FieldManualVault_MD_2026-11.zip, about 800 MB), read with
/// HTTP range requests so only the chosen publications' text is transferred. The archive stores one zip per topic
/// (MD/&lt;Category&gt;/&lt;Topic&gt;.zip, uncompressed), each holding that topic's .md files. A file is reached through
/// both tables of contents, which are read once per run: a few small requests per topic, then one per file.
/// </summary>
public sealed class RemoteZip
{
    /// <summary>Bytes from..to (inclusive) of a file and the file's total size.</summary>
    public delegate Task<(byte[] Data, long Total)> RangeReader(string url, long from, long to, CancellationToken ct);

    private sealed record Entry(string Name, long HeaderOffset, long CompressedSize, long Size, int Method);

    /// <summary>A zip's byte span inside the file at its address (the whole file, or a topic zip inside the archive).</summary>
    private sealed record Span(long Start, long Length);

    private readonly RangeReader _range;
    private readonly Dictionary<string, long> _totals = new();
    private readonly Dictionary<string, Dictionary<string, Entry>> _directories = new();
    private readonly Dictionary<string, Span> _topics = new();

    public RemoteZip(RangeReader range) => _range = range;

    /// <summary>
    /// The file at <paramref name="member"/> as the index gives it (MD/Training &amp; Courses/Small-Unit Tactics.zip/TC 3-21.76 ….md)
    /// in the archive at <paramref name="url"/>.
    /// </summary>
    /// <exception cref="FileNotFoundException">The archive doesn't hold that file.</exception>
    /// <exception cref="InvalidDataException">The archive can't be read (an unexpected format).</exception>
    public async Task<byte[]> ReadAsync(string url, string member, CancellationToken ct)
    {
        var cut = member.IndexOf(".zip/", StringComparison.OrdinalIgnoreCase);
        if (cut < 0) throw new InvalidDataException($"Not a path inside a topic archive: {member}");
        var topicPath = member[..(cut + 4)];
        var name = member[(cut + 5)..];

        if (!_totals.TryGetValue(url, out var total))
            _totals[url] = total = (await _range(url, 0, 0, ct)).Total;
        var outer = await DirectoryAsync(url, url, new Span(0, total), ct);
        var topicKey = url + "|" + topicPath;
        if (!_topics.TryGetValue(topicKey, out var topic))
        {
            // The archive's entries sit under a top folder (FieldManualVault/MD/…): match by the end of the name.
            var entry = outer.Values.FirstOrDefault(e => e.Name.Equals(topicPath, StringComparison.Ordinal) || e.Name.EndsWith("/" + topicPath, StringComparison.Ordinal))
                        ?? throw new FileNotFoundException($"The Markdown archive has no {topicPath}.");
            if (entry.Method != 0) throw new InvalidDataException($"{topicPath} is compressed inside the archive.");
            _topics[topicKey] = topic = new Span(await DataStartAsync(url, new Span(0, total), entry, ct), entry.CompressedSize);
        }
        var inner = await DirectoryAsync(url, topicKey, topic, ct);
        if (!inner.TryGetValue(name, out var file) && !inner.TryGetValue(WebUtility.HtmlDecode(name), out file))
            throw new FileNotFoundException($"{topicPath} has no {name}.");
        return await ContentAsync(url, topic, file, ct);
    }

    /// <summary>The entries of the zip in <paramref name="span"/>, from its end-of-central-directory record and central directory.</summary>
    private async Task<Dictionary<string, Entry>> DirectoryAsync(string url, string key, Span span, CancellationToken ct)
    {
        if (_directories.TryGetValue(key, out var known)) return known;
        var tailLength = Math.Min(span.Length, 22 + 0xFFFF);
        var tail = await ExactAsync(url, span.Start + span.Length - tailLength, tailLength, ct);
        var end = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
            if (U32(tail, i) == 0x06054b50) { end = i; break; }
        if (end < 0) throw new InvalidDataException("No zip directory at the end of the archive.");
        long size = U32(tail, end + 12), offset = U32(tail, end + 16);
        if (size == 0xFFFFFFFF || offset == 0xFFFFFFFF || offset + size > span.Length) throw new InvalidDataException("Unsupported zip directory (zip64).");

        var cd = await ExactAsync(url, span.Start + offset, size, ct);
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        for (var p = 0; p + 46 <= cd.Length && U32(cd, p) == 0x02014b50;)
        {
            int method = U16(cd, p + 10), nameLength = U16(cd, p + 28), extraLength = U16(cd, p + 30), commentLength = U16(cd, p + 32);
            long compressed = U32(cd, p + 20), uncompressed = U32(cd, p + 24), header = U32(cd, p + 42);
            if (compressed == 0xFFFFFFFF || uncompressed == 0xFFFFFFFF || header == 0xFFFFFFFF) throw new InvalidDataException("Unsupported zip entry (zip64).");
            var name = Encoding.UTF8.GetString(cd, p + 46, nameLength);
            entries[name] = new Entry(name, header, compressed, uncompressed, method);
            p += 46 + nameLength + extraLength + commentLength;
        }
        return _directories[key] = entries;
    }

    /// <summary>Where an entry's data starts, after its local header (whose extra field can differ from the directory's).</summary>
    private async Task<long> DataStartAsync(string url, Span span, Entry e, CancellationToken ct)
    {
        var header = await ExactAsync(url, span.Start + e.HeaderOffset, 30, ct);
        if (U32(header, 0) != 0x04034b50) throw new InvalidDataException($"No local header for {e.Name}.");
        return span.Start + e.HeaderOffset + 30 + U16(header, 26) + U16(header, 28);
    }

    /// <summary>An entry's content in one request (its local header with some room for the extra field, then the data).</summary>
    private async Task<byte[]> ContentAsync(string url, Span span, Entry e, CancellationToken ct)
    {
        var at = span.Start + e.HeaderOffset;
        var guess = Math.Min(30 + Encoding.UTF8.GetByteCount(e.Name) + 512 + e.CompressedSize, span.Start + span.Length - at);
        var bytes = await ExactAsync(url, at, guess, ct);
        if (U32(bytes, 0) != 0x04034b50) throw new InvalidDataException($"No local header for {e.Name}.");
        var dataAt = 30 + U16(bytes, 26) + U16(bytes, 28);
        var data = dataAt + e.CompressedSize <= bytes.Length
            ? bytes.AsSpan(dataAt, (int)e.CompressedSize).ToArray()
            : await ExactAsync(url, at + dataAt, e.CompressedSize, ct);
        switch (e.Method)
        {
            case 0:
                return data;
            case 8:
                await using (var inflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress))
                {
                    var output = new MemoryStream((int)Math.Min(e.Size, int.MaxValue));
                    await inflate.CopyToAsync(output, ct);
                    if (output.Length != e.Size) throw new InvalidDataException($"{e.Name}: {output.Length:N0} bytes instead of {e.Size:N0}.");
                    return output.ToArray();
                }
            default:
                throw new InvalidDataException($"{e.Name}: unsupported compression ({e.Method}).");
        }
    }

    private async Task<byte[]> ExactAsync(string url, long from, long length, CancellationToken ct)
    {
        if (length <= 0) return Array.Empty<byte>();
        var (data, _) = await _range(url, from, from + length - 1, ct);
        if (data.Length != length) throw new IOException($"Expected {length:N0} bytes of the archive, got {data.Length:N0}.");
        return data;
    }

    private static int U16(byte[] b, int i) => b[i] | b[i + 1] << 8;

    private static long U32(byte[] b, int i) => (uint)(b[i] | b[i + 1] << 8 | b[i + 2] << 16 | b[i + 3] << 24);
}
