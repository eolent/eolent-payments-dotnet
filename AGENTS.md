# AGENTS.md

Guidance for AI coding agents (and humans) working in this repository. The module itself has its own guide, [`src/Eolent.Payments/AGENTS.md`](src/Eolent.Payments/AGENTS.md): read both.

## What this repository is

The C# implementation of the **Payments** add-on module of Eolent (hub [ADR 0013](https://github.com/eolent/eolent/blob/main/docs/adr/0013-add-on-modules.md)). It needs the Invoicing add-on. The specification lives in the hub, [eolent/eolent](https://github.com/eolent/eolent): `docs/prd/payments.md` (the ERD is not written yet), the API conventions and the ADRs. When this code and the specification disagree, the specification wins, and the fix is a pull request in one of the two repositories.

The kernel is **not** here: this repository uses the released `Eolent.Kernel*` packages from nuget.org (from [eolent-dotnet](https://github.com/eolent/eolent-dotnet)), and of Invoicing only the released `Eolent.Invoicing.Contracts` (the tests also host `Eolent.Invoicing` and `Eolent.Parties`). A Kotlin implementation follows the same design, so nothing in the contract is specific to .NET.

## Layout

```
Eolent.Payments.sln
Directory.Build.props       shared settings, package metadata, the one version of this repository's packages
Directory.Packages.props    every dependency version; EolentKernelVersion, EolentInvoicingVersion and EolentPartiesVersion
src/Eolent.Payments/     the module: five layer projects and the package Eolent.Payments
tests/Eolent.Payments.Tests
build/                      the package checks and the release gate, as in the kernel
```

## Versions

One version for all of Eolent (hub ADR 0013, amended): the module is released with every kernel release, with the kernel's version, and its implementations release together. `<Version>` in `Directory.Build.props` equals the `version` of `module.json`.

## Rules

1. Warnings are errors. Run `dotnet format` before pushing (the CI job `format` checks it).
2. Target `net10.0`.
3. A new NuGet dependency must be permissive (hub ADR 0005); its version goes to `Directory.Packages.props` only.
4. Sign off every commit (`git commit -s`).
5. Never commit secrets, credentials or personal data. Sample data uses invented names, numbers and the domains `example.com`, `*.example` and `*.test`.
6. Money is never a floating-point number: amounts are `decimal` with two places.
7. Keep pull requests small and tied to one plan item.
8. This repository is public. A file, test or commit message names no customer, employer, internal project or private repository, and holds no path of a machine.

## Standards

ReviewBot holds pull requests here to the rules the hub generates from its ADRs; see [`.reviewbot.yaml`](.reviewbot.yaml). Releases: [`docs/releasing.md`](docs/releasing.md).
