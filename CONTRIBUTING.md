# Contributing

## Build and test

```bash
dotnet build
dotnet test
```

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

Every push and pull request runs the full test suite via GitHub Actions.

## Releasing

Releases are published to NuGet automatically when a version tag is pushed:

```bash
git tag v1.4.0
git push origin v1.4.0
```

The publish workflow packs both projects at the tagged version, pushes to NuGet.org, and creates a GitHub Release with auto-generated notes. A `NUGET_API_KEY` secret must be configured under **repo → Settings → Secrets and variables → Actions**.

## Further reading

- [Architecture](docs/architecture.md): how the engine works internally
- [Storage Format](docs/storage-format.md): on-disk layout of every file
