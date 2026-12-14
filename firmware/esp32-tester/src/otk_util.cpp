#include "otk_util.h"

#include <esp_mac.h>
#include <esp_random.h>
#include <mbedtls/base64.h>
#include <mbedtls/md.h>
#include <string.h>
#include <time.h>

namespace otk {

uint32_t crc32(const uint8_t *data, size_t len) {
    uint32_t crc = 0xFFFFFFFFu;
    for (size_t i = 0; i < len; ++i) {
        crc ^= data[i];
        for (int b = 0; b < 8; ++b) {
            crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
        }
    }
    return ~crc;
}

bool hmacSha256Base64(const uint8_t *key, size_t key_len,
                      const uint8_t *data, size_t len,
                      String &out) {
    uint8_t mac[32];
    const mbedtls_md_info_t *info = mbedtls_md_info_from_type(MBEDTLS_MD_SHA256);
    if (info == nullptr || mbedtls_md_hmac(info, key, key_len, data, len, mac) != 0) {
        return false;
    }

    unsigned char b64[64];
    size_t written = 0;
    if (mbedtls_base64_encode(b64, sizeof(b64), &written, mac, sizeof(mac)) != 0) {
        return false;
    }

    out = String(reinterpret_cast<const char *>(b64)).substring(0, written);
    return true;
}

String networkTag(const uint8_t *key32) {
    static const char kInfo[] = "ardu-otk/beacon/v1";
    uint8_t mac[32];
    const mbedtls_md_info_t *info = mbedtls_md_info_from_type(MBEDTLS_MD_SHA256);
    if (info == nullptr ||
        mbedtls_md_hmac(info, key32, 32, reinterpret_cast<const uint8_t *>(kInfo), sizeof(kInfo) - 1, mac) != 0) {
        return String();
    }

    char text[17];
    for (int i = 0; i < 8; ++i) {
        snprintf(text + i * 2, 3, "%02X", mac[i]);
    }
    return String(text);
}

String uuid4() {
    uint8_t b[16];
    esp_fill_random(b, sizeof(b));
    b[6] = (b[6] & 0x0F) | 0x40;
    b[8] = (b[8] & 0x3F) | 0x80;

    char text[37];
    snprintf(text, sizeof(text),
             "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x",
             b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
             b[8], b[9], b[10], b[11], b[12], b[13], b[14], b[15]);
    return String(text);
}

String formatUtc(uint64_t unix_ms) {
    time_t seconds = static_cast<time_t>(unix_ms / 1000);
    struct tm t;
    gmtime_r(&seconds, &t);

    char text[32];
    snprintf(text, sizeof(text), "%04d-%02d-%02dT%02d:%02d:%02d.%03uZ",
             t.tm_year + 1900, t.tm_mon + 1, t.tm_mday, t.tm_hour, t.tm_min, t.tm_sec,
             static_cast<unsigned>(unix_ms % 1000));
    return String(text);
}

String deviceMac() {
    uint8_t mac[6] = {};
    esp_read_mac(mac, ESP_MAC_WIFI_STA);

    char text[18];
    snprintf(text, sizeof(text), "%02X:%02X:%02X:%02X:%02X:%02X",
             mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);
    return String(text);
}

static int hexNibble(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

bool hexToBytes(const char *hex, uint8_t *out, size_t out_len) {
    if (hex == nullptr || strlen(hex) != out_len * 2) {
        return false;
    }

    for (size_t i = 0; i < out_len; ++i) {
        int hi = hexNibble(hex[2 * i]);
        int lo = hexNibble(hex[2 * i + 1]);
        if (hi < 0 || lo < 0) {
            return false;
        }
        out[i] = static_cast<uint8_t>((hi << 4) | lo);
    }
    return true;
}

bool hexToFloatBits(const char *hex, float &out) {
    uint8_t b[4];
    if (!hexToBytes(hex, b, sizeof(b))) {
        return false;
    }

    // Станция пишет Int32 в hex старшим байтом вперёд.
    uint32_t bits = (static_cast<uint32_t>(b[0]) << 24) | (static_cast<uint32_t>(b[1]) << 16) |
                    (static_cast<uint32_t>(b[2]) << 8) | b[3];
    memcpy(&out, &bits, sizeof(out));
    return true;
}

} // namespace otk
