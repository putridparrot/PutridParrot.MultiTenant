#!/usr/bin/env bash
# Packs the libraries, then builds and tests the samples against the packages instead of the source.
# Takes the version to give them. A release publishes the packages this leaves in artifacts/packages.
set -euo pipefail
cd "$(dirname "$0")/.."

version="${1:-0.1.0-local.$(date +%s)}" # new each time, so NuGet's cache can't supply an older build
rm -rf artifacts/packages
for project in src/*/*.csproj; do
  dotnet pack "$project" -c Release -o artifacts/packages -p:Version="$version"
done

feed="$(pwd -W 2>/dev/null || pwd)/artifacts/packages"
dotnet test tests/PutridParrot.MultiTenant.Samples.Tests -c Release \
  -p:UsePackages=true -p:MultiTenantVersion="$version" -p:RestoreAdditionalProjectSources="$feed"
