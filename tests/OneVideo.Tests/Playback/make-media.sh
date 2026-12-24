#!/bin/sh
# Makes the files RealMediaTests plays from WebM's VP9 test vectors of natural film (CC BY, Blender
# Foundation), with ffmpeg run as a black box. Beside each file go ffmpeg's own checksum of every frame and
# its decoded sound, which the tests compare against.
#
#   make-media.sh <corpus directory> <output directory> [seconds, default 65]
#   ONEVIDEO_PLAYBACK_MEDIA=<output directory> then runs the tests.
set -eu
corpus=$1/vp9
out=$2
length=${3:-65}
mkdir -p "$out"
q='-hide_banner -loglevel error -nostdin -y'
noise() { echo "anoisesrc=color=pink:amplitude=0.4:sample_rate=48000:duration=$length:seed=$1"; }
sintel=$corpus/vp90-2-sintel_1920x818_tile_1x4_fpm_2279kbps.webm
bbb=$corpus/vp90-2-bbb_1920x1080_tile_1x4_2586kbps.webm
tos=$corpus/vp90-2-tos_1920x800_tile_1x4_fpm_2335kbps.webm

# make <name> <source> <start> <size> <noise seed> <encoder options>...
make() {
    name=$1 source=$2 start=$3 size=$4 seed=$5
    shift 5
    ffmpeg $q -ss $start -t $length -i "$source" -f lavfi -i "$(noise $seed)" -vf scale=$size -map 0:v -map 1:a -ac 2 "$@" "$out/$name"
}

# The openings are skipped so there is picture to look at.
make h264-aac.mp4 "$bbb" 100 640:360 5 -c:v libx264 -preset fast -g 120 -b:v 900k -pix_fmt yuv420p -c:a aac -b:a 128k
make vp8-opus.webm "$sintel" 100 640:272 1 -c:v libvpx -g 120 -b:v 900k -deadline good -cpu-used 4 -c:a libopus -b:a 96k
make vp8-vorbis.webm "$bbb" 100 640:360 2 -c:v libvpx -g 120 -b:v 1200k -deadline good -cpu-used 4 -c:a libvorbis -q:a 3
make vp9-opus.webm "$tos" 200 480:200 6 -c:v libvpx-vp9 -g 120 -b:v 400k -deadline good -cpu-used 4 -c:a libopus -b:a 96k
make vp9-aac.mp4 "$sintel" 300 480:204 7 -c:v libvpx-vp9 -g 120 -b:v 400k -deadline good -cpu-used 4 -c:a aac -b:a 128k
# AV1, small enough to decode on one thread, in both containers at 8 and 10 bits.
make av1-aac.mp4 "$bbb" 100 426:240 11 -c:v libsvtav1 -preset 8 -g 120 -b:v 300k -pix_fmt yuv420p -c:a aac -b:a 128k
make av1-opus.webm "$sintel" 100 426:182 12 -c:v libsvtav1 -preset 8 -g 120 -b:v 300k -pix_fmt yuv420p -c:a libopus -b:a 96k
make av1-10-opus.mp4 "$tos" 200 426:178 13 -c:v libsvtav1 -preset 8 -g 120 -b:v 300k -pix_fmt yuv420p10le -c:a libopus -b:a 96k
make av1-10-vorbis.webm "$sintel" 300 426:182 14 -c:v libsvtav1 -preset 8 -g 120 -b:v 300k -pix_fmt yuv420p10le -c:a libvorbis -q:a 3
# Alpha: a soft-edged disc that drifts across the picture.
ffmpeg $q -ss 200 -t $length -i "$tos" \
    -f lavfi -i "color=black:size=320x134:rate=48:duration=$length,format=gray,geq=lum='clip((90-hypot(X-160-90*sin(T/3),Y-67))*16,0,255)'" \
    -f lavfi -i "$(noise 3)" -filter_complex '[0:v]scale=320:134,format=yuv420p[c];[c][1:v]alphamerge,fps=24[v]' \
    -map '[v]' -map 2:a -ac 2 -c:v libvpx -pix_fmt yuva420p -auto-alt-ref 0 -g 96 -b:v 500k -deadline good -cpu-used 4 -c:a libopus -b:a 96k "$out/vp8-alpha-opus.webm"

ffmpeg $q -ss 200 -t $length -i "$tos" \
    -f lavfi -i "color=black:size=320x134:rate=48:duration=$length,format=gray,geq=lum='clip((90-hypot(X-160-90*sin(T/3),Y-67))*16,0,255)'" \
    -f lavfi -i "$(noise 3)" -filter_complex '[0:v]scale=320:134,format=yuv420p[c];[c][1:v]alphamerge,fps=24[v]' \
    -map '[v]' -map 2:a -ac 2 -c:v libvpx-vp9 -pix_fmt yuva420p -auto-alt-ref 0 -g 96 -b:v 500k -deadline good -cpu-used 4 -c:a libopus -b:a 96k "$out/vp9-alpha-opus.webm"

# Sound that starts a second and a half after the picture.
late() {
    name=$1 seed=$2
    shift 2
    ffmpeg $q -ss 400 -t $length -i "$sintel" -itsoffset 1.5 -f lavfi -i "$(noise $seed)" -vf scale=320:136 -map 0:v -map 1:a -ac 2 \
        -c:v libvpx -g 120 -b:v 300k -deadline good -cpu-used 5 -t $length "$@" "$out/$name"
}
late late-opus.webm 8 -c:a libopus -b:a 96k
late late-vorbis.webm 9 -c:a libvorbis -q:a 3
late late-aac.mkv 10 -c:a aac -b:a 128k

for file in h264-aac.mp4 vp8-opus.webm vp8-vorbis.webm vp9-opus.webm vp9-aac.mp4 vp8-alpha-opus.webm vp9-alpha-opus.webm late-opus.webm late-vorbis.webm late-aac.mkv av1-aac.mp4 av1-opus.webm av1-10-opus.mp4 av1-10-vorbis.webm; do
    pixels=yuv420p
    decoder=
    case $file in av1-10-*) pixels=yuv420p10le ;; esac
    # libvpx, because ffmpeg's own VP8 and VP9 decoders leave the alpha out.
    [ $file = vp8-alpha-opus.webm ] && pixels=yuva420p && decoder='-c:v libvpx'
    [ $file = vp9-alpha-opus.webm ] && pixels=yuva420p && decoder='-c:v libvpx-vp9'
    ffmpeg $q -copyts $decoder -i "$out/$file" -map 0:v -fps_mode passthrough -enc_time_base -1 -pix_fmt $pixels -f framemd5 "$out/${file%.*}.framemd5"
    # The sound on the file's timeline from zero: silence up to where a late track starts, nothing from before zero.
    ffmpeg $q -copyts -i "$out/$file" -map 0:a -af aresample=first_pts=0 -ac 2 -ar 48000 -f f32le "$out/${file%.*}.f32"
done
