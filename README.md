# Field Manual Vault Importer

A one-window Windows program that downloads the public-domain military publications of the
[T.REX ARMS Field Manual Vault](https://www.trex-arms.com/field-manual-vault) to a folder of your choice:

```
<folder>\<Branch>\<Type>\<Designation> <Title> (<Year>).pdf / .epub / .md
<folder>\<Category>\<Topic>\…                      (or by the Vault's own categories)
```

## Using it

1. Choose the destination folder, the collections (Current Doctrine, Recent Archive, Lessons Learned, Historic)
   the file types (PDF, EPUB, Markdown, or any mix) and the folders: by branch and type (Army\FM) or by the
   Vault's category and topic (Training & Courses\Small-Unit Tactics). A folder keeps the arrangement it was
   started with.
2. Start. The program first reads the catalog (one page every two seconds: about an hour for Current Doctrine,
   three and a half hours for all four collections), then downloads the files one at a time.
3. Pause / Resume and Cancel at any time. After a crash or a power cut, choosing the same folder offers to resume:
   finished files are kept, a partial file continues from where it stopped.
4. Later, to bring the folder up to date: choose it again and click **Check for new publications** (or Start). Only
   the publications added since are read, and only new files, or files the site has replaced, are downloaded. Tick
   another collection or file type first to add it to the folder.

Progress is kept in `vault-download.json` in the destination folder, so it travels with the files.

Every downloaded file is checked against the SHA-256 the Vault's `index.csv` gives for it. A file that doesn't match is
downloaded once more; if it still doesn't match it's kept (the site may have replaced it after the index was made) and
the log says so.

Markdown files (the text only, a few KB each, for search, notes and AI tools) come out of the Vault's Markdown archive
(`FieldManualVault_MD_<release>.zip`, about 800 MB, linked from the Download All page). The program reads only the
chosen publications' files from it, with HTTP range requests: a few small requests per topic, then one per file.

## Cloudflare checks

If the site asks for a browser check, the run pauses and **Open the site to verify** appears. Complete the check in
the built-in browser (Microsoft Edge WebView2, part of Windows 10/11); the run then continues through that browser,
more slowly. The program never answers a check itself. Three checks within an hour mean the site wants less traffic:
continue later.

Since December 2026 the site asks for this check at the start of every run, before it shows the program any Vault
page. The file server doesn't, so downloads still go directly.

## Building

.NET 8 SDK, Windows:

```
dotnet publish src/FieldManualVaultImporter -c Release -o publish
```

gives `publish\FieldManualVaultImporter.exe`, a single self-contained file (no .NET needed where it runs).

The site is read as a visitor or a search engine reads it, using only what robots.txt allows: the Vault's sitemap
(`/sitemap-vault.xml`) for the list of publications, the `index.csv` linked from the Download All page for their
collections, and each chosen publication's page for its details and files. The Vault's searches and filters
(`/field-manual-vault?…`) and the data endpoints (`/api/`, `__data.json`) are disallowed and aren't used.

To download the whole Vault at once (about 108 GB, every format), the site also offers it as a torrent on its
[Download All](https://www.trex-arms.com/field-manual-vault/download) page: **The whole Vault by torrent…** in the
window opens that page, and its magnet link hands the torrent to your own torrent client.

## License

[MIT](LICENSE). The exe also contains the .NET runtime and the WebView2 SDK, under their own licenses: see
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Not affiliated with T.REX ARMS. The publications are U.S. government works in the public domain.
