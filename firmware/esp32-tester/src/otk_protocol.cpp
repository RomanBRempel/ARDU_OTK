#include "otk_protocol.h"

#include <Update.h>
#include <mbedtls/base64.h>
#include <string.h>

#include "config.h"
#include "otk_util.h"

namespace {
constexpr const char *kPrefix = "@OTK ";
constexpr size_t kPrefixLen = 5;
constexpr const char *kFormatTag = "ardu-otk-precheck/1"; // PrecheckSignature.FormatTag
} // namespace

void OtkProtocol::begin(OtkStore &store, Precheck &precheck) {
    store_ = &store;
    precheck_ = &precheck;
}

void OtkProtocol::update() {
    while (Serial.available() > 0) {
        int c = Serial.read();
        if (c < 0) {
            break;
        }
        if (c == '\r') {
            continue;
        }
        if (c == '\n') {
            if (!line_overflow_) {
                line_[line_len_] = '\0';
                handleLine(line_, line_len_);
            }
            line_len_ = 0;
            line_overflow_ = false;
            continue;
        }
        if (line_len_ + 1 < kLineMax) {
            line_[line_len_++] = static_cast<char>(c);
        } else {
            line_overflow_ = true;
        }
    }

    // Перезапуск после обновления — когда ответ уже ушёл в порт.
    if (restart_at_ms_ != 0 && static_cast<int32_t>(millis() - restart_at_ms_) >= 0) {
        Serial.println("[OTA] restarting into new firmware");
        Serial.flush();
        ESP.restart();
    }
}

void OtkProtocol::handleLine(const char *line, size_t len) {
    // Всё, что не кадр, — чужое (например, ручной ввод в мониторе порта).
    if (len < kPrefixLen + 10 || strncmp(line, kPrefix, kPrefixLen) != 0) {
        return;
    }

    const char *star = strrchr(line, '*');
    if (star == nullptr || (line + len) - star != 9) {
        return;
    }

    const char *json = line + kPrefixLen;
    const size_t json_len = static_cast<size_t>(star - json);
    char crc_text[9];
    snprintf(crc_text, sizeof(crc_text), "%08lX",
             static_cast<unsigned long>(otk::crc32(reinterpret_cast<const uint8_t *>(json), json_len)));
    if (strncmp(crc_text, star + 1, 8) != 0) {
        return; // Повредился в пути: станция повторит запрос.
    }

    JsonDocument req;
    if (deserializeJson(req, json, json_len) != DeserializationError::Ok) {
        return;
    }

    JsonDocument resp;
    resp["seq"] = req["seq"];
    dispatch(req, resp);
    send(resp);
}

void OtkProtocol::send(JsonDocument &resp) {
    String json;
    serializeJson(resp, json);
    char crc_text[9];
    snprintf(crc_text, sizeof(crc_text), "%08lX",
             static_cast<unsigned long>(otk::crc32(reinterpret_cast<const uint8_t *>(json.c_str()), json.length())));

    Serial.print(kPrefix);
    Serial.print(json);
    Serial.print('*');
    Serial.print(crc_text);
    Serial.print('\n');
}

static bool fail(JsonDocument &resp, const String &error) {
    resp["ok"] = false;
    resp["error"] = error;
    return false;
}

