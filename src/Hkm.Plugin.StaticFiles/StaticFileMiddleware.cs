using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Hkm.Plugin.Http.Api.Contracts;
using Hkm.Plugin.StaticFiles.Api.Contracts;

namespace Hkm.Plugin.StaticFiles;

/// <summary>
/// Serves files from a root directory: ETags, conditional requests, byte ranges and
/// pre-compressed variants.
/// </summary>
/// <remarks>
/// <para>
/// THE PATH CHECK IS THE ONLY PART THAT HAS TO BE PERFECT. Everything else here is
/// a performance or caching decision; <see cref="TryResolve"/> is the difference
/// between a static file server and an arbitrary file disclosure. It is the third of
/// three independent defences — the HTTP parser refuses a <c>..</c> in the decoded
/// target, the <c>{x:path}</c> route type refuses one in a captured parameter, and
/// this one refuses any resolved path that does not sit under the root. Three,
/// because every real traversal bug in a web server has been one layer being certain
/// another had already checked.
/// </para>
/// <para>
/// IT DOES NOT CALL <c>next</c> WHEN IT SERVES. A middleware that found the file is
/// the answer to the request. It DOES call next when it finds nothing, so routing
/// and the action bridge behind it still get their turn — which is what lets
/// <c>/index.html</c> be a file and <c>/api/users</c> be an action on the same
/// prefix.
/// </para>
/// </remarks>
public sealed class StaticFileMiddleware : IHttpMiddleware
{
    private readonly StaticFileOptions _options;
    private readonly string _root;
    private readonly ConcurrentDictionary<string, CacheEntry>? _metadata;

    // File CONTENT, keyed on path + ETag. Separate from the metadata cache because
    // the two have different lifetimes: metadata expires on a short TTL so a changed
    // file is noticed, while content is keyed on the ETag and so can never go stale —
    // a changed file produces a different key.
    private readonly ConcurrentDictionary<string, byte[]>? _content;
    private long _contentBytes;

