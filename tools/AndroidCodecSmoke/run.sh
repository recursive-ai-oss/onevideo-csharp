#!/bin/sh
# run.sh <ndk> [linux-bionic-x64|linux-bionic-arm64]: publishes the check as a native Android executable.
# Then: adb push <out>/AndroidCodecSmoke <clips>.ivf /data/local/tmp/ && adb shell /data/local/tmp/AndroidCodecSmoke check /data/local/tmp/*.ivf
set -e
ndk=$1
rid=${2:-linux-bionic-x64}
case $rid in *arm64) arch=aarch64 ;; *) arch=x86_64 ;; esac
bin=$ndk/toolchains/llvm/prebuilt/linux-x86_64/bin
PATH=$bin:$PATH dotnet publish "$(dirname "$0")" -c Release -r "$rid" -m:4 \
  -p:DisableUnsupportedError=true -p:PublishAotUsingRuntimePack=true \
  -p:CppCompilerAndLinker="$bin/${arch}-linux-android28-clang" -p:ObjCopyName="$bin/llvm-objcopy"
