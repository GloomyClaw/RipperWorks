# RipperWorks

Windows desktop mod manager for Cyberpunk 2077.

This repository contains the complete application source code for RipperWorks v1.0.4. The source under `src/` contains the six application projects. Internal development documents, agent instructions, tests and review tools are intentionally excluded from this public repository.

## Building

Requirements:

- Windows
- .NET SDK 10.0.405, as pinned in `global.json`

Build the application with:

```powershell
dotnet build .\RipperWorks.sln -c Release
```

## Nexus Mods integration

RipperWorks includes Nexus Mods integration for metadata, requirements/dependencies, update checking, NXM handling, and download workflows. Authenticated functionality uses OAuth; user-supplied Nexus Personal API Keys are not supported.

## License

No open-source license has been granted at this time. See [Third-party notices](THIRD-PARTY-NOTICES.md) for the licenses of components used by the application.
