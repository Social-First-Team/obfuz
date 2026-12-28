#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"

CLIENT=/home/olivato/Clones/SocialFirst/PixelWorld/pixelworldsclient
ORIG="$CLIENT/Library/Obfuz/StandaloneWindows64/OriginalAssemblies/Assembly-CSharp.dll"
UNITY_MANAGED=/home/olivato/Unity/Hub/Editor/6000.3.27f2/Editor/Data/Managed
UNITY_ENGINE="$UNITY_MANAGED/UnityEngine"

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
cp "$ORIG" "$WORK/Assembly-CSharp.dll"

SEARCH=("$UNITY_ENGINE" "$UNITY_MANAGED" "$CLIENT/Library/ScriptAssemblies"
    "$CLIENT/Library/Obfuz/StandaloneWindows64/OriginalAssemblies")
while IFS= read -r d; do SEARCH+=("$d"); done < <(find "$CLIENT/Library/PackageCache" -type d -name Plugins 2>/dev/null)

dotnet build check.csproj -v q --nologo
dotnet bin/Debug/net7.0/fieldchurncheck.dll "$WORK/Assembly-CSharp.dll" "${SEARCH[@]}"
