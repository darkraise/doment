#!/usr/bin/env bash
# Converts an encoded video file into a size trace (media sources spec, section 4).
# Usage: trace.sh <encoded file> --content <label> --encoder <label> --fps <n> --bitrate <kbps> --out <trace>
#        [--segments <file>]
# Exits 2 on a usage error, 1 when the recording cannot become a trace.
set -uo pipefail

usage() {
  echo "usage: trace.sh <encoded file> --content <label> --encoder <label> --fps <n> --bitrate <kbps> --out <trace> [--segments <file>]" >&2
  exit 2
}
die() {
  echo "trace.sh: $*" >&2
  exit 1
}
is_label() { [[ $1 =~ ^[a-z0-9-]{1,32}$ ]]; }

[[ $# -ge 1 ]] || usage
input=$1
shift
content= encoder= fps= bitrate= out= segments=
while [[ $# -gt 0 ]]; do
  [[ $# -ge 2 ]] || usage
  case $1 in
    --content) [[ -z $content ]] || usage; content=$2 ;;
    --encoder) [[ -z $encoder ]] || usage; encoder=$2 ;;
    --fps) [[ -z $fps ]] || usage; fps=$2 ;;
    --bitrate) [[ -z $bitrate ]] || usage; bitrate=$2 ;;
    --out) [[ -z $out ]] || usage; out=$2 ;;
    --segments) [[ -z $segments ]] || usage; segments=$2 ;;
    *) usage ;;
  esac
  shift 2
done
[[ -n $content && -n $encoder && -n $fps && -n $bitrate && -n $out ]] || usage
is_label "$content" || usage
is_label "$encoder" || usage
[[ $fps =~ ^[0-9]{1,3}$ ]] && ((10#$fps >= 10 && 10#$fps <= 120)) || usage
[[ $bitrate =~ ^[0-9]{1,6}$ ]] && ((10#$bitrate >= 500 && 10#$bitrate <= 100000)) || usage
fps=$((10#$fps))
bitrate=$((10#$bitrate))

command -v ffprobe > /dev/null 2>&1 || die "ffprobe missing"
[[ -r $input ]] || die "cannot read $input"

# A Windows ffprobe under Git Bash ends its lines with CR LF.
size=$(timeout 120 ffprobe -v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0:s=x "$input" |
  tr -d '\r') || die "ffprobe cannot read the video stream of $input"
# A container with programs (MPEG-TS) lists the stream once per program and once more on its own.
size=$(awk 'NF { print; exit }' <<< "$size")
[[ $size =~ ^[0-9]+x[0-9]+$ ]] || die "no video stream in $input"

packets=$(mktemp) || die "cannot create a temporary file"
trap 'rm -f "$packets"' EXIT
timeout 600 ffprobe -v error -select_streams v:0 -show_entries packet=pts,dts,size,flags -of compact=p=0 "$input" |
  tr -d '\r' > "$packets" || die "ffprobe cannot read the packets of $input"

count=$(wc -l < "$packets")
((count > 0)) || die "no packets in $input"
if [[ -n $segments ]]; then
  [[ -r $segments ]] || die "cannot read $segments"
  labels=$(wc -l < "$segments")
  ((labels == count)) || die "$segments has $labels lines for $count packets"
  bad=$(grep -nvE '^[a-z0-9-]{1,32}$' "$segments" | head -1)
  [[ -z $bad ]] || die "$segments line ${bad%%:*} is not a segment label"
fi

# One line per packet, in the file's (decode) order: the size, k or d, and the label when there is one. A packet with
# no pts or dts, or whose pts is below an earlier one (a reordered stream), stops the conversion.
frames=$(awk -F'|' -v segments="$segments" '
  BEGIN { if (segments != "") while ((getline label < segments) > 0) labels[++n] = label }
  {
    pts = dts = size = flags = ""
    for (i = 1; i <= NF; i++) {
      split($i, kv, "=")
      if (kv[1] == "pts") pts = kv[2]
      else if (kv[1] == "dts") dts = kv[2]
      else if (kv[1] == "size") size = kv[2]
      else if (kv[1] == "flags") flags = kv[2]
    }
    if (pts !~ /^-?[0-9]+$/ || dts !~ /^-?[0-9]+$/) { printf "packet %d has no pts or dts\n", NR > "/dev/stderr"; exit 3 }
    if (NR > 1 && pts + 0 < top) { printf "packet %d is reordered: pts %s after pts %s\n", NR, pts, top > "/dev/stderr"; exit 3 }
    if (NR == 1 || pts + 0 > top) top = pts + 0
    line = (substr(flags, 1, 1) == "K" ? "k" : "d") " " size
    if (segments != "") line = line " " labels[NR]
    print line
  }' "$packets") || die "$input cannot be a trace"

{
  printf 'doment-trace 1 %s %s %s %s %s\n' "$content" "$size" "$fps" "$bitrate" "$encoder"
  printf '%s\n' "$frames"
} > "$out" || die "cannot write $out"
