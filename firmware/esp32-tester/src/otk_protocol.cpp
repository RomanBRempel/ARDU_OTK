#include "otk_protocol.h"

#include <Update.h>
#include <mbedtls/base64.h>
#include <string.h>

#include "config.h"
#include "esc_check.h"
#include "otk_lock.h"
#include "otk_records.h"
#include "otk_util.h"

namespace {
constexpr const char *kPrefix = "@OTK ";
constexpr size_t kPrefixLen = 5;

// Столько без fw_data — и обновление брошено: кабель выдернут или станция
// закрыта посреди записи. Иначе fw_active_ остаётся навсегда и предпроверка
// не запускается до перезагрузки тестера. Станция шлёт куски подряд, пауза
// между ними — доли секунды.
constexpr uint32_t kFwIdleTimeoutMs = 30000;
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

    checkUpdateTimeout();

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
    dispatch(req, resp, false);
    send(resp);
}

void OtkProtocol::send(JsonDocument &resp) {
    String json;
    serializeJson(resp, json);
    char crc_text[9];
    snprintf(crc_text, sizeof(crc_text), "%08lX",
             static_cast<unsigned long>(otk::crc32(reinterpret_cast<const uint8_t *>(json.c_str()), json.length())));

    // Одной записью: журнал других задач не вклинится посреди кадра.
    String frame;
    frame.reserve(json.length() + 16);
    frame += kPrefix;
    frame += json;
    frame += '*';
    frame += crc_text;
    frame += '\n';
    Serial.write(reinterpret_cast<const uint8_t *>(frame.c_str()), frame.length());
}

static bool fail(JsonDocument &resp, const String &error) {
    resp["ok"] = false;
    resp["error"] = error;
    return false;
}

