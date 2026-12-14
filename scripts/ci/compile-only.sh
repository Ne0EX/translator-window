#!/usr/bin/env bash
# Compile-only check of the Windows-targeted projects on a Linux or macOS host (needs the .NET 8 SDK).
# Nothing is run: the app and the check projects are WPF/WinForms, so their checks stay in the Windows job.
# What this proves: every project still compiles with the Windows targeting pack, with warnings as errors except
# the baseline below. NuGet audit is off here so a new advisory cannot fail a compile check; the Windows job audits.
# Usage: scripts/ci/compile-only.sh
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/../.."

# One line per build: project | warning ids tolerated (comma separated) | extra MSBuild arguments.
# The tolerated ids are the baseline measured on 2026-12-05; delete an id when the warning is fixed, never add one.
# A new Windows-targeted project joins by adding one line.
# Left out on purpose: tests/OcrSmoke (does not compile at the commit this was written: SpatialOcr.cs uses a missing
# SourceStyleEvidence type) and the legacy src/Translumo.* libraries (not referenced by the app or the solution).
builds=(
  "src/Translumo/Translumo.csproj|WFAC010|"
  "src/Translumo/Translumo.csproj|WFAC010|-p:Channel=nightly"
  "tests/overlay/OverlayCheck.csproj|CS0649|"
  "tests/layout-hold/LayoutHoldCheck.csproj|CS0649,CS8604|"
  "tests/replay/ReplayCheck.csproj|WFAC010|"
  "tests/color-style/ColorStyleCheck.csproj||"
  "tests/scroll-alignment/ScrollAlignmentCheck.csproj||"
  "tests/reading-scope/ReadingScopeCheck.csproj||"
  "tests/unreadable/UnreadableCheck.csproj|WFAC010|"
  "tests/manga/MangaCheck.csproj|WFAC010|"
  "tests/integration/IntegrationCheck.csproj|WFAC010|"
  "tests/capture/CaptureCheck.csproj||"
  "local-model/check/BridgeCheck.csproj||"
)

for build in "${builds[@]}"; do
  IFS='|' read -r project tolerated extra <<<"$build"
  echo "== compile-only: $project $extra (tolerating: ${tolerated:-nothing})"
  # shellcheck disable=SC2086  # $extra is intentionally split into arguments
  dotnet build "$project" -c Release --nologo -v q --no-incremental \
    -p:EnableWindowsTargeting=true -p:NuGetAudit=false \
    -p:TreatWarningsAsErrors=true "-p:WarningsNotAsErrors=${tolerated//,/%3B}" $extra
done
echo "compile-only: ${#builds[@]} builds passed"
