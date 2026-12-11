#!/usr/bin/env bash
# The trademark gate of the release workflow (plan GL3, the release checklist of the hub): while no clearance is recorded, only an alpha prerelease (X.Y.Z-alpha.N, or X.Y.Z-alpha.N.M for a fix between two kernel releases, hub ADR 0024) may be packed for publication.
# A clearance is recorded by the maintainer, who then sets the repository variable TRADEMARK_CLEARED to "true" (see docs/releasing.md); nothing else makes a stable, beta or release candidate version pass.
# Usage: build/check-release-version.sh <version>      (reads TRADEMARK_CLEARED from the environment)
#        build/check-release-version.sh --self-test    (runs the rule over a table of cases; CI runs it on every pull request)
set -euo pipefail

check() {
  local version="$1" cleared="${2:-}"
  if [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+-alpha\.[0-9]+(\.[0-9]+)?$ ]]; then
    return 0
  fi
  [[ "$cleared" == "true" ]]
}

if [[ "${1:-}" == "--self-test" ]]; then
  failed=0
  expect() { # expect <accepted|refused> <version> [cleared]
    local want="$1" version="$2" cleared="${3:-}" got=refused
    if check "$version" "$cleared"; then got=accepted; fi
    if [[ "$got" != "$want" ]]; then echo "FAIL: version '$version' with TRADEMARK_CLEARED='$cleared' was $got, expected $want." >&2; failed=1; fi
  }
  expect accepted 0.1.0-alpha.0
  expect accepted 0.1.0-alpha.1
  expect accepted 0.1.0-alpha.2
  expect accepted 0.2.0-alpha.1
  expect accepted 0.1.0-alpha.12
  expect accepted 1.2.3-alpha.1
  # A fix between two kernel releases (hub ADR 0024).
  expect accepted 0.2.0-alpha.6.1
  expect accepted 0.2.0-alpha.6.12
  expect refused 0.2.0-alpha.6.
  expect refused 0.2.0-alpha.6.1.1
  expect refused 0.2.0-alpha.6.x
  expect refused 0.1.0
  expect refused 1.0.0
  expect refused 0.1.0-beta.1
  expect refused 0.1.0-rc.1
  expect refused 0.1.0-alpha
  expect refused 0.1.0-alpha.
  expect refused 0.1.0-alphabet.1
  expect refused 0.1.0-alpha.1-x
  expect refused 0.1.0+alpha.1
  expect refused ""
  # Only the exact value "true" is a recorded clearance; an empty, "false" or "1" variable is not.
  expect accepted 1.0.0 true
  expect accepted 0.2.0-beta.1 true
  expect refused 1.0.0 false
  expect refused 1.0.0 1
  expect refused 1.0.0 ""
  expect refused 1.0.0 TRUE
  [[ "$failed" == 0 ]] && echo "The release gate behaves as written."
  exit "$failed"
fi

version="${1:?usage: build/check-release-version.sh <version>}"
if check "$version" "${TRADEMARK_CLEARED:-}"; then
  echo "Version $version may be packed for release."
else
  echo "Version $version is not an alpha prerelease (X.Y.Z-alpha.N or X.Y.Z-alpha.N.M) and no trademark clearance is recorded (the repository variable TRADEMARK_CLEARED is not \"true\")." >&2
  echo "Until the maintainer records the clearance (docs/releasing.md), only an -alpha.N (or -alpha.N.M) version is released." >&2
  exit 1
fi
