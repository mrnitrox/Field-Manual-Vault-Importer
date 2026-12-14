using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace FieldManualVaultImporter.Vault;

/// <summary>What the window shows while a run is going.</summary>
public sealed record RunStatus(
    string Stage, double Overall, string Current, double CurrentPercent,
    int ManualsDone, int ManualsTotal, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal, TimeSpan? TimeLeft);

/// <summary>Why a run stopped before the end.</summary>
public enum StopReason { Paused, Cancelled }

/// <summary>
/// One run: catalog (the sitemap and index, then each publication's page) → download (the chosen file types of each;
/// Markdown files come out of the Vault's Markdown archive).
/// Every step can be stopped at any point and picks up where it left off: the catalog is saved as it grows, and
/// downloads go to .part files that continue with an HTTP range request. Each file is checked against the SHA-256 the
/// Vault's index gives. Run again on a finished folder, it reads and downloads only what's new or changed.
/// </summary>
public sealed class VaultRunner
{
    private const int SaveEvery = 20;
    /// <summary>Chunk size of a download through the built-in browser (passed to the program as base64).</summary>
    private const int BrowserChunk = 4 << 20;

    private readonly RunState _state;
    private readonly IProgress<RunStatus> _status;
    private readonly Action<string> _log;
    private readonly VaultSite _site;
    private readonly Stopwatch _clock = new();
    private readonly Queue<(TimeSpan At, long Bytes)> _speed = new();
    private long _bytesDone;
    private long _bytesThisSession;
    private int _savedAfter;
    private VaultIndex? _index;
    private RemoteZip? _markdown;

    /// <summary>Files downloaded by this run (new, continued or replaced).</summary>
    public int FilesDownloaded => _savedAfter;

    public VaultRunner(RunState state, IProgress<RunStatus> status, Action<string> log, VaultSite? site = null)
    {
        _site = site ?? new VaultSite();
        _state = state;
        _status = status;
        _log = log;
    }

