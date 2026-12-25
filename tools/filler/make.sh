#!/bin/bash
# Makes the still clip that stream links show while nothing is on, and cuts it into the chunk files
# that the server carries inside itself (src/Neox.Server/Streaming/Filler).
#
#   tools/filler/make.sh [picture.png]
#
# Without a picture, slate.html is drawn with the Chromium of Playwright (node, with the playwright package).
# The clip must stay exactly 6.4 seconds at 25 pictures a second with 48 kHz AAC sound: that is 160 pictures
# and 300 sound frames, which lets the server repeat it without a seam. Needs ffmpeg with libx264.
# The clip goes through an MP4 file, because that keeps the exact times of the pictures and the sound.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

picture=${1:-}
if [ -z "$picture" ]; then
  picture="$work/slate.png"
  node -e '
    const { chromium } = require("playwright");
    (async () => {
      const browser = await chromium.launch();
      const page = await browser.newPage({ viewport: { width: 1280, height: 720 }, deviceScaleFactor: 1 });
      await page.goto("file://" + process.argv[1]);
      await page.screenshot({ path: process.argv[2] });
      await browser.close();
    })();' "$here/slate.html" "$picture"
fi

ffmpeg -v error -y -loop 1 -framerate 25 -i "$picture" -f lavfi -i anullsrc=r=48000:cl=stereo -t 6.4 \
  -vf "scale=1280:720:out_color_matrix=bt709:out_range=tv,format=yuv420p" \
  -c:v libx264 -preset veryslow -tune stillimage -profile:v high -level 3.1 -bf 0 -g 160 -keyint_min 160 -sc_threshold 0 \
  -colorspace bt709 -color_primaries bt709 -color_trc bt709 \
  -c:a aac -b:a 64k -ar 48000 -ac 2 "$work/Nothing is on.mp4"

dotnet run --project "$root/src/Neox.Chunker.Cli" -c Release -- "$work/Nothing is on.mp4" --out "$work/out" --seconds 7 --no-aac
title=$(find "$work/out" -mindepth 1 -maxdepth 1 -type d | head -1)
sound=$(find "$title" -mindepth 1 -maxdepth 1 -type d ! -name v | head -1)
target="$root/src/Neox.Server/Streaming/Filler"
mkdir -p "$target"
cp "$title/v/init.mp4" "$target/video-init.mp4"
cp "$title/v/00000.m4s" "$target/video.m4s"
cp "$sound/init.mp4" "$target/sound-init.mp4"
cp "$sound/00000.m4s" "$target/sound.m4s"
if [ -e "$title/v/00001.m4s" ] || [ -e "$sound/00001.m4s" ]; then echo "The clip was cut into more than one chunk." >&2; exit 1; fi
ls -l "$target"