void OtkProtocol::dispatch(JsonDocument &req, JsonDocument &resp, bool remote) {
    // Команды с USB и по сети приходят из разных задач и меняют общее состояние.
    otk::Guard guard;

    const String cmd = req["cmd"] | "";
    String error;
    resp["ok"] = true;
    // По протоколу говорит только станция: тестер на связи со станцией, в ERP
    // напрямую не шлёт (otk_erp.h).
    store_->noteStation();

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
    } else if (cmd == "esc_begin") {
        // Набор настроек регуляторов AM32 сети — отдельно от эталона; действует
        // только целиком (esc_end). Пустой id и count 0 — набор очищен.
        if (!store_->beginEscSettings(req["id"] | "", req["hash"] | "", req["fw"] | "", req["count"] | 0u, error)) {
            fail(resp, error);
        }
    } else if (cmd == "esc_items") {
        // Поля набора: [[offset, value], …], до 32 за кадр. received — сколько
        // принято всего с esc_begin (повтор кадра не удваивает счёт).
        JsonArray items = req["items"].as<JsonArray>();
        if (items.size() > 32) {
            fail(resp, "полей регулятора — не больше 32 за кадр");
            return;
        }
        uint32_t received = store_->escUploaded();
        for (JsonArray item : items) {
            if (!item[0].is<int32_t>() || !item[1].is<int32_t>()) {
                fail(resp, "поле регулятора — [смещение, значение]");
                return;
            }
            if (!store_->appendEscField(item[0].as<int32_t>(), item[1].as<int32_t>(), received, error)) {
                fail(resp, error);
                return;
            }
        }
        resp["received"] = received;
    } else if (cmd == "esc_end") {
        if (!store_->commitEscSettings(error)) {
            fail(resp, error);
            return;
        }
        resp["id"] = store_->escId();
        resp["count"] = static_cast<uint32_t>(store_->escFields().size());
    } else if (cmd == "esc_read") {
        cmdEscRead(resp);
    } else if (cmd == "ref_end") {
        if (!store_->commitReference(error)) {
            fail(resp, error);
            return;
        }
        resp["params"] = static_cast<uint32_t>(store_->params().size());
        resp["rules"] = static_cast<uint32_t>(store_->rules().size());
    } else if (cmd == "svc_begin") {
        // Список сервисных бортов — как эталон: действует только целиком (svc_end).
        if (!store_->beginServiceList(req["hash"] | "", req["count"] | 0u, error)) {
            fail(resp, error);
        }
    } else if (cmd == "svc_items") {
        uint32_t received = 0;
        for (JsonVariant item : req["items"].as<JsonArray>()) {
            if (!store_->appendServiceUid(item | "", error)) {
                fail(resp, error);
                return;
            }
            received++;
        }
        resp["received"] = received;
    } else if (cmd == "svc_end") {
        if (!store_->commitServiceList(error)) {
            fail(resp, error);
            return;
        }
        resp["count"] = static_cast<uint32_t>(store_->serviceCount());
    } else if (cmd == "name") {
        const String name = req["name"] | "";
        if (name.length() > 32 || name.indexOf('\t') >= 0 || name.indexOf('\n') >= 0) {
            fail(resp, "имя тестера — до 32 знаков");
            return;
        }
        if (!store_->setName(name.c_str())) {
            fail(resp, "имя не сохранено");
        }
    } else if (cmd == "master") {
        // Мастер, за которым закреплён тестер: ключ из справочника станций и ФИО.
        const String id = req["id"] | "";
        const String name = req["name"] | "";
        if ((id.length() != 0 && id.length() != 36) || name.length() > 128 ||
            name.indexOf('\n') >= 0 || id.indexOf('\n') >= 0 || (id.length() > 0 && name.length() == 0)) {
            fail(resp, "мастер — ключ (GUID) и ФИО");
            return;
        }
        if (!store_->setMaster(id.c_str(), name.c_str())) {
            fail(resp, "мастер не сохранён");
        }
    } else if (cmd == "mode") {
        // Режим тестера (FC / ESC / GPS) — выбор слесаря, доставленный станцией.
        // setAt — время выбора: по нему станции решают, чей выбор новее.
        // Идущая проверка дорабатывает в прежнем режиме (Precheck::update).
        const String mode = req["mode"] | "";
        if (!OtkStore::isKnownMode(mode.c_str())) {
            fail(resp, "режим — fc, esc или gps");
            return;
        }
        const uint64_t set_at = req["setAt"] | static_cast<uint64_t>(0);
        if (!store_->setMode(mode.c_str(), set_at)) {
            fail(resp, "режим не сохранён");
            return;
        }
        resp["mode"] = store_->mode();
    } else if (cmd == "erp" && remote) {
        // Токен по сети ушёл бы открытым текстом (как ключ сети).
        fail(resp, "ERP задаётся только по USB");
    } else if (cmd == "erp") {
        // Адрес ERP и токен тестера (блок «Тестеры ОТК» в ERP); пустой url — выключить.
        if (!store_->setErp(req["url"] | "", req["token"] | "")) {
            fail(resp, "ERP — адрес https:// до 120 знаков и токен до 128");
            return;
        }
        resp["url"] = store_->erpUrl();
        resp["tokenSet"] = store_->hasErpToken();
    } else if (cmd == "key" && remote) {
        fail(resp, "ключ сети меняется только по USB");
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
        const String ssid = req["ssid"] | "";
        const String password = req["password"] | "";
        if (mode == "usb" && remote) {
            // По сети тестер, переведённый на USB, стал бы недоступен.
            fail(resp, "выключить Wi-Fi можно только по USB");
            return;
        }
        if (mode == "usb") {
            if (!store_->setTransport("usb", "", "")) {
                fail(resp, "канал не сохранён");
            }
            return;
        }
        if (mode != "wifi") {
            fail(resp, "канал — usb или wifi");
            return;
        }
        // Пределы WPA2: имя сети до 32 байт, пароль пустой (открытая сеть) или 8–63.
        if (ssid.length() == 0 || ssid.length() > 32 ||
            (password.length() != 0 && (password.length() < 8 || password.length() > 63))) {
            fail(resp, "сеть Wi-Fi — до 32 знаков, пароль — 8–63 знака или пусто");
            return;
        }
        const bool saved = remote ? store_->setWifiTrial(ssid.c_str(), password.c_str())
                                  : store_->setTransport("wifi", ssid.c_str(), password.c_str());
        if (!saved) {
            fail(resp, "канал не сохранён");
        }
    } else if (cmd == "next") {
        cmdNext(req, resp);
    } else if (cmd == "ack") {
        const String id = req["id"] | "";
        store_->remove(id);
        resp["queue"] = static_cast<uint32_t>(store_->queueSize());
    } else if (cmd == "fw_begin") {
        if (cmdFwBegin(req, resp)) {
            fw_remote_ = remote;
            fw_last_ms_ = millis();
        }
    } else if (cmd == "fw_data") {
        fw_last_ms_ = millis();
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
    resp["name"] = store_->name();
    if (store_->masterId().length() > 0) {
        JsonObject master = resp["master"].to<JsonObject>();
        master["id"] = store_->masterId();
        master["name"] = store_->masterName();
    }
    // Есть поле — прошивка понимает команду mode.
    resp["mode"] = store_->mode();
    resp["modeSetAt"] = store_->modeSetAt();
    // Функции сверх протокола: "escset" — тестер программирует регуляторы AM32
    // по набору сети (esc_begin/esc_items/esc_end, esc_read, поле esc ниже).
    // "esc" (0.24–0.25, раздел в эталоне) больше не объявляется.
    JsonArray features = resp["features"].to<JsonArray>();
    features.add("escset");
    // "erp" — отметки в ERP напрямую, когда станций нет (команда erp, поле erp ниже).
    features.add("erp");
    resp["fw"] = TESTER_FW_VERSION;
    resp["keySet"] = store_->hasKey();
    resp["transport"] = store_->transport();
    resp["ssid"] = store_->ssid();
    resp["queue"] = static_cast<uint32_t>(store_->queueSize());
    precheck_->describe(resp["check"].to<JsonObject>());

    // Есть поле — прошивка умеет сервисную проверку; станция сверяет отпечаток.
    JsonObject service = resp["service"].to<JsonObject>();
    service["hash"] = store_->serviceHash();
    service["count"] = static_cast<uint32_t>(store_->serviceCount());

    if (erp_ != nullptr) {
        erp_->describe(resp["erp"].to<JsonObject>());
    }

    // Набор настроек регуляторов AM32: станция сверяет id и hash.
    JsonObject esc = resp["esc"].to<JsonObject>();
    esc["id"] = store_->escId();
    esc["hash"] = store_->escHash();
    esc["count"] = static_cast<uint32_t>(store_->escFields().size());
    esc["fw"] = store_->escFirmware();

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

// Снять EEPROM регулятора для эталона. Обмен идёт в задаче полётника
// (EscCheck::step), команда ждёт его итога, отпустив блокировку: под ней задача
// полётника стояла бы. Отметки не создаёт и в регулятор не пишет.
bool OtkProtocol::cmdEscRead(JsonDocument &resp) {
    EscCheck *esc = precheck_->esc();
    // Режим ESC выбран, но задача полётника ещё не перешла в него (команда mode
    // только что): подождать перехода, а не отказать.
    for (int i = 0; i < 40 && store_->mode() == "esc" && !precheck_->escActive(); ++i) {
        otk::Unguard unguard;
        vTaskDelay(pdMS_TO_TICKS(50));
    }
    if (esc == nullptr || !precheck_->escActive()) {
        return fail(resp, "тестер не в режиме ESC");
    }
    const uint32_t ticket = esc->requestRead();
    const uint32_t started = millis();
    for (;;) {
        {
            otk::Unguard unguard;
            vTaskDelay(pdMS_TO_TICKS(50));
        }
        if (esc->readFinished(ticket)) {
            break;
        }
        if (!precheck_->escActive()) {
            return fail(resp, "режим ESC выключен во время чтения");
        }
        // Запас на случай, если задача полётника не идёт (обновление прошивки):
        // свой срок у EscCheck короче (ESC_READ_TIMEOUT_MS).
        if (otk::since(millis(), started) >= ESC_READ_TIMEOUT_MS + 1500) {
            return fail(resp, "регулятор не прочитан: задача обмена не отвечает");
        }
    }
    String error;
    if (!esc->readResult(resp, error)) {
        return fail(resp, error);
    }
    return true;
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

    String error;
    if (!otk::buildSignedRecord(*store_, rec, resp["record"].to<JsonObject>(), error)) {
        resp.remove("record");
        return fail(resp, error);
    }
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

void OtkProtocol::abortUpdate(const char *reason) {
    if (!fw_active_) {
        return;
    }
    Update.abort();
    fw_active_ = false;
    Serial.printf("[OTA] aborted: %s (%lu/%lu bytes)\n", reason, static_cast<unsigned long>(fw_written_),
                  static_cast<unsigned long>(fw_size_));
}

void OtkProtocol::checkUpdateTimeout() {
    otk::Guard guard;
    if (fw_active_ && otk::since(millis(), fw_last_ms_) >= kFwIdleTimeoutMs) {
        abortUpdate("no fw_data for 30 s");
    }
}

void OtkProtocol::channelDropped(bool remote) {
    otk::Guard guard;
    if (fw_active_ && fw_remote_ == remote) {
        abortUpdate("station channel dropped");
    }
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
