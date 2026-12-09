#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "$0")"
runtime="${1:-win-x64}"
case "$runtime" in
    win-x64|win-arm64) ;;
    *) printf 'Usage: %s [win-x64|win-arm64]\n' "$0" >&2; exit 2 ;;
esac

dotnet test tests/ResolveDuck.Core.Tests -c Release -p:RestoreLockedMode=true
dotnet publish src/ResolveDuck.App -c Release -p:ResolveDuckRuntime="$runtime" \
    -p:RestoreLockedMode=true -o "$PWD/artifacts/$runtime"

cd "artifacts/$runtime"
sha256sum ResolveDuck.exe > SHA256SUMS.txt
