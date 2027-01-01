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

void copyText(char *dst, size_t cap, const char *src) {
    strncpy(dst, src, cap - 1);
    dst[cap - 1] = '\0';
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
    no_reply_ = 0;
    ok_count_ = 0;
    fail_count_ = 0;
    slot_note_ = String();
    slots_.reset(0, millis());
    channel_phase_ = PrecheckPhase::ESC_CONNECT;
    channel_message_ = String();
    publish();
}

void EscCheck::stop() {
    closeLink(millis());
    active_ = false;
    if (read_pending_) {
        finishRead(false, "режим ESC выключен во время чтения");
    }
}

void EscCheck::closeLink(uint32_t now) {
    if (link_ != nullptr) {
        link_->close();
        link_ = nullptr;
    }
    // Незавершённые слоты отметок не получают; с новым каналом — всё заново.
    slots_.reset(0, now);
}

void EscCheck::setChannelState(PrecheckPhase phase, const char *message) {
    channel_phase_ = phase;
    channel_message_ = message ? message : "";
    publish();
}

bool EscCheck::hasReference() const {
    otk::Guard guard;
    return store_->hasEscSettings();
}

void EscCheck::publish(const char *work) {
    const uint32_t now = millis();
    const bool has_ref = hasReference();

    PrecheckPhase phase;
    String message;
    if (link_ == nullptr) {
        phase = channel_phase_;
        message = channel_message_;
    } else if (!has_ref) {
        // Набора настроек AM32 нет — сверять не с чем (esc_read при этом работает).
        phase = PrecheckPhase::ESC_ERROR;
        message = "no ESC settings";
    } else {
        switch (slots_.summary()) {
            case esc::SlotsSummary::CHECKING: phase = PrecheckPhase::ESC_CHECK; break;
            case esc::SlotsSummary::FAIL:     phase = PrecheckPhase::ESC_FAIL; break;
            case esc::SlotsSummary::PASS:     phase = PrecheckPhase::ESC_PASS; break;
            case esc::SlotsSummary::WAIT:
            default:                          phase = PrecheckPhase::ESC_WAIT; break;
        }
        if (work != nullptr && work[0] != '\0') {
            message = work;
        } else if (slot_note_.length() > 0) {
            message = slot_note_;
        } else if (slots_.allEmptyFor(now, ESC_POWER_HINT_MS)) {
            // Регуляторы подключены, но не отвечают — чаще всего нет силового питания.
            message = "power?";
        }
    }

    char glyphs[esc::SlotTracker::kMaxSlots + 1];
    slots_.glyphs(glyphs);
    const char *via = link_ ? link_->via() : "";

    otk::Guard guard;
    // То же состояние не перерисовывается: обход идёт раз в секунду.
    if (view_->phase == phase && strcmp(view_->message, message.c_str()) == 0 &&
        strcmp(view_->esc_via, via) == 0 && strcmp(view_->esc_slots, glyphs) == 0 &&
        view_->esc_ok == ok_count_ && view_->esc_failed == fail_count_) {
        return;
    }
    view_->phase = phase;
    copyText(view_->message, sizeof(view_->message), message.c_str());
    copyText(view_->esc_via, sizeof(view_->esc_via), via);
    copyText(view_->esc_slots, sizeof(view_->esc_slots), glyphs);
    view_->esc_ok = ok_count_;
    view_->esc_failed = fail_count_;
    view_->rev++;
}

