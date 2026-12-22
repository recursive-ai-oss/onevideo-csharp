#!/bin/sh
# Checks playback through a real Linux sound path without any sound hardware: a private PipeWire with only a
# null sink, ALSA's default pointed at it, and SoundCheck playing into it. Takes real time (about five minutes).
#
#   run.sh <media directory> <output directory> [scenario...]
#
# The media directory is what tests/OneVideo.Tests/Playback/make-media.sh writes. Needs pipewire,
# pipewire-pulse, wireplumber (0.5), pipewire-alsa, pactl, parec, dbus-run-session and a .NET 10 SDK.
set -eu
media=$(cd "$1" && pwd)
mkdir -p "$2"
out=$(cd "$2" && pwd)
shift 2
scenarios=${*:-drift seek underrun unplug kill-server}
project=$(cd "$(dirname "$0")" && pwd)

if [ -z "${SOUNDCHECK_PRIVATE:-}" ]; then
    for tool in pipewire pipewire-pulse wireplumber pactl parec dbus-run-session; do
        command -v $tool >/dev/null || { echo "missing: $tool" >&2; exit 2; }
    done
    dotnet build "$project/SoundCheck.csproj" -c Release -o "$out/bin" -v q -nologo -m:4

    # Each file and scenario gets a server of its own, in a session and directories of its own.
    status=0
    for file in h264-aac.mp4 vp9-opus.webm; do
        for scenario in $scenarios; do
            private=$(mktemp -d)
            chmod 700 "$private"
            mkdir -p "$private/run" "$private/config/wireplumber/wireplumber.conf.d" "$private/state" "$private/home"
            echo "=== $file $scenario (quantum ${QUANTUM:-default})"
            env -u PIPEWIRE_REMOTE -u PULSE_SINK \
                SOUNDCHECK_PRIVATE=1 XDG_RUNTIME_DIR="$private/run" PIPEWIRE_RUNTIME_DIR="$private/run" \
                XDG_CONFIG_HOME="$private/config" XDG_STATE_HOME="$private/state" \
                PULSE_SERVER="unix:$private/run/pulse/native" DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$HOME}" \
                HOME="$private/home" private="$private" \
                timeout 300 dbus-run-session -- sh "$project/run.sh" "$media" "$out" $file $scenario || { echo "exit $?"; status=1; }
            cp "$private/server.log" "$out/$file.$scenario.server.log" 2>/dev/null || true
            rm -rf "$private"
        done
    done
    exit $status
fi

# Inside the private session: $1 is the file, $2 the scenario.
file=$1
scenario=$2

# No hardware: the session manager links streams but looks for no devices.
cat >"$XDG_CONFIG_HOME/wireplumber/wireplumber.conf.d/no-devices.conf" <<'EOF'
wireplumber.profiles = {
  main = {
    monitor.alsa = disabled
    monitor.alsa-midi = disabled
    monitor.bluez = disabled
    monitor.bluez-midi = disabled
    monitor.libcamera = disabled
    monitor.v4l2 = disabled
  }
}
EOF
if [ -n "${QUANTUM:-}" ]; then
    mkdir -p "$XDG_CONFIG_HOME/pipewire/pipewire.conf.d"
    echo "context.properties = { default.clock.quantum = $QUANTUM default.clock.min-quantum = $QUANTUM default.clock.max-quantum = $QUANTUM }" \
        >"$XDG_CONFIG_HOME/pipewire/pipewire.conf.d/quantum.conf"
fi
printf 'pcm.!default { type %s }\nctl.!default { type %s }\n' "${ALSA_PLUGIN:-pipewire}" "${ALSA_PLUGIN:-pipewire}" >"$HOME/.asoundrc"

pipewire >>"$private/server.log" 2>&1 &
core=$!
wireplumber >>"$private/server.log" 2>&1 &
session=$!
pipewire-pulse >>"$private/server.log" 2>&1 &
pulse=$!
trap 'kill $pulse $session $core 2>/dev/null || true' EXIT
for _ in $(seq 100); do pactl info >/dev/null 2>&1 && break; sleep 0.1; done
pactl load-module module-null-sink sink_name=nullsink rate=48000 channels=2 >/dev/null
pactl set-default-sink nullsink
sleep 0.5
SOUNDCHECK_SERVER_PIDS="$pulse $core" "$out/bin/SoundCheck" "$media/$file" "$media/${file%.*}.f32" "$scenario" "$out"
