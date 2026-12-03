#!/usr/bin/env bash
# Builds the plugin ZIP (DLL + meta.json + icon) for Jellyfin 12.4.
# Usage: scripts/package.sh 0.1.0  →  dist/Jellyfin.Plugin.Healfin_12.4.zip (net10.0, targetAbi 12.4.0.0)
# CONFIGURATION=Debug builds the fault-injection variant, for a test server only.
set -euo pipefail
version="${1:?usage: scripts/package.sh <version, e.g. 0.1.0>}"
full="${version}.0"
config="${CONFIGURATION:-Release}"
root="$(cd "$(dirname "$0")/.." && pwd)"
dist="$root/dist"
stage="$dist/stage"
zip="$dist/Jellyfin.Plugin.Healfin_12.4.zip"
rm -rf "$dist"
mkdir -p "$stage"

# Everything but the final key=value lines goes to stderr: the CI appends stdout to $GITHUB_OUTPUT.
dotnet build "$root/Jellyfin.Plugin.Healfin/Healfin.csproj" --configuration "$config" --no-incremental --nologo -v q \
  -p:Version="$full" -p:AssemblyVersion="$full" -p:FileVersion="$full" >&2
cp "$root/Jellyfin.Plugin.Healfin/bin/$config/net10.0/Jellyfin.Plugin.Healfin.dll" "$stage/" >&2
cp "$root/assets/icon.png" "$stage/" >&2

# Jellyfin reads these keys case-sensitively (camelCase): PascalCase ones are silently ignored.
jq -n --arg ver "$full" --arg ts "$(date -u +%Y-%m-%dT%H:%M:%S)" '{
  guid: "bfee0977-b440-423d-a408-9b0413d8e3a4",
  name: "Healfin",
  description: "Read-only operational health checks for Jellyfin.",
  overview: "Measures the server from inside and returns verdicts for an external monitor.",
  owner: "MorganKryze",
  category: "General",
  version: $ver,
  timestamp: $ts,
  targetAbi: "12.4.0.0",
  changelog: "",
  autoUpdate: true,
  imagePath: "icon.png",
  assemblies: ["Jellyfin.Plugin.Healfin.dll"]
}' > "$stage/meta.json"

(cd "$stage" && zip -q -X "$zip" Jellyfin.Plugin.Healfin.dll meta.json icon.png) >&2
echo "version=$full"
echo "checksum=$( (md5sum "$zip" 2>/dev/null || md5 -r "$zip") | awk '{print toupper($1)}')"
