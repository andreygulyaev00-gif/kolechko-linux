#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."

sdk=${DOTNET:-dotnet}
project=desktop/Kolechko.csproj
PACKAGE_VERSION=$("$sdk" msbuild "$project" -nologo -getProperty:Version)
export PACKAGE_VERSION
if [[ -n "${RELEASE_TAG:-}" && "$RELEASE_TAG" != "v$PACKAGE_VERSION" ]]; then
    echo "Version $PACKAGE_VERSION in $project differs from tag $RELEASE_TAG" >&2
    exit 1
fi

stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
PUBLISH_DIR="$stage/publish"
"$sdk" restore "$project" --locked-mode
"$sdk" publish "$project" -c Release -r linux-x64 --no-restore --self-contained true \
    -p:DebugSymbols=false -p:DebugType=None -o "$PUBLISH_DIR"
chmod 755 "$PUBLISH_DIR/Kolechko"
mkdir -p dist
cp -R packaging licenses LICENSE THIRD-PARTY-NOTICES.md "$stage/"
(cd "$stage" && nfpm package --config packaging/nfpm.yaml --packager deb --target Kolechko-Linux-amd64.deb)
mv "$stage/Kolechko-Linux-amd64.deb" dist/
