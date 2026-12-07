# Hkm.Plugin.StaticFiles

Serves files from a root directory, with ETags, conditional requests, byte ranges and pre-compressed variants.

A plugin for the [AlfacodeTeam Service Platform](https://github.com/AlfaCode-Team/AlfacodeTeam.ServicePlatform) — the Gated Demand Architecture kernel for .NET. Pure C#, Base Class Library only, no third-party dependencies.

```
dotnet add package Hkm.Plugin.StaticFiles
```

## What it declares

`module.json` is the single source of truth the kernel reads at boot. This section is generated from it.

| | |
|---|---|
| **Solves** | `http.static` |
| **Requires** | `http.protocol` |
| **Exposes** | `StaticFileOptions` |

### Configuration

Every one of these is declared in `module.json`. A key the module reads but does not declare fails the boot rather than reading as absent.

| Key | Type | Default |
|---|---|---|
| `STATIC_ROOT` | string | `"wwwroot"` |
| `STATIC_PREFIX` | string | `"/"` |
| `STATIC_CACHE_SECONDS` | int | `3600` |
| `STATIC_IMMUTABLE_CACHE_SECONDS` | int | `31536000` |
| `STATIC_SERVE_PRECOMPRESSED` | bool | `true` |
| `STATIC_INDEX_FILE` | string | `"index.html"` |
| `STATIC_DIRECTORY_LISTING` | bool | `false` |
| `STATIC_METADATA_CACHE_ENTRIES` | int | `1024` |

## Package dependencies

Pinned to an **exact** version, deliberately:

- [`Hkm.Plugin.Http`](https://github.com/AlfaCode-Team/Hkm.Plugin.Http)
- [`AlfacodeTeam.ServicePlatform.Kernel`](https://github.com/AlfaCode-Team/AlfacodeTeam.ServicePlatform)

The whole platform ships on one version number. A plugin references the kernel and sometimes a sibling, and .NET resolves those references at **build** time but binds them at **load** time: a signature that changed between two independently-versioned packages is not a compile error in the consuming application, it is a `MissingMethodException` the first time that code path runs. So every first-party reference here is written `[0.1.0]` — in brackets, meaning that version and no other — and the combination you restore is the combination that was built and tested together.

## Composing it

How the twelve plugins order themselves, what each security decision costs, and how to run them as a service are documented once for the whole set, in [the kernel repository](https://github.com/AlfaCode-Team/AlfacodeTeam.ServicePlatform/blob/main/plugins/README.md).

## Licence

MIT. See [LICENSE](LICENSE).
