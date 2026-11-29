// Reading text in a grayscale picture with Tesseract (Linux only: Windows has its own OCR), for suggestions. A thin
// wrapper over Tesseract's C API: one reader per thread, each with its own copy of the language data.
//
// The text comes back as the words Tesseract is at least `min_confidence` percent sure of, separated by spaces, with
// a line break between lines: words it can barely make out are mostly noise, and Windows' OCR leaves them out too.

#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include <leptonica/allheaders.h>
#include <tesseract/capi.h>

#include "worklapse_native.h"

struct wl_ocr {
    TessBaseAPI *api;
};

WL_API const char *wl_ocr_version(void)
{
    return TessVersion();
}

WL_API wl_ocr *wl_ocr_create(const char *data_folder, const char *language, int page_mode, char *error)
{
    wl_ocr *ocr = calloc(1, sizeof *ocr);
    if (!ocr) {
        snprintf(error, WL_ERROR_LEN, "Out of memory.");
        return NULL;
    }
    // Leptonica says when it falls back from PNG (left out of this build) to BMP for the line images Tesseract keeps,
    // dozens of times a picture; nothing it says is for Worklapse's error output.
    setMsgSeverity(L_SEVERITY_NONE);
    ocr->api = TessBaseAPICreate();
    // Before Init: what Tesseract would print while loading and reading (the resolution it guesses, words it can't
    // place) goes nowhere instead of to Worklapse's error output.
    TessBaseAPISetVariable(ocr->api, "debug_file", "/dev/null");
    if (TessBaseAPIInit2(ocr->api, data_folder, language, OEM_LSTM_ONLY) != 0) {
        snprintf(error, WL_ERROR_LEN, "Tesseract couldn't load the language data '%s' from %s.", language, data_folder);
        TessBaseAPIDelete(ocr->api);
        free(ocr);
        return NULL;
    }
    TessBaseAPISetPageSegMode(ocr->api, (TessPageSegMode)page_mode);
    return ocr;
}

WL_API void wl_ocr_destroy(wl_ocr *ocr)
{
    if (!ocr) {
        return;
    }
    TessBaseAPIEnd(ocr->api);
    TessBaseAPIDelete(ocr->api);
    free(ocr);
}

// A text that grows as words are added.
typedef struct {
    char *data;
    size_t length;
    size_t capacity;
} text_buffer;

static int append(text_buffer *text, const char *part, size_t length)
{
    if (text->length + length + 1 > text->capacity) {
        size_t capacity = text->capacity ? text->capacity * 2 : 4096;
        while (capacity < text->length + length + 1) {
            capacity *= 2;
        }
        char *grown = realloc(text->data, capacity);
        if (!grown) {
            return -1;
        }
        text->data = grown;
        text->capacity = capacity;
    }
    memcpy(text->data + text->length, part, length);
    text->length += length;
    text->data[text->length] = '\0';
    return 0;
}

