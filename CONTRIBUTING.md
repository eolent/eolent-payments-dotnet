# Contributing to eolent-payments-dotnet

This repository follows the contribution rules of the hub: [CONTRIBUTING.md in eolent/eolent](https://github.com/eolent/eolent/blob/main/CONTRIBUTING.md). The points that matter here:

1. Keep pull requests small and focused on one plan item.
2. Sign off every commit with `git commit -s`. The DCO check in CI rejects commits without a `Signed-off-by` line ([ADR 0002](https://github.com/eolent/eolent/blob/main/docs/adr/0002-developer-certificate-of-origin.md)).
3. Run `dotnet build` and `dotnet test` before opening a pull request. Warnings are errors.
4. Run `dotnet format` before pushing. The rules are in `.editorconfig` (the same as in eolent-dotnet): Allman braces, four spaces, file-scoped namespaces, `System` usings first, `_camelCase` private fields, PascalCase types, members and constants, `I` and `T` prefixes, no `this.`, braces on every block. The build fails on the code-style and naming rules, and the CI job `format` runs `dotnet format whitespace` and `dotnet format style` with `--verify-no-changes`. A change to a rule starts in eolent-dotnet.
5. Adding a dependency: check its licence against [ADR 0005](https://github.com/eolent/eolent/blob/main/docs/adr/0005-technology-choices-and-dependency-policy.md), add its version to `Directory.Packages.props` (versions live only there) and add a row to the ADR's table in the hub. CI runs a licence scan against `allowed-licenses.json` on every pull request.
6. Never commit secrets, credentials or personal data.

By contributing, you agree that your contributions are licensed under the Apache License 2.0.
