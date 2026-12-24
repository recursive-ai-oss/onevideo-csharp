# Run from the repo root. tools/conformance.sh <step>...: conformance streams at 1 and 8 threads. Steps: h264 vp9 vp8 av1:<corpus set>.
# An Argon set can be run in parts: av1:<corpus set>:<part>/<parts>, parts counted from 0.
C=${ONEVIDEO_CORPUS:-$PWD/.cache/corpus} # fetched there as needed
mkdir -p .cache
dotnet build tests/OneVideo.Tests -c Release -nologo -v q > .cache/conf-build.log 2>&1 || { grep error .cache/conf-build.log | head -5; exit 1; }
N=RecursiveAI.OneVideo.Tests
for step in "$@"; do
  case $step in
    h264) sets='h264-avcv1 h264-frext h264-professional'; run="-class $N.H264.ConformanceTests"; sweep=;;
    vp9) sets='vp9-profile0 vp9-profile2'; run="-class $N.Vp9.Vp9ConformanceTests"; sweep=;;
    vp8) sets=vp8; run="-class $N.Vp8.Vp8ConformanceTests"; sweep=;;
    av1:av1) sets='av1-b8 av1-b10'; run="-method $N.Av1.Av1ConformanceTests.Sweep"; sweep=av1;;
    av1:*) sets=${step#av1:}; part=; case $sets in *:*) part=:${sets#*:}; sets=${sets%%:*};; esac
      run="-method $N.Av1.Av1ConformanceTests.Sweep"; sweep=argon/${sets#argon-}$part;;
  esac
  python3 tools/fetch-corpus.py --dir $C $sets > .cache/conf-fetch.log 2>&1 || { echo "$step fetch failed"; tail -2 .cache/conf-fetch.log; continue; }
  for t in 8 1; do
    name=$(echo $step | tr :/ --)-$t
    start=$(date +%s)
    ONEVIDEO_CORPUS=$C ONEVIDEO_THREADS=$t ONEVIDEO_AV1_SWEEP=$sweep dotnet artifacts/bin/OneVideo.Tests/release/$N.dll -noColor $run > .cache/conf-$name.log 2>&1
    status=$?
    counts=; [ -z "$sweep" ] || counts="streams ok $(grep -a -c '^OK ' .cache/conf-$name.log) fail $(grep -a -c '^FAIL ' .cache/conf-$name.log)"
    echo "CONF $step threads=$t status=$status $(($(date +%s) - start))s $(grep -a -o 'Total: [0-9].*' .cache/conf-$name.log | tail -1) $counts"
    grep -a -A1 '\[SKIP\]' .cache/conf-$name.log | grep -a -v '\[SKIP\]\|^--' | sort | uniq -c | head -4 | cut -c1-200
    grep -a -E '^FAIL |\[FAIL\]' .cache/conf-$name.log | head -3 | cut -c1-200
  done
done