    public StaticFileMiddleware(StaticFileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        _options = options;

        // RESOLVED ONCE, AT STARTUP, to a full path with no trailing separator. Doing
        // it per request would mean the containment check below depends on the
        // process's current directory — which anything in the application can change.
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.RootPath));

        if (!Directory.Exists(_root))
        {
            // A startup failure naming the path, rather than 404 for every asset with
            // nothing to say why.
            throw new DirectoryNotFoundException(
                $"The static file root \"{_root}\" does not exist. Create it, or point "
                + "StaticFileOptions.RootPath at the directory the build publishes.");
        }

        _metadata = options.MetadataCacheEntries > 0
            ? new ConcurrentDictionary<string, CacheEntry>(StringComparer.Ordinal)
            : null;

        _content = options.MemoryCacheBytes > 0
            ? new ConcurrentDictionary<string, byte[]>(StringComparer.Ordinal)
            : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 30: after security (10–19) and before routing (20) would be wrong — an asset
    /// must not shadow an API route declared on the same path. Sitting just after
    /// routing means a declared route wins and anything unclaimed falls through to
    /// the filesystem.
    /// </remarks>
    public int Order => 30;

    /// <inheritdoc />
    public async Task InvokeAsync(IHttpContext context, HttpDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        var request = context.Request;

        // ONLY GET AND HEAD. A POST to a static path is not a request for the file,
        // and answering it with the file hides the fact that nothing handles the POST.
        if (request.Method is not ("GET" or "HEAD"))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!TryResolve(request.Path, out var resolved, out var contentType))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var meta = Describe(resolved, request.Headers["Accept-Encoding"]);

        if (meta is null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var file = meta.Value;
        var etag = file.ETag;

        context.Response.Headers.Set("ETag", etag);
        context.Response.Headers.Set("Last-Modified", file.LastModifiedUtc.ToString("R", CultureInfo.InvariantCulture));
        context.Response.Headers.Set("Cache-Control", CacheControlFor(file.IsImmutable));

        // ACCEPT-RANGES IS ADVERTISED BEFORE THE CONDITIONAL CHECK, because a 304 is
        // still a response about a resource that supports ranges, and a client that
        // learns otherwise will not resume a download it already has part of.
        context.Response.Headers.Set("Accept-Ranges", "bytes");

        if (IsNotModified(request, etag, file.LastModifiedUtc))
        {
            // 304 CARRIES NO BODY AND NO CONTENT-LENGTH. Sending either is the classic
            // way to desynchronise a keep-alive connection — the client reads the next
            // response's first bytes as this one's body.
            context.Response.StatusCode = 304;
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (contentType is not null)
        {
            context.Response.ContentType = contentType;
        }

        if (file.CompressedEncoding is { } encoding)
        {
            context.Response.Headers.Set("Content-Encoding", encoding);

            // VARY IS NOT OPTIONAL HERE. Without it a shared cache stores the brotli
            // body under the plain URL and then serves those bytes to a client that
            // cannot decode them — a broken page for everyone behind that proxy.
            context.Response.Headers.Set("Vary", "Accept-Encoding");
        }

        var range = RangeHeader.Parse(request.Headers["Range"], file.Length);

        if (range.IsUnsatisfiable)
        {
            context.Response.StatusCode = 416;
            context.Response.Headers.Set("Content-Range", $"bytes */{file.Length}");
            context.Response.ContentLength = 0;
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (range.IsPartial)
        {
            context.Response.StatusCode = 206;
            context.Response.Headers.Set(
                "Content-Range",
                $"bytes {range.Start}-{range.End}/{file.Length}");
            context.Response.ContentLength = range.Length;
        }
        else
        {
            context.Response.ContentLength = file.Length;
        }

        if (request.Method == "HEAD")
        {
            // The headers above describe the body a GET would return — which is the
            // entire purpose of HEAD. The connection handler suppresses the bytes.
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        // STRAIGHT FROM MEMORY WHERE WE HAVE IT — no open, no read, no close, and no
        // pooled copy buffer. This is the path a hot asset takes.
        var cached = ReadCached(file);

        if (cached is not null)
        {
            var slice = range.IsPartial
                ? new ReadOnlyMemory<byte>(cached, (int)range.Start, (int)range.Length)
                : new ReadOnlyMemory<byte>(cached);

            await context.Response.WriteAsync(slice, context.RequestAborted).ConfigureAwait(false);
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        await SendAsync(context, file.PhysicalPath, range).ConfigureAwait(false);
    }

    /// <summary>
    /// The file's bytes from the memory cache, reading and storing them on a miss.
    /// </summary>
    /// <remarks>
    /// <para>
    /// THE ARRAY IS NEVER HANDED OUT FOR MUTATION. Callers get a
    /// <see cref="ReadOnlyMemory{T}"/> over it and the response writer copies into the
    /// output pipe, so one array serves every concurrent request for that file. That
    /// is the whole saving: a shared immutable buffer instead of a per-request read.
    /// </para>
    /// <para>
    /// THE BUDGET IS ENFORCED BY CLEARING, not by eviction. An LRU here would be a
    /// lock on the hottest path in the server to decide which stylesheet to forget;
    /// clearing is a rare, cheap event that costs one re-read per live asset. The
    /// counter is kept with <see cref="Interlocked"/> so two threads filling the cache
    /// at once cannot drive it past the budget unnoticed.
    /// </para>
    /// </remarks>
    private byte[]? ReadCached(FileMetadata file)
    {
        if (_content is null || file.Length > _options.MemoryCacheMaxFileBytes)
        {
            return null;
        }

        // KEYED ON THE ETAG AS WELL AS THE PATH, so a file that changes is a cache
        // MISS rather than a stale hit. The ETag is (mtime, size) — the same pair that
        // decides a 304 — which means the cache can never serve bytes that disagree
        // with the ETag the client was given.
        var key = file.PhysicalPath + "\u0000" + file.ETag;

        if (_content.TryGetValue(key, out var hit))
        {
            return hit;
        }

        byte[] bytes;

        try
        {
            bytes = File.ReadAllBytes(file.PhysicalPath);
        }
        catch (IOException)
        {
            // Deleted or locked between the stat and the read. Fall back to the
            // streaming path, which reports the failure properly.
            return null;
        }

        if (bytes.Length != file.Length)
        {
            // Changed under us. Serve what we read but do not cache it against an
            // ETag that no longer describes it.
            return bytes;
        }

        if (Interlocked.Add(ref _contentBytes, bytes.Length) > _options.MemoryCacheBytes)
        {
            _content.Clear();
            Interlocked.Exchange(ref _contentBytes, bytes.Length);
        }

        _content[key] = bytes;
        return bytes;
    }

    private async Task SendAsync(IHttpContext context, string path, RangeHeader range)
    {
        FileStream stream;

        try
        {
            // FileOptions.Asynchronous and SequentialScan: the first makes the reads
            // actually asynchronous rather than a thread-pool thread blocking on the
            // disk, and the second tells the OS to read ahead and not to keep the
            // pages — which matters when serving files larger than memory.
            stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (FileNotFoundException)
        {
            // Deleted between the stat and the open. A deployment does this.
            context.Response.StatusCode = 404;
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }
        catch (IOException)
        {
            context.Response.StatusCode = 404;
            await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        await using (stream.ConfigureAwait(false))
        {
            if (range.IsPartial)
            {
                stream.Seek(range.Start, SeekOrigin.Begin);
                await CopyBoundedAsync(context, stream, range.Length).ConfigureAwait(false);
            }
            else
            {
                await context.Response.WriteStreamAsync(stream, context.RequestAborted).ConfigureAwait(false);
            }
        }

        await context.Response.CompleteAsync(context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task CopyBoundedAsync(IHttpContext context, Stream source, long length)
    {
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);

        try
        {
            var left = length;

            while (left > 0)
            {
                var want = (int)Math.Min(buffer.Length, left);
                var read = await source.ReadAsync(buffer.AsMemory(0, want), context.RequestAborted).ConfigureAwait(false);

                if (read == 0)
                {
                    // The file shrank mid-send. Declared Content-Length can no longer
                    // be met, so the response writer will close the connection — which
                    // is the only truthful signal left.
                    break;
                }

                await context.Response.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted).ConfigureAwait(false);
                left -= read;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Map a request path to a file inside the root, or refuse.
    /// </summary>
    /// <remarks>
    /// The containment check is <see cref="Path.GetFullPath(string)"/> followed by a
    /// prefix comparison against the root INCLUDING its directory separator. The
    /// separator is load-bearing: comparing against <c>/srv/www</c> without it would
    /// also accept <c>/srv/www-backup/secrets.env</c>, which is a different directory
    /// that happens to share a prefix.
    /// </remarks>
    private bool TryResolve(string requestPath, out string physicalPath, out string? contentType)
    {
        physicalPath = string.Empty;
        contentType = null;

        if (requestPath.Length == 0 || requestPath[0] != '/')
        {
            return false;
        }

        var relative = requestPath;

        if (_options.RequestPrefix.Length > 1)
        {
            if (!relative.StartsWith(_options.RequestPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            relative = relative[_options.RequestPrefix.Length..];
        }

        relative = relative.TrimStart('/');

        if (relative.Length == 0)
        {
            relative = _options.IndexFile;

            if (relative.Length == 0)
            {
                return false;
            }
        }

        // A belt-and-braces re-check. The parser already refused these, and this still
        // runs: see the type's remarks on why three layers rather than one.
        if (relative.Contains("..", StringComparison.Ordinal)
            || relative.Contains('\0', StringComparison.Ordinal)
            || relative.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = Path.GetFullPath(Path.Combine(_root, relative));

        if (!IsInsideRoot(candidate))
        {
            return false;
        }

        if (Directory.Exists(candidate))
        {
            if (_options.IndexFile.Length == 0)
            {
                return false;
            }

            candidate = Path.Combine(candidate, _options.IndexFile);

            // Re-checked, because IndexFile is configuration and could be "../x".
            if (!IsInsideRoot(candidate))
            {
                return false;
            }
        }

        var extension = Path.GetExtension(candidate);
        contentType = ContentTypes.For(extension, _options.ContentTypes);

        if (contentType is null && !_options.ServeUnknownTypes)
        {
            // See StaticFileOptions.ServeUnknownTypes: refusing an unknown extension
            // is what stops a stray .bak or .pem from being published.
            return false;
        }

        physicalPath = candidate;
        return true;
    }

    private bool IsInsideRoot(string candidate)
    {
        if (!candidate.StartsWith(_root, StringComparison.Ordinal))
        {
            return false;
        }

        if (candidate.Length == _root.Length)
        {
            return true;
        }

        // THE SEPARATOR CHECK. Without it "/srv/www" also matches
        // "/srv/www-backup/secrets.env" — a different directory with a shared prefix.
        return candidate[_root.Length] == Path.DirectorySeparatorChar
            || candidate[_root.Length] == Path.AltDirectorySeparatorChar;
    }

    /// <summary>Stat the file, preferring a pre-compressed sibling, with a short-lived cache.</summary>
    private FileMetadata? Describe(string path, string? acceptEncoding)
    {
        // THE ENCODING IS PART OF THE CACHE KEY. One path can resolve to three
        // different files — the plain one, the .br and the .gz — and caching them
        // under the bare path would serve brotli bytes to a client that cannot decode
        // them as soon as one brotli-capable request warmed the entry.
        var chosen = ChooseEncoding(path, acceptEncoding);
        var cacheKey = chosen is null ? path : path + "\u0000" + chosen;

        if (_metadata is not null
            && _metadata.TryGetValue(cacheKey, out var cached)
            && DateTimeOffset.UtcNow - cached.StoredAt < _options.MetadataCacheTtl)
        {
            return cached.Metadata;
        }

        // The body comes from the compressed sibling when there is one, but the ETag
        // and modification time still describe the RESOURCE. A client that asked for
        // brotli and later asks without it must not be told the resource changed.
        var bodyPath = chosen is null ? path : path + SuffixFor(chosen);
        var info = new FileInfo(path);
        var bodyInfo = chosen is null ? info : new FileInfo(bodyPath);

        if (!info.Exists)
        {
            return null;
        }

        if (chosen is not null && !bodyInfo.Exists)
        {
            // The sibling vanished between the probe and here. Fall back to the plain
            // file rather than 404 a file that is sitting right there.
            chosen = null;
            bodyInfo = info;
        }

        var metadata = new FileMetadata
        {
            PhysicalPath = bodyInfo.FullName,
            Length = bodyInfo.Length,
            LastModifiedUtc = info.LastWriteTimeUtc,
            CompressedEncoding = chosen,
            IsImmutable = IsImmutableName(Path.GetFileName(path)),

            // THE ETAG IS (SIZE, MTIME), NOT A CONTENT HASH. Hashing means reading the
            // whole file on every conditional request — so a 304, whose entire purpose
            // is to avoid moving the bytes, would read all of them anyway. Size and
            // modification time change together on any real edit, and the weak-ish
            // guarantee that buys is the same one every production web server makes.
            ETag = "\"" + info.LastWriteTimeUtc.Ticks.ToString("x", CultureInfo.InvariantCulture)
                + "-" + info.Length.ToString("x", CultureInfo.InvariantCulture) + "\"",
        };

        if (_metadata is not null)
        {
            // BOUNDED BY CLEARING, not by eviction. The key is a request path, which
            // the client chooses, so an unbounded cache is a memory-exhaustion attack
            // dressed as an optimisation. Clearing wholesale is crude and costs one
            // stat per path afterwards; an LRU here would be more machinery guarding
            // a two-second window.
            if (_metadata.Count >= _options.MetadataCacheEntries)
            {
                _metadata.Clear();
            }

            _metadata[cacheKey] = new CacheEntry(metadata, DateTimeOffset.UtcNow);
        }

        return metadata;
    }

    /// <summary>
    /// The best pre-compressed sibling the client accepts, or <c>null</c> for the
    /// plain file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// BROTLI BEFORE GZIP, because at the same content it is 15–20% smaller and every
    /// client that advertises <c>br</c> can decode it. There is no quality-value
    /// negotiation: a client that lists both wants the better one, and honouring a
    /// <c>q=</c> preference between two encodings it accepts is not a distinction any
    /// real client is making.
    /// </para>
    /// <para>
    /// IT ONLY SERVES WHAT THE BUILD PRODUCED. If <c>app.js.br</c> does not exist the
    /// plain file is served uncompressed — this plugin never compresses on the fly,
    /// which is the compression plugin's job and a different trade (CPU per request
    /// instead of bytes on disk).
    /// </para>
    /// </remarks>
    private string? ChooseEncoding(string path, string? acceptEncoding)
    {
        if (!_options.ServePrecompressed || string.IsNullOrEmpty(acceptEncoding))
        {
            return null;
        }

        // Already-compressed formats are left alone. A .br of a .jpg is bigger than
        // the .jpg, and a build that produced one did so by accident.
        var extension = Path.GetExtension(path);

        if (extension is ".br" or ".gz" or ".zip" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".avif" or ".woff2" or ".mp4")
        {
            return null;
        }

        if (Accepts(acceptEncoding, "br") && File.Exists(path + ".br"))
        {
            return "br";
        }

        if (Accepts(acceptEncoding, "gzip") && File.Exists(path + ".gz"))
        {
            return "gzip";
        }

        return null;
    }

    private static string SuffixFor(string encoding) => encoding == "br" ? ".br" : ".gz";

    /// <summary>
    /// Does an <c>Accept-Encoding</c> header accept this coding?
    /// </summary>
    /// <remarks>
    /// <c>q=0</c> is an explicit REFUSAL, not a low preference — "gzip;q=0" means do
    /// not send gzip. Matching on substring alone would read that as acceptance and
    /// send a body the client has just said it will not decode.
    /// </remarks>
    private static bool Accepts(string header, string coding)
    {
        foreach (var part in header.Split(','))
        {
            var span = part.AsSpan().Trim();

            if (span.Length == 0)
            {
                continue;
            }

            var semicolon = span.IndexOf(';');
            var name = semicolon < 0 ? span : span[..semicolon].Trim();

            if (!name.Equals(coding, StringComparison.OrdinalIgnoreCase) && !name.Equals("*", StringComparison.Ordinal))
            {
                continue;
            }

            if (semicolon >= 0)
            {
                var parameters = span[(semicolon + 1)..];
                var q = parameters.IndexOf("q=", StringComparison.OrdinalIgnoreCase);

                if (q >= 0)
                {
                    var value = parameters[(q + 2)..].Trim();
                    var end = value.IndexOf(';');

                    if (end >= 0)
                    {
                        value = value[..end];
                    }

                    if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var quality)
                        && quality <= 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Does this filename look content-addressed, and so safe to cache forever?
    /// </summary>
    /// <remarks>
    /// The patterns look for a hex run of eight or more between separators — the shape
    /// every bundler emits. A false NEGATIVE costs a revalidation request; a false
    /// POSITIVE pins a stale asset in every user's browser for a year with no way to
    /// recall it, so the test is deliberately narrow.
    /// </remarks>
    private bool IsImmutableName(string fileName)
    {
        foreach (var pattern in _options.ImmutablePatterns)
        {
            if (pattern is "*.[0-9a-f]{8,}.*" or "*-[0-9a-f]{8,}.*")
            {
                var separator = pattern[1];

                if (HasHexRun(fileName, separator))
                {
                    return true;
                }

                continue;
            }

            // A literal pattern, matched as a simple prefix/suffix wildcard.
            if (WildcardMatch(fileName, pattern))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasHexRun(string fileName, char separator)
    {
        var start = 0;

        while (start < fileName.Length)
        {
            var at = fileName.IndexOf(separator, start);

            if (at < 0)
            {
                return false;
            }

            var run = at + 1;

            while (run < fileName.Length && Uri.IsHexDigit(fileName[run]))
            {
                run++;
            }

            // The run has to be terminated by a '.' — a hash sits between the name and
            // the extension, so "app.9f2c1b3d.js" qualifies and "9f2c1b3dabcdef" alone
            // (which could be any filename) does not.
            if (run - at - 1 >= 8 && run < fileName.Length && fileName[run] == '.')
            {
                return true;
            }

            start = at + 1;
        }

        return false;
    }

    private static bool WildcardMatch(string value, string pattern)
    {
        var star = pattern.IndexOf('*', StringComparison.Ordinal);

        if (star < 0)
        {
            return string.Equals(value, pattern, StringComparison.OrdinalIgnoreCase);
        }

        var prefix = pattern[..star];
        var suffix = pattern[(star + 1)..];

        return value.Length >= prefix.Length + suffix.Length
            && value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The <c>Cache-Control</c> for a file.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>immutable</c> IS WHAT MAKES A FINGERPRINTED ASSET FREE. Without it a browser
    /// revalidates on every reload — a conditional request per asset, so a page with
    /// forty bundles is forty round trips to be told nothing changed. With it the
    /// browser does not ask at all.
    /// </para>
    /// <para>
    /// It is also the one header here that cannot be taken back, which is why
    /// <see cref="IsImmutableName"/> is narrow: the promise is "this URL's bytes will
    /// never change", and a year is a long time to be wrong about that.
    /// </para>
    /// </remarks>
    private string CacheControlFor(bool immutable) =>
        immutable
            ? $"public, max-age={_options.ImmutableCacheSeconds.ToString(CultureInfo.InvariantCulture)}, immutable"
            : $"public, max-age={_options.CacheSeconds.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Does the client already have this exact version?
    /// </summary>
    /// <remarks>
    /// <c>If-None-Match</c> WINS OVER <c>If-Modified-Since</c> when both are present,
    /// which RFC 9110 requires and which matters in practice: the ETag is exact and
    /// the date has one-second resolution, so a file rewritten twice within a second
    /// is correctly a miss by ETag and incorrectly a hit by date.
    /// </remarks>
    private static bool IsNotModified(IHttpRequest request, string etag, DateTime lastModifiedUtc)
    {
        var ifNoneMatch = request.Headers["If-None-Match"];

        if (ifNoneMatch is not null)
        {
            if (ifNoneMatch.Trim() == "*")
            {
                return true;
            }

            foreach (var candidate in ifNoneMatch.Split(','))
            {
                var trimmed = candidate.Trim();

                // A weak validator ("W/\"abc\"") compares equal to its strong form for
                // the purposes of a 304 on a whole representation.
                if (trimmed.StartsWith("W/", StringComparison.Ordinal))
                {
                    trimmed = trimmed[2..];
                }

                if (string.Equals(trimmed, etag, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            // An ETag was offered and did not match. The date is NOT consulted: the
            // client told us exactly which version it has.
            return false;
        }

        var ifModifiedSince = request.Headers["If-Modified-Since"];

        if (ifModifiedSince is null)
        {
            return false;
        }

        if (!DateTimeOffset.TryParse(
                ifModifiedSince,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal,
                out var since))
        {
            return false;
        }

        // TRUNCATED TO THE SECOND on both sides. HTTP dates have no sub-second
        // precision, so comparing a file time with ticks against a parsed header is a
        // comparison the file always loses — every conditional request would be a
        // miss, and the header would silently do nothing.
        var fileSecond = new DateTimeOffset(lastModifiedUtc, TimeSpan.Zero);
        return fileSecond.ToUnixTimeSeconds() <= since.ToUnixTimeSeconds();
    }

    private readonly record struct CacheEntry(FileMetadata Metadata, DateTimeOffset StoredAt);

    private readonly record struct FileMetadata
    {
        public required string PhysicalPath { get; init; }

        public required long Length { get; init; }

        public required DateTime LastModifiedUtc { get; init; }

        public required string ETag { get; init; }

        /// <summary>The encoding of a pre-compressed variant, when one is being served.</summary>
        public string? CompressedEncoding { get; init; }

        /// <summary>Does the filename carry a content hash, making it cacheable forever?</summary>
        public bool IsImmutable { get; init; }
    }
}
