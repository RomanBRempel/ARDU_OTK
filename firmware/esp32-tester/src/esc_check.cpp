#include "esc_check.h"

#include <string.h>
#include <vector>

#include "config.h"
#include "otk_lock.h"
#include "otk_util.h"

namespace {
constexpr size_t kMaxDetail = 60;   // как у сверки полётника: 30 расхождений + 30 исправлений

// Блок похож на EEPROM AM32, а не на стёртую страницу или код загрузчика
// (старый загрузчик не знает адреса 0x0020 и может отдать по нему что угодно).
// Признак — версия прошивки AM32 в байтах 3–4. Не проверено на стенде.
bool plausible(const uint8_t *block) {
    const uint8_t major = block[esc::kOffFwMajor];
    return major != 0x00 && major != 0xFF && block[esc::kOffEepromVersion] != 0xFF;
}

String versionText(const uint8_t *block) {
    char text[8];
    snprintf(text, sizeof(text), "%u.%u", block[esc::kOffFwMajor], block[esc::kOffFwMinor]);
    return String(text);
}

String devinfoText(const uint8_t devinfo[4]) {
    char hex[9];
    esc::toHex(devinfo, 4, hex);
    return String(hex);
}
} // namespace

void EscCheck::begin(OtkStore &store, UsbCdcHost &usb, PrecheckView &view) {
    store_ = &store;
    usb_ = &usb;
    view_ = &view;
    pass_ = new EscLinkPassthrough(usb);
}

void EscCheck::start() {
    active_ = true;
    open_failed_ms_ = 0;
    last_poll_ms_ = 0;
    no_reply_ = 0;
    checked_ = false;
    absent_since_ms_ = 0;
    error_count_ = 0;
    setPhase(PrecheckPhase::ESC_CONNECT, "");
}

void EscCheck::stop() {
    closeLink();
    active_ = false;
    if (read_pending_) {
        finishRead(false, "режим ESC выключен во время чтения");
    }
}

void EscCheck::closeLink() {
    if (link_ != nullptr) {
        link_->close();
        link_ = nullptr;
    }
}

void EscCheck::setPhase(PrecheckPhase phase, const char *message) {
    otk::Guard guard;
    const char *via = link_ ? link_->via() : "";
    if (message == nullptr) {
        message = "";
    }
    // То же состояние не перерисовывается: опрос идёт раз в секунду.
    if (view_->phase == phase && strncmp(view_->message, message, sizeof(view_->message) - 1) == 0 &&
        strcmp(view_->esc_via, via) == 0) {
        return;
    }
    view_->phase = phase;
    strncpy(view_->message, message, sizeof(view_->message) - 1);
    view_->message[sizeof(view_->message) - 1] = '\0';
    strncpy(view_->esc_via, via, sizeof(view_->esc_via) - 1);
    view_->esc_via[sizeof(view_->esc_via) - 1] = '\0';
    view_->rev++;
}

void EscCheck::setWaiting() {
    bool has_ref;
    {
        otk::Guard guard;
        has_ref = store_->hasEscReference();
    }
    // Эталон без раздела регулятора — сверять не с чем (esc_read при этом работает).
    if (!has_ref) {
        setPhase(PrecheckPhase::ESC_ERROR, "no ESC reference");
    } else {
        setPhase(PrecheckPhase::ESC_WAIT, "");
    }
}

