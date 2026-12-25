#!/bin/sh
# Makes the files LinuxNvdecTests decodes on a graphics card, with ffmpeg run as a black box, and beside each one
# the checksum of every frame as ffmpeg's own software decoder gives it. Where a file is an elementary stream put into
# MP4, the checksums are of the stream itself: ffmpeg made up the times in that MP4 and leaves a picture out reading it.
#
#   make-media.sh <H.264 conformance directory> <output directory>
#   ONEVIDEO_H264_MEDIA=<output directory> then runs the tests.
set -eu
corpus=$1
out=$2
mkdir -p "$out"
q='-hide_banner -loglevel error -nostdin -y'
x='-c:v libx264 -pix_fmt yuv420p'
make() { name=$1 size=$2 frames=$3; shift 3; ffmpeg $q -f lavfi -i testsrc2=s=$size:r=30 -frames:v $frames $x "$@" "$out/$name.mp4"; }

make high720 1280x720 120 -bf 3
make high1080 1920x1080 90 -bf 3
make odd-crop 854x482 60 -bf 2
make small 176x144 60 -bf 3
make large 4096x2304 10 -bf 2
make interlaced 720x576 60 -bf 2 -flags +ildct+ilme -x264-params tff=1
# One track whose size and parameter sets change midway.
ffmpeg $q -f lavfi -i testsrc2=s=640x360:r=30 -frames:v 40 $x -bf 3 "$out/a.h264"
ffmpeg $q -f lavfi -i testsrc2=s=1280x720:r=30 -frames:v 40 $x -bf 3 "$out/b.h264"
cat "$out/a.h264" "$out/b.h264" > "$out/sizes.h264"
ffmpeg $q -framerate 30 -i "$out/sizes.h264" -c copy "$out/sizes.mp4"
ffmpeg $q -f lavfi -i testsrc2=s=640x360:r=30:d=12 -f lavfi -i sine=frequency=440:sample_rate=48000:duration=12 \
    $x -g 60 -bf 3 -c:a aac -ac 2 "$out/h264-aac.mp4"

sums() { ffmpeg $q -i "$1" -map 0:v -noautoscale -fps_mode passthrough -f framemd5 "$2.framemd5"; }
sums "$out/sizes.h264" "$out/sizes"
rm "$out"/*.h264

for name in BA1_Sony_D BANM_MW_D BA1_FT_C CAMA1_Sony_C CABI3_Sony_B MR1_BT_A MR1_MW_A MR3_TANDBERG_B CVFI1_Sony_D \
    FRExt1_Panasonic_D alphaconformanceG CAFI1_SVA_C CAMP_MOT_MBAFF_L30 CAMANL3_Sand_E CVFC1_Sony_C; do
    stream=$(find -L "$corpus" -path "*$name*" -type f \( -name '*.264' -o -name '*.26l' -o -name '*.jsv' -o -name '*.jvt' \
        -o -name '*.avc' -o -name '*.h264' \) | head -1)
    if [ -n "$stream" ]; then
        ffmpeg $q -framerate 30 -i "$stream" -c copy "$out/$name.mp4"
        sums "$stream" "$out/$name"
    else
        echo "no $name" >&2
    fi
done

for file in "$out"/*.mp4; do
    [ -f "${file%.mp4}.framemd5" ] || sums "$file" "${file%.mp4}"
done