    public RunState State => _state;

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            _clock.Start();
            if (_state.Phase == RunPhase.Catalog)
            {
                await CatalogAsync(ct);
                _state.Phase = RunPhase.Download;
                _state.Save();
            }
            if (_state.Phase == RunPhase.Download)
            {
                await DownloadAsync(ct);
                _state.Phase = RunPhase.Done;
                _state.Save();
            }
        }
        finally
        {
            _site.Dispose();
            TrySave();
        }
    }

    private void TrySave()
    {
        try { _state.Save(); }
        catch (IOException e) { _log($"Couldn't save the progress: {e.Message}"); }
    }

    // ------------------------------------------------------------------ 1. catalog

    private async Task CatalogAsync(CancellationToken ct)
    {
        if (!_state.Listed) await ListAsync(ct);

        // The chosen collections' publications, and those whose collection only their page tells.
        var pending = _state.Manuals.Where(m => !m.Detailed && !m.NotPublication
                                                && (m.Collection.Length == 0 || _state.Collections.Contains(m.Collection))).ToList();
        var done = 0;
        foreach (var m in pending)
        {
            Report($"1. Catalog · publication {done + 1:N0} of {pending.Count:N0}", (double)done / pending.Count, m.Slug, 0);
            try
            {
                await _site.ReadManualAsync(m, ct);
                if (_index != null && _index.ById.TryGetValue(m.Id, out var entry)) Categorize(m, entry);
                Place(m);
                Unique(m);
                ApplyIndex(m, collection: false);   // the page tells the collection; the index, the checksums and the Markdown
            }
            catch (NotAPublicationException)
            {
                m.NotPublication = true;
                m.Error = null;
            }
            catch (Exception e) when (e is HttpRequestException or FormatException or InvalidCastException or KeyNotFoundException or IndexOutOfRangeException)
            {
                m.Error = e.Message;
                _log($"Couldn't read {m.Slug}: {e.Message}");
            }
            if (++done % SaveEvery == 0) _state.Save();
        }
        _state.Save();
        var failed = _state.Manuals.Count(m => m.Error != null && !m.Detailed);
        var unsized = _state.ChosenFiles.Any(f => f.Member != null && f.Size == 0);
        var bytes = _state.ChosenFiles.Sum(f => f.Size);
        var size = bytes == 0 && unsized ? "sized as they download" : Size(bytes) + (unsized ? " plus the Markdown (sized as it downloads)" : "");
        _log($"Catalog: {_state.Chosen.Count():N0} publications, {_state.ChosenFiles.Count():N0} files, {size}"
             + (failed > 0 ? $" · {failed} couldn't be read (retried on the next resume)" : ""));
    }

    /// <summary>
    /// Every publication of the Vault from its sitemap, with its collection from the index where the index tells it.
    /// Publications already known (read by an earlier run, or listed by collection by version 1.1) are kept; on a
    /// finished folder this is the check for new publications, which also takes their current collection and checksums
    /// from the index and marks the files the site has replaced since.
    /// </summary>
    private async Task ListAsync(CancellationToken ct)
    {
        var update = _state.Manuals.Any(m => m.Detailed);
        Report("1. Catalog · the list of publications", 0, "Reading the Vault's sitemap", 0);
        var slugs = await _site.SitemapAsync(ct);
        Report("1. Catalog · the list of publications", 0, "Reading the Vault's index", 0);
        try { _index = await _site.IndexAsync(slugs, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested
                                  && e is HttpRequestException or TaskCanceledException or FormatException or VaultBlockedException or IOException)
        {
            _log($"Couldn't read the Vault's index ({e.Message}): each publication's page tells its collection, and files aren't checked");
        }

        var known = _state.Manuals.Select(m => m.Slug).ToHashSet();
        var added = slugs.Where(known.Add).Select(s => new VaultManual { Slug = s }).ToList();
        _state.Manuals.AddRange(added);
        foreach (var m in _state.Manuals.Where(m => !m.Detailed && m.Collection.Length == 0))
            m.Collection = _index?.CollectionBySlug.GetValueOrDefault(m.Slug) ?? "";
        foreach (var m in _state.Manuals.Where(m => m.Detailed)) ApplyIndex(m, collection: true);
        _state.Listed = true;
        _state.ListedAt = DateTime.Now;
        _state.IndexRelease = _index?.Release;
        _state.IndexUrl = _index?.Url;
        _state.Version = 2;
        _state.Save();

        var unknown = _state.Manuals.Count(m => !m.Detailed && !m.NotPublication && m.Collection.Length == 0);
        _log($"{slugs.Count:N0} publications in the Vault"
             + (_index != null ? $" · index {_index.Release}" : "")
             + (unknown > 0 ? $" · {unknown:N0} {(unknown == 1 ? "page is read to learn its" : "pages are read to learn their")} collection" : ""));
        if (update)
        {
            var outdated = _state.ChosenFiles.Count(f => f.Outdated);
            _log($"Since the last check: {Count(added.Count, "new publication")}"
                 + (outdated > 0 ? $" · {Count(outdated, "file")} replaced on the site, downloaded again" : ""));
        }
    }

    /// <summary>
    /// What the index says about a publication it lists (by the id its page gave): optionally its collection, and the
    /// checksum of each file. A file already on disk whose checksum the index now gives differently was replaced on the
    /// site: it's marked to be downloaded again.
    /// </summary>
    private void ApplyIndex(VaultManual m, bool collection)
    {
        if (_index == null || !_index.ById.TryGetValue(m.Id, out var entry)) return;
        if (collection && entry.Collection.Length > 0) m.Collection = entry.Collection;
        Categorize(m, entry);
        // Its Markdown file: in the archive of the index's release (a newer release's archive once the folder is checked again).
        if (entry.MarkdownPath != null && _index.MarkdownUrl != null)
        {
            var md = m.Files.FirstOrDefault(f => f.Format == "MD");
            if (md == null) m.Files.Add(md = new VaultFile { Format = "MD", RelativePath = MarkdownPath(m, entry.MarkdownPath) });
            md.Url = _index.MarkdownUrl;
            md.Member = entry.MarkdownPath;
        }
        foreach (var f in m.Files)
        {
            if (!entry.Sha256.TryGetValue(f.Format, out var sha)) continue;
            if (f.Sha256 != null && f.Sha256 != sha && IsDone(f)) f.Outdated = true;
            f.Sha256 = sha;
        }
    }

    /// <summary>
    /// A paused run resumes without reading the catalog again: it gets the index from the file server (no check there)
    /// for the checksums of the files that don't have one yet.
    /// </summary>
    private async Task EnsureIndexAsync(CancellationToken ct)
    {
        if (_index != null || _state.IndexUrl == null || !_state.ChosenFiles.Any(f => f.Sha256 == null)) return;
        Report("2. Download · reading the Vault's index", 0, "For the files' checksums", 0);
        try
        {
            _index = await _site.LoadIndexAsync(_state.IndexUrl, Array.Empty<string>(), ct);
            foreach (var m in _state.Chosen) ApplyIndex(m, collection: false);
        }
        catch (Exception e) when (!ct.IsCancellationRequested
                                  && e is HttpRequestException or TaskCanceledException or FormatException or VaultBlockedException or IOException)
        {
            _log($"Couldn't read the Vault's index again ({e.Message}): files without a checksum aren't checked");
        }
    }

    /// <summary>The finished .part has the SHA-256 the index gives (or the index gives none).</summary>
    private static async Task<bool> ChecksumOkAsync(VaultFile f, string part, CancellationToken ct)
    {
        if (f.Sha256 == null) return true;
        await using var stream = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
        return hash.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The category and topic the index gives, for a publication whose page didn't.</summary>
    private static void Categorize(VaultManual m, IndexEntry entry)
    {
        if (m.Family.Length == 0) m.Family = entry.Family;
        if (m.Group.Length == 0) m.Group = entry.Group;
    }

    /// <summary>A newly read publication's files into the folder the layout gives (the page's are by branch and type).</summary>
    private void Place(VaultManual m)
    {
        if (_state.Layout == FolderLayouts.Branch) return;
        var folder = VaultSite.Folder(m, _state.Layout);
        foreach (var f in m.Files) f.RelativePath = Path.Combine(folder, Path.GetFileName(f.RelativePath));
    }

    /// <summary>Beside its PDF or EPUB, with the same name; else by the name it has in the archive.</summary>
    private string MarkdownPath(VaultManual m, string member)
    {
        if (m.Files.FirstOrDefault(f => f.Format != "MD") is { } sibling) return Path.ChangeExtension(sibling.RelativePath, ".md");
        var name = WebUtility.HtmlDecode(member[(member.LastIndexOf('/') + 1)..]);
        return Path.Combine(VaultSite.Folder(m, _state.Layout), VaultSite.SafeName(name));
    }

    /// <summary>Two publications whose files would get the same name: the later one gets its Vault id added.</summary>
    private void Unique(VaultManual m)
    {
        var taken = _state.Manuals.Where(o => o != m && o.Detailed).SelectMany(o => o.Files)
            .Select(f => f.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in m.Files.Where(f => taken.Contains(f.RelativePath)))
            f.RelativePath = Path.Combine(Path.GetDirectoryName(f.RelativePath)!,
                Path.GetFileNameWithoutExtension(f.RelativePath) + $" [{VaultSite.SafeName(m.Id)}]" + Path.GetExtension(f.RelativePath));
    }

    // ------------------------------------------------------------------ 2. download

    /// <summary>
    /// Complete: a file only gets its final name once it has every byte the server announced. (The sizes the Vault lists
    /// can be a few KB off the real files, so they aren't compared.)
    /// </summary>
    public bool IsDone(VaultFile f) => File.Exists(FullPath(f));

    private string FullPath(VaultFile f) => Path.Combine(_state.Root, f.RelativePath);

    private async Task DownloadAsync(CancellationToken ct)
    {
        await EnsureIndexAsync(ct);
        var manuals = _state.Chosen.ToList();
        var files = _state.ChosenFiles.ToList();
        foreach (var f in files) f.Missing = false;   // a file the site lacked last time is tried again
        var check = files.Count(f => File.Exists(FullPath(f)) || File.Exists(FullPath(f) + ".part"));
        if (check > 0)
        {
            Report("2. Download · checking the files on disk", 0, $"Checking {check:N0} files…", 0);
            await Task.Run(() => _bytesDone = files.Where(IsDone).Sum(f => new FileInfo(FullPath(f)).Length), ct);
            var partial = files.Count(f => !IsDone(f) && File.Exists(FullPath(f) + ".part"));
            _log($"On disk: {files.Count(IsDone):N0} complete files" + (partial > 0 ? $", {partial} partial (continued from where they stopped)" : ""));
        }

        foreach (var m in manuals)
        {
            foreach (var f in _state.FilesOf(m).Where(f => !f.Missing && (f.Outdated || !IsDone(f))))
            {
                _folder = Path.GetDirectoryName(f.RelativePath)!.Replace(Path.DirectorySeparatorChar.ToString(), " › ");
                ct.ThrowIfCancellationRequested();
                if (f.Outdated && IsDone(f)) _bytesDone -= new FileInfo(FullPath(f)).Length;   // counted as done; downloaded again
                await DownloadFileAsync(f, ct);
                await Task.Delay(TimeSpan.FromMilliseconds(_site.Slow ? 2000 : 300), ct);
            }
        }
        var missing = files.Where(f => f.Missing).ToList();
        _log(missing.Count == 0 ? "All files downloaded" : $"Downloaded; {Count(missing.Count, "file")} {(missing.Count == 1 ? "isn't" : "aren't")} available on the site (see above)");
    }

    private async Task DownloadFileAsync(VaultFile f, CancellationToken ct)
    {
        var path = FullPath(f);
        var part = path + ".part";
        var name = Path.GetFileName(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var mismatches = 0;

        // A file whose checksum differs from the index is downloaded once more; if it differs again it's kept (the
        // site may have replaced the file after its index was made) and the log says so.
        async Task<bool> VerifiedAsync()
        {
            if (await ChecksumOkAsync(f, part, ct)) return true;
            var length = new FileInfo(part).Length;
            if (++mismatches < 2)
            {
                _log($"Checksum doesn't match the Vault's index, downloading again: {name}");
                File.Delete(part);
                _bytesDone -= length;
                return false;
            }
            _log($"Kept, but its checksum still differs from the Vault's index (the site's file may be newer than its index): {name}");
            return true;
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                if (f.Member != null)
                {
                    if (!await MarkdownAsync(f, part, name, ct)) return;
                    if (!await VerifiedAsync()) continue;
                    File.Move(part, path, overwrite: true);
                    Downloaded(f, new FileInfo(path).Length, name);
                    return;
                }
                if (_site.FilesThroughBrowser && _site.Browser != null)
                {
                    if (!await BrowserDownloadAsync(f, part, name, ct)) return;
                    if (!await VerifiedAsync()) continue;
                    File.Move(part, path, overwrite: true);
                    Downloaded(f, new FileInfo(path).Length, name);
                    return;
                }
                using var request = new HttpRequestMessage(HttpMethod.Get, f.Url);
                if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
                using var response = await _site.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                VaultSite.ThrowIfChallenge(response, f.Url);
                if (response.StatusCode == HttpStatusCode.Forbidden && response.Content.Headers.ContentType?.MediaType == "text/html")
                    throw new VaultBlockedException(f.Url);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    f.Missing = true;
                    _log($"Not on the site (404): {name}");
                    return;
                }
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    File.Delete(part);   // the partial file doesn't match the one on the site any more
                    continue;
                }
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.PartialContent) have = 0;   // no range support: from the start
                var total = response.Content.Headers.ContentRange?.Length ?? (have + response.Content.Headers.ContentLength) ?? f.Size;
                if (f.Size <= 0 && total > 0) f.Size = total;

                await using (var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                await using (var input = await response.Content.ReadAsStreamAsync(ct))
                {
                    var buffer = new byte[1 << 17];
                    var written = have;
                    var lastReport = TimeSpan.Zero;
                    int n;
                    while ((n = await input.ReadAsync(buffer, ct)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, n), ct);
                        written += n;
                        _bytesDone += n;
                        _bytesThisSession += n;
                        if (_clock.Elapsed - lastReport > TimeSpan.FromMilliseconds(250))
                        {
                            lastReport = _clock.Elapsed;
                            ReportDownload(name, written, total);
                        }
                    }
                }
                var length = new FileInfo(part).Length;
                if (total > 0 && length != total) throw new IOException($"Incomplete: {length:N0} of {total:N0} bytes");
                if (!await VerifiedAsync()) continue;
                File.Move(part, path, overwrite: true);
                Downloaded(f, length, name);
                return;
            }
            catch (IOException e) when ((e.HResult & 0xFFFF) is 0x70 or 0x27)   // disk full
            {
                throw new IOException($"The destination drive is full ({e.Message}).", e);
            }
            catch (Exception e) when (attempt < 5 && !ct.IsCancellationRequested && e is IOException or HttpRequestException or TaskCanceledException
                                      && (e as HttpRequestException)?.StatusCode is null or >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests)
            {
                _log($"Retrying {name} ({e.Message})");
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt * attempt), ct);
            }
        }
    }

    private void Downloaded(VaultFile f, long length, string name)
    {
        _counted = DateTime.MinValue;
        f.Size = length;   // the real size, for the totals (the site's figure can be off or missing)
        f.Outdated = false;
        if (++_savedAfter % SaveEvery == 0) TrySave();
        _log($"✓ {name}");
    }

    /// <summary>
    /// A Markdown file out of the Vault's Markdown archive (see <see cref="RemoteZip"/>), written to the .part file whole.
    /// False when the archive doesn't hold it or can't be read: it's skipped for this run, as a file the site lacks.
    /// </summary>
    private async Task<bool> MarkdownAsync(VaultFile f, string part, string name, CancellationToken ct)
    {
        _markdown ??= new RemoteZip(_site.RangeAsync);
        byte[] bytes;
        try { bytes = await _markdown.ReadAsync(f.Url, f.Member!, ct); }
        catch (Exception e) when (e is FileNotFoundException or InvalidDataException
                                  || e is HttpRequestException { StatusCode: not null and < HttpStatusCode.InternalServerError and not HttpStatusCode.TooManyRequests })
        {
            f.Missing = true;
            _log(e is FileNotFoundException ? $"Not in the Vault's Markdown archive: {name}" : $"Couldn't read {name} from the Vault's Markdown archive ({e.Message})");
            return false;
        }
        await File.WriteAllBytesAsync(part, bytes, ct);
        _bytesDone += bytes.Length;
        _bytesThisSession += bytes.Length;
        ReportDownload(name, bytes.Length, bytes.Length);
        return true;
    }

    /// <summary>
    /// The file in 4 MB range requests sent by the built-in browser, appended to the .part file, so it continues after a
    /// pause as a direct download does. False when the site doesn't have the file (404).
    /// </summary>
    private async Task<bool> BrowserDownloadAsync(VaultFile f, string part, string name, CancellationToken ct)
    {
        long total = 0;
        while (true)
        {
            var have = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (total > 0 && have >= total) break;
            var r = await _site.Browser!.GetAsync(f.Url, have, have + BrowserChunk - 1, binary: true, ct);
            if (r.Mitigated || (r.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ?? false)) throw new VaultBlockedException(f.Url);
            if (r.Status == 404)
            {
                f.Missing = true;
                _log($"Not on the site (404): {name}");
                return false;
            }
            if (r.Status == 416)
            {
                // "bytes */N": nothing left past the end. Complete if the .part has exactly N bytes, else start over.
                if (r.ContentRange is { } all && long.TryParse(all[(all.LastIndexOf('/') + 1)..], out var size) && size == have) { total = size; break; }
                File.Delete(part);   // the partial file doesn't match the one on the site any more
                total = 0;
                continue;
            }
            if (r.Status is < 200 or >= 300 || r.Data == null) throw new HttpRequestException($"Response status code does not indicate success: {r.Status}.");
            if (r.Status == 200) have = 0;   // the whole file came back: no range support
            else if (r.ContentRange is { } cr && cr.LastIndexOf('/') is var slash and > 0 && long.TryParse(cr[(slash + 1)..], out var t)) total = t;
            await using (var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                await output.WriteAsync(r.Data, ct);
            _bytesDone += r.Data.Length;
            _bytesThisSession += r.Data.Length;
            if (r.Status == 200) { total = r.Data.Length; break; }
            if (r.Data.Length == 0) throw new IOException("The server sent an empty range.");
            ReportDownload(name, have + r.Data.Length, total);
        }
        var length = new FileInfo(part).Length;
        if (total > 0 && length != total) throw new IOException($"Incomplete: {length:N0} of {total:N0} bytes");
        return true;
    }

    private void ReportDownload(string name, long written, long total)
    {
        var files = SelectedFiles();
        var bytesTotal = files.Sum(f => f.Size);
        _speed.Enqueue((_clock.Elapsed, _bytesThisSession));
        while (_speed.Count > 2 && _clock.Elapsed - _speed.Peek().At > TimeSpan.FromSeconds(20)) _speed.Dequeue();
        var (at, bytes) = _speed.Peek();
        var seconds = (_clock.Elapsed - at).TotalSeconds;
        var rate = seconds > 1 ? (_bytesThisSession - bytes) / seconds : 0;
        TimeSpan? left = rate > 0 ? TimeSpan.FromSeconds(Math.Max(0, bytesTotal - _bytesDone) / rate) : null;
        var (manualsDone, filesDone) = Counts();
        _status.Report(new RunStatus(
            $"2. Download · {_folder}", bytesTotal > 0 ? (double)_bytesDone / bytesTotal : 0,
            $"{name} · {Size(written)} of {Size(total)}" + (rate > 0 ? $" · {Size((long)rate)}/s" : ""), total > 0 ? (double)written / total : 0,
            manualsDone, ManualsTotal(), filesDone, files.Count, _bytesDone, bytesTotal, left));
    }

    private string _folder = "";

    private List<VaultFile> SelectedFiles() => _state.ChosenFiles.ToList();

    private int ManualsTotal() => _state.Manuals.Count(m => _state.Collections.Contains(m.Collection));

    // Counting done files reads the disk: at most every few seconds, and right after a file completes.
    private (int Manuals, int Files) _counts;
    private DateTime _counted = DateTime.MinValue;

    private (int Manuals, int Files) Counts()
    {
        if (DateTime.UtcNow - _counted < TimeSpan.FromSeconds(3)) return _counts;
        var manuals = _state.Chosen.ToList();
        var done = manuals.Select(m => _state.FilesOf(m).Count(f => !f.Missing && IsDone(f))).ToList();
        _counts = (manuals.Where((m, i) => done[i] == _state.FilesOf(m).Count(f => !f.Missing)).Count(), done.Sum());
        _counted = DateTime.UtcNow;
        return _counts;
    }

    // ------------------------------------------------------------------ reporting

    private void Report(string stage, double overall, string current, double currentPercent)
    {
        var files = SelectedFiles();
        var (manualsDone, filesDone) = _state.Phase == RunPhase.Catalog ? (0, 0) : Counts();
        _status.Report(new RunStatus(stage, overall, current, currentPercent, manualsDone, ManualsTotal(),
            filesDone, files.Count, _bytesDone, files.Sum(f => f.Size), null));
    }

    /// <summary>"1 file", "2 files".</summary>
    private static string Count(int n, string noun) => $"{n:N0} {noun}{(n == 1 ? "" : "s")}";

    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };
}