void EscCheck::step() {
    if (!active_) {
        return;
    }
    const uint32_t now = millis();

    // Канал: USB-устройство есть — через полётник, USB пуст — прямой провод.
    // Пока USB-устройство опознаётся (или не CDC) — ни то ни другое.
    const UsbCdcState us = usb_->state();
    EscLink *want = nullptr;
    if (us == UsbCdcState::CDC_READY) {
        want = pass_;
    } else if (us == UsbCdcState::DISCONNECTED) {
        want = &direct_;
    }
    if (link_ != nullptr && link_ != want) {
        Serial.printf("[ESC] channel %s closed\n", link_->via());
        closeLink();
        open_failed_ms_ = 0;
    }

    failReadIfDue(now);

    if (link_ == nullptr) {
        if (want == nullptr) {
            setPhase(PrecheckPhase::ESC_CONNECT, us == UsbCdcState::UNSUPPORTED_DEVICE ? "USB: not a FC" : "");
            return;
        }
        if (open_failed_ms_ != 0 && otk::since(now, open_failed_ms_) < ESC_CONNECT_RETRY_MS) {
            return;
        }
        link_ = want;   // via для OLED уже на время входа
        setPhase(PrecheckPhase::ESC_CONNECT, "");
        String error;
        if (!want->open(error)) {
            Serial.printf("[ESC] %s: %s\n", want->via(), error.c_str());
            link_ = nullptr;
            open_failed_ms_ = millis() | 1;
            setPhase(PrecheckPhase::ESC_ERROR, error.c_str());
            return;
        }
        open_failed_ms_ = 0;
        no_reply_ = 0;
        checked_ = false;
        absent_since_ms_ = 0;
        error_count_ = 0;
        last_poll_ms_ = 0;
        setWaiting();
    }

    if (last_poll_ms_ != 0 && otk::since(now, last_poll_ms_) < ESC_POLL_MS) {
        link_->idle(now);
        return;
    }
    last_poll_ms_ = now | 1;

    uint8_t devinfo[4] = {};
    const EscIo io = link_->initEsc(devinfo);
    if (io == EscIo::NO_REPLY) {
        // Канал молчит: полётник вышел из passthrough (перезагрузка, выход по
        // таймауту) или прямой провод не возвращает эхо. Три раза подряд — заново.
        if (++no_reply_ >= 3) {
            const bool direct = link_ == &direct_;
            Serial.printf("[ESC] %s channel lost\n", link_->via());
            closeLink();
            open_failed_ms_ = millis() | 1;
            setPhase(PrecheckPhase::ESC_ERROR, direct ? "ESC line: no echo" : "FC left passthrough");
            return;
        }
        onAbsent(now);
        return;
    }
    no_reply_ = 0;
    if (io == EscIo::NACK) {
        onAbsent(now);
        return;
    }
    onPresent(devinfo, now);
}

void EscCheck::onAbsent(uint32_t now) {
    if (checked_) {
        // Перезапуск после DeviceReset — не пропажа: регулятор вернётся в загрузчик сам.
        if (otk::since(now, reset_ms_) < ESC_REBOOT_GRACE_MS) {
            absent_since_ms_ = 0;
            return;
        }
        if (absent_since_ms_ == 0) {
            absent_since_ms_ = now | 1;
        }
        if (otk::since(now, absent_since_ms_) >= ESC_GONE_MS) {
            Serial.println("[ESC] ESC gone: next one will be checked");
            checked_ = false;
            error_count_ = 0;
            absent_since_ms_ = 0;
        }
    }
    // Итог прежнего регулятора виден, пока не начнётся следующая проверка.
    if (view_->phase != PrecheckPhase::ESC_PASS && view_->phase != PrecheckPhase::ESC_FAIL &&
        view_->phase != PrecheckPhase::ESC_WAIT && !(view_->phase == PrecheckPhase::ESC_ERROR && checked_)) {
        setWaiting();
    }
}

void EscCheck::onPresent(const uint8_t devinfo[4], uint32_t now) {
    absent_since_ms_ = 0;

    bool read_pending;
    bool has_ref;
    {
        otk::Guard guard;
        read_pending = read_pending_;
        has_ref = store_->hasEscReference();
    }

    if (!esc::isAm32(devinfo)) {
        if (read_pending) {
            const String error = "на линии не AM32 (devinfo " + devinfoText(devinfo) + ")";
            finishRead(false, error.c_str());
        }
        if (!checked_) {
            Serial.printf("[ESC] not AM32: devinfo %s\n", devinfoText(devinfo).c_str());
            setPhase(PrecheckPhase::ESC_ERROR, "ESC is not AM32");
            checked_ = true;
            reset_ms_ = now;
        }
        return;
    }

    if (read_pending) {
        doRead(devinfo);
        // Снятый регулятор — образцовый: технолог работает с ним, и сверка не
        // должна переписать его эталоном, пока он на линии.
        checked_ = true;
        reset_ms_ = millis();
        return;
    }
    if (checked_) {
        return;
    }
    if (!has_ref) {
        setWaiting();
        return;
    }
    runCheck(devinfo);
}

EscIo EscCheck::readEeprom(const uint8_t devinfo[4], uint8_t *block, uint16_t &addr) {
    // Загрузчик AM32 ≥ v2 понимает магический адрес 0x0020 = начало EEPROM.
    addr = esc::kEepromMagicAddr;
    EscIo io = link_->read(addr, block, esc::kEepromSize);
    if (io == EscIo::NO_REPLY || (io == EscIo::OK && plausible(block))) {
        return io;
    }
    // Старый загрузчик: адрес по коду флеша. Не проверено на стенде.
    const uint16_t legacy = esc::legacyEepromAddr(devinfo[1]);
    if (legacy == 0) {
        return io;
    }
    uint8_t second[esc::kEepromSize];
    const EscIo io2 = link_->read(legacy, second, esc::kEepromSize);
    if (io2 == EscIo::OK && (plausible(second) || io != EscIo::OK)) {
        memcpy(block, second, esc::kEepromSize);
        addr = legacy;
        return EscIo::OK;
    }
    return io == EscIo::OK ? io : io2;
}

