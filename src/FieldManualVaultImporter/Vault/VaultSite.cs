using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace FieldManualVaultImporter.Vault;

/// <summary>
/// The site answered with a bot check (Cloudflare challenge) instead of the page or file. The run pauses; the program
/// never answers it. The user can complete it in the built-in browser, which then sends that host's requests.
/// </summary>
public sealed class VaultBlockedException : Exception
{
    public VaultBlockedException(string url) : base("The site asked for a browser check (Cloudflare).") => Url = url;

    /// <summary>What was being read: the check is completed on this address.</summary>
    public string Url { get; }

    /// <summary>The file server challenged (not the Vault's pages).</summary>
    public bool IsFile => !new Uri(Url).Host.Equals(new Uri(VaultSite.Base).Host, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A page the sitemap lists that carries no publication (a Vault page such as the FAQ).</summary>
public sealed class NotAPublicationException : Exception
{
    public NotAPublicationException() : base("Not a publication page.") { }
}

/// <summary>
/// The Vault's index: its release (2026-11) and address, how many publications it lists, the collection of each page it
/// matched, and each publication's collection and file checksums by its id.
/// </summary>
/// <param name="MarkdownUrl">The Markdown archive of the same release, when the Download All page was read and links to one.</param>
public sealed record VaultIndex(string Release, string Url, int Rows, Dictionary<string, string> CollectionBySlug, Dictionary<string, IndexEntry> ById,
                                string? MarkdownUrl = null);

/// <summary>
/// One publication in the index: its collection, category and topic (family, group), the path of its Markdown file
/// in the Markdown archive, and the SHA-256 (lower-case hex) of each file, by format (PDF, EPUB, MD).
/// </summary>
public sealed record IndexEntry(string Collection, Dictionary<string, string> Sha256, string Family = "", string Group = "", string? MarkdownPath = null);

/// <summary>
/// Reads the T.REX ARMS Field Manual Vault the way a visitor does: each publication's page, whose HTML carries its details for hydration. robots.txt allows these pages and disallows the
/// site's data endpoints (/api, __data.json), which aren't used. One page request at a time, at least a second apart.
/// The publications come from the Vault's sitemap, and their collections from the index.csv the Download All page
/// links to: robots.txt disallows the searches and filters (/field-manual-vault?…), which aren't used either.
/// </summary>
public sealed partial class VaultSite : IDisposable
{
    public const string Base = "https://www.trex-arms.com";

    private readonly HttpClient _http;
    private DateTime _lastPage = DateTime.MinValue;

    public VaultSite()
    {
        _http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
        }) { Timeout = Timeout.InfiniteTimeSpan };
        var version = typeof(VaultSite).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "1";
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("FieldManualVaultImporter", version));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(personal library import; one request at a time)"));
    }

    public HttpClient Http => _http;

    /// <summary>The built-in browser in which the user completed a check, if any.</summary>
    public IBrowserFetcher? Browser { get; init; }
    /// <summary>The Vault's pages are read through <see cref="Browser"/> (they were challenged).</summary>
    public bool PagesThroughBrowser { get; init; }
    /// <summary>The files are downloaded through <see cref="Browser"/> (the file server was challenged).</summary>
    public bool FilesThroughBrowser { get; init; }
    /// <summary>After any challenge, everything goes slower: two seconds between pages and between files.</summary>
    public bool Slow => PagesThroughBrowser || FilesThroughBrowser;

    private TimeSpan PageGap => TimeSpan.FromSeconds(Slow ? 2 : 1);

    public void Dispose() => _http.Dispose();

    // ------------------------------------------------------------------ pages

    private async Task<string> PageAsync(string pathAndQuery, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var wait = _lastPage + PageGap - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            _lastPage = DateTime.UtcNow;
            if (PagesThroughBrowser && Browser != null)
            {
                var r = await Browser.GetAsync(Base + pathAndQuery, null, null, binary: false, ct);
                if (r.Mitigated || IsChallengePage(r.Text ?? "")) throw new VaultBlockedException(Base + pathAndQuery);
                if (r.Status is 429 or 503 or 0 && attempt < 4)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30 * attempt), ct);
                    continue;
                }
                if (r.Status is < 200 or >= 300) throw new HttpRequestException($"Response status code does not indicate success: {r.Status}.", null, (HttpStatusCode)r.Status);
                return r.Text ?? "";
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                using var response = await _http.GetAsync(Base + pathAndQuery, timeout.Token);
                ThrowIfChallenge(response, Base + pathAndQuery);
                if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable && attempt < 4)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30 * attempt), ct);
                    continue;
                }
                response.EnsureSuccessStatusCode();
                var html = await response.Content.ReadAsStringAsync(timeout.Token);
                if (IsChallengePage(html)) throw new VaultBlockedException(Base + pathAndQuery);
                return html;
            }
            catch (Exception e) when (attempt < 4 && !ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException
                                      && (e as HttpRequestException)?.StatusCode is null or >= HttpStatusCode.InternalServerError)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
            }
        }
    }

    public static void ThrowIfChallenge(HttpResponseMessage response, string url)
    {
        if (response.Headers.TryGetValues("cf-mitigated", out var v) && v.Any(x => x.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
            throw new VaultBlockedException(url);
    }

    public static bool IsChallengePage(string html) =>
        html.Length < 60_000 && (html.Contains("<title>Just a moment", StringComparison.OrdinalIgnoreCase) || html.Contains("cf-chl-", StringComparison.Ordinal));

    /// <summary>
    /// The number of publications in each collection, from the statistics the Vault's page carries
    /// (stats:{total:…,by_collection:{current:…}}), or null if they can't be read.
    /// </summary>
    public async Task<Dictionary<string, int>?> CountsAsync(CancellationToken ct)
    {
        var html = await PageAsync("/field-manual-vault", ct);
        var at = html.IndexOf("by_collection:{", StringComparison.Ordinal);
        if (at < 0 || JsLiteral.Parse(html, at + "by_collection:".Length) is not Dictionary<string, object?> stats) return null;
        var counts = Collections.All.Where(c => stats.GetValueOrDefault(c.Key) is long).ToDictionary(c => c.Key, c => (int)(long)stats[c.Key]!);
        return counts.Count == Collections.All.Length ? counts : null;
    }

    /// <summary>Pages of the Vault that aren't publications.</summary>
    private static readonly HashSet<string> VaultPages = new(StringComparer.OrdinalIgnoreCase) { "all", "faq", "download", "ai", "citations" };

    /// <summary>The slug of every publication page the Vault's sitemap lists, in its order.</summary>
    public async Task<List<string>> SitemapAsync(CancellationToken ct)
    {
        var xml = await PageAsync("/sitemap-vault.xml", ct);
        var slugs = SitemapLoc().Matches(xml).Select(m => m.Groups[1].Value).Where(s => !VaultPages.Contains(s)).Distinct().ToList();
        if (slugs.Count == 0) throw new FormatException("The Vault's sitemap lists no publications.");
        return slugs;
    }

    /// <summary>
    /// The collection of each publication, from the index.csv the Download All page links to (one row per publication),
    /// or null when that page links to none. The index has no page slugs: a row belongs to the page whose slug is its
    /// designation and edition month ("TC 3-21.76", 2025-09 → tc-3-21-76-2025-09). Only one-to-one matches are kept;
    /// the other publications' pages are read to learn their collection.
    /// </summary>
    public async Task<VaultIndex?> IndexAsync(IReadOnlyCollection<string> slugs, CancellationToken ct)
    {
        var page = await PageAsync("/field-manual-vault/download", ct);
        if (IndexLink().Match(page) is not { Success: true } link) return null;
        var index = await LoadIndexAsync(WebUtility.HtmlDecode(link.Groups[1].Value), slugs, ct);
        return MarkdownLink().Match(page) is { Success: true } md ? index with { MarkdownUrl = WebUtility.HtmlDecode(md.Groups[1].Value) } : index;
    }

    /// <summary>
    /// The index at <paramref name="url"/> (on the file server, which doesn't challenge the program: a paused run gets it
    /// again without the Vault's pages). Besides the collections it gives the SHA-256 of each publication's files, by the
    /// publication's id, which its page also carries.
    /// </summary>
    public async Task<VaultIndex> LoadIndexAsync(string url, IReadOnlyCollection<string> slugs, CancellationToken ct)
    {
        var rows = Csv(await FileTextAsync(url, ct));
        if (rows.Count < 2) throw new FormatException("The index is empty.");
        var header = rows[0].Select((name, i) => (name, i)).ToDictionary(c => c.name.Trim(), c => c.i, StringComparer.OrdinalIgnoreCase);
        if (!header.TryGetValue("id", out var id) || !header.TryGetValue("designation", out var designation)
            || !header.TryGetValue("edition_date", out var date) || !header.TryGetValue("collection", out var collection))
            throw new FormatException("The index has unexpected columns.");
        // sha256_pdf, sha256_epub, sha256_md: the checksum of each format's file.
        int? Column(string name) => header.TryGetValue(name, out var i) ? i : null;
        var (familyColumn, groupColumn, markdownColumn) = (Column("family"), Column("group"), Column("md_path"));
        string Field(string[] row, int? column) => column is { } c ? WebUtility.HtmlDecode(row[c]).Trim() : "";
        var hashColumns = header.Where(h => h.Key.StartsWith("sha256_", StringComparison.OrdinalIgnoreCase))
            .Select(h => (Format: h.Key["sha256_".Length..].ToUpperInvariant(), Column: h.Value)).ToList();

        var byKey = new Dictionary<string, List<string>>();
        var byId = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        foreach (var row in rows.Skip(1).Where(r => r.Length == rows[0].Length))
        {
            var d = row[date];
            var key = SlugKey(WebUtility.HtmlDecode(row[designation]) + " " + d[..Math.Min(7, d.Length)]);
            if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new();
            list.Add(row[collection].Trim());
            var hashes = hashColumns.Where(h => Sha256Hex().IsMatch(row[h.Column].Trim()))
                .ToDictionary(h => h.Format, h => row[h.Column].Trim().ToLowerInvariant());
            // md_path stays as written: the archive's file names carry the same entities (&lt;SANITIZED&gt; ….md).
            var markdown = markdownColumn is { } mc && row[mc].Trim().Length > 0 ? row[mc].Trim() : null;
            byId[row[id].Trim()] = new IndexEntry(row[collection].Trim(), hashes, Field(row, familyColumn), Field(row, groupColumn), markdown);
        }
        var bySlug = slugs.Where(s => byKey.TryGetValue(s, out var c) && c.Count == 1).ToDictionary(s => s, s => byKey[s][0]);
        var release = new Uri(url).Segments is { Length: >= 2 } seg ? seg[^2].TrimEnd('/') : "";
        return new VaultIndex(release, url, rows.Count - 1, bySlug, byId);
    }

    /// <summary>Lower case, every run of other characters as one hyphen: how the Vault turns names into slugs.</summary>
    public static string SlugKey(string s) => NotSlug().Replace(s.ToLowerInvariant(), "-").Trim('-');

    /// <summary>
    /// Bytes <paramref name="from"/>..<paramref name="to"/> (inclusive) of a file on the file server, and the file's size:
    /// through the built-in browser once that host has challenged. A server that ignores the range is an error (the
    /// whole archive would come).
    /// </summary>
    public async Task<(byte[] Data, long Total)> RangeAsync(string url, long from, long to, CancellationToken ct)
    {
        if (FilesThroughBrowser && Browser != null)
        {
            var r = await Browser.GetAsync(url, from, to, binary: true, ct);
            if (r.Mitigated || (r.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ?? false)) throw new VaultBlockedException(url);
            if (r.Status != 206 || r.Data == null)
                throw new HttpRequestException($"Range request answered with {r.Status}.", null, (HttpStatusCode)r.Status);
            return (r.Data, TotalOf(r.ContentRange));
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(from, to);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        ThrowIfChallenge(response, url);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw new HttpRequestException($"Range request answered with {(int)response.StatusCode}.", null, response.StatusCode);
        return (await response.Content.ReadAsByteArrayAsync(timeout.Token), response.Content.Headers.ContentRange?.Length ?? 0);
    }

    /// <summary>"bytes 0-0/786808339" → 786808339.</summary>
    private static long TotalOf(string? contentRange) =>
        contentRange is { } cr && cr.LastIndexOf('/') is var slash and > 0 && long.TryParse(cr[(slash + 1)..], out var total) ? total : 0;

    /// <summary>A text file from the file server: through the built-in browser once that host has challenged.</summary>
    private async Task<string> FileTextAsync(string url, CancellationToken ct)
    {
        if (FilesThroughBrowser && Browser != null)
        {
            var r = await Browser.GetAsync(url, null, null, binary: false, ct);
            if (r.Mitigated || IsChallengePage(r.Text ?? "")) throw new VaultBlockedException(url);
            if (r.Status is < 200 or >= 300) throw new HttpRequestException($"Response status code does not indicate success: {r.Status}.", null, (HttpStatusCode)r.Status);
            return r.Text ?? "";
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        using var response = await _http.GetAsync(url, timeout.Token);
        ThrowIfChallenge(response, url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>RFC 4180 CSV: quoted fields may hold commas, doubled quotes and line breaks.</summary>
    public static List<string[]> Csv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new System.Text.StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString());
                field.Clear();
                rows.Add(row.ToArray());
                row.Clear();
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row.ToArray()); }
        return rows;
    }

    /// <summary>Reads a publication's page into <paramref name="m"/>.</summary>
    /// <exception cref="NotAPublicationException">The sitemap lists a Vault page that isn't a publication.</exception>
    public async Task ReadManualAsync(VaultManual m, CancellationToken ct)
    {
        var html = await PageAsync("/field-manual-vault/" + m.Slug, ct);
        var at = html.IndexOf("data:{pub:{", StringComparison.Ordinal);
        if (at < 0) throw new NotAPublicationException();
        if (JsLiteral.Parse(html, at + "data:{pub:".Length) is not Dictionary<string, object?> pub) throw new FormatException("Unreadable publication data.");

        m.Id = Str(pub, "id") ?? m.Slug;
        if (Str(pub, "collection") is { } collection) m.Collection = collection;
        m.Designation = Str(pub, "designation") ?? "";
        m.PubType = Str(pub, "pub_type") ?? "";
        m.Branch = Str(pub, "branch") ?? "";
        m.BranchLabel = Str(pub, "branch_label") ?? Culture.TextInfo.ToTitleCase(m.Branch);
        m.Services = (pub.GetValueOrDefault("services") as List<object?>)?.OfType<string>().ToList() ?? new();
        m.EditionDate = Str(pub, "edition_date");
        m.ChangeLevel = Str(pub, "change_level");
        m.Status = Str(pub, "status");
        m.Pages = pub.GetValueOrDefault("page_count") is long p and > 0 ? (int)p : null;
        m.Function = Str(pub, "functional_category");
        m.Echelon = Str(pub, "echelon");
        m.Purpose = Str(pub, "purpose");
        m.Proponent = Str(pub, "proponent");
        m.Family = Str(pub, "family") ?? m.Family;
        m.Group = Str(pub, "group") ?? m.Group;
        m.Toc = Toc(pub.GetValueOrDefault("toc") as List<object?>);
        m.Title = TitleFrom(html, m.Designation) ?? Culture.TextInfo.ToTitleCase((Str(pub, "title") ?? m.Slug).ToLowerInvariant());

        var sizes = (pub.GetValueOrDefault("assets") as List<object?>)?.OfType<Dictionary<string, object?>>()
            .ToDictionary(a => (Str(a, "format") ?? "").ToUpperInvariant(), a => a.GetValueOrDefault("file_size") is long n ? n : 0)
            ?? new Dictionary<string, long>();
        m.Files.Clear();
        foreach (Match d in DownloadLink().Matches(html))
        {
            var url = WebUtility.HtmlDecode(d.Groups[1].Value);
            var format = Path.GetExtension(new Uri(url).AbsolutePath).TrimStart('.').ToUpperInvariant();
            if (format is not ("PDF" or "EPUB") || m.Files.Any(f => f.Format == format)) continue;
            var name = WebUtility.HtmlDecode(d.Groups[2].Value);
            if (string.IsNullOrWhiteSpace(name)) name = $"{m.Designation} {m.Title}.{format.ToLowerInvariant()}";
            m.Files.Add(new VaultFile
            {
                Format = format,
                Url = url,
                RelativePath = Path.Combine(Folder(m, FolderLayouts.Branch), SafeName(name)),
                Size = sizes.GetValueOrDefault(format),
            });
        }
        var image = OgImage().Match(html);
        m.CoverUrl = pub.GetValueOrDefault("has_thumb") is true && image.Success ? WebUtility.HtmlDecode(image.Groups[1].Value) : null;
        m.CoverFile = m.CoverUrl != null ? Path.Combine(".covers", SafeName(m.Id) + Path.GetExtension(new Uri(m.CoverUrl).AbsolutePath)) : null;
        m.Error = null;
        m.Detailed = true;
    }

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

    private static string? Str(Dictionary<string, object?> d, string key) => d.GetValueOrDefault(key) switch
    {
        string s when s.Trim().Length > 0 => s.Trim(),
        long n => n.ToString(CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>The title as the page shows it ("TC 3-21.76: Ranger Handbook | …" → "Ranger Handbook"); the data has it in capitals.</summary>
    private static string? TitleFrom(string html, string designation)
    {
        var m = OgTitle().Match(html);
        if (!m.Success) return null;
        var t = WebUtility.HtmlDecode(m.Groups[1].Value);
        var bar = t.LastIndexOf(" | ", StringComparison.Ordinal);
        if (bar > 0) t = t[..bar];
        if (designation.Length > 0 && t.StartsWith(designation + ": ", StringComparison.OrdinalIgnoreCase)) t = t[(designation.Length + 2)..];
        return t.Trim().Length > 0 ? t.Trim() : null;
    }

    /// <summary>[[level, text, page], …] → one line per entry, indented by level, with its page.</summary>
    private static string? Toc(List<object?>? toc)
    {
        if (toc == null || toc.Count == 0) return null;
        var lines = toc.OfType<List<object?>>().Where(e => e.Count >= 2 && e[1] is string).Select(e =>
        {
            var level = e[0] is long l ? (int)Math.Clamp(l, 1, 6) : 1;
            var page = e.Count > 2 && e[2] is long p ? "  " + p.ToString(CultureInfo.InvariantCulture) : "";
            return new string(' ', (level - 1) * 4) + ((string)e[1]!).Trim() + page;
        });
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>The folder of a publication's files: &lt;Branch&gt;\&lt;Type&gt; (Army\FM), or &lt;Category&gt;\&lt;Topic&gt; by the Vault's catalog.</summary>
    public static string Folder(VaultManual m, string layout) => layout == FolderLayouts.Category
        ? Path.Combine(SafeName(m.Family.Length > 0 ? m.Family : "Other"), SafeName(m.Group.Length > 0 ? m.Group : "Other"))
        : Path.Combine(SafeName(m.BranchLabel), SafeName(m.PubType.Length > 0 ? m.PubType : "Other"));

    public static string SafeName(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var s = new string(name.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return s.Length > 0 ? s : "_";
    }

    [GeneratedRegex("<loc>\\s*https://www\\.trex-arms\\.com/field-manual-vault/([^<\"/?#\\s]+)\\s*</loc>")]
    private static partial Regex SitemapLoc();

    [GeneratedRegex("href=\"(https://files\\.trex-arms\\.com/[^\"]*/index\\.csv)\"")]
    private static partial Regex IndexLink();

    [GeneratedRegex("href=\"(https://files\\.trex-arms\\.com/[^\"]*_MD_[^\"]*\\.zip)\"")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotSlug();

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Hex();

    [GeneratedRegex("<a class=\"download[^\"]*\" href=\"([^\"]+)\"[^>]*?download=\"([^\"]*)\"")]
    private static partial Regex DownloadLink();

    [GeneratedRegex("property=\"og:title\" content=\"([^\"]+)\"")]
    private static partial Regex OgTitle();

    [GeneratedRegex("property=\"og:image\" content=\"([^\"]+)\"")]
    private static partial Regex OgImage();
}
