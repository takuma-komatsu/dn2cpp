#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
revision=cd019d6d4e69a9aeeb981b4a6ce4b89e3298f7f4
destination="${1:-$root/artifacts/unrealsharp/plugin}"
if [[ -e "$destination" || -L "$destination" ]]; then
    echo "Refusing to modify an existing checkout: $destination" >&2
    exit 1
fi
mkdir -p "$(dirname "$destination")"
git clone --no-checkout https://github.com/takuma-komatsu/UnrealSharp-dn2cpp.git "$destination"
git -C "$destination" checkout --detach "$revision"
printf '%s\n' "Prepared $destination at $revision with dn2cpp integration."
