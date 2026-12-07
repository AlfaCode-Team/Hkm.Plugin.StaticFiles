using System;
using System.Collections.Generic;

namespace Hkm.Plugin.StaticFiles.Api.Contracts;

/// <summary>What to serve, from where, and with what caching.</summary>
public sealed class StaticFileOptions
{
    /// <summary>The directory to serve from. Resolved to a full path at startup.</summary>
    public string RootPath { get; set; } = "wwwroot";

    /// <summary>The URL prefix this serves. <c>/</c> serves everything.</summary>
    public string RequestPrefix { get; set; } = "/";

    /// <summary><c>Cache-Control: max-age</c> for an ordinary file. Default 1 hour.</summary>
    public int CacheSeconds { get; set; } = 3600;

    /// <summary>
    /// <c>max-age</c> for a file whose name contains a content hash. Default 1 year.
    /// </summary>
    /// <remarks>
    /// A YEAR IS CORRECT, AND ONLY FOR A FINGERPRINTED NAME. <c>app.9f2c1b.js</c>
    /// cannot change without its URL changing, so the browser never needs to ask
    /// again — and <c>immutable</c> tells it not to even on a reload. The same header
    /// on <c>app.js</c> would pin a stale bundle in every user's cache for a year,
    /// with no way to push a fix. <see cref="ImmutablePatterns"/> decides which is
    /// which, and defaults to names that look fingerprinted.
    /// </remarks>
    public int ImmutableCacheSeconds { get; set; } = 31_536_000;

    /// <summary>
    /// Filename patterns treated as immutable. A <c>*</c> matches any run of
    /// characters.
    /// </summary>
    /// <remarks>
    /// The defaults match a hyphen-or-dot separated hex run of 8 or more — the shape
    /// every bundler emits. A build that fingerprints differently should replace
    /// these rather than widen them.
    /// </remarks>
    public IList<string> ImmutablePatterns { get; } = new List<string>
    {
        "*.[0-9a-f]{8,}.*",
        "*-[0-9a-f]{8,}.*",
    };

    /// <summary>
    /// Serve <c>file.br</c> or <c>file.gz</c> when the client accepts it. Default true.
    /// </summary>
    /// <remarks>
    /// PRE-COMPRESSED BEATS COMPRESSING ON THE FLY, by a wide margin and in both
    /// directions: the bytes were compressed once at build time at maximum effort, so
    /// they are smaller AND cost no CPU per request. A server that gzips the same
    /// asset for every visitor is doing the same work thousands of times to get a
    /// worse result.
    /// </remarks>
    public bool ServePrecompressed { get; set; } = true;

    /// <summary>What to serve for a directory. Empty disables it.</summary>
    public string IndexFile { get; set; } = "index.html";

    /// <summary>
    /// List a directory that has no index file. Default FALSE.
    /// </summary>
    /// <remarks>
    /// OFF, because a listing publishes every filename in the directory — including
    /// the backup, the editor swap file and the <c>.env.bak</c> somebody left there.
    /// It is a development convenience and a production information leak.
    /// </remarks>
    public bool DirectoryListing { get; set; }

    /// <summary>
    /// How many files' metadata to keep. Default 1024. Zero disables the cache.
    /// </summary>
    /// <remarks>
    /// Each entry saves a <c>stat</c> syscall per request. Bounded because the key is
    /// the request path, which an attacker chooses: an unbounded cache keyed on
    /// attacker input is a memory-exhaustion attack dressed as an optimisation.
    /// </remarks>
    public int MetadataCacheEntries { get; set; } = 1024;

    /// <summary>
    /// Total bytes of file CONTENT to keep in memory. Default 8 MB. Zero disables it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THIS IS WHAT MAKES A STATIC SERVER FAST. Without it every request for the same
    /// stylesheet opens the file, reads it and closes it — three syscalls and a
    /// 64 KB pooled buffer to deliver 800 bytes that have not changed since the
    /// process started. With it a hot asset is served out of memory with no syscall at
    /// all, which on a page with twenty assets is the difference between the server
    /// being disk-bound and being network-bound.
    /// </para>
    /// <para>
    /// IT IS A BYTE BUDGET, NOT AN ENTRY COUNT, and that matters because the entries
    /// are files of wildly different sizes: "1024 entries" is 1 MB of favicons or
    /// 20 GB of video. The budget is the number an operator can reason about against
    /// the memory the process is allowed.
    /// </para>
    /// </remarks>
    public long MemoryCacheBytes { get; set; } = 8 * 1024 * 1024;

    /// <summary>
    /// Largest single file eligible for the memory cache. Default 256 KB.
    /// </summary>
    /// <remarks>
    /// A ceiling as well as a budget, so one large file cannot evict every small one.
    /// Caching a 7 MB bundle to serve it twice is a worse use of the budget than
    /// caching two hundred icons, and a large file is also the case where streaming
    /// from disk costs least per byte.
    /// </remarks>
    public int MemoryCacheMaxFileBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// How long a cached metadata entry is trusted. Default 2 seconds.
    /// </summary>
    /// <remarks>
    /// SHORT ON PURPOSE. The window is how long a deployment keeps serving the old
    /// ETag for a changed file; two seconds is below anyone's notice and still
    /// collapses a burst of requests for the same asset into one stat.
    /// </remarks>
    public TimeSpan MetadataCacheTtl { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Extra extension-to-type mappings, merged over the built-in table.
    /// </summary>
    public IDictionary<string, string> ContentTypes { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Serve a file whose extension is not in the type table. Default FALSE.
    /// </summary>
    /// <remarks>
    /// REFUSING IS THE SAFE DEFAULT. An unknown extension served without a
    /// <c>Content-Type</c> is sniffed by the browser, and a file the application
    /// never meant to publish — a <c>.bak</c>, a <c>.sql</c>, a <c>.pem</c> — is then
    /// handed over as whatever it looks like. Allowing it is a deliberate choice for
    /// a download directory, and should come with
    /// <c>Content-Disposition: attachment</c>.
    /// </remarks>
    public bool ServeUnknownTypes { get; set; }
}
