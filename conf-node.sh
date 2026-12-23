# conf-node.sh <step>...: conformance streams at 1 and 8 threads. Steps: h264 vp9 av1:<corpus set>.
for d in $HOME/dotnet10 $HOME/.dotnet; do [ -x $d/dotnet ] && { export PATH=$d:$PATH DOTNET_ROOT=$d; break; }; done
export NUGET_PACKAGES=$HOME/ci-dotnet/nuget NUGET_HTTP_CACHE_PATH=$HOME/ci-dotnet/nuget-http
C=$HOME/onevideo/corpus
[ -d /home/kurtis/onevideo ] || [ $(uname) = Darwin ] || C=$PWD/.cache/corpus
mkdir -p .cache
dotnet build tests/OneVideo.Tests -c Release -nologo -v q > .cache/conf-build.log 2>&1 || { grep error .cache/conf-build.log | head -5; exit 1; }
N=RecursiveAI.OneVideo.Tests
for step in "$@"; do
  case $step in
    h264) sets='h264-avcv1 h264-frext h264-professional'; run="-class $N.H264.ConformanceTests"; sweep=;;
    vp9) sets='vp9-profile0 vp9-profile2'; run="-class $N.Vp9.Vp9ConformanceTests"; sweep=;;
    av1:av1) sets='av1-b8 av1-b10'; run="-method $N.Av1.Av1ConformanceTests.Sweep"; sweep=av1;;
    av1:*) sets=${step#av1:}; run="-method $N.Av1.Av1ConformanceTests.Sweep"; sweep=argon/${sets#argon-};;
  esac
  python3 tools/fetch-corpus.py --dir $C $sets > .cache/conf-fetch.log 2>&1 || { echo "$step fetch failed"; tail -2 .cache/conf-fetch.log; continue; }
  for t in 8 1; do
    name=$(echo $step | tr : -)-$t
    start=$(date +%s)
    ONEVIDEO_CORPUS=$C ONEVIDEO_THREADS=$t ONEVIDEO_AV1_SWEEP=$sweep dotnet artifacts/bin/OneVideo.Tests/release/$N.dll $run > .cache/conf-$name.log 2>&1
    echo "CONF $step threads=$t status=$? $(($(date +%s) - start))s $(grep -a -o 'Total: [^T]*' .cache/conf-$name.log | tail -1)"
    grep -a '\[FAIL\]' .cache/conf-$name.log | head -3 | cut -c1-200
  done
done
