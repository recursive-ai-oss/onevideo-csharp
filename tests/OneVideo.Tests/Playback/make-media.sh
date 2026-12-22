#!/bin/sh
# Makes the files RealMediaTests plays from WebM's VP9 test vectors of natural film (CC BY, Blender
# Foundation), with ffmpeg run as a black box: VP8 with Opus, with Vorbis, and with alpha. Beside each file
# go ffmpeg's own checksum of every frame and its decoded sound, which the tests compare against.
#
#   make-media.sh <corpus directory> <output directory>
#   ONEVIDEO_PLAYBACK_MEDIA=<output directory> then runs the tests.
set -eu
corpus=$1/vp9
out=$2
mkdir -p "$out"
q='-hide_banner -loglevel error -nostdin -y'
noise() { echo "anoisesrc=color=pink:amplitude=0.4:sample_rate=48000:duration=$1:seed=$2"; }

# Skip the opening titles so there is picture to look at.
ffmpeg $q -ss 100 -t 75 -i "$corpus/vp90-2-sintel_1920x818_tile_1x4_fpm_2279kbps.webm" -f lavfi -i "$(noise 75 1)" \
    -vf scale=640:272 -map 0:v -map 1:a -ac 2 -c:v libvpx -g 120 -b:v 900k -deadline good -cpu-used 4 -c:a libopus -b:a 96k "$out/opus.webm"
ffmpeg $q -ss 100 -t 70 -i "$corpus/vp90-2-bbb_1920x1080_tile_1x4_2586kbps.webm" -f lavfi -i "$(noise 70 2)" \
    -vf scale=640:360 -map 0:v -map 1:a -ac 2 -c:v libvpx -g 120 -b:v 1200k -deadline good -cpu-used 4 -c:a libvorbis -q:a 3 "$out/vorbis.webm"
# Alpha: a soft-edged disc that drifts across the picture.
ffmpeg $q -ss 200 -t 65 -i "$corpus/vp90-2-tos_1920x800_tile_1x4_fpm_2335kbps.webm" \
    -f lavfi -i "color=black:size=320x134:rate=48:duration=65,format=gray,geq=lum='clip((90-hypot(X-160-90*sin(T/3),Y-67))*16,0,255)'" \
    -f lavfi -i "$(noise 65 3)" -filter_complex '[0:v]scale=320:134,format=yuv420p[c];[c][1:v]alphamerge,fps=24[v]' \
    -map '[v]' -map 2:a -ac 2 -c:v libvpx -pix_fmt yuva420p -auto-alt-ref 0 -g 96 -b:v 500k -deadline good -cpu-used 4 -c:a libopus -b:a 96k "$out/alpha.webm"

for name in opus vorbis alpha; do
    pixels=yuv420p
    [ $name = alpha ] && pixels=yuva420p
    # libvpx, because ffmpeg's own VP8 decoder leaves the alpha out.
    ffmpeg $q -copyts -c:v libvpx -i "$out/$name.webm" -map 0:v -fps_mode passthrough -enc_time_base 1:1000 -pix_fmt $pixels -f framemd5 "$out/$name.framemd5"
    ffmpeg $q -i "$out/$name.webm" -map 0:a -ac 2 -ar 48000 -f f32le "$out/$name.f32"
done
