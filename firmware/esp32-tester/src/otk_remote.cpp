#include "otk_remote.h"

#include <ArduinoJson.h>
#include <mbedtls/md.h>
#include <string.h>

#include "otk_util.h"

namespace {
constexpr uint32_t kIdleTimeoutMs = 30000;
// Столько новое соединение ждёт в стороне своей первой подписанной строки.
// Станция шлёт запрос сразу за приветствием тестера.
constexpr uint32_t kAuthTimeoutMs = 5000;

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

void OtkRemote::drop(Session &s) {
    if (s.client) {
        s.client.stop();
    }
    const bool was_open = s.open;
    s.open = false;
    s.line_len = 0;
    s.overflow = false;
    // Обновление прошивки, начатое по этому сеансу, продолжить уже некому.
    if (was_open && &s == active_) {
        protocol_->channelDropped(true);
    }
}

void OtkRemote::update(bool connected) {
    if (!connected || !store_->hasKey()) {
        if (listening_) {
            drop(*pending_);
            drop(*active_);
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

    if (pending_->open) {
        if (!pending_->client.connected() || otk::since(millis(), pending_->last_rx_ms) >= kAuthTimeoutMs) {
            drop(*pending_);
        } else {
            pump(*pending_);
        }
    }

    if (active_->open) {
        if (!active_->client.connected() || otk::since(millis(), active_->last_rx_ms) >= kIdleTimeoutMs) {
            drop(*active_);
        } else {
            pump(*active_);
        }
    }
}

void OtkRemote::pump(Session &s) {
    while (s.open && s.client.available() > 0) {
        const int c = s.client.read();
        if (c < 0) {
            break;
        }
        if (&s == active_) {
            s.last_rx_ms = millis();
        }
        if (c == '\r') {
            continue;
        }
        if (c == '\n') {
            if (!s.overflow) {
                s.line[s.line_len] = '\0';
                handleLine(s);
            }
            s.line_len = 0;
            s.overflow = false;
            continue;
        }
        if (s.line_len + 1 < kLineMax) {
            s.line[s.line_len++] = static_cast<char>(c);
        } else {
            s.overflow = true;
        }
    }
}

void OtkRemote::accept() {
    WiFiClient incoming = server_.available();
    if (!incoming) {
        return;
    }

    // Одно ожидающее соединение: новое вытесняет прежнее ожидающее, но не
    // действующий сеанс — тот уступит только подписанной строке (handleLine).
    drop(*pending_);
    Session &s = *pending_;
    s.client = incoming;
    s.client.setNoDelay(true);
    s.open = true;

    uint8_t random[16];
    esp_fill_random(random, sizeof(random));
    for (int i = 0; i < 16; ++i) {
        snprintf(s.nonce + i * 2, 3, "%02X", random[i]);
    }
    s.last_seq = -1;
    s.last_rx_ms = millis();

    JsonDocument hello;
    hello["nonce"] = s.nonce;
    hello["mac"] = otk::deviceMac();
    String text;
    serializeJson(hello, text);
    s.client.print(text);
    s.client.print('\n');
    Serial.printf("[REMOTE] station %s connected\n", s.client.remoteIP().toString().c_str());
}

void OtkRemote::handleLine(Session &s) {
    const char *star = strrchr(s.line, '*');
    if (star == nullptr || strlen(star + 1) != 64) {
        drop(s);
        return;
    }

    const size_t json_len = static_cast<size_t>(star - s.line);
    char expected[65];
    if (!hmacHex(store_->key(), s.nonce, "\n", s.line, json_len, expected) ||
        !equalFixedTime(expected, star + 1, 64)) {
        // Чужая подпись: ключ другой сети или подделка. Разговор окончен.
        Serial.println("[REMOTE] bad signature, connection dropped");
        drop(s);
        return;
    }

    JsonDocument req;
    if (deserializeJson(req, s.line, json_len) != DeserializationError::Ok) {
        drop(s);
        return;
    }

    const int64_t seq = req["seq"] | static_cast<int64_t>(-1);
    if (seq <= s.last_seq) {
        Serial.println("[REMOTE] replayed request, connection dropped");
        drop(s);
        return;
    }
    s.last_seq = seq;

    if (&s == pending_) {
        // Новая станция подтвердила ключ сети: теперь она вытесняет прежнюю,
        // а не ждёт её тайм-аута.
        drop(*active_);
        Session *const previous = active_;
        active_ = pending_;
        pending_ = previous;
        s.last_rx_ms = millis();
        Serial.printf("[REMOTE] station %s authenticated\n", s.client.remoteIP().toString().c_str());
    }

    JsonDocument resp;
    resp["seq"] = seq;
    protocol_->dispatch(req, resp, true);
    reply(s, resp);
}

void OtkRemote::reply(Session &s, JsonDocument &resp) {
    String json;
    serializeJson(resp, json);
    char mac[65];
    if (!hmacHex(store_->key(), s.nonce, "\nr\n", json.c_str(), json.length(), mac)) {
        drop(s);
        return;
    }
    s.client.print(json);
    s.client.print('*');
    s.client.print(mac);
    s.client.print('\n');
}
