#!/usr/bin/env bash
# Builds softdec.wasm, the video decoder that the player runs for MPEG-1, MPEG-2 and VC-1.
# It is FFmpeg's libavcodec with only those decoders, compiled with Emscripten.
#
#   tools/softdec/build.sh [ffmpeg source tarball]
#
# Needs emcc (Emscripten 3.1 or later), make and curl. Without an argument the FFmpeg source is downloaded.
# For a source archive that you changed, set FFMPEG_SHA256 to its checksum.
set -euo pipefail

FFMPEG_VERSION=8.0.1
FFMPEG_SHA256=${FFMPEG_SHA256:-05ee0b03119b45c0bdb4df654b96802e909e0a752f72e4fe3794f487229e5a41}

here=$(cd "$(dirname "$0")" && pwd)
out=$here/../../src/Neox.Server/wwwroot/lib/softdec
work=${SOFTDEC_WORK:-$here/build}
tarball=${1:-$work/ffmpeg-$FFMPEG_VERSION.tar.xz}

mkdir -p "$work" "$out"
if [ ! -f "$tarball" ]; then
    curl -fL -o "$tarball" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
fi
echo "$FFMPEG_SHA256  $tarball" | sha256sum -c -

src=$work/ffmpeg-$FFMPEG_VERSION
if [ ! -d "$src" ]; then
    tar -xf "$tarball" -C "$work"
fi

cd "$src"
if [ ! -f libavcodec/libavcodec.a ]; then
    emconfigure ./configure \
        --cc=emcc --ar=emar --ranlib=emranlib --nm=llvm-nm \
        --enable-cross-compile --target-os=none --arch=wasm32 \
        --disable-everything --disable-autodetect --disable-programs --disable-doc --disable-debug \
        --disable-avdevice --disable-avformat --disable-avfilter --disable-swscale --disable-swresample \
        --disable-network --disable-pthreads --disable-runtime-cpudetect --disable-asm --disable-stripping \
        --enable-decoder=mpeg1video --enable-decoder=mpeg2video --enable-decoder=vc1 \
        --extra-cflags="-O3 ${SOFTDEC_CFLAGS:-}"
    emmake make -j"$(nproc)" libavcodec/libavcodec.a libavutil/libavutil.a
fi

exports=_nx_open,_nx_close,_nx_flush,_nx_skip,_nx_malloc,_nx_free,_nx_send,_nx_receive
exports+=,_nx_frame_time,_nx_frame_info,_nx_frame_plane,_nx_frame_stride

emcc -O3 ${SOFTDEC_CFLAGS:-} -I. "$here/softdec.c" libavcodec/libavcodec.a libavutil/libavutil.a \
    --no-entry -sSTANDALONE_WASM -sALLOW_MEMORY_GROWTH -sINITIAL_MEMORY=33554432 \
    -sEXPORTED_FUNCTIONS="$exports" \
    -o "$out/softdec.wasm"
ls -l "$out/softdec.wasm"
