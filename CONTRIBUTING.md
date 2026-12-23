# Contributing to XamlR

Issues and pull requests are welcome.

## Building and testing

Requirements: the .NET SDK pinned in `global.json` and the MAUI workload (`dotnet workload install maui`).

```shell
dotnet build XamlR.slnx
dotnet test XamlR.slnx
```

The build treats warnings as errors. Storage provider tests skip themselves unless real databases are
running; see `tests/docker-compose.storage.yml` and the README.

## Conventions

- Everything in the repository is in English: code, XML docs, comments, commit messages, issues and pull requests.
- Public types and members need XML doc comments (`GenerateDocumentationFile` is on for every library under `src/`).
- Comments explain why, not what. Do not narrate history ("now", "no longer"); that belongs in commit messages.
- Client code must stay trimming- and NativeAOT-safe.
- Prefer extending the public API to changing it. While XamlR is 0.x, a breaking change needs a minor version bump.
- Package versions are managed centrally in `Directory.Packages.props`.

## Pull requests

- Target `main`. CI must be green: build and tests on Windows, storage providers on Linux.
- Keep a pull request to one topic and add tests for behaviour changes.
- Commit messages: a short imperative or descriptive summary line (about 72 characters), a blank line, then details if needed.
- To release, bump `<Version>` in `Directory.Build.props`. CI publishes to nuget.org after the merge.
