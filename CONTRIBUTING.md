# Contributing

## Build and test

```bash
dotnet build
dotnet test
```

Building requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). `dotnet test` runs the tests on .NET 8, 9 and 10, so it also needs the .NET 8 and 9 runtimes. To test on .NET 10 only, use `dotnet test -f net10.0`.

Every push and pull request runs the full test suite via GitHub Actions.

## Releasing

Releases are published to NuGet automatically when a version tag is pushed:

```bash
git tag v1.4.0
git push origin v1.4.0
```

The publish workflow packs both projects at the tagged version, pushes to NuGet.org, and creates a GitHub Release with auto-generated notes. It signs in with [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so no API key is stored: nuget.org needs a policy for repository owner `chayceheiberg`, repository `PithosDB` and workflow `publish.yml`, with no environment.

## Further reading

- [Architecture](docs/architecture.md): how the engine works internally
- [Storage Format](docs/storage-format.md): on-disk layout of every file
