#include "otk_remote.h"

#include <ArduinoJson.h>
#include <mbedtls/md.h>
#include <string.h>

#include "otk_util.h"

namespace {
constexpr uint32_t kIdleTimeoutMs = 30000;

bool hmacHex(const uint8_t *key, const char *nonce, const char *marker, const char *json, size_t json_len,
             char out[65]) {
    const mbedtls_md_info_t *info = mbedtls_md_info_from_type(MBEDTLS_MD_SHA256);
    mbedtls_md_context_t ctx;
    mbedtls_md_init(&ctx);
    bool ok = info != nullptr && mbedtls_md_setup(&ctx, info, 1) == 0 && mbedtls_md_hmac_starts(&ctx, key, 32) == 0;
    uint8_t mac[32];
    if (ok) {
        ok = mbedtls_md_hmac_update(&ctx, reinterpret_cast<const uint8_t *>(nonce), strlen(nonce)) == 0 &&
             mbedtls_md_hmac_update(&ctx, reinterpret_cast<const uint8_t *>(marker), strlen(marker)) == 0 &&
             mbedtls_md_hmac_update(&ctx, reinterpret_cast<const uint8_t *>(json), json_len) == 0 &&
             mbedtls_md_hmac_finish(&ctx, mac) == 0;
    }
    mbedtls_md_free(&ctx);
    if (!ok) {
        return false;
    }
    for (int i = 0; i < 32; ++i) {
        snprintf(out + i * 2, 3, "%02X", mac[i]);
    }
    return true;
}

// Сравнение без раннего выхода: время ответа не подсказывает, сколько знаков подписи угадано.
bool equalFixedTime(const char *a, const char *b, size_t len) {
    uint8_t diff = 0;
    for (size_t i = 0; i < len; ++i) {
        diff |= static_cast<uint8_t>(a[i] ^ b[i]);
    }
    return diff == 0;
}
} // namespace

void OtkRemote::begin(OtkStore &store, OtkProtocol &protocol) {
    store_ = &store;
    protocol_ = &protocol;
}

void OtkRemote::drop() {
    if (client_) {
        client_.stop();
    }
    line_len_ = 0;
    overflow_ = false;
}

void OtkRemote::update(bool connected) {
    if (!connected || !store_->hasKey()) {
        if (listening_) {
            drop();
            server_.end();
            listening_ = false;
        }
        return;
    }

    if (!listening_) {
        server_.begin();
        server_.setNoDelay(true);
        listening_ = true;
        Serial.printf("[REMOTE] listening on %s:%u\n", WiFi.localIP().toString().c_str(), kPort);
    }

    accept();
    if (!client_ || !client_.connected()) {
        return;
    }

    if (millis() - last_rx_ms_ >= kIdleTimeoutMs) {
        drop();
        return;
    }

    while (client_.available() > 0) {
        const int c = client_.read();
        if (c < 0) {
            break;
        }
        last_rx_ms_ = millis();
        if (c == '\r') {
            continue;
        }
        if (c == '\n') {
            if (!overflow_) {
                line_[line_len_] = '\0';
                handleLine();
            }
            line_len_ = 0;
            overflow_ = false;
            if (!client_) {
                return;
            }
            continue;
        }
        if (line_len_ + 1 < kLineMax) {
            line_[line_len_++] = static_cast<char>(c);
        } else {
            overflow_ = true;
        }
    }
}

void OtkRemote::accept() {
    WiFiClient incoming = server_.available();
    if (!incoming) {
        return;
    }

    // Одно соединение за раз: новая станция вытесняет прежнюю, а не ждёт её тайм-аута.
    drop();
    client_ = incoming;
    client_.setNoDelay(true);

    uint8_t random[16];
    esp_fill_random(random, sizeof(random));
    for (int i = 0; i < 16; ++i) {
        snprintf(nonce_ + i * 2, 3, "%02X", random[i]);
    }
    last_seq_ = -1;
    last_rx_ms_ = millis();

    JsonDocument hello;
    hello["nonce"] = nonce_;
    hello["mac"] = otk::deviceMac();
    String text;
    serializeJson(hello, text);
    client_.print(text);
    client_.print('\n');
    Serial.printf("[REMOTE] station %s connected\n", client_.remoteIP().toString().c_str());
}

void OtkRemote::handleLine() {
    const char *star = strrchr(line_, '*');
    if (star == nullptr || strlen(star + 1) != 64) {
        drop();
        return;
    }

    const size_t json_len = static_cast<size_t>(star - line_);
    char expected[65];
    if (!hmacHex(store_->key(), nonce_, "\n", line_, json_len, expected) ||
        !equalFixedTime(expected, star + 1, 64)) {
        // Чужая подпись: ключ другой сети или подделка. Разговор окончен.
        Serial.println("[REMOTE] bad signature, connection dropped");
        drop();
        return;
    }

    JsonDocument req;
    if (deserializeJson(req, line_, json_len) != DeserializationError::Ok) {
        drop();
        return;
    }

    const int64_t seq = req["seq"] | static_cast<int64_t>(-1);
    if (seq <= last_seq_) {
        Serial.println("[REMOTE] replayed request, connection dropped");
        drop();
        return;
    }
    last_seq_ = seq;

    JsonDocument resp;
    resp["seq"] = seq;
    protocol_->dispatch(req, resp, true);
    reply(resp);
}

void OtkRemote::reply(JsonDocument &resp) {
    String json;
    serializeJson(resp, json);
    char mac[65];
    if (!hmacHex(store_->key(), nonce_, "\nr\n", json.c_str(), json.length(), mac)) {
        drop();
        return;
    }
    client_.print(json);
    client_.print('*');
    client_.print(mac);
    client_.print('\n');
}