void OtkProtocol::dispatch(JsonDocument &req, JsonDocument &resp) {
    const String cmd = req["cmd"] | "";
    String error;
    resp["ok"] = true;

    if (cmd == "hello") {
        cmdHello(resp);
    } else if (cmd == "time") {
        uint64_t unix_ms = req["unixMs"] | static_cast<uint64_t>(0);
        if (unix_ms == 0) {
            fail(resp, "нет unixMs");
            return;
        }
        store_->syncTime(unix_ms);
    } else if (cmd == "ref_begin") {
        if (!store_->beginReference(req["id"] | "", req["hash"] | "", req["name"] | "", req["firmware"] | "",
                                    req["params"] | 0u, req["rules"] | 0u, error)) {
            fail(resp, error);
        }
    } else if (cmd == "ref_params") {
        uint32_t received = 0;
        for (JsonArray item : req["items"].as<JsonArray>()) {
            if (!store_->appendParam(item[0] | "", item[1] | "", error)) {
                fail(resp, error);
                return;
            }
            received++;
        }
        resp["received"] = received;
    } else if (cmd == "ref_rules") {
        uint32_t received = 0;
        for (JsonArray item : req["items"].as<JsonArray>()) {
            if (!store_->appendRule(item[0] | "", (item[1] | 0) != 0, error)) {
                fail(resp, error);
                return;
            }
            received++;
        }
        resp["received"] = received;
    } else if (cmd == "ref_end") {
        if (!store_->commitReference(error)) {
            fail(resp, error);
            return;
        }
        resp["params"] = static_cast<uint32_t>(store_->params().size());
        resp["rules"] = static_cast<uint32_t>(store_->rules().size());
    } else if (cmd == "key") {
        uint8_t key[32];
        if (!otk::hexToBytes(req["hex"] | "", key, sizeof(key))) {
            fail(resp, "ключ — 64 hex-знака");
            return;
        }
        if (!store_->setKey(key)) {
            fail(resp, "ключ не сохранён");
        }
    } else if (cmd == "transport") {
        const String mode = req["mode"] | "";
        if (mode != "usb") {
            fail(resp, "этот тестер поддерживает только канал usb");
            return;
        }
        if (!store_->setTransport(mode.c_str())) {
            fail(resp, "канал не сохранён");
        }
    } else if (cmd == "next") {
        cmdNext(req, resp);
    } else if (cmd == "ack") {
        const String id = req["id"] | "";
        store_->remove(id);
        resp["queue"] = static_cast<uint32_t>(store_->queueSize());
    } else if (cmd == "fw_begin") {
        cmdFwBegin(req, resp);
    } else if (cmd == "fw_data") {
        cmdFwData(req, resp);
    } else if (cmd == "fw_end") {
        cmdFwEnd(resp);
    } else if (cmd == "fw_abort") {
        if (fw_active_) {
            Update.abort();
            fw_active_ = false;
        }
    } else {
        fail(resp, "неизвестная команда " + cmd);
    }
}

void OtkProtocol::cmdHello(JsonDocument &resp) {
    resp["proto"] = kVersion;
    resp["chip"] = ESP.getChipModel();
    resp["mac"] = otk::deviceMac();
    resp["fw"] = TESTER_FW_VERSION;
    resp["keySet"] = store_->hasKey();
    resp["transport"] = store_->transport();
    resp["queue"] = static_cast<uint32_t>(store_->queueSize());

    if (store_->hasReference()) {
        JsonObject ref = resp["reference"].to<JsonObject>();
        ref["id"] = store_->refId();
        ref["hash"] = store_->refHash();
        ref["name"] = store_->refName();
        ref["firmware"] = store_->refFirmware();
        ref["params"] = static_cast<uint32_t>(store_->params().size());
        ref["rules"] = static_cast<uint32_t>(store_->rules().size());
    } else {
        resp["reference"] = nullptr;
    }
}

