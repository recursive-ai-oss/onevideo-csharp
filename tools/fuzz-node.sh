# Run from the repo root. fuzz-node.sh <first seed> <h264|vp9|av1|vp8>:<seconds>...: two fuzzing processes side by side, one codec after another.
for d in $HOME/dotnet10 $HOME/.dotnet; do [ -x $d/dotnet ] && { export PATH=$d:$PATH DOTNET_ROOT=$d; break; }; done
export NUGET_PACKAGES=$HOME/ci-dotnet/nuget NUGET_HTTP_CACHE_PATH=$HOME/ci-dotnet/nuget-http
seed=$1; shift
C=$HOME/onevideo/corpus
[ -d /home/kurtis/onevideo ] || C=$PWD/.cache/corpus
for part in "$@"; do
codec=${part%:*} seconds=${part#*:}
case $codec in
  h264) sets=; [ -d $C/h264 ] && [ $(ls $C/h264 | wc -l) -gt 150 ] || sets='h264-avcv1 h264-frext h264-professional'; class=H264.FuzzTests;;
  vp9) sets=vp9-profile0; class=Vp9.Vp9FuzzTests;;
  av1) sets='av1-b8 av1-b10 argon-profile0_core argon-profile0_core_special argon-profile0_not_annexb argon-profile_switching'; class=Av1.Av1DecoderTests;;
  vp8) sets=vp8; class=Vp8.Vp8FuzzTests;;
esac
mkdir -p .cache
if [ -n "$sets" ]; then python3 tools/fetch-corpus.py --dir $C $sets > .cache/fetch-$codec.log 2>&1 || { echo fetch failed; tail -3 .cache/fetch-$codec.log; continue; }; fi
export ONEVIDEO_FUZZ_STREAMS=$PWD/tools/fuzz-streams
dotnet build tests/OneVideo.Tests -c Release -nologo -v q > .cache/build-$codec.log 2>&1 || { grep error .cache/build-$codec.log | head -5; exit 1; }
run() {
  s=$2; end=$(($(date +%s) + seconds))
  while left=$((end - $(date +%s))); [ $left -gt 20 ]; do
    rm -f .cache/case-$codec-$1
    ONEVIDEO_CORPUS=$C ONEVIDEO_FUZZ_SECONDS=$left ONEVIDEO_FUZZ_SEED=$s ONEVIDEO_FUZZ_LOG=$PWD/.cache/case-$codec-$1 \
      timeout $((left + 240)) dotnet artifacts/bin/OneVideo.Tests/release/RecursiveAI.OneVideo.Tests.dll -method "RecursiveAI.OneVideo.Tests.$class.DamagedStreamsOnSeveralThreads" > .cache/run-$codec-$1.log 2>&1
    status=$?
    grep -a '^FUZZ' .cache/run-$codec-$1.log | cut -c1-600
    [ $status = 0 ] && [ ! -f .cache/case-$codec-$1 ] && { echo "SKIPPED $codec"; grep -a -A2 SKIP .cache/run-$codec-$1.log | head -4; break; }
    [ $status = 0 ] && { echo "CLEAN: $(tr "\n" " " < .cache/case-$codec-$1)"; break; }
    grep -a -q "^FUZZ .*failures, " .cache/run-$codec-$1.log && break
    # The process died or hung: say where, and carry on past it.
    echo "CRASH status $status: $(tr '\n' ' ' < .cache/case-$codec-$1)"
    grep -a -m12 -E 'hung|Unhandled|Exception|Fatal|   at ' .cache/run-$codec-$1.log | cut -c1-250
    last=$(sed -n '1s/.* seed \([0-9]*\) .*/\1/p' .cache/case-$codec-$1); [ -n "$last" ] || break
    s=$((last + 1))
  done
}
run a $seed & run b $((seed + 1000000)) & wait
done
uptime
