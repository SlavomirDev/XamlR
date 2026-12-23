# XamlR: rules for coding agents

XamlR is a public, general-purpose library: server-driven UI for .NET MAUI. Nothing here may depend on or name a private product that uses it. Examples use neutral subjects: a shop, videos, tasks.

Read `CONTRIBUTING.md` for conventions and `docs/ARCHITECTURE.md` for the contracts between the parts.

## Code

- .NET first, and our own code before a new dependency. A new package needs a reason in the pull request.
- Server and Client never reference each other; both reference only Protocol.
- Client code stays trimming- and NativeAOT-safe.
- Comments are in English and only where they add something the code does not say: a reason, a limit, a trap.
- The public API is extended rather than changed. A breaking change bumps the minor version while XamlR is 0.x.

## Checks

```shell
dotnet build XamlR.slnx
dotnet test XamlR.slnx
```

Storage tests skip themselves without databases; CI runs them on real ones.

## Git

- Work in a branch, one topic each. `main` changes only through a pull request with green CI, and holds only finished work.
- No secrets, personal data, private addresses or machine paths in code, tests, docs or commit messages.
- Commits written with Claude end with a `Co-Authored-By: Claude <model> <noreply@anthropic.com>` line.
- A release is a bump of `<Version>` in `Directory.Build.props`; CI publishes it after the merge.