bool OtkProtocol::cmdNext(JsonDocument &req, JsonDocument &resp) {
    uint64_t now_ms = req["unixMs"] | static_cast<uint64_t>(0);
    if (now_ms != 0) {
        store_->syncTime(now_ms);
    }

    QueuedRecord rec;
    if (!store_->oldest(rec)) {
        resp["record"] = nullptr;
        return true;
    }

    if (!store_->hasKey()) {
        return fail(resp, "ключ сети не задан: отметку нечем подписать");
    }

    // Время проверки: записанное, вычисленное по этой загрузке или неизвестное.
    uint64_t checked_ms = rec.unixMs;
    if (checked_ms == 0 && rec.bootId == store_->bootId()) {
        store_->unixAtUptime(rec.uptimeMs, checked_ms);
    }
    String detail = rec.detail;
    if (checked_ms == 0) {
        if (!store_->nowUnixMs(checked_ms)) {
            return fail(resp, "время не задано: пришлите unixMs");
        }
        JsonDocument items;
        deserializeJson(items, detail);
        JsonObject note = items.as<JsonArray>().add<JsonObject>();
        note["name"] = "@time";
        note["kind"] = "note";
        note["expected"] = nullptr;
        note["actual"] = "время проверки неизвестно";
        detail = String();
        serializeJson(items, detail);
    }

    const String checked = otk::formatUtc(checked_ms);
    const String device = otk::deviceMac();

    // 🔴 Каноническая форма — PrecheckSignature.Canonical на станции, байт в байт.
    String canonical;
    canonical.reserve(512 + detail.length());
    canonical += kFormatTag; canonical += '\n';
    canonical += rec.id; canonical += '\n';
    canonical += rec.boardUid; canonical += '\n';
    canonical += "esp32"; canonical += '\n';
    canonical += device; canonical += '\n';
    canonical += rec.referenceId; canonical += '\n';
    canonical += rec.referenceHash; canonical += '\n';
    canonical += rec.firmware; canonical += '\n';
    canonical += rec.boardType; canonical += '\n';
    canonical += rec.verdict; canonical += '\n';
    canonical += checked; canonical += '\n';
    canonical += detail;

    String signature;
    if (!otk::hmacSha256Base64(store_->key(), 32,
                               reinterpret_cast<const uint8_t *>(canonical.c_str()), canonical.length(),
                               signature)) {
        return fail(resp, "подпись не вычислена");
    }

    JsonObject r = resp["record"].to<JsonObject>();
    r["id"] = rec.id;
    r["boardUid"] = rec.boardUid;
    r["source"] = "esp32";
    r["deviceId"] = device;
    r["referenceId"] = rec.referenceId;
    r["referenceHash"] = rec.referenceHash;
    r["firmware"] = rec.firmware;
    r["boardType"] = rec.boardType;
    r["verdict"] = rec.verdict;
    r["detail"] = detail;
    r["checkedUtc"] = checked;
    r["signature"] = signature;
    return true;
}

bool OtkProtocol::cmdFwBegin(JsonDocument &req, JsonDocument &resp) {
    const uint32_t size = req["size"] | 0u;
    const String md5 = req["md5"] | "";
    if (size == 0 || md5.length() != 32) {
        return fail(resp, "нужны size и md5");
    }

    if (fw_active_) {
        Update.abort();
    }

    if (!Update.begin(size, U_FLASH)) {
        return fail(resp, String("обновление не начато: ") + Update.errorString());
    }
    Update.setMD5(md5.c_str());

    fw_active_ = true;
    fw_size_ = size;
    fw_written_ = 0;
    Serial.printf("[OTA] begin: %lu bytes\n", static_cast<unsigned long>(size));
    return true;
}

bool OtkProtocol::cmdFwData(JsonDocument &req, JsonDocument &resp) {
    if (!fw_active_) {
        return fail(resp, "обновление не начато");
    }

    const uint32_t offset = req["offset"] | 0xFFFFFFFFu;
    if (offset != fw_written_) {
        // Повтор уже записанного куска (ответ потерялся) подтверждается без записи.
        if (offset < fw_written_) {
            resp["written"] = fw_written_;
            return true;
        }
        return fail(resp, "пропущен кусок прошивки");
    }

    const char *b64 = req["data"] | "";
    uint8_t chunk[2048];
    size_t len = 0;
    if (mbedtls_base64_decode(chunk, sizeof(chunk), &len,
                              reinterpret_cast<const unsigned char *>(b64), strlen(b64)) != 0) {
        return fail(resp, "кусок прошивки не декодирован");
    }

    if (Update.write(chunk, len) != len) {
        String error = String("запись не удалась: ") + Update.errorString();
        Update.abort();
        fw_active_ = false;
        return fail(resp, error);
    }

    fw_written_ += len;
    resp["written"] = fw_written_;
    return true;
}

bool OtkProtocol::cmdFwEnd(JsonDocument &resp) {
    if (!fw_active_) {
        return fail(resp, "обновление не начато");
    }
    fw_active_ = false;

    if (fw_written_ != fw_size_) {
        Update.abort();
        return fail(resp, "прошивка пришла не полностью");
    }

    // end(true) проверяет MD5 и только тогда делает новый раздел загрузочным.
    if (!Update.end(true)) {
        return fail(resp, String("прошивка отклонена: ") + Update.errorString());
    }

    restart_at_ms_ = millis() + 500;
    return true;
}