void EscCheck::checkError(const char *message) {
    error_count_++;
    Serial.printf("[ESC] error: %s (%u)\n", message, error_count_);
    setPhase(PrecheckPhase::ESC_ERROR, message);
    // Не вышло трижды — регулятор ждёт замены, а не мучается по кругу.
    if (error_count_ >= 3) {
        checked_ = true;
        reset_ms_ = millis();
    }
}

void EscCheck::runCheck(const uint8_t devinfo[4]) {
    setPhase(PrecheckPhase::ESC_CHECK, "read");

    uint8_t block[esc::kEepromSize];
    uint16_t addr = 0;
    if (readEeprom(devinfo, block, addr) != EscIo::OK) {
        checkError("ESC read failed");
        return;
    }

    // Снимок эталона: дальше обмен без блокировки, а эталон могут заменить.
    std::vector<RefEscField> fields;
    String ref_fw, ref_id, ref_hash, master_id, master_name;
    {
        otk::Guard guard;
        fields = store_->escFields();
        ref_fw = store_->escFirmware();
        ref_id = store_->refId();
        ref_hash = store_->refHash();
        master_id = store_->masterId();
        master_name = store_->masterName();
        strncpy(view_->esc_fw, versionText(block).c_str(), sizeof(view_->esc_fw) - 1);
        view_->esc_fw[sizeof(view_->esc_fw) - 1] = '\0';
    }

    // Версия ниже эталонной — расхождение. Прошивку тестер не меняет, и
    // настройки в неё не пишет: раскладка EEPROM у старых версий может быть иной.
    uint8_t ref_major = 0, ref_minor = 0;
    const bool old_fw = ref_fw.length() > 0 && esc::parseVersion(ref_fw.c_str(), ref_major, ref_minor) &&
                        (block[esc::kOffFwMajor] < ref_major ||
                         (block[esc::kOffFwMajor] == ref_major && block[esc::kOffFwMinor] < ref_minor));

    uint8_t target[esc::kEepromSize];
    memcpy(target, block, sizeof(target));
    size_t planned = 0;
    for (const RefEscField &f : fields) {
        if (block[f.offset] != f.value) {
            target[f.offset] = f.value;
            planned++;
        }
    }

    // Расхождения — один раз записать блок целиком (прочитанный с подменёнными
    // байтами) и перечитать: в отметку — то, что регулятор принял на самом деле.
    uint8_t after[esc::kEepromSize];
    memcpy(after, block, sizeof(after));
    if (planned > 0 && !old_fw) {
        if (!plausible(block)) {
            checkError("ESC EEPROM blank");
            return;
        }
        setPhase(PrecheckPhase::ESC_CHECK, "write");
        const EscIo wio = link_->write(addr, target, esc::kEepromSize);
        Serial.printf("[ESC] write %u fields at 0x%04X: %s\n", static_cast<unsigned>(planned), addr,
                      wio == EscIo::OK ? "ok" : wio == EscIo::NACK ? "NACK" : "no reply");
        // Перечитывается при любом исходе записи: что в регуляторе на самом деле.
        if (link_->read(addr, after, esc::kEepromSize) != EscIo::OK) {
            checkError("ESC re-read failed");
            return;
        }
    }

    const String fw = versionText(block);
    JsonDocument detail;
    JsonArray items = detail.to<JsonArray>();
    size_t differs = 0, fixed = 0, total = 0;
    auto add = [&](const char *name, const char *kind, const String &expected, const String &actual) {
        total++;
        if (items.size() >= kMaxDetail) {
            return;
        }
        JsonObject o = items.add<JsonObject>();
        o["name"] = name;
        o["kind"] = kind;
        o["expected"] = expected;
        o["actual"] = actual;
    };

    if (old_fw) {
        add("ESC.firmware", "differs", ref_fw, fw);
        differs++;
    }
    for (const RefEscField &f : fields) {
        char name[48];
        esc::fieldLabel(f.offset, name, sizeof(name));
        const uint8_t was = block[f.offset];
        const uint8_t now = after[f.offset];
        if (now == f.value) {
            if (was != f.value) {
                add(name, "fixed", String(f.value), String(was));
                fixed++;
            }
        } else {
            add(name, "differs", String(f.value), String(now));
            differs++;
        }
    }
    if (total > items.size()) {
        JsonObject o = items.add<JsonObject>();
        o["name"] = "@more";
        o["kind"] = "note";
        o["expected"] = nullptr;
        o["actual"] = String(total - (items.size() - 1));
    }
    String note = "AM32 " + fw + ", исправлено " + String(static_cast<unsigned>(fixed)) + ", via " + link_->via();
    if (link_ == pass_ && pass_->fcUid().length() == 0) {
        note += ", UID полётника не получен";
    }
    JsonObject o = items.add<JsonObject>();
    o["name"] = "@esc";
    o["kind"] = "note";
    o["expected"] = nullptr;
    o["actual"] = note;

    QueuedRecord rec;
    rec.id = otk::uuid4();
    rec.boardUid = boardUid();
    rec.referenceId = ref_id;
    rec.referenceHash = ref_hash;
    rec.firmware = "AM32 " + fw;
    rec.boardType = "ESC " + devinfoText(devinfo);
    rec.verdict = differs == 0 ? "pass" : "fail";
    rec.mode = "esc";
    rec.masterId = master_id;
    rec.masterName = master_name;
    serializeJson(detail, rec.detail);
    rec.bootId = 0;

    // Регулятор — из загрузчика в прошивку; повторно он проверится, только
    // пропав с линии (onAbsent).
    link_->resetEsc();
    reset_ms_ = millis();
    checked_ = true;
    error_count_ = 0;

    bool saved;
    {
        otk::Guard guard;
        rec.bootId = store_->bootId();
        rec.uptimeMs = millis();
        uint64_t unix_ms = 0;
        rec.unixMs = store_->nowUnixMs(unix_ms) ? unix_ms : 0;
        saved = store_->enqueue(rec);
        view_->fixed = static_cast<uint16_t>(fixed);
        view_->mismatches = static_cast<uint16_t>(differs);
    }
    setPhase(differs == 0 ? PrecheckPhase::ESC_PASS : PrecheckPhase::ESC_FAIL, saved ? "" : "record not saved");

    Serial.printf("[ESC] %s: %s AM32 %s via %s, fixed %u, differs %u, record %s\n", rec.verdict.c_str(),
                  rec.boardUid.c_str(), fw.c_str(), link_->via(), static_cast<unsigned>(fixed),
                  static_cast<unsigned>(differs), rec.id.c_str());
}

