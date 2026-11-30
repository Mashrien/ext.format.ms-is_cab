/* Pull decoder used only for compressed Microsoft folders. The host owns the
   bounded CAB block reader and output span for the duration of each call. */
#include <stdlib.h>
#include <string.h>
#include "system.h"
#include "mszip.h"
#include "qtm.h"
#include "lzx.h"

typedef int (*read_bytes)(void *, void *, int);
typedef struct {
    struct mspack_system system;
    read_bytes read;
    void *source, *codec;
    unsigned char *destination;
    int method, remaining;
} cab_decoder;

static void *allocate(struct mspack_system *s, size_t n) { (void)s; return malloc(n); }
static void copy_bytes(void *from, void *to, size_t size) { memcpy(to, from, size); }
static void message(struct mspack_file *f, const char *msg, ...) { (void)f; (void)msg; }
static int read_input(struct mspack_file *file, void *buffer, int count) {
    cab_decoder *d = (cab_decoder *)file;
    return d->read(d->source, buffer, count);
}
static int write_output(struct mspack_file *file, void *buffer, int count) {
    cab_decoder *d = (cab_decoder *)file;
    if (count < 0 || count > d->remaining) return -1;
    memcpy(d->destination, buffer, (size_t)count);
    d->destination += count;
    d->remaining -= count;
    return count;
}
cab_decoder *mnxcab_open(int type, int length, void *source, read_bytes reader) {
    cab_decoder *d = calloc(1, sizeof(*d));
    if (!d) return NULL;
    d->source = source;
    d->read = reader;
    d->method = type & 15;
    d->system.alloc = allocate;
    d->system.free = free;
    d->system.copy = copy_bytes;
    d->system.message = message;
    d->system.read = read_input;
    d->system.write = write_output;
    struct mspack_file *file = (struct mspack_file *)d;
    int bits = (type >> 8) & 31;
    switch (d->method) {
    case 1: d->codec = mszipd_init(&d->system, file, file, 4096, 0); break;
    case 2: d->codec = qtmd_init(&d->system, file, file, bits, 4096); break;
    case 3: d->codec = lzxd_init(&d->system, file, file, bits, 0, 4096, length, 0); break;
    }
    if (!d->codec) { free(d); return NULL; }
    return d;
}
int mnxcab_read(cab_decoder *d, unsigned char *out, int count) {
    d->destination = out;
    d->remaining = count;
    int error;
    switch (d->method) {
    case 1: error = mszipd_decompress(d->codec, count); break;
    case 2: error = qtmd_decompress(d->codec, count); break;
    default: error = lzxd_decompress(d->codec, count); break;
    }
    d->destination = NULL;
    return error || d->remaining;
}
void mnxcab_close(cab_decoder *d) {
    switch (d->method) {
    case 1: mszipd_free(d->codec); break;
    case 2: qtmd_free(d->codec); break;
    case 3: lzxd_free(d->codec); break;
    }
    free(d);
}
