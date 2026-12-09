#!/usr/bin/env bash
# Records 30 s of the primary screen at 2560 x 1440 and 120 fps into H.264 with NVENC, for a real desktop or game trace
# (media sources spec, section 4). Runs in Git Bash on Windows with an NVIDIA GPU; README.md gives the conversion.
# Usage: record-nvenc.sh <desktop|game> --bitrate <kbps> --out <file.mkv>
# Exits 2 on a usage error, 1 when the recording fails.
set -uo pipefail

usage() {
  echo "usage: record-nvenc.sh <desktop|game> --bitrate <kbps> --out <file.mkv>" >&2
  exit 2
}
die() {
  echo "record-nvenc.sh: $*" >&2
  exit 1
}

[[ $# -eq 5 && $2 == --bitrate && $4 == --out && -n $5 ]] || usage
content=$1
bitrate=$3
out=$5
[[ $content == desktop || $content == game ]] || usage
[[ $bitrate =~ ^[0-9]{1,6}$ ]] && ((10#$bitrate >= 500 && 10#$bitrate <= 100000)) || usage
bitrate=$((10#$bitrate))
command -v ffmpeg > /dev/null 2>&1 || die "ffmpeg missing"

echo "record-nvenc.sh: recording 30 s of $content at ${bitrate} kbit/s into $out" >&2
timeout 120 ffmpeg -hide_banner -nostdin -v error \
  -f lavfi -i "ddagrab=output_idx=0:framerate=120:video_size=2560x1440:draw_mouse=1" -t 30 \
  -c:v h264_nvenc -preset p1 -tune ull -rc cbr -zerolatency 1 -bf 0 -g 100000 -no-scenecut 1 \
  -b:v "${bitrate}k" -maxrate "${bitrate}k" -bufsize $((bitrate * 1000 * 4 / 120)) \
  -f matroska -y "$out" || die "ffmpeg could not record $content"