bool EscCheck::openLink(EscLink *want, uint32_t now) {
    if (open_failed_ms_ != 0 && otk::since(now, open_failed_ms_) < ESC_CONNECT_RETRY_MS) {
        return false;
    }
    channel_phase_ = PrecheckPhase::ESC_CONNECT;
    channel_message_ = String();
    // Пока идёт вход (до 6 с), OLED показывает канал, к которому подключаемся.
    {
        otk::Guard guard;
        view_->phase = PrecheckPhase::ESC_CONNECT;
        view_->message[0] = '\0';
        copyText(view_->esc_via, sizeof(view_->esc_via), want->via());
        view_->esc_slots[0] = '\0';
        view_->rev++;
    }
    String error;
    if (!want->open(error)) {
        Serial.printf("[ESC] %s: %s\n", want->via(), error.c_str());
        open_failed_ms_ = millis() | 1;
        setChannelState(PrecheckPhase::ESC_ERROR, error.c_str());
        return false;
    }
    link_ = want;
    open_failed_ms_ = 0;
    no_reply_ = 0;
    next_slot_ = 0;
    scan_started_ms_ = 0;
    slot_note_ = String();
    slots_.reset(link_->slots(), millis());
    Serial.printf("[ESC] %s: %u slot(s)\n", link_->via(), slots_.count());
    publish();
    return true;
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
        closeLink(now);
        open_failed_ms_ = 0;
        setChannelState(PrecheckPhase::ESC_CONNECT, "");
    }

    failReadIfDue(now);

    if (link_ == nullptr) {
        if (want == nullptr) {
            setChannelState(PrecheckPhase::ESC_CONNECT, us == UsbCdcState::UNSUPPORTED_DEVICE ? "USB: not a FC" : "");
            return;
        }
        if (!openLink(want, now)) {
            return;
        }
    }

    // Обход начинается не чаще ESC_POLL_MS; между обходами — keepalive.
    if (next_slot_ == 0) {
        if (scan_started_ms_ != 0 && otk::since(now, scan_started_ms_) < ESC_POLL_MS) {
            link_->idle(now);
            publish();   // подсказка «power?» появляется по времени
            return;
        }
        scan_started_ms_ = now | 1;
    }
    const uint8_t slot = next_slot_;
    next_slot_ = static_cast<uint8_t>((next_slot_ + 1) % slots_.count());
    scanSlot(slot, now);
    publish();
}

void EscCheck::scanSlot(uint8_t slot, uint32_t now) {
    uint8_t devinfo[4] = {};
    const EscIo io = link_->initEsc(slot, devinfo);
    if (io == EscIo::NO_REPLY) {
        // Канал молчит: полётник вышел из passthrough (перезагрузка, выход по
        // таймауту) или прямой провод не возвращает эхо. Три раза подряд — заново.
        if (++no_reply_ >= ESC_IO_TRIES) {
            const bool direct = link_ == &direct_;
            Serial.printf("[ESC] %s channel lost\n", link_->via());
            closeLink(now);
            open_failed_ms_ = millis() | 1;
            setChannelState(PrecheckPhase::ESC_ERROR, direct ? "ESC line: no echo" : "FC left passthrough");
            return;
        }
        slots_.onScan(slot, false, now);
        return;
    }
    no_reply_ = 0;
    if (io == EscIo::NACK) {
        // Слот не ответил: регулятора нет, он без питания или не в загрузчике.
        slots_.onScan(slot, false, now);
        return;
    }
    const bool fresh = slots_.onScan(slot, true, now);

    bool read_pending;
    {
        otk::Guard guard;
        read_pending = read_pending_;
    }
    if (read_pending) {
        if (!esc::isAm32(devinfo)) {
            Serial.printf("[ESC] slot %u: not AM32 for esc_read (devinfo %s)\n", slot + 1,
                          devinfoText(devinfo).c_str());
            return;   // другой слот может оказаться AM32; срок — failReadIfDue
        }
        doRead(slot, devinfo);
        // Снятый регулятор — образцовый: технолог работает с ним, и сверка не
        // должна переписать его набором сети, пока он на линии.
        if (fresh) {
            slots_.finish(slot, esc::SlotState::SAMPLE, millis());
        }
        return;
    }
    if (!fresh) {
        return;
    }
    if (!hasReference()) {
        slots_.markWaiting(slot);
        return;
    }
    if (!esc::isAm32(devinfo)) {
        recordNotAm32(slot, devinfo, ("devinfo " + devinfoText(devinfo)).c_str());
        return;
    }
    runCheck(slot, devinfo);
}

EscIo EscCheck::readTries(uint16_t addr, uint8_t *block) {
    EscIo io = EscIo::NO_REPLY;
    for (uint8_t i = 0; i < ESC_IO_TRIES && io == EscIo::NO_REPLY; ++i) {
        io = link_->read(addr, block, esc::kEepromSize);
    }
    return io;
}

