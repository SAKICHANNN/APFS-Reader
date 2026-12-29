/* Narrow, decode-only ABI. The caller provides one byte of headroom to detect overflow. */
#include "lzvn_decode_base.h"
#include <stdlib.h>
#include <string.h>

int image_decode(const unsigned char *, int, unsigned char *, int, int);

__declspec(dllexport) int __cdecl apfs_decode_v2(const unsigned char *src, int count,
                                              unsigned char *dest, int size, int kind) {
    if (!src || !dest || count <= 0 || size <= 0 || count > 9 * 1024 * 1024 || size > 8 * 1024 * 1024) return 0;
    if (kind != 0 && kind != 1) return image_decode(src, count, dest, size, kind);
    if (kind == 1) {
        if (count > 69632 || size > 65536) return 0;
        lzvn_decoder_state st;
        memset(&st, 0, sizeof(st));
        st.src = src;
        st.src_end = src + count;
        st.dst_begin = st.dst = st.dst_current = dest;
        st.dst_end = dest + size + 1;
        lzvn_decode(&st);
        return st.end_of_stream && st.src == st.src_end && st.dst == dest + size ? size : 0;
    }
    lzfse_decoder_state *st = (lzfse_decoder_state *)calloc(1, sizeof(*st));
    if (!st) return 0;
    st->src_begin = st->src = src;
    st->src_end = src + count;
    st->dst_begin = st->dst = dest;
    st->dst_end = dest + size + 1;
    int ok = lzfse_decode(st) == LZFSE_STATUS_OK && st->end_of_stream &&
             st->src == st->src_end && st->dst == dest + size;
    free(st);
    return ok ? size : 0;
}
