/*
 * A small C interface over FFmpeg's libavcodec, compiled to WebAssembly.
 * The player uses it for video that browsers can't decode themselves (MPEG-1, MPEG-2 and VC-1).
 * One module instance holds one decoder.
 */
#include <math.h>
#include <string.h>

#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
#include <libavutil/log.h>
#include <libavutil/mem.h>
#include <libavutil/pixdesc.h>

static AVCodecContext *ctx;
static AVPacket *pkt;
static AVFrame *frame;

static const AVRational MICROSECONDS = { 1, 1000000 };

static enum AVCodecID codec_id(int codec)
{
    switch (codec) {
    case 1: return AV_CODEC_ID_MPEG1VIDEO;
    case 2: return AV_CODEC_ID_MPEG2VIDEO;
    case 3: return AV_CODEC_ID_VC1;
    default: return AV_CODEC_ID_NONE;
    }
}

void nx_close(void)
{
    avcodec_free_context(&ctx);
    av_packet_free(&pkt);
    av_frame_free(&frame);
}

/* Returns 0, or a negative number when the decoder can't be opened. */
int nx_open(int codec, int width, int height, const uint8_t *extradata, int extradata_size)
{
    const AVCodec *decoder = avcodec_find_decoder(codec_id(codec));

    nx_close();
    av_log_set_level(AV_LOG_QUIET);
    if (!decoder)
        return -1;
    ctx = avcodec_alloc_context3(decoder);
    pkt = av_packet_alloc();
    frame = av_frame_alloc();
    if (!ctx || !pkt || !frame)
        return -2;

    ctx->width = ctx->coded_width = width;
    ctx->height = ctx->coded_height = height;
    ctx->pkt_timebase = MICROSECONDS;
    ctx->thread_count = 1;
    if (extradata_size > 0) {
        ctx->extradata = av_mallocz(extradata_size + AV_INPUT_BUFFER_PADDING_SIZE);
        if (!ctx->extradata)
            return -2;
        memcpy(ctx->extradata, extradata, extradata_size);
        ctx->extradata_size = extradata_size;
    }
    return avcodec_open2(ctx, decoder, NULL) < 0 ? -3 : 0;
}

/* Forgets everything decoded so far. Call before decoding from another position. */
void nx_flush(void)
{
    if (ctx)
        avcodec_flush_buffers(ctx);
}

/* 1 leaves out the frames that no other frame needs, which is faster. 0 decodes everything. */
void nx_skip(int level)
{
    if (ctx)
        ctx->skip_frame = level ? AVDISCARD_NONREF : AVDISCARD_DEFAULT;
}

/* Input buffers must have AV_INPUT_BUFFER_PADDING_SIZE (64) zero bytes after the data. */
void *nx_malloc(int size)
{
    return av_malloc(size);
}

void nx_free(void *buffer)
{
    av_free(buffer);
}

static int64_t microseconds(double seconds)
{
    return isnan(seconds) ? AV_NOPTS_VALUE : llrint(seconds * 1e6);
}

/*
 * Hands one coded picture to the decoder. Times are in seconds. A size of 0 says that the stream is over.
 * A pts that is not a number says that only the decoding time is known. The frames that come out then carry
 * the decoding time of the picture that released them, which is when they are due.
 * Returns 0, 1 when the frames must be fetched with nx_receive first, or a negative number on an error.
 */
int nx_send(uint8_t *data, int size, double pts, double dts, int key)
{
    int result;

    if (!ctx)
        return -1;
    if (size <= 0)
        result = avcodec_send_packet(ctx, NULL);
    else {
        av_packet_unref(pkt);
        pkt->data = data;
        pkt->size = size;
        pkt->pts = microseconds(pts);
        pkt->dts = microseconds(dts);
        pkt->flags = key ? AV_PKT_FLAG_KEY : 0;
        result = avcodec_send_packet(ctx, pkt);
    }
    if (result == AVERROR(EAGAIN))
        return 1;
    return result < 0 && result != AVERROR_EOF ? -2 : 0;
}

/* Returns 1 when a frame is ready, 0 when the decoder needs more input, -1 at the end and -2 on an error. */
int nx_receive(void)
{
    const AVPixFmtDescriptor *desc;
    int result;

    if (!ctx)
        return -2;
    result = avcodec_receive_frame(ctx, frame);
    if (result == AVERROR(EAGAIN))
        return 0;
    if (result == AVERROR_EOF)
        return -1;
    if (result < 0)
        return -2;

    /* The player draws planar YUV with 8 bits a sample, which is all these codecs produce. */
    desc = av_pix_fmt_desc_get(frame->format);
    if (!desc || desc->nb_components < 3 || desc->comp[0].depth != 8
        || !(desc->flags & AV_PIX_FMT_FLAG_PLANAR) || (desc->flags & AV_PIX_FMT_FLAG_RGB))
        return -2;
    return 1;
}

double nx_frame_time(void)
{
    int64_t pts = frame->best_effort_timestamp;
    return pts == AV_NOPTS_VALUE ? NAN : pts / 1e6;
}

/* Facts about the frame that nx_receive returned. */
int nx_frame_info(int what)
{
    const AVPixFmtDescriptor *desc = av_pix_fmt_desc_get(frame->format);

    switch (what) {
    case 0: return frame->width;
    case 1: return frame->height;
    case 2: return desc->log2_chroma_w;
    case 3: return desc->log2_chroma_h;
    case 4: return !!(frame->flags & AV_FRAME_FLAG_INTERLACED);
    case 5: /* 1 for the BT.709 colours of HD video, 0 for BT.601, -1 when the stream doesn't say. */
        if (frame->colorspace == AVCOL_SPC_BT709)
            return 1;
        if (frame->colorspace == AVCOL_SPC_BT470BG || frame->colorspace == AVCOL_SPC_SMPTE170M)
            return 0;
        return -1;
    case 6: return frame->color_range == AVCOL_RANGE_JPEG;
    default: return 0;
    }
}

uint8_t *nx_frame_plane(int plane)
{
    return frame->data[plane];
}

int nx_frame_stride(int plane)
{
    return frame->linesize[plane];
}