EscIo EscCheck::writeTries(uint16_t addr, const uint8_t *block) {
    // Повтор записи того же блока безвреден: загрузчик стирает страницу заново.
    EscIo io = EscIo::NO_REPLY;
    for (uint8_t i = 0; i < ESC_IO_TRIES && io == EscIo::NO_REPLY; ++i) {
        io = link_->write(addr, block, esc::kEepromSize);
    }
    return io;
}

EscIo EscCheck::readEeprom(const uint8_t devinfo[4], uint8_t *block, uint16_t &addr) {
    // Загрузчик AM32 ≥ v2 понимает магический адрес 0x0020 = начало EEPROM.
    addr = esc::kEepromMagicAddr;
    EscIo io = readTries(addr, block);
    if (io == EscIo::NO_REPLY || (io == EscIo::OK && plausible(block))) {
        return io;
    }
    // Старый загрузчик: адрес по коду флеша. Не проверено на стенде.
    const uint16_t legacy = esc::legacyEepromAddr(devinfo[1]);
    if (legacy == 0) {
        return io;
    }
    uint8_t second[esc::kEepromSize];
    const EscIo io2 = readTries(legacy, second);
    if (io2 == EscIo::OK && (plausible(second) || io != EscIo::OK)) {
        memcpy(block, second, esc::kEepromSize);
        addr = legacy;
        return EscIo::OK;
    }
    return io == EscIo::OK ? io : io2;
}

void EscCheck::slotError(uint8_t slot, const char *what) {
    // Ошибка обмена посреди слота: отметки нет, слот пуст и проверится при
    // следующем обходе (если регулятор всё ещё отвечает).
    char note[24];
    snprintf(note, sizeof(note), "%u: %s", slot + 1, what);
    slot_note_ = note;
    slots_.abort(slot);
    Serial.printf("[ESC] slot %u: %s\n", slot + 1, what);
}

