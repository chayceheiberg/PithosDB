# Contributing

## Build and test

```bash
dotnet build
dotnet test -f net10.0   # .NET 10 only
dotnet test              # .NET 8, 9 and 10
```

### What you need to install

| To | Install |
|---|---|
| Build everything | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) |
| Run the tests on .NET 10 only | Nothing more |
| Run the tests on every supported version | [.NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) and [.NET 9](https://dotnet.microsoft.com/download/dotnet/9.0) runtimes |

The .NET 10 SDK builds the library for .NET 8, 9 and 10, so you don't need the older SDKs. The older runtimes are only needed to run the tests on those versions.

Plain `dotnet test` runs the tests on all three versions and fails if a runtime is missing. With only .NET 10 installed, use:

```bash
dotnet test -f net10.0
```

That is enough to open a pull request. Every pull request, and every push to `main`, runs the full test suite on all three versions via GitHub Actions.

Code in the library has to compile for .NET 8, so newer APIs need a fallback for the older versions.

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
