#!/usr/bin/env bash
# Makes the ready-to-run packages: the server and the chunker, each for Windows and for Linux.
# They bring .NET along, so nothing has to be installed to run them. The chunker still needs ffmpeg.
#
#   tools/package.sh [folder for the packages]      (default: dist)
#
# Needs the .NET 10 SDK, zip and tar. It makes the packages for both systems in one run.
# It was written and tried on Linux.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
mkdir -p "${1:-$root/dist}"
out=$(cd "${1:-$root/dist}" && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
version=$(git -C "$root" describe --always --dirty 2>/dev/null || echo unknown)
export AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

# One program file that holds the app and .NET. The files an app reads at run time stay beside it.
# The file is not compressed inside: the archive does that, and the program starts faster.
# The fourth argument says whether the program file also holds the libraries that are not .NET code.
# It has to unpack those into the user's folder at every first start, so the server keeps them beside it.
publish() {
    dotnet publish "$root/src/$1" -c Release -r "$2" --self-contained true -o "$3" -v quiet \
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract="${4:-true}" \
        -p:DebugType=None -p:DebugSymbols=false
    # Debug files of the drawing libraries, and the settings for a web server that is not used here.
    rm -f "$3"/*.pdb "$3/web.config"
}

pack() {
    local name=$1 rid=$2
    cp "$root/README.md" "$work/$name/"
    echo "Built from $version" > "$work/$name/VERSION.txt"
    if [ "$rid" = win-x64 ]; then
        (cd "$work" && rm -f "$out/$name.zip" && zip -qr "$out/$name.zip" "$name")
        echo "$out/$name.zip"
    else
        tar -C "$work" -czf "$out/$name.tar.gz" "$name"
        echo "$out/$name.tar.gz"
    fi
}

for rid in win-x64 linux-x64; do
    server=neox-server-$rid
    publish Neox.Server "$rid" "$work/$server" false
    cp "$root/packaging/server/START-HERE.txt" "$work/$server/"
    if [ "$rid" = win-x64 ]; then
        cp "$root/packaging/server/start-server.bat" "$work/$server/"
    else
        cp "$root/packaging/server/start-server.sh" "$work/$server/"
        chmod +x "$work/$server/start-server.sh" "$work/$server/Neox.Server"
    fi
    pack "$server" "$rid"

    chunker=neox-chunker-$rid
    publish Neox.Chunker "$rid" "$work/$chunker"
    publish Neox.Chunker.Cli "$rid" "$work/$chunker"
    cp "$root/packaging/chunker/START-HERE.txt" "$work/$chunker/"
    [ "$rid" = win-x64 ] || chmod +x "$work/$chunker/Neox.Chunker" "$work/$chunker/neox-chunk"
    pack "$chunker" "$rid"
done