// Scales an 8-bit picture by `scale` (above 1) with bilinear interpolation. Tesseract reads screen text, small next
// to the print it was trained on, better a little larger.
static uint8_t *scale_up(const uint8_t *gray, int width, int height, double scale, int *scaled_width,
                         int *scaled_height)
{
    int out_width = (int)(width * scale + 0.5);
    int out_height = (int)(height * scale + 0.5);
    uint8_t *out = malloc((size_t)out_width * out_height);
    int *x0 = malloc(sizeof(int) * (size_t)out_width);
    int *fx = malloc(sizeof(int) * (size_t)out_width);
    if (!out || !x0 || !fx) {
        free(out);
        free(x0);
        free(fx);
        return NULL;
    }
    // Source positions in 1/256 of a pixel, pixel centres aligned.
    for (int x = 0; x < out_width; x++) {
        double source = (x + 0.5) / scale - 0.5;
        if (source < 0) {
            source = 0;
        }
        int whole = (int)source;
        if (whole >= width - 1) {
            whole = width - 1;
            source = whole;
        }
        x0[x] = whole;
        fx[x] = (int)((source - whole) * 256);
    }
    for (int y = 0; y < out_height; y++) {
        double source = (y + 0.5) / scale - 0.5;
        if (source < 0) {
            source = 0;
        }
        int y0 = (int)source;
        if (y0 >= height - 1) {
            y0 = height - 1;
            source = y0;
        }
        int fy = (int)((source - y0) * 256);
        int y1 = y0 + 1 < height ? y0 + 1 : y0;
        const uint8_t *row0 = gray + (size_t)y0 * width;
        const uint8_t *row1 = gray + (size_t)y1 * width;
        uint8_t *target = out + (size_t)y * out_width;
        for (int x = 0; x < out_width; x++) {
            int left = x0[x];
            int right = left + 1 < width ? left + 1 : left;
            int top = row0[left] * (256 - fx[x]) + row0[right] * fx[x];
            int bottom = row1[left] * (256 - fx[x]) + row1[right] * fx[x];
            target[x] = (uint8_t)((top * (256 - fy) + bottom * fy + (1 << 15)) >> 16);
        }
    }
    free(x0);
    free(fx);
    *scaled_width = out_width;
    *scaled_height = out_height;
    return out;
}

// Reads a grayscale picture, rows packed (`width` bytes each), scaled by `scale_percent` first (100: as it is).
// Returns 0 and the text through `text` (free it with wl_ocr_free_text; empty when there's none), or -1 with a
// message in `error`.
WL_API int wl_ocr_read(wl_ocr *ocr, const uint8_t *gray, int width, int height, int scale_percent, int min_confidence,
                       char **text, char *error)
{
    *text = NULL;
    uint8_t *scaled = NULL;
    if (scale_percent > 100) {
        scaled = scale_up(gray, width, height, scale_percent / 100.0, &width, &height);
        if (!scaled) {
            snprintf(error, WL_ERROR_LEN, "Out of memory scaling a %dx%d picture.", width, height);
            return -1;
        }
        gray = scaled;
    }
    TessBaseAPISetImage(ocr->api, gray, width, height, 1, width);
    // Screens are shown at about 96 dots per inch; told so, Tesseract doesn't guess from the text.
    TessBaseAPISetSourceResolution(ocr->api, scale_percent > 100 ? 96 * scale_percent / 100 : 96);
    int result = TessBaseAPIRecognize(ocr->api, NULL);
    free(scaled);
    if (result != 0) {
        TessBaseAPIClear(ocr->api);
        snprintf(error, WL_ERROR_LEN, "Tesseract couldn't read a %dx%d picture.", width, height);
        return -1;
    }

    text_buffer out = {0};
    int failed = append(&out, "", 0);
    TessResultIterator *words = TessBaseAPIGetIterator(ocr->api);
    if (words) {
        const TessPageIterator *place = TessResultIteratorGetPageIteratorConst(words);
        int first = 1;
        do {
            char *word = TessResultIteratorGetUTF8Text(words, RIL_WORD);
            if (word && *word && TessResultIteratorConfidence(words, RIL_WORD) >= min_confidence) {
                const char *gap = first ? "" : TessPageIteratorIsAtBeginningOf(place, RIL_TEXTLINE) ? "\n" : " ";
                failed |= append(&out, gap, strlen(gap));
                failed |= append(&out, word, strlen(word));
                first = 0;
            }
            TessDeleteText(word);
        } while (!failed && TessResultIteratorNext(words, RIL_WORD));
        TessResultIteratorDelete(words);
    }
    // What it found is let go now rather than at the next picture.
    TessBaseAPIClear(ocr->api);
    if (failed) {
        free(out.data);
        snprintf(error, WL_ERROR_LEN, "Out of memory collecting the text read.");
        return -1;
    }
    *text = out.data;
    return 0;
}

WL_API void wl_ocr_free_text(char *text)
{
    free(text);
}
