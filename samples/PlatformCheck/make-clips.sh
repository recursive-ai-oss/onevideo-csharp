#!/bin/sh
# Makes PlatformCheck's clips and their expected checksums with ffmpeg, run as a black box. Each codec gets a bare stream for
# the decoder (Annex B or IVF), the same packets in a container with sound for the player, and the SHA-256 of ffmpeg's decoded
# frames of both (they are the same frames).
set -eu
cd "$(dirname "$0")/Clips"
q='-hide_banner -loglevel error -nostdin -y'
rm -f ./*

# make <name> <bare extension> <container extension> <audio codec> <pixel format> <encoder options>...
make() {
    name=$1 bare=$2 container=$3 audio=$4 format=$5
    shift 5
    ffmpeg $q -f lavfi -i testsrc2=size=192x112:rate=30 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=1.34 \
        -map 0:v -map 1:a -frames:v 40 -pix_fmt "$format" -g 20 "$@" -c:a "$audio" -b:a 48k "$name.$container"
    ffmpeg $q -i "$name.$container" -map 0:v -c:v copy "$name.$bare"
    # The decoder that ffmpeg picks for the stream; its frames are compared, never its source.
    ffmpeg $q -i "$name.$bare" -fps_mode passthrough -f rawvideo -pix_fmt "$format" - | sha256sum | cut -c1-64 > "$name.sha256"
}

make h264 h264 mp4 aac yuv420p -c:v libx264 -bf 3 -b:v 300k
make vp8 ivf webm libvorbis yuv420p -c:v libvpx -b:v 300k
make vp9 ivf webm libopus yuv420p -c:v libvpx-vp9 -b:v 200k
make vp9-10 ivf webm libopus yuv420p10le -c:v libvpx-vp9 -b:v 200k
make av1 ivf mp4 aac yuv420p -c:v libaom-av1 -cpu-used 6 -b:v 200k
make av1-10 ivf webm libopus yuv420p10le -c:v libaom-av1 -cpu-used 6 -b:v 200k
