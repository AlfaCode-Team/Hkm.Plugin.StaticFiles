using System;
using System.Collections.Generic;
using AlfacodeTeam.ServicePlatform.Config;
using AlfacodeTeam.ServicePlatform.Container;
using AlfacodeTeam.ServicePlatform.Contracts;
using Hkm.Plugin.StaticFiles.Api.Contracts;

namespace Hkm.Plugin.StaticFiles;

/// <summary>
/// <c>http.static</c> — serving files from a directory.
/// </summary>
/// <remarks>
/// ONE THING. It does not compress (that is <c>http.compression</c>, a different
/// trade), does not route, and does not render. What it does own is the part of a
/// static server that is actually hard: conditional requests, byte ranges,
/// pre-compressed variants, and never serving a file outside its root.
/// </remarks>
public sealed class Module : ModuleBase
{
    /// <inheritdoc />
    public override string Solves => "http.static";

    /// <inheritdoc />
    public override IReadOnlyList<string> Requires => ["http.protocol"];

    /// <inheritdoc />
    public override IReadOnlyList<Type> Exposes => [typeof(StaticFileOptions)];

    /// <inheritdoc />
    public override void Register(ModuleContainer container)
    {
        ArgumentNullException.ThrowIfNull(container);

        container.Bind(_ => new StaticFileOptions(), shared: true);
    }
}

/// <summary>Reads <see cref="StaticFileOptions"/> from configuration.</summary>
public static class StaticFileConfiguration
{
    /// <summary>The options, from the compiled configuration.</summary>
    public static StaticFileOptions From(ConfigRepository config)
    {
        ArgumentNullException.ThrowIfNull(config);

        return new StaticFileOptions
        {
            RootPath = config.Get("STATIC_ROOT", "wwwroot"),
            RequestPrefix = config.Get("STATIC_PREFIX", "/"),
            CacheSeconds = config.Int("STATIC_CACHE_SECONDS", 3600),
            ImmutableCacheSeconds = config.Int("STATIC_IMMUTABLE_CACHE_SECONDS", 31_536_000),
            ServePrecompressed = config.Bool("STATIC_SERVE_PRECOMPRESSED", true),
            IndexFile = config.Get("STATIC_INDEX_FILE", "index.html"),
            DirectoryListing = config.Bool("STATIC_DIRECTORY_LISTING", false),
            MetadataCacheEntries = config.Int("STATIC_METADATA_CACHE_ENTRIES", 1024),
        };
    }
}
