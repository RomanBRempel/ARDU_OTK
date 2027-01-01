#include "otk_erp.h"

#include <HTTPClient.h>
#include <WiFiClientSecure.h>
#include <sys/time.h>
#include <time.h>

#include "config.h"
#include "otk_erp_roots.h"
#include "otk_lock.h"
#include "otk_records.h"
#include "otk_util.h"

namespace {
constexpr const char *kIngestPath = "/api/otk/ingest/tester-prechecks";
// Раньше этого времени часы не сверены (SNTP ещё не ответил).
constexpr time_t kSaneUnix = 1767225600;   // 2026-01-01
// Всё отправлено — очередь пересматривается не чаще этого: обход каталога /q не бесплатный.
constexpr uint32_t kIdleRecheckMs = 10000;
} // namespace

bool OtkErp::ensureTime(uint32_t now) {
    (void)now;
    if (store_->timeSynced()) {
        return true;
    }
    // Станций нет — время берётся у NTP: и для отметок без времени, и для TLS.
    if (!sntp_started_) {
        configTime(0, 0, "pool.ntp.org", "time.google.com");
        sntp_started_ = true;
        Serial.println("[ERP] clock: asking NTP");
    }
    struct timeval tv {};
    gettimeofday(&tv, nullptr);
    if (tv.tv_sec < kSaneUnix) {
        return false;
    }
    store_->syncTime(static_cast<uint64_t>(tv.tv_sec) * 1000ULL + static_cast<uint64_t>(tv.tv_usec / 1000));
    Serial.println("[ERP] clock synced from NTP");
    return true;
}

void OtkErp::update(bool online, bool station_lost, bool busy) {
    const bool usable = online && station_lost && store_->hasErpToken();
    if (!usable) {
        active_ = false;
        return;
    }
    active_ = true;
    if (busy) {
        return;
    }

    const uint32_t now = millis();
    if (store_->erpToken() != token_seen_) {
        token_seen_ = store_->erpToken();
        failed_ = false;
    }
    // После неудачи — пауза; всё отправлено — пересмотр раз в kIdleRecheckMs;
    // после успеха следующая пачка сразу, пока есть что слать.
    const uint32_t pause = failed_ ? ERP_RETRY_MS : idle_ ? kIdleRecheckMs : 0;
    if (pause != 0 && otk::since(now, try_ms_) < pause) {
        return;
    }
    if (!ensureTime(now)) {
        return;
    }

    try_ms_ = now;
    QueuedRecord probe;
    idle_ = !store_->oldestAfter(store_->erpSeq(), probe);
    if (idle_) {
        return;   // всё отправлено
    }
    failed_ = !sendBatch();
}

bool OtkErp::sendBatch() {
    JsonDocument body;
    JsonArray items = body["prechecks"].to<JsonArray>();
    uint32_t last_seq = store_->erpSeq();
    for (int i = 0; i < ERP_BATCH; ++i) {
        QueuedRecord rec;
        if (!store_->oldestAfter(last_seq, rec)) {
            break;
        }
        String error;
        if (!otk::buildErpPrecheck(*store_, rec, items.add<JsonObject>(), error)) {
            error_ = error;
            return false;
        }
        last_seq = rec.seq;
    }
    if (items.size() == 0) {
        return true;
    }

    String payload;
    serializeJson(body, payload);
    String url = store_->erpUrl();
    while (url.endsWith("/")) {
        url.remove(url.length() - 1);
    }
    url += kIngestPath;
    const String auth = String("Bearer ") + store_->erpToken();
    const size_t count = items.size();

    int code = 0;
    String reply;
    {
        // HTTPS — секунды: блокировка отпущена, как у push станции.
        otk::Unguard unguard;
        WiFiClientSecure tls;
        tls.setCACert(kErpRootCa);
        tls.setTimeout(ERP_HTTP_TIMEOUT_MS / 1000);
        HTTPClient http;
        http.setTimeout(ERP_HTTP_TIMEOUT_MS);
        http.setConnectTimeout(ERP_HTTP_TIMEOUT_MS);
        if (!http.begin(tls, url)) {
            code = -1;
        } else {
            http.addHeader("Content-Type", "application/json");
            http.addHeader("Authorization", auth);
            code = http.POST(payload);
            if (code > 0) {
                reply = http.getString();
            }
            http.end();
        }
    }

    if (code == 200) {
        store_->setErpSeq(last_seq);
        store_->nowUnixMs(sent_at_);
        error_ = String();
        Serial.printf("[ERP] %u records accepted\n", static_cast<unsigned>(count));
        return true;
    }
    if (code == 400 || code == 422) {
        // Пачку ERP не примет никогда; станция дошлёт эти отметки своим путём
        // (у неё своя проверка при приёме). Напрямую — следующие.
        store_->setErpSeq(last_seq);
        error_ = String("ERP отклонил пачку: ") + reply.substring(0, 120);
        Serial.printf("[ERP] batch rejected (%d): %s\n", code, reply.c_str());
        return false;
    }
    if (code == 401 || code == 403) {
        error_ = "токен тестера отклонён ERP";
    } else if (code < 0) {
        error_ = String("нет связи с ERP: ") + HTTPClient::errorToString(code);
    } else {
        error_ = String("ERP ответил ") + code;
    }
    Serial.printf("[ERP] send failed: %s\n", error_.c_str());
    return false;
}

void OtkErp::describe(JsonObject out) {
    out["url"] = store_->erpUrl();
    out["tokenSet"] = store_->hasErpToken();
    out["active"] = active_;
    out["pending"] = static_cast<uint32_t>(store_->hasErpToken() ? store_->countAfter(store_->erpSeq()) : 0);
    out["sentAt"] = sent_at_;
    out["error"] = error_;
}
