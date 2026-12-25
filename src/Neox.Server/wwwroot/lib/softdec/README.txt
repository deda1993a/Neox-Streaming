softdec.wasm decodes MPEG-1, MPEG-2 and VC-1 video in the player, for browsers that can't.

It is built from FFmpeg 8.0.1 (https://ffmpeg.org), of which it holds libavcodec and libavutil with only the
mpeg1video, mpeg2video and vc1 decoders, and from tools/softdec/softdec.c of this repository.
FFmpeg is licensed under the GNU Lesser General Public License, version 2.1 or later: see LICENSE.txt.

tools/softdec/build.sh builds the file again. It downloads the FFmpeg source it was made from, checks it,
and shows how FFmpeg was configured. To use a changed FFmpeg, give that script your own source archive
and set FFMPEG_SHA256 to its checksum.
