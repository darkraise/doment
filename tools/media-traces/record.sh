#!/usr/bin/env bash
# Renders 30 s of synthetic 2560 x 1440 desktop or game content at 120 fps with ffmpeg, encodes it with libx264 and
# converts it into a size trace (media sources spec, section 4).
# Usage: record.sh <desktop|game> --out <trace>
# Exits 2 on a usage error, 1 when the recording or the conversion fails.
set -uo pipefail

usage() {
  echo "usage: record.sh <desktop|game> --out <trace>" >&2
  exit 2
}
die() {
  echo "record.sh: $*" >&2
  exit 1
}

[[ $# -eq 3 && $2 == --out && -n $3 ]] || usage
content=$1
out=$3
case $content in
  desktop) bitrate=30000 ;;
  game) bitrate=50000 ;;
  *) usage ;;
esac

here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
command -v ffmpeg > /dev/null 2>&1 || die "ffmpeg missing"
command -v fc-match > /dev/null 2>&1 || die "fc-match missing"
font=$(fc-match -f '%{file}' monospace) && [[ -r $font ]] || die "no monospace font"

work=$(mktemp -d) || die "cannot create a temporary directory"
trap 'rm -rf "$work"' EXIT

for ((i = 1; i <= 300; i++)); do
  printf 'line %03d  the quick brown fox %d jumps over the lazy dog, pack my box with %d dozen liquor jugs\n' \
    "$i" $((i * 7919 % 1000)) $((i * 104729 % 100))
done > "$work/page.txt"
head -n 40 "$work/page.txt" > "$work/window.txt"

labels=$work/labels.txt
: > "$labels"
# Appends <frames> copies of <label> to the label file, one per frame.
label() { awk -v n="$1" -v l="$2" 'BEGIN { for (i = 0; i < n; i++) print l }' >> "$labels"; }

ink="fontfile=$font:fontsize=22:fontcolor=black"
end=format=yuv420p,setsar=1

if [[ $content == desktop ]]; then
  base() { echo "color=c=0x1e3a5f:s=2560x1440:r=120,trim=end_frame=$1,drawbox=y=1392:h=48:c=0x202020:t=fill"; }
  window="drawbox=x=400:y=200:w=1400:h=900:c=0xf0f0f0:t=fill,drawtext=$ink:textfile=$work/window.txt:x=420:y=220"
  graph="$(base 1200),$window,${end}[s0];"
  graph+="$(base 720),$window,drawtext=$ink:text='%{eif\:floor(t*5)\:d}':x=420:y=1060,${end}[s1];"
  graph+="$(base 600),drawbox=x=400:y=200:w=1400:h=900:c=0xf0f0f0:t=fill,"
  graph+="drawtext=$ink:textfile=$work/page.txt:x=420:y=220-mod(t*1200\,6000),${end}[s2];"
  # drawbox evaluates its position once, so the dragged window is its own source moved by overlay, which evaluates
  # its position every frame.
  graph+="$(base 480)[b3];"
  graph+="color=c=0xf0f0f0:s=1400x900:r=120,trim=end_frame=480,drawtext=$ink:textfile=$work/window.txt:x=20:y=20[w3];"
  graph+="[b3][w3]overlay=x=400+t*300:y=200,${end}[s3];"
  graph+="$(base 600),${window}[b4];testsrc2=s=640x360:r=120,trim=end_frame=600[v4];"
  graph+="[b4][v4]overlay=x=1000:y=500,${end}[s4];"
  graph+="[s0][s1][s2][s3][s4]concat=n=5:v=1:a=0[out]"
  label 1200 still
  label 720 typing
  label 600 scroll
  label 480 drag
  label 600 video
else
  sources=(
    "mandelbrot=s=2560x1440:r=120"
    "life=s=640x360:r=120:mold=10:ratio=0.5:seed=1,scale=2560:1440:flags=neighbor"
    "cellauto=s=640x360:r=120:rule=110:seed=1,scale=2560:1440:flags=neighbor"
    "testsrc2=s=2560x1440:r=120"
    "gradients=s=2560x1440:r=120:speed=0.05:seed=1"
    "cellauto=s=640x360:r=120:rule=30:seed=1,scale=2560:1440:flags=neighbor"
  )
  graph=
  inputs=
  for i in "${!sources[@]}"; do
    graph+="${sources[i]},trim=end_frame=600,noise=alls=30:allf=t,${end}[s$i];"
    inputs+="[s$i]"
    if ((i == 0)); then
      label 600 motion
    else
      label 1 cut
      label 599 motion
    fi
  done
  graph+="${inputs}concat=n=${#sources[@]}:v=1:a=0[out]"
fi

timeout 1800 ffmpeg -hide_banner -nostdin -v error -filter_complex "$graph" -map '[out]' \
  -c:v libx264 -preset veryfast -tune zerolatency -bf 0 -g 100000 -x264-params scenecut=0 -qmin 10 \
  -b:v "${bitrate}k" -maxrate "${bitrate}k" -bufsize $((bitrate * 1000 * 4 / 120)) \
  -f matroska -y "$work/recording.mkv" || die "ffmpeg could not record $content"

"$here/trace.sh" "$work/recording.mkv" --content "$content" --encoder x264 --fps 120 --bitrate "$bitrate" \
  --out "$out" --segments "$labels" || die "cannot convert the $content recording"
