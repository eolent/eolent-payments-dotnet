# Releasing

Every `Eolent.Payments*` package of this repository is released together, with one version (hub ADR 0004 as amended by ADR 0013: lockstep per repository). The release workflow (`.github/workflows/release.yml`) is the kernel's ([eolent-dotnet `docs/releasing.md`](https://github.com/eolent/eolent-dotnet/blob/main/docs/releasing.md)) without the hub documents of the command line tool: it packs, checks, writes the SBOM and attests on every `v*` tag, and publishes only when the two switches below are on. The gates a release must pass are in the hub's [release checklist](https://github.com/eolent/eolent/blob/main/docs/release-checklist.md).

## The two switches that guard publication

1. The repository variable **`PUBLISH_ENABLED`** is `true`. Until the trademark clearance is recorded (`TRADEMARK_CLEARED`), only an alpha (`X.Y.Z-alpha.N`, or `X.Y.Z-alpha.N.M` for a fix) passes the gate of the pack job, as in the kernel.
2. The **`release` environment** has a required reviewer (the maintainer). The publish job waits for their approval every time.

The publish job asks nuget.org for a short-lived API key with **trusted publishing** (`NuGet/login`; the repository variable `NUGET_USER` names the nuget.org account) and pushes the packages and their symbols. There is no long-lived API key.

## One-time setup (the maintainer, on the websites)

1. nuget.org, Trusted Publishing: add a policy for the owner of the `Eolent.` prefix, with the repository `eolent/eolent-payments-dotnet`, the workflow file `release.yml` and the environment `release`. The package ids are new, so the first version of each may have to be pushed by hand.
2. GitHub, repository settings: create the environment `release` with the maintainer as required reviewer; add the repository variables `NUGET_USER` and `PUBLISH_ENABLED` (`true`).
3. ReviewBot: register the repository in the gate of the project, so that pull requests here are reviewed.

## To release

One version for all of Eolent (hub ADR 0013, amended): the module is released with every kernel release, with the kernel's version, even when nothing in it changed, and its .NET and React implementations release together. A fix between two kernel releases takes the kernel's version with one more number (`0.2.0-alpha.6.1`), which sorts after it and before the next kernel release.

1. After the kernel release (and the releases of `Eolent.Parties` and `Eolent.Invoicing` with the same version) is on nuget.org, in a pull request: change `<Version>` to the kernel's version in `Directory.Build.props` and the `version` of `src/Eolent.Payments/Eolent.Payments.Api/module.json` (CI checks that they are equal), restore with `dotnet restore --force-evaluate` and commit the lock files, and move the `Unreleased` entries of `CHANGELOG.md` into a section of the version with its upgrade note. Raise `EolentInvoicingVersion` and `EolentPartiesVersion` too, and the range of `invoicing` in `module.json`. If the release needs a newer kernel, raise `EolentKernelVersion` in `Directory.Packages.props` in the same pull request, after that kernel is on nuget.org.
2. Release the React implementation (`eolent-payments-react`) with the same version, so the module catalog can name one version for both and the whole of Eolent has one.
3. Tag the merge commit with `v` and the version (`vX.Y.Z-alpha.N`, or `vX.Y.Z-alpha.N.M` for a fix) once CI is green on it, and push the tag. The tag must equal the version, or the workflow stops.
4. Approve the `release` environment. The packages appear on nuget.org after its validation.
5. Add or update the module's entry in the hub's `modules/catalog.json` (version range of the kernel, package, repository).

A published version cannot be changed or reused. A mistake is fixed with a new version, and the bad one is unlisted.
