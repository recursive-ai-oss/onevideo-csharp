#!/bin/sh
# PlatformCheck as a NativeAOT program for this machine, then, given --wasm, in browser WASM under Node (needs the
# wasm-tools workload). Publishing fails on any trim or AOT warning.
set -eu
cd "$(dirname "$0")/../.."
out=$PWD/artifacts/platformcheck
dotnet publish samples/PlatformCheck -c Release -o "$out/native"
"$out/native/PlatformCheck"
if [ "${1:-}" = --wasm ]; then
    dotnet publish samples/PlatformCheck.Wasm -c Release -o "$out/wasm"
    (cd "$out/wasm/wwwroot" && node main.mjs)
fi
