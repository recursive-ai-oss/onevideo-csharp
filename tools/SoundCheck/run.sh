#!/bin/sh
# Checks playback through a real Linux sound path without any sound hardware: a private PipeWire with only a
# null sink, ALSA's default pointed at it, and SoundCheck playing into it. Takes real time (about seven minutes).
#
#   run.sh <media directory> <output directory> [scenario...]
#
# The media directory is what tests/OneVideo.Tests/Playback/make-media.sh writes. Needs pipewire,
# pipewire-pulse, wireplumber (0.4 or 0.5), pipewire-alsa, pactl, parec, dbus-run-session and a .NET 10 SDK.
set -eu
media=$(cd "$1" && pwd)
mkdir -p "$2"
out=$(cd "$2" && pwd)
shift 2
scenarios=${*:-drift seek underrun unplug kill-server}
project=$(cd "$(dirname "$0")" && pwd)

# A session can mount folders under its own directories, and deleting through a mount removes the files behind it.
# So unmount first, and leave the directory alone if anything is still mounted or the mounts can't be read.
mounts_under() { awk -v d="$1/" 'index($5 "/", d) == 1 { print $5 }' /proc/self/mountinfo; }
remove_session() {
    mounts=$(mounts_under "$1") || { echo "left $1: can't read the mounts" >&2; return 1; }
    for mount in $(echo "$mounts" | sort -r); do
        fusermount3 -u "$mount" 2>/dev/null || fusermount -u "$mount" 2>/dev/null || umount "$mount" 2>/dev/null || true
    done
    mounts=$(mounts_under "$1") && [ -z "$mounts" ] || { echo "left $1: still mounted: $mounts" >&2; return 1; }
    rm -rf --one-file-system "$1"
}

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
            mkdir -p "$private/run" "$private/config/wireplumber/wireplumber.conf.d" "$private/state" "$private/data" "$private/cache" "$private/home"
            chmod 700 "$private" "$private/run"
            echo "=== $file $scenario"
            env -u PIPEWIRE_REMOTE -u PULSE_SINK \
                SOUNDCHECK_PRIVATE=1 XDG_RUNTIME_DIR="$private/run" PIPEWIRE_RUNTIME_DIR="$private/run" \
                XDG_CONFIG_HOME="$private/config" XDG_STATE_HOME="$private/state" \
                XDG_DATA_HOME="$private/data" XDG_CACHE_HOME="$private/cache" \
                PULSE_SERVER="unix:$private/run/pulse/native" DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$HOME}" \
                HOME="$private/home" private="$private" GVFS_DISABLE_FUSE=1 \
                timeout 300 dbus-run-session -- sh "$project/run.sh" "$media" "$out" $file $scenario || { echo "exit $?"; status=1; }
            cp "$private/server.log" "$out/$file.$scenario.server.log" 2>/dev/null || true
            remove_session "$private" || status=1
        done
    done
    exit $status
fi

# Inside the private session: $1 is the file, $2 the scenario.
file=$1
scenario=$2

# No hardware: the session manager links streams but looks for no devices. 0.5 takes a profile; 0.4 takes
# files that replace those of the same name which switch the monitors on.
config=$XDG_CONFIG_HOME/wireplumber
cat >"$config/wireplumber.conf.d/no-devices.conf" <<'EOF'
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
mkdir -p "$config/main.lua.d" "$config/bluetooth.lua.d"
cat >"$config/main.lua.d/90-enable-all.lua" <<'EOF'
load_module("metadata")
default_access.enable()
device_defaults.enable()
stream_defaults.enable()
load_script("intended-roles.lua")
load_script("suspend-node.lua")
load_script("sm-objects.lua")
EOF
: >"$config/bluetooth.lua.d/90-enable-all.lua"
printf 'pcm.!default { type %s }\nctl.!default { type %s }\n' "${ALSA_PLUGIN:-pipewire}" "${ALSA_PLUGIN:-pipewire}" >"$HOME/.asoundrc"

# The server, as a script of its own so that SoundCheck can start it again after killing it.
cat >"$private/start-server" <<'EOF'
: >"$private/pids"
# The other two give up if PipeWire is not listening yet. A killed server leaves its socket behind.
rm -f "$XDG_RUNTIME_DIR/pipewire-0"
for daemon in pipewire wireplumber pipewire-pulse; do
    $daemon >>"$private/server.log" 2>&1 &
    echo $! >>"$private/pids"
    for _ in $(seq 300); do [ -S "$XDG_RUNTIME_DIR/pipewire-0" ] && break; sleep 0.1; done
done
for _ in $(seq 100); do pactl info >/dev/null 2>&1 && break; sleep 0.1; done
pactl load-module module-null-sink sink_name=nullsink rate=48000 channels=2 >/dev/null
# The session manager may still be starting, and the server refuses a default sink until it has.
for _ in $(seq 300); do pactl set-default-sink nullsink 2>/dev/null && exit 0; sleep 0.1; done
pactl set-default-sink nullsink
EOF
trap 'kill $(cat "$private/pids") 2>/dev/null || true' EXIT
sh "$private/start-server"
uname -sr; pactl info | grep -i "server name"; echo "sinks: $(pactl list short sinks | cut -f2 | tr '\n' ' ')"; echo "$(nproc) cores, load $(cut -d' ' -f1-3 /proc/loadavg)"
pactl set-default-sink nullsink
sleep 0.5
SOUNDCHECK_SERVER_PIDS="$private/pids" SOUNDCHECK_START_SERVER="sh $private/start-server" "$out/bin/SoundCheck" "$media/$file" "$media/${file%.*}.f32" "$scenario" "$out"
echo "load after $(cut -d' ' -f1-3 /proc/loadavg)"