String EscCheck::boardUid() const {
    // Номер регулятора по 4-way не прочитать: отметка привязывается к стенду —
    // UID сервисного полётника или MAC тестера при прямом подключении.
    if (link_ == pass_ && pass_->fcUid().length() > 0) {
        return "ESC-" + pass_->fcUid();
    }
    String mac = otk::deviceMac();
    mac.replace(":", "");
    return "ESC-" + mac;
}

uint32_t EscCheck::requestRead() {
    if (!read_pending_) {
        read_pending_ = true;
        read_started_ms_ = millis();
    }
    return read_seq_ + 1;
}

void EscCheck::doRead(const uint8_t devinfo[4]) {
    setPhase(PrecheckPhase::ESC_CHECK, "read");
    uint8_t block[esc::kEepromSize];
    uint16_t addr = 0;
    const EscIo io = readEeprom(devinfo, block, addr);
    if (io != EscIo::OK) {
        finishRead(false, "EEPROM регулятора не прочитан");
        setWaiting();
        return;
    }
    char hex[2 * esc::kEepromSize + 1];
    esc::toHex(block, sizeof(block), hex);
    {
        otk::Guard guard;
        read_devinfo_ = devinfoText(devinfo);
        read_fw_ = versionText(block);
        read_eeprom_version_ = block[esc::kOffEepromVersion];
        read_hex_ = hex;
        read_via_ = link_->via();
        strncpy(view_->esc_fw, read_fw_.c_str(), sizeof(view_->esc_fw) - 1);
        view_->esc_fw[sizeof(view_->esc_fw) - 1] = '\0';
    }
    Serial.printf("[ESC] read for station: devinfo %s, AM32 %s, EEPROM at 0x%04X\n", read_devinfo_.c_str(),
                  read_fw_.c_str(), addr);
    finishRead(true, "");
    setWaiting();
}

void EscCheck::finishRead(bool ok, const char *error) {
    otk::Guard guard;
    if (!read_pending_) {
        return;
    }
    read_ok_ = ok;
    read_error_ = error ? error : "";
    read_pending_ = false;
    read_seq_++;
}

void EscCheck::failReadIfDue(uint32_t now) {
    bool due;
    {
        otk::Guard guard;
        due = read_pending_ && otk::since(now, read_started_ms_) >= ESC_READ_TIMEOUT_MS;
    }
    if (due) {
        finishRead(false, link_ == nullptr ? "канал до регулятора не открыт" : "регулятор не ответил");
    }
}

bool EscCheck::readResult(JsonDocument &resp, String &error) const {
    if (!read_ok_) {
        error = read_error_.length() ? read_error_ : String("регулятор не прочитан");
        return false;
    }
    resp["devinfo"] = read_devinfo_;
    resp["fw"] = read_fw_;
    resp["eepromVersion"] = read_eeprom_version_;
    resp["hex"] = read_hex_;
    resp["via"] = read_via_;
    return true;
}
