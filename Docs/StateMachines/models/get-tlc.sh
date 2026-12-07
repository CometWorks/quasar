#!/usr/bin/env bash
# Downloads the pinned TLA+ tools (TLC, SANY, PlusCal) into Docs/StateMachines/models/.tools and checks the SHA-256.
# The jar is not committed. To move to another release, change both values below.
set -euo pipefail

VERSION=v1.7.4
SHA256=936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88

dir="$(cd "$(dirname "$0")" && pwd)/.tools"
jar="$dir/tla2tools.jar"

ok() { echo "$SHA256  $jar" | sha256sum --check --status; }

if [ -f "$jar" ] && ok; then
    exit 0
fi
mkdir -p "$dir"
curl --fail --silent --show-error --location --output "$jar.part" \
    "https://github.com/tlaplus/tlaplus/releases/download/$VERSION/tla2tools.jar"
mv "$jar.part" "$jar"
if ! ok; then
    echo "get-tlc.sh: SHA-256 mismatch for $jar ($VERSION)" >&2
    rm -f "$jar"
    exit 1
fi
echo "get-tlc.sh: tla2tools.jar $VERSION ready"
