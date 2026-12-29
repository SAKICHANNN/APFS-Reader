/* Strict single-member decoders. No streams, filenames, or file-system access. */
#include <windows.h>
#include <stdint.h>
#include <stdbool.h>
#include "bzlib.h"
#include "xz.h"

#define BZ_ASSERTION ((DWORD)0xe14d4701)
void bz_internal_error(int error) {
    ULONG_PTR detail = (ULONG_PTR)error;
    RaiseException(BZ_ASSERTION, EXCEPTION_NONCONTINUABLE, 1, &detail);
}

static int bzip(const unsigned char *src, int count, unsigned char *dest, int size) {
    bz_stream st = {0};
    st.next_in = (char *)src;
    st.avail_in = count;
    st.next_out = (char *)dest;
    st.avail_out = size + 1;
    if (BZ2_bzDecompressInit(&st, 0, 0) != BZ_OK) return 0;
    int ok;
    __try {
        ok = BZ2_bzDecompress(&st) == BZ_STREAM_END && st.avail_in == 0 && st.avail_out == 1;
    } __except(GetExceptionCode() == BZ_ASSERTION ? EXCEPTION_EXECUTE_HANDLER : EXCEPTION_CONTINUE_SEARCH) {
        ok = 0;
    }
    BZ2_bzDecompressEnd(&st);
    return ok ? size : 0;
}

static INIT_ONCE once = INIT_ONCE_STATIC_INIT;
static BOOL CALLBACK tables(PINIT_ONCE init, PVOID input, PVOID *output) {
    (void)init; (void)input; (void)output;
    xz_crc32_init();
    xz_crc64_init();
    return TRUE;
}

static int unpack_xz(const unsigned char *src, int count, unsigned char *dest, int size) {
    if (!InitOnceExecuteOnce(&once, tables, NULL, NULL)) return 0;
    struct xz_dec *decoder = xz_dec_init(XZ_SINGLE, 0);
    if (!decoder) return 0;
    struct xz_buf b = {0};
    b.in = src;
    b.in_size = count;
    b.out = dest;
    b.out_size = size + 1;
    int ok = xz_dec_run(decoder, &b) == XZ_STREAM_END && b.in_pos == b.in_size && b.out_pos == (size_t)size;
    xz_dec_end(decoder);
    return ok ? size : 0;
}

int image_decode(const unsigned char *src, int count, unsigned char *dest, int size, int kind) {
    switch (kind) {
    case 2: return bzip(src, count, dest, size);
    case 3: return unpack_xz(src, count, dest, size);
    default: return 0;
    }
}
