using System;
using System.Collections.Generic;

namespace Hkm.Plugin.StaticFiles;

/// <summary>Extension to <c>Content-Type</c>.</summary>
/// <remarks>
/// <para>
/// A FIXED TABLE, NOT A LOOKUP IN THE OPERATING SYSTEM'S. The system mime database
/// differs between a developer's laptop, a build container and a production host, so
/// a server that consults it serves the same file as a different type depending on
/// where it is deployed — and for a <c>.js</c> file that difference is the browser
/// refusing to execute it. A table in the binary behaves identically everywhere.
/// </para>
/// <para>
/// EVERY TEXT TYPE CARRIES <c>charset=utf-8</c>. Without it a browser guesses, and a
/// guess of windows-1252 on a UTF-8 page is mojibake at best; for HTML it was also
/// historically a cross-site-scripting vector, because a page sniffed as UTF-7 could
/// smuggle a script tag past an escaper that only knew about UTF-8.
/// </para>
/// </remarks>
internal static class ContentTypes
{
    private static readonly Dictionary<string, string> Table = new(StringComparer.OrdinalIgnoreCase)
    {
        // Markup and styling
        [".html"] = "text/html; charset=utf-8",
        [".htm"] = "text/html; charset=utf-8",
        [".xhtml"] = "application/xhtml+xml; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".xml"] = "application/xml; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8",
        [".csv"] = "text/csv; charset=utf-8",

        // Scripts and data
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".map"] = "application/json; charset=utf-8",
        [".wasm"] = "application/wasm",

        // Images
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".avif"] = "image/avif",
        [".ico"] = "image/x-icon",
        [".bmp"] = "image/bmp",

        // SVG IS NOT JUST AN IMAGE. It can contain script, and a browser executes it
        // when the file is navigated to directly — so user-uploaded SVG served from
        // the same origin is stored cross-site scripting. The type is correct here;
        // an upload directory should serve it as an attachment instead.
        [".svg"] = "image/svg+xml",

        // Fonts
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".eot"] = "application/vnd.ms-fontobject",

        // Media
        [".mp4"] = "video/mp4",
        [".webm"] = "video/webm",
        [".ogv"] = "video/ogg",
        [".mp3"] = "audio/mpeg",
        [".ogg"] = "audio/ogg",
        [".wav"] = "audio/wav",
        [".flac"] = "audio/flac",
        [".m4a"] = "audio/mp4",

        // Documents and archives
        [".pdf"] = "application/pdf",
        [".zip"] = "application/zip",
        [".gz"] = "application/gzip",
        [".br"] = "application/brotli",
        [".tar"] = "application/x-tar",

        // Manifests
        [".webmanifest"] = "application/manifest+json; charset=utf-8",
        [".appcache"] = "text/cache-manifest; charset=utf-8",
    };

    /// <summary>The type for an extension, or <c>null</c> when it is not known.</summary>
    public static string? For(string extension, IDictionary<string, string>? overrides)
    {
        if (extension.Length == 0)
        {
            return null;
        }

        // Overrides win, so an application can add a type or correct one without this
        // file being edited.
        if (overrides is not null && overrides.TryGetValue(extension, out var custom))
        {
            return custom;
        }

        return Table.TryGetValue(extension, out var known) ? known : null;
    }
}