void EscCheck::runCheck(uint8_t slot, const uint8_t devinfo[4]) {
    char work[16];
    slots_.begin(slot);
    snprintf(work, sizeof(work), "%u read", slot + 1);
    publish(work);

    uint8_t block[esc::kEepromSize];
    uint16_t addr = 0;
    if (readEeprom(devinfo, block, addr) != EscIo::OK) {
        slotError(slot, "read failed");
        return;
    }
    // Ответ есть, но это не EEPROM AM32 (стёртая страница, чужой загрузчик).
    if (!plausible(block)) {
        recordNotAm32(slot, devinfo, ("EEPROM v" + String(block[esc::kOffEepromVersion]) + " fw " +
                                      versionText(block)).c_str());
        return;
    }

    // Снимок набора: дальше обмен без блокировки, а набор могут заменить.
    std::vector<RefEscField> fields;
    String ref_fw, ref_id, ref_hash;
    {
        otk::Guard guard;
        fields = store_->escFields();
        ref_fw = store_->escFirmware();
        ref_id = store_->escId();
        ref_hash = store_->escHash();
        copyText(view_->esc_fw, sizeof(view_->esc_fw), versionText(block).c_str());
    }

    // Версия ниже заданной в наборе — расхождение: прошивку тестер не меняет. Настройки
    // при этом всё равно сверяются и исправляются (решение 2026-12-18), итог — не годен.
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
    // Повторная запись в этот слот — только после переподключения регулятора.
    uint8_t after[esc::kEepromSize];
    memcpy(after, block, sizeof(after));
    if (planned > 0) {
        snprintf(work, sizeof(work), "%u write", slot + 1);
        publish(work);
        const EscIo wio = writeTries(addr, target);
        Serial.printf("[ESC] slot %u: write %u fields at 0x%04X: %s\n", slot + 1, static_cast<unsigned>(planned),
                      addr, wio == EscIo::OK ? "ok" : wio == EscIo::NACK ? "NACK" : "no reply");
        // Перечитывается при любом исходе записи: что в регуляторе на самом деле.
        if (readTries(addr, after) != EscIo::OK) {
            slotError(slot, "re-read failed");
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

    // Регулятор — из загрузчика в прошивку; повторно он проверится, только
    // пропав из слота (SlotTracker).
    link_->resetEsc(slot);
    saveRecord(slot, devinfo, fw, ref_id, ref_hash, detail, fixed, differs);
}

void EscCheck::recordNotAm32(uint8_t slot, const uint8_t devinfo[4], const char *why) {
    // Не AM32 (BLHeli_S/32, другой загрузчик): отметка «не годен», запись не
    // делается, DeviceReset не шлётся — чужая прошивка могла бы не вернуться в
    // загрузчик, и слот проверялся бы по кругу.
    Serial.printf("[ESC] slot %u: not AM32 (%s)\n", slot + 1, why);
    JsonDocument detail;
    JsonArray items = detail.to<JsonArray>();
    JsonObject o = items.add<JsonObject>();
    o["name"] = "ESC.type";
    o["kind"] = "differs";
    o["expected"] = "AM32";
    o["actual"] = why;
    String ref_id, ref_hash;
    {
        otk::Guard guard;
        ref_id = store_->escId();
        ref_hash = store_->escHash();
    }
    slots_.begin(slot);
    saveRecord(slot, devinfo, String(), ref_id, ref_hash, detail, 0, 1);
}

bool EscCheck::saveRecord(uint8_t slot, const uint8_t devinfo[4], const String &fw, const String &ref_id,
                          const String &ref_hash, JsonDocument &detail, size_t fixed, size_t differs) {
    String note = "слот " + String(slot + 1) + ", via " + link_->via() + ", " +
                  (fw.length() ? "AM32 " + fw : String("не AM32")) + ", исправлено " +
                  String(static_cast<unsigned>(fixed));
    if (link_ == pass_ && pass_->fcUid().length() == 0) {
        note += ", UID полётника не получен";
    }
    JsonObject o = detail.as<JsonArray>().add<JsonObject>();
    o["name"] = "@esc";
    o["kind"] = "note";
    o["expected"] = nullptr;
    o["actual"] = note;

    QueuedRecord rec;
    rec.id = otk::uuid4();
    rec.boardUid = boardUid();
    rec.firmware = fw.length() ? "AM32 " + fw : String();
    rec.boardType = "ESC " + devinfoText(devinfo);
    rec.referenceId = ref_id;
    rec.referenceHash = ref_hash;
    rec.verdict = differs == 0 ? "pass" : "fail";
    rec.mode = "esc";
    serializeJson(detail, rec.detail);

    const bool pass = differs == 0;
    slots_.finish(slot, pass ? esc::SlotState::PASS : esc::SlotState::FAIL, millis());
    if (pass) {
        ok_count_++;
    } else {
        fail_count_++;
    }

    bool saved;
    {
        otk::Guard guard;
        rec.masterId = store_->masterId();
        rec.masterName = store_->masterName();
        rec.bootId = store_->bootId();
        rec.uptimeMs = millis();
        uint64_t unix_ms = 0;
        rec.unixMs = store_->nowUnixMs(unix_ms) ? unix_ms : 0;
        saved = store_->enqueue(rec);
        view_->fixed = static_cast<uint16_t>(fixed);
        view_->mismatches = static_cast<uint16_t>(differs);
    }
    slot_note_ = saved ? String() : String("record not saved");

    Serial.printf("[ESC] slot %u %s: %s %s via %s, fixed %u, differs %u, record %s\n", slot + 1,
                  rec.verdict.c_str(), rec.boardUid.c_str(), rec.firmware.c_str(), link_->via(),
                  static_cast<unsigned>(fixed), static_cast<unsigned>(differs), rec.id.c_str());
    return saved;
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

void EscCheck::doRead(uint8_t slot, const uint8_t devinfo[4]) {
    char work[16];
    snprintf(work, sizeof(work), "%u read", slot + 1);
    publish(work);
    uint8_t block[esc::kEepromSize];
    uint16_t addr = 0;
    const EscIo io = readEeprom(devinfo, block, addr);
    if (io != EscIo::OK) {
        finishRead(false, "EEPROM регулятора не прочитан");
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
        read_slot_ = slot;
        copyText(view_->esc_fw, sizeof(view_->esc_fw), read_fw_.c_str());
    }
    Serial.printf("[ESC] read for station: slot %u, devinfo %s, AM32 %s, EEPROM at 0x%04X\n", slot + 1,
                  read_devinfo_.c_str(), read_fw_.c_str(), addr);
    finishRead(true, "");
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
        finishRead(false, link_ == nullptr ? "канал до регулятора не открыт" : "регулятор AM32 не ответил");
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
    resp["slot"] = read_slot_ + 1;
    return true;
}
