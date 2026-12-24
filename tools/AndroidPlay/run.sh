#!/bin/bash
# Runs the Android test player through its scenarios in a headless emulator of its own, and collects logs and screenshots.
#
#   run.sh <apk> <media directory> <output directory> [scenario...]
#
# ANDROID_HOME names an SDK with platform-tools, emulator and the system image; IMAGE names the image under it
# (default system-images/android-35/default/arm64-v8a). lost-device and noisy need an image that allows "adb root".
set -u
apk=$1
media=$2
mkdir -p "$3"
out=$(cd "$3" && pwd)
shift 3
scenarios=${*:-play controls mse background steal noisy lost-device bench}
image=${IMAGE:-system-images/android-35/default/arm64-v8a}
abi=${image##*/}
app=ai.recursive.onevideo.androidplay
files=/sdcard/Android/data/$app/files

work="$out/../.emulator"
mkdir -p "$work/avd/ov.avd" "$work/home"
export ANDROID_AVD_HOME="$work/avd" ANDROID_USER_HOME="$work/home" ANDROID_SDK_ROOT="$ANDROID_HOME"
export ANDROID_ADB_SERVER_PORT=$((20000 + $$ % 10000))
port=$((5600 + ($$ % 40) * 2))
serial=emulator-$port
adb() { "$ANDROID_HOME/platform-tools/adb" -s $serial "$@"; }

printf 'avd.ini.encoding=UTF-8\npath=%s\ntarget=android-35\n' "$work/avd/ov.avd" > "$work/avd/ov.ini"
cat > "$work/avd/ov.avd/config.ini" <<EOF
AvdId=ov
abi.type=$abi
hw.cpu.arch=$([ "$abi" = arm64-v8a ] && echo arm64 || echo x86_64)
hw.cpu.ncore=4
hw.ramSize=3072
hw.lcd.width=1080
hw.lcd.height=2400
hw.lcd.density=420
hw.gpu.enabled=yes
hw.audioOutput=yes
disk.dataPartition.size=2G
image.sysdir.1=$image/
tag.id=default
EOF

"$ANDROID_HOME/platform-tools/adb" start-server >/dev/null 2>&1
"$ANDROID_HOME/emulator/emulator" -avd ov -port $port -no-window -no-audio -no-boot-anim -no-snapshot -gpu swiftshader_indirect \
    > "$out/emulator.log" 2>&1 &
emulator=$!
trap 'adb emu kill >/dev/null 2>&1; sleep 2; kill $emulator 2>/dev/null; "$ANDROID_HOME/platform-tools/adb" kill-server' EXIT
for _ in $(seq 300); do
    [ "$(adb shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" = 1 ] && break
    kill -0 $emulator 2>/dev/null || { tail -5 "$out/emulator.log"; exit 1; }
    sleep 1
done
[ "$(adb shell getprop sys.boot_completed | tr -d '\r')" = 1 ] || { echo "the emulator did not boot"; exit 1; }
adb install -r "$apk" >/dev/null || exit 1
adb shell mkdir -p $files
for file in "$media"/*.webm "$media"/*.mp4; do
    adb push "$file" $files/ >/dev/null || exit 1
done

# start <name> <file> <action> [extra am arguments, as one string]
start() {
    name=$1
    adb shell am force-stop $app
    adb logcat -c
    adb shell "am start -W -n $app/.MainActivity --es file $2 --es action $3 ${4:-}" >/dev/null
}

# await <pattern> <seconds>
await() {
    for _ in $(seq "$2"); do
        adb logcat -d -s OVPLAY:I | grep -qE "$1" && return 0
        sleep 1
    done
    echo "$name: waited in vain for $1"
    return 1
}

finish() {
    await ': (DONE|FAIL Java|FAIL System)' "${1:-90}"
    adb logcat -d -v time -s OVPLAY:I AndroidRuntime:E DEBUG:F libc:F > "$out/$name.log"
    echo "== $name"
    grep -E 'PASS|FAIL|sync:|cost:|rate 1.5:|bench |playing [0-9]|Fatal|FATAL' "$out/$name.log" | sed 's/^.*OVPLAY[^:]*: //' | cut -c1-200
}

# Whether the app has an active track in the audio server, and the levels the mixer has seen.
audio() {
    adb shell dumpsys audio | grep -E "AudioPlaybackConfiguration.*$(adb shell pidof $app | tr -d '\r')" | grep -oE 'state:[a-z]+|usage=[A-Z_]+' | tr '\n' ' '
}

for scenario in $scenarios; do
    case $scenario in
    play)
        for file in vp9-opus-720.webm vp9-opus-1080.webm av1-aac-720.mp4 av1-aac-1080.mp4; do
            start "play-${file%.*}" $file play
            await 'playing [0-9]' 40
            sleep 3
            adb exec-out screencap -p > "$out/$name.png"
            echo "$name audio: $(audio)" | tee "$out/$name.audio.txt"
            adb shell dumpsys media.audio_flinger | grep -A6 -m3 'Signal power history' >> "$out/$name.audio.txt"
            finish
        done
        ;;
    undrawn)
        for file in vp9-opus-720.webm vp9-opus-1080.webm av1-aac-720.mp4 av1-aac-1080.mp4; do
            start "undrawn-${file%.*}" $file play "--es draw none"
            finish
        done
        ;;
    controls)
        for file in vp9-opus-720.webm av1-aac-720.mp4; do
            start "controls-${file%.*}" $file controls
            finish
        done
        ;;
    mse)
        start mse-vp9-opus vp9-opus-720.webm mse "--es type 'video/webm; codecs=\"vp9,opus\"'"
        finish
        start mse-av1-aac av1-aac-720-frag.mp4 mse "--es type 'video/mp4; codecs=\"av01.0.05M.08,mp4a.40.2\"'"
        finish
        ;;
    background)
        start background vp9-opus-720.webm play
        await 'at 3\.|at 2\.' 40
        echo "before: $(audio)"
        adb shell input keyevent KEYCODE_HOME
        sleep 4
        echo "in the background: $(audio)"
        adb shell am start -n $app/.MainActivity >/dev/null
        sleep 2
        echo "back: $(audio)"
        finish
        grep -E 'background:|foreground:' "$out/$name.log" | sed 's/^.*OVPLAY[^:]*: //'
        ;;
    steal)
        start steal vp9-opus-720.webm steal
        finish
        ;;
    noisy)
        adb root >/dev/null && adb wait-for-device
        start noisy vp9-opus-720.webm play
        await 'at 2\.' 40
        adb shell am broadcast -a android.media.AUDIO_BECOMING_NOISY >/dev/null
        sleep 2
        adb logcat -d -v time -s OVPLAY:I > "$out/$name.log"
        echo "== $name"
        grep -E 'noisy|paused' "$out/$name.log" | tail -3 | sed 's/^.*OVPLAY[^:]*: //'
        ;;
    lost-device)
        adb root >/dev/null && adb wait-for-device
        start lost-device vp9-opus-720.webm play
        await 'at 2\.' 40
        adb shell pkill audioserver
        sleep 2
        echo "after the audio server died: $(audio)"
        finish
        grep -E ': at ' "$out/$name.log" | sed 's/^.*OVPLAY[^:]*: //' | head -12
        ;;
    bench)
        for file in vp9-opus-720.webm vp9-opus-1080.webm av1-aac-720.mp4 av1-aac-1080.mp4; do
            start "bench-${file%.*}" $file bench
            finish 600
        done
        ;;
    esac
done
