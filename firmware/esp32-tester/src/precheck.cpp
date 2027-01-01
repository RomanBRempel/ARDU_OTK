#include "precheck.h"

#include <ArduinoJson.h>
#include <algorithm>
#include <math.h>
#include <string.h>

#include "config.h"
#include "esc_check.h"
#include "otk_util.h"

namespace {
constexpr size_t kMaxDetail = 30;               // TesterReference.MaxDetail
constexpr float kRelativeEpsilon = 1e-6f;       // ReferenceParamFile.DefaultRelativeEpsilon
constexpr float kAbsoluteFloor = 1e-9f;         // ReferenceParamFile.DefaultAbsoluteFloor
constexpr uint8_t kMissingPerRound = 20;

String formatValue(float v) {
    char text[24];
    snprintf(text, sizeof(text), "%.9g", static_cast<double>(v));
    return String(text);
}

const char *productName(uint8_t type) {
    // 🔴 Таблица — копия SerialVehicleLink.HandleAutopilotVersion: строка прошивки
    // сверяется с эталоном посимвольно.
    switch (type) {
        case 1: case 19: case 20: case 21: case 22: case 23: case 24: case 25: case 28:
            return "ArduPlane";
        case 2: case 3: case 4: case 13: case 14: case 15: case 29:
            return "ArduCopter";
        case 10: case 11:
            return "ArduRover";
        case 12:
            return "ArduSub";
        default:
            return "ArduPilot";
    }
}
} // namespace

void Precheck::begin(OtkStore &store, ArduPilotChecker &checker, UsbCdcHost &usb, EscCheck &esc) {
    store_ = &store;
    checker_ = &checker;
    usb_ = &usb;
    esc_ = &esc;
    esc.begin(store, usb, view_);
    // Начальный режим из NVS: вход в ESC — как смена режима (latchMode).
    active_mode_ = "fc";
    checker.setMessageSink(&Precheck::onMessageThunk, this);
    reset();
    latchMode(true);
}

void Precheck::latchMode(bool force) {
    if (!force && active_mode_ == store_->mode()) {
        return;
    }
    if (active_mode_ != store_->mode()) {
        Serial.printf("[PRECHECK] mode %s -> %s\n", active_mode_.c_str(), store_->mode().c_str());
    }
    const bool was_esc = modeIs("esc");
    active_mode_ = store_->mode();
    reset();
    const bool esc = modeIs("esc");
    if (was_esc != esc) {
        // USB делят полётник и регулятор. В режиме ESC разбор MAVLink съедал
        // бы ответы MSP/4-way, а HEARTBEAT тестера закрыл бы ArduPilot вход в
        // passthrough. Проверка полётника начинается заново: с выхода из ESC
        // подключённое устройство — новое для неё.
        if (was_esc) {
            esc_->stop();
        }
        checker_->begin();
        session_ = checker_->sessionId();
    }
    if (esc) {
        esc_->start();
    }
}

bool Precheck::wantsService(const FcCheckResult &res) const {
    return modeIs("gps") || store_->isServiceUid(res.board_uid);
}

void Precheck::reset() {
    view_ = PrecheckView{};
    strncpy(view_.mode, store_->mode().c_str(), sizeof(view_.mode) - 1);
    board_.clear();
    board_.shrink_to_fit();
    received_at_last_round_ = 0;
    idle_rounds_ = 0;
    list_requests_ = 0;
    fixes_.clear();
    fix_round_ = false;
    fix_next_ = 0;
    fixing_ = false;
    svc_ = ServiceState{};
}

void Precheck::fail(const char *message) {
    view_.phase = PrecheckPhase::ERROR;
    error_ms_ = millis();
    strncpy(view_.message, message, sizeof(view_.message) - 1);
    view_.message[sizeof(view_.message) - 1] = '\0';
    board_.clear();
    board_.shrink_to_fit();
    Serial.printf("[PRECHECK] error: %s\n", message);
}

// Сверка прервана, потому что полётник перестал быть «ArduPilot на связи»:
// в отметке и на станции — настоящая причина, а не всегда «обрыв связи».
void Precheck::failOnStatus(CheckStatus status) {
    switch (status) {
        case CheckStatus::ERR_LINK_LOST:     fail("FC link lost"); break;
        case CheckStatus::ERR_NOT_ARDUPILOT: fail("FC is not ArduPilot"); break;
        case CheckStatus::WAIT_USB:          fail("FC unplugged"); break;
        default:                             fail(ArduPilotChecker::statusName(status)); break;
    }
}

void Precheck::update() {
    const FcCheckResult &res = checker_->result();
    const uint32_t now = millis();

    // Режим, заданный сейчас, — для OLED; проверка идёт в active_mode_.
    strncpy(view_.mode, store_->mode().c_str(), sizeof(view_.mode) - 1);
    view_.mode[sizeof(view_.mode) - 1] = '\0';

    // Режим ESC: работу ведёт EscCheck::step (main.cpp, вне блокировки). Его
    // проверка регулятора идёт одним шагом, и между шагами режим меняется сразу.
    if (modeIs("esc")) {
        latchMode(false);
        if (modeIs("esc")) {
            return;
        }
    }

    // Новое подключение — новая плата: прежний вердикт к ней не относится,
    // и режим берётся заново.
    if (checker_->sessionId() != session_) {
        session_ = checker_->sessionId();
        reset();
        retries_ = 0;
        latchMode(true);
    } else if (view_.phase == PrecheckPhase::NO_REFERENCE ||
               (view_.phase == PrecheckPhase::IDLE && res.status != CheckStatus::ARDUPILOT_OK) ||
               view_.phase == PrecheckPhase::PASS || view_.phase == PrecheckPhase::FAIL ||
               view_.phase == PrecheckPhase::SERVICE_PASS || view_.phase == PrecheckPhase::SERVICE_FAIL ||
               (view_.phase == PrecheckPhase::ERROR && retries_ >= kRetries)) {
        // Проверки нет (не начнётся без эталона или уже закончилась) — новый
        // режим действует сразу, без переподключения: станция переводит тестер
        // в ESC, чтобы снять регулятор, и ждёт этого сразу после команды mode.
        latchMode(false);
    }

    if (modeIs("esc")) {
        return;
    }

    // Ошибка сверки — не приговор до переподключения борта: когда полётник
    // на связи, сверка начинается заново через kRetryDelayMs, не больше
    // kRetries раз за подключение. Причина последней ошибки остаётся в журнале.
    if (view_.phase == PrecheckPhase::ERROR && res.status == CheckStatus::ARDUPILOT_OK &&
        retries_ < kRetries && otk::since(now, error_ms_) >= kRetryDelayMs) {
        retries_++;
        Serial.printf("[PRECHECK] retrying after \"%s\" (%u/%u)\n", view_.message, retries_, kRetries);
        reset();
    }

    switch (view_.phase) {
        case PrecheckPhase::IDLE:
            if (res.status == CheckStatus::ARDUPILOT_OK) {
                // Без эталона сверять не с чем, но сервисному борту эталон не
                // нужен: в режиме GPS или при непустом списке сервисных сначала узнаём UID.
                if (!store_->hasReference() && store_->serviceCount() == 0 && !modeIs("gps")) {
                    view_.phase = PrecheckPhase::NO_REFERENCE;
                    return;
                }
                view_.phase = PrecheckPhase::WAIT_VERSION;
                phase_started_ms_ = now;
            }
            return;

        case PrecheckPhase::NO_REFERENCE:
            // Эталон или список сервисных пришли, пока борт подключён: проверка
            // начинается без переподключения.
            if (res.status == CheckStatus::ARDUPILOT_OK &&
                (store_->hasReference() ||
                 (res.has_version ? store_->isServiceUid(res.board_uid) : store_->serviceCount() > 0))) {
                view_.phase = PrecheckPhase::IDLE;
            }
            return;

        case PrecheckPhase::SERVICE:
            updateService(now);
            return;

        case PrecheckPhase::WAIT_VERSION:
            if (res.status != CheckStatus::ARDUPILOT_OK) {
                failOnStatus(res.status);
                return;
            }
            if (res.has_version) {
                if (res.board_uid[0] == '\0') {
                    fail("FC sent no UID");
                    return;
                }
                if (wantsService(res)) {
                    startService(now);
                    return;
                }
                if (!store_->hasReference()) {
                    view_.phase = PrecheckPhase::NO_REFERENCE;
                    return;
                }
                view_.phase = PrecheckPhase::READING;
                phase_started_ms_ = now;
                last_rx_ms_ = now;
                requestList();
            } else if (otk::since(now, phase_started_ms_) >= PRECHECK_VERSION_WAIT_MS) {
                fail("no AUTOPILOT_VERSION");
            }
            return;

        case PrecheckPhase::READING:
            if (res.status != CheckStatus::ARDUPILOT_OK) {
                failOnStatus(res.status);
                return;
            }
            if (fixing_) {
                if (!writeNextFix(now)) {
                    return;
                }
                fixing_ = false;
                phase_started_ms_ = now;
                last_rx_ms_ = now;
                requestList();
                return;
            }
            if (otk::since(now, phase_started_ms_) >= PRECHECK_READ_TIMEOUT_MS) {
                fail("params incomplete");
                return;
            }
            if (view_.total > 0 && view_.received >= view_.total) {
                evaluate();
                return;
            }
            if (otk::since(now, last_rx_ms_) >= PRECHECK_PARAM_STALL_MS) {
                last_rx_ms_ = now;
                if (view_.total == 0) {
                    if (list_requests_ >= 3) {
                        fail("FC sends no params");
                    } else {
                        requestList();
                    }
                    return;
                }

                idle_rounds_ = view_.received == received_at_last_round_ ? idle_rounds_ + 1 : 0;
                received_at_last_round_ = view_.received;
                if (idle_rounds_ >= PRECHECK_MAX_IDLE_ROUNDS) {
                    fail("params incomplete");
                    return;
                }
                requestMissing();
            }
            return;

        default:
            return;
    }
}

void Precheck::onMessageThunk(const mavlink_message_t &msg, void *ctx) {
    static_cast<Precheck *>(ctx)->onMessage(msg);
}

void Precheck::onMessage(const mavlink_message_t &msg) {
    if (view_.phase == PrecheckPhase::SERVICE) {
        onServiceMessage(msg);
        return;
    }
    if (view_.phase != PrecheckPhase::READING || msg.msgid != MAVLINK_MSG_ID_PARAM_VALUE) {
        return;
    }

    mavlink_param_value_t pv;
    mavlink_msg_param_value_decode(&msg, &pv);

    if (view_.total == 0) {
        if (pv.param_count == 0 || pv.param_count > PRECHECK_MAX_PARAMS) {
            fail("too many params");
            return;
        }
        view_.total = pv.param_count;
        board_.assign(view_.total, BoardParam{});
    }

    if (pv.param_index >= board_.size() || board_[pv.param_index].got) {
        return;
    }

    BoardParam &p = board_[pv.param_index];
    memcpy(p.name, pv.param_id, 16);
    p.name[16] = '\0';
    p.value = pv.param_value;
    p.type = pv.param_type;
    p.got = true;
    view_.received++;
    last_rx_ms_ = millis();
}

void Precheck::requestList() {
    const FcCheckResult &res = checker_->result();
    mavlink_message_t msg;
    mavlink_msg_param_request_list_pack(TESTER_MAVLINK_SYSID, TESTER_MAVLINK_COMPID, &msg,
                                        res.sysid, res.compid);
    checker_->send(*usb_, msg);
    list_requests_++;
    Serial.printf("[PRECHECK] PARAM_REQUEST_LIST (#%u)\n", list_requests_);
}

// Одно исправление за вызов, не чаще kFixIntervalMs: борт пишет каждый
// параметр во флеш. Пауза — между тактами задачи, а не delay() под
// блокировкой: разбор MAVLink всё это время идёт. true — всё отправлено.
bool Precheck::writeNextFix(uint32_t now) {
    if (fix_next_ >= fixes_.size()) {
        return true;
    }
    if (fix_next_ > 0 && otk::since(now, last_fix_ms_) < kFixIntervalMs) {
        return false;
    }

    const FcCheckResult &res = checker_->result();
    const Fix &fix = fixes_[fix_next_];
    mavlink_message_t msg;
    mavlink_msg_param_set_pack(TESTER_MAVLINK_SYSID, TESTER_MAVLINK_COMPID, &msg, res.sysid, res.compid,
                               fix.name, fix.value, fix.type);
    checker_->send(*usb_, msg);
    last_fix_ms_ = now;
    fix_next_++;

    if (fix_next_ < fixes_.size()) {
        return false;
    }
    Serial.printf("[PRECHECK] wrote %u reference values to the board, re-reading\n",
                  static_cast<unsigned>(fixes_.size()));
    return true;
}

void Precheck::requestMissing() {
    const FcCheckResult &res = checker_->result();
    uint8_t sent = 0;
    for (uint16_t i = 0; i < board_.size() && sent < kMissingPerRound; ++i) {
        if (board_[i].got) {
            continue;
        }
        mavlink_message_t msg;
        char empty[16] = {};
        mavlink_msg_param_request_read_pack(TESTER_MAVLINK_SYSID, TESTER_MAVLINK_COMPID, &msg,
                                            res.sysid, res.compid, empty, static_cast<int16_t>(i));
        checker_->send(*usb_, msg);
        sent++;
    }
    Serial.printf("[PRECHECK] %u/%u received, re-requested %u\n", view_.received, view_.total, sent);
}

String Precheck::firmwareString(const FcCheckResult &res) {
    if (res.flight_sw_version == 0) {
        return String();
    }

    String text = productName(res.mav_type);
    text += " V";
    text += String((res.flight_sw_version >> 24) & 0xFF);
    text += ".";
    text += String((res.flight_sw_version >> 16) & 0xFF);
    text += ".";
    text += String((res.flight_sw_version >> 8) & 0xFF);

    // Хеш — байты до первого нуля, с обрезкой пробелов по краям (string.Trim на станции).
    String hash = String(res.fw_custom_raw);
    hash.trim();
    if (hash.length() > 0) {
        text += " (";
        text += hash;
        text += ")";
    }
    return text;
}

bool Precheck::globMatch(const char *pattern, const char *name) {
    auto upper = [](char c) { return (c >= 'a' && c <= 'z') ? static_cast<char>(c - 32) : c; };

    const char *p = pattern;
    const char *n = name;
    const char *star = nullptr;
    const char *mark = nullptr;

    while (*n) {
        if (*p && (*p == '?' || upper(*p) == upper(*n))) {
            p++;
            n++;
        } else if (*p == '*') {
            star = p++;
            mark = n;
        } else if (star) {
            p = star + 1;
            n = ++mark;
        } else {
            return false;
        }
    }

    while (*p == '*') {
        p++;
    }
    return *p == '\0';
}

bool Precheck::valuesEqual(float reference, float actual, uint8_t type) {
    if (reference == 0.0f) reference = 0.0f; // -0 → 0
    if (actual == 0.0f) actual = 0.0f;

    // Целые знаковые типы — точно, после округления к ближайшему чётному
    // (MathF.Round на станции). Беззнаковые станция сравнивает как вещественные.
    if (type == MAV_PARAM_TYPE_INT8 || type == MAV_PARAM_TYPE_INT16 || type == MAV_PARAM_TYPE_INT32) {
        if (isnan(reference) || isnan(actual) || isinf(reference) || isinf(actual)) {
            return false;
        }
        return static_cast<int>(nearbyintf(reference)) == static_cast<int>(nearbyintf(actual));
    }

    if (reference == actual) {
        return true;
    }
    if (isnan(reference) || isnan(actual) || isinf(reference) || isinf(actual)) {
        return false;
    }

    float tolerance = fmaxf(kRelativeEpsilon * fmaxf(fabsf(reference), fabsf(actual)), kAbsoluteFloor);
    return fabsf(reference - actual) <= tolerance;
}

bool Precheck::isControlled(const char *name) const {
    for (const RefRule &rule : store_->rules()) {
        if (globMatch(rule.pattern, name)) {
            return rule.controlled;
        }
    }
    return true;
}

void Precheck::evaluate() {
    const FcCheckResult &res = checker_->result();
    const std::vector<RefParam> &ref = store_->params();

    // Индекс борта по имени, побайтовый порядок — как OrderBy(Ordinal) на станции.
    std::vector<const BoardParam *> sorted;
    sorted.reserve(board_.size());
    for (const BoardParam &p : board_) {
        sorted.push_back(&p);
    }
    std::sort(sorted.begin(), sorted.end(),
              [](const BoardParam *a, const BoardParam *b) { return strcmp(a->name, b->name) < 0; });

    auto findBoard = [&](const char *name) -> const BoardParam * {
        auto it = std::lower_bound(sorted.begin(), sorted.end(), name,
                                   [](const BoardParam *p, const char *n) { return strcmp(p->name, n) < 0; });
        return (it != sorted.end() && strcmp((*it)->name, name) == 0) ? *it : nullptr;
    };
    auto inReference = [&](const char *name) {
        auto it = std::lower_bound(ref.begin(), ref.end(), name,
                                   [](const RefParam &p, const char *n) { return strcmp(p.name, n) < 0; });
        return it != ref.end() && strcmp(it->name, name) == 0;
    };

    JsonDocument detail;
    JsonArray items = detail.to<JsonArray>();
    size_t total = 0;

    auto add = [&](const char *name, const char *kind, const String *expected, const String *actual) {
        total++;
        if (items.size() >= kMaxDetail) {
            return;
        }
        JsonObject o = items.add<JsonObject>();
        o["name"] = name;
        o["kind"] = kind;
        if (expected) o["expected"] = *expected; else o["expected"] = nullptr;
        if (actual) o["actual"] = *actual; else o["actual"] = nullptr;
    };

    // 1. Прошивка.
    const String firmware = firmwareString(res);
    if (store_->refFirmware().length() > 0 && firmware != store_->refFirmware()) {
        const String &expected = store_->refFirmware();
        add("@firmware", "firmware", &expected, firmware.length() ? &firmware : nullptr);
    }

    // 2. Параметры эталона.
    for (const RefParam &p : ref) {
        const String expected = formatValue(p.value);
        const BoardParam *b = findBoard(p.name);
        if (b == nullptr) {
            add(p.name, "missing", &expected, nullptr);
        } else if (!valuesEqual(p.value, b->value, b->type)) {
            const String actual = formatValue(b->value);
            add(p.name, "differs", &expected, &actual);
            if (!fix_round_) {
                Fix fix{};
                strncpy(fix.name, p.name, 16);
                fix.value = p.value;
                fix.old = b->value;
                fix.type = b->type;
                fixes_.push_back(fix);
            }
        }
    }

    // 3. Имена борта вне эталона, которые правила объявляют контролируемыми.
    for (const BoardParam *b : sorted) {
        if (!inReference(b->name) && isControlled(b->name)) {
            const String actual = formatValue(b->value);
            add(b->name, "extra", nullptr, &actual);
        }
    }

    // Есть что исправить — пишем эталон в борт и читаем таблицу заново; отметка
    // будет по итогу второй сверки. На взведённом борту параметры не трогаем.
    if (!fix_round_ && !fixes_.empty()) {
        fix_round_ = true;
        if (!res.armed) {
            // Запись и перечитывание — в фазе READING (update): исправления
            // уходят по одному за такт, затем таблица запрашивается заново.
            board_.clear();
            board_.shrink_to_fit();
            view_ = PrecheckView{};
            view_.phase = PrecheckPhase::READING;
            view_.fixed = static_cast<uint16_t>(fixes_.size());
            received_at_last_round_ = 0;
            idle_rounds_ = 0;
            list_requests_ = 0;
            fix_next_ = 0;
            fixing_ = true;
            return;
        }
        fixes_.clear();
    }

    if (total > items.size()) {
        JsonObject o = items.add<JsonObject>();
        o["name"] = "@more";
        o["kind"] = "note";
        o["expected"] = nullptr;
        o["actual"] = String(total - (items.size() - 1));
    }

    // Что тестер исправил — в отметку, после расхождений и «@more» (счёт «@more»
    // идёт только по расхождениям): станция показывает, с чем борт пришёл.
    for (const Fix &fix : fixes_) {
        if (items.size() >= 2 * kMaxDetail) {
            break;
        }
        JsonObject o = items.add<JsonObject>();
        o["name"] = fix.name;
        o["kind"] = "fixed";
        o["expected"] = formatValue(fix.value);
        o["actual"] = formatValue(fix.old);
    }


    QueuedRecord rec;
    rec.id = otk::uuid4();
    rec.boardUid = res.board_uid;
    rec.referenceId = store_->refId();
    rec.referenceHash = store_->refHash();
    rec.firmware = firmware;
    char board_type[12];
    snprintf(board_type, sizeof(board_type), "0x%08lX", static_cast<unsigned long>(res.board_version));
    rec.boardType = board_type;
    rec.verdict = total == 0 ? "pass" : "fail";
    rec.masterId = store_->masterId();
    rec.masterName = store_->masterName();
    serializeJson(detail, rec.detail);
    rec.bootId = store_->bootId();
    rec.uptimeMs = millis();
    uint64_t unix_ms = 0;
    rec.unixMs = store_->nowUnixMs(unix_ms) ? unix_ms : 0;

    view_.mismatches = static_cast<uint16_t>(total > 0xFFFF ? 0xFFFF : total);
    view_.fixed = static_cast<uint16_t>(fixes_.size());
    view_.phase = total == 0 ? PrecheckPhase::PASS : PrecheckPhase::FAIL;
    board_.clear();
    board_.shrink_to_fit();

    if (!store_->enqueue(rec)) {
        strncpy(view_.message, "record not saved", sizeof(view_.message) - 1);
    }

    Serial.printf("[PRECHECK] %s: UID %s, mismatches %u, record %s\n",
                  rec.verdict.c_str(), rec.boardUid.c_str(), static_cast<unsigned>(total), rec.id.c_str());
}

// --- Сервисная проверка ----------------------------------------------------
//
// Борт из списка сервисных станции: параметры не читаются и не пишутся,
// эталон не нужен. Проверяется, что к полётнику подключены GPS и компас и от
// них идут данные (docs/esp32-tester-protocol.md, «Сервисная проверка»):
//   GPS    — пришёл GPS_RAW_INT с fix_type >= 1 (приёмник отвечает; фикс в
//            помещении не нужен) и в SYS_STATUS датчик GPS есть и исправен;
//   компас — в SYS_STATUS магнитометр есть и исправен, а поле магнитометра
//            (RAW_IMU / SCALED_IMU*) не нулевое и меняется за окно.

void Precheck::startService(uint32_t now) {
    view_.phase = PrecheckPhase::SERVICE;
    phase_started_ms_ = now;
    svc_ = ServiceState{};
    requestServiceStreams();
    svc_.last_request_ms = now;
    Serial.printf("[PRECHECK] service board %s: checking GPS and compass\n", checker_->result().board_uid);
}

void Precheck::requestServiceStreams() {
    const FcCheckResult &res = checker_->result();
    const uint16_t wanted[] = {MAVLINK_MSG_ID_SYS_STATUS, MAVLINK_MSG_ID_GPS_RAW_INT, MAVLINK_MSG_ID_RAW_IMU};
    for (uint16_t id : wanted) {
        if ((id == MAVLINK_MSG_ID_SYS_STATUS && svc_.sys_status) ||
            (id == MAVLINK_MSG_ID_GPS_RAW_INT && svc_.gps_msg) ||
            (id == MAVLINK_MSG_ID_RAW_IMU && svc_.mag_msg)) {
            continue;
        }
        mavlink_message_t msg;
        mavlink_msg_command_long_pack(TESTER_MAVLINK_SYSID, TESTER_MAVLINK_COMPID, &msg, res.sysid, res.compid,
                                      MAV_CMD_SET_MESSAGE_INTERVAL, 0, static_cast<float>(id),
                                      static_cast<float>(SERVICE_STREAM_INTERVAL_US), 0, 0, 0, 0, 0);
        checker_->send(*usb_, msg);
    }
}

void Precheck::onServiceMessage(const mavlink_message_t &msg) {
    switch (msg.msgid) {
        case MAVLINK_MSG_ID_SYS_STATUS: {
            mavlink_sys_status_t st;
            mavlink_msg_sys_status_decode(&msg, &st);
            svc_.sys_status = true;
            svc_.present = st.onboard_control_sensors_present;
            svc_.health = st.onboard_control_sensors_health;
            break;
        }
        case MAVLINK_MSG_ID_GPS_RAW_INT: {
            mavlink_gps_raw_int_t gps;
            mavlink_msg_gps_raw_int_decode(&msg, &gps);
            svc_.gps_msg = true;
            if (gps.fix_type > svc_.gps_fix) {
                svc_.gps_fix = gps.fix_type;
            }
            break;
        }
        case MAVLINK_MSG_ID_RAW_IMU:
        case MAVLINK_MSG_ID_SCALED_IMU:
        case MAVLINK_MSG_ID_SCALED_IMU2: {
            int16_t mag[3];
            if (msg.msgid == MAVLINK_MSG_ID_RAW_IMU) {
                mavlink_raw_imu_t imu;
                mavlink_msg_raw_imu_decode(&msg, &imu);
                mag[0] = imu.xmag; mag[1] = imu.ymag; mag[2] = imu.zmag;
            } else if (msg.msgid == MAVLINK_MSG_ID_SCALED_IMU) {
                mavlink_scaled_imu_t imu;
                mavlink_msg_scaled_imu_decode(&msg, &imu);
                mag[0] = imu.xmag; mag[1] = imu.ymag; mag[2] = imu.zmag;
            } else {
                mavlink_scaled_imu2_t imu;
                mavlink_msg_scaled_imu2_decode(&msg, &imu);
                mag[0] = imu.xmag; mag[1] = imu.ymag; mag[2] = imu.zmag;
            }
            const bool nonzero = mag[0] != 0 || mag[1] != 0 || mag[2] != 0;
            if (!nonzero) {
                break;   // нули шлёт борт без компаса — это не данные
            }
            if (!svc_.mag_nonzero) {
                memcpy(svc_.mag_first, mag, sizeof(mag));
                svc_.mag_nonzero = true;
            } else if (memcmp(svc_.mag_first, mag, sizeof(mag)) != 0) {
                svc_.mag_changed = true;
            }
            svc_.mag_msg = true;
            break;
        }
        default:
            break;
    }
}

bool Precheck::serviceGpsOk() const {
    const uint32_t bit = MAV_SYS_STATUS_SENSOR_GPS;
    return svc_.gps_msg && svc_.gps_fix >= GPS_FIX_TYPE_NO_FIX && svc_.sys_status &&
           (svc_.present & bit) != 0 && (svc_.health & bit) != 0;
}

bool Precheck::serviceCompassOk() const {
    const uint32_t bit = MAV_SYS_STATUS_SENSOR_3D_MAG;
    return svc_.sys_status && (svc_.present & bit) != 0 && (svc_.health & bit) != 0 &&
           svc_.mag_nonzero && svc_.mag_changed;
}

void Precheck::updateService(uint32_t now) {
    const FcCheckResult &res = checker_->result();
    if (res.status != CheckStatus::ARDUPILOT_OK) {
        failOnStatus(res.status);
        return;
    }

    // Оба есть — итог сразу; иначе ждём окно целиком: компас мог ещё не
    // успеть «шевельнуться», а GPS — ответить после холодного старта.
    if (serviceGpsOk() && serviceCompassOk()) {
        finishService();
        return;
    }
    if (otk::since(now, phase_started_ms_) >= SERVICE_CHECK_WINDOW_MS) {
        finishService();
        return;
    }
    if (otk::since(now, svc_.last_request_ms) >= SERVICE_STREAM_REQUEST_MS) {
        svc_.last_request_ms = now;
        requestServiceStreams();
    }
}

void Precheck::finishService() {
    const FcCheckResult &res = checker_->result();
    const bool gps = serviceGpsOk();
    const bool compass = serviceCompassOk();

    // Что именно пришло — в пометки отметки: по ним на стенде видно, какой
    // признак не выполнился, а критерии проверяются на живом борте.
    JsonDocument detail;
    JsonArray items = detail.to<JsonArray>();
    auto note = [&](const char *name, const String &text) {
        JsonObject o = items.add<JsonObject>();
        o["name"] = name;
        o["kind"] = "note";
        o["expected"] = nullptr;
        o["actual"] = text;
    };
    auto sensorText = [&](uint32_t bit) -> String {
        if (!svc_.sys_status) return "SYS_STATUS не пришёл";
        if ((svc_.present & bit) == 0) return "в SYS_STATUS нет";
        return (svc_.health & bit) != 0 ? "в SYS_STATUS исправен" : "в SYS_STATUS неисправен";
    };

    String gps_text = "GPS: ";
    if (svc_.gps_msg) {
        gps_text += "GPS_RAW_INT fix ";
        gps_text += static_cast<unsigned>(svc_.gps_fix);
    } else {
        gps_text += "GPS_RAW_INT не пришёл";
    }
    gps_text += ", ";
    gps_text += sensorText(MAV_SYS_STATUS_SENSOR_GPS);
    note("@gps", gps_text);

    String mag_text = "компас: ";
    mag_text += sensorText(MAV_SYS_STATUS_SENSOR_3D_MAG);
    mag_text += ", поле ";
    mag_text += !svc_.mag_nonzero ? "не пришло или нулевое" : svc_.mag_changed ? "меняется" : "не меняется";
    note("@compass", mag_text);

    QueuedRecord rec;
    rec.id = otk::uuid4();
    rec.boardUid = res.board_uid;
    // Эталона у сервисной проверки нет: ни ключа, ни хеша.
    rec.firmware = firmwareString(res);
    char board_type[12];
    snprintf(board_type, sizeof(board_type), "0x%08lX", static_cast<unsigned long>(res.board_version));
    rec.boardType = board_type;
    rec.verdict = gps && compass ? "pass" : "fail";
    rec.mode = "service";
    rec.gps = gps ? 1 : 0;
    rec.compass = compass ? 1 : 0;
    rec.masterId = store_->masterId();
    rec.masterName = store_->masterName();
    serializeJson(detail, rec.detail);
    rec.bootId = store_->bootId();
    rec.uptimeMs = millis();
    uint64_t unix_ms = 0;
    rec.unixMs = store_->nowUnixMs(unix_ms) ? unix_ms : 0;

    view_.gps = rec.gps;
    view_.compass = rec.compass;
    view_.phase = gps && compass ? PrecheckPhase::SERVICE_PASS : PrecheckPhase::SERVICE_FAIL;

    if (!store_->enqueue(rec)) {
        strncpy(view_.message, "record not saved", sizeof(view_.message) - 1);
    }

    Serial.printf("[PRECHECK] service %s: UID %s, GPS %s, compass %s, record %s\n",
                  rec.verdict.c_str(), rec.boardUid.c_str(), gps ? "yes" : "no", compass ? "yes" : "no",
                  rec.id.c_str());
}

namespace {
const char *phaseName(PrecheckPhase phase) {
    switch (phase) {
        case PrecheckPhase::NO_REFERENCE: return "no_reference";
        case PrecheckPhase::WAIT_VERSION: return "wait_version";
        case PrecheckPhase::READING:      return "reading";
        case PrecheckPhase::PASS:         return "pass";
        case PrecheckPhase::FAIL:         return "fail";
        case PrecheckPhase::ERROR:        return "error";
        case PrecheckPhase::SERVICE:      return "service_wait";
        case PrecheckPhase::SERVICE_PASS: return "service_pass";
        case PrecheckPhase::SERVICE_FAIL: return "service_fail";
        case PrecheckPhase::ESC_CONNECT:  return "esc_connect";
        case PrecheckPhase::ESC_WAIT:     return "esc_wait";
        case PrecheckPhase::ESC_CHECK:    return "esc_check";
        case PrecheckPhase::ESC_PASS:     return "esc_pass";
        case PrecheckPhase::ESC_FAIL:     return "esc_fail";
        case PrecheckPhase::ESC_ERROR:    return "esc_error";
        default:                          return "idle";
    }
}
} // namespace

LedSignal ledSignal(const FcCheckResult &res, const PrecheckView &pre) {
    // Режим ESC: полётник тут ни при чём (его проверка стоит). Сигнал — сводка
    // по слотам стенда: синий часто — какой-то слот проверяется; синий медленно —
    // все пусты, ждём; итог — общими цветами: зелёный — все проверенные годны,
    // пурпурный — среди них есть не годный.
    switch (pre.phase) {
        case PrecheckPhase::ESC_CONNECT:
        case PrecheckPhase::ESC_WAIT:  return {"blue_slow", 0, 0, 4, LedBlink::SLOW};
        case PrecheckPhase::ESC_CHECK: return {"blue_fast", 0, 0, 4, LedBlink::FAST};
        case PrecheckPhase::ESC_PASS:  return {"green", 0, 4, 0, LedBlink::STEADY};
        case PrecheckPhase::ESC_FAIL:  return {"magenta", 4, 0, 4, LedBlink::STEADY};
        case PrecheckPhase::ESC_ERROR: return {"orange", 4, 1, 0, LedBlink::STEADY};
        default:                       break;
    }
    switch (res.status) {
        case CheckStatus::WAIT_USB:          return {"red_slow", 4, 0, 0, LedBlink::SLOW};
        case CheckStatus::ERR_NOT_CDC:       return {"white", 3, 3, 3, LedBlink::STEADY};
        case CheckStatus::ERR_NOT_ARDUPILOT: return {"white_slow", 3, 3, 3, LedBlink::SLOW};
        case CheckStatus::PROBING_MAVLINK:   return {"yellow_slow", 4, 4, 0, LedBlink::SLOW};
        case CheckStatus::ERR_NO_MAVLINK:    return {"red", 4, 0, 0, LedBlink::STEADY};
        case CheckStatus::ERR_LINK_LOST:     return {"red_fast", 4, 0, 0, LedBlink::FAST};
        case CheckStatus::ARDUPILOT_OK:
        default:
            break;
    }

    switch (pre.phase) {
        case PrecheckPhase::NO_REFERENCE: return {"blue", 0, 0, 4, LedBlink::STEADY};
        case PrecheckPhase::FAIL:         return {"magenta", 4, 0, 4, LedBlink::STEADY};
        case PrecheckPhase::ERROR:        return {"orange", 4, 1, 0, LedBlink::STEADY};
        case PrecheckPhase::PASS:         return {"green", 0, 4, 0, LedBlink::STEADY};
        // Сервис — те же цвета итога, но мигают: годность к сдаче не проверялась.
        case PrecheckPhase::SERVICE:      return {"yellow_fast", 4, 4, 0, LedBlink::FAST};
        case PrecheckPhase::SERVICE_PASS: return {"green_slow", 0, 4, 0, LedBlink::SLOW};
        case PrecheckPhase::SERVICE_FAIL: return {"magenta_slow", 4, 0, 4, LedBlink::SLOW};
        case PrecheckPhase::READING:
            // Перечитывает таблицу после записи эталона в борт.
            if (pre.fixed > 0) {
                return {"cyan_fast", 0, 4, 4, LedBlink::FAST};
            }
            return {"cyan_slow", 0, 4, 4, LedBlink::SLOW};
        case PrecheckPhase::WAIT_VERSION:
        case PrecheckPhase::IDLE:
        default:
            // ArduPilot опознан, сверка начинается — тот же «идёт сверка».
            return {"cyan_slow", 0, 4, 4, LedBlink::SLOW};
    }
}

void Precheck::describe(JsonObject out) const {
    out["led"] = ledSignal(checker_->result(), view_).code;
    if (isEscPhase(view_.phase)) {
        // Полётник в режиме ESC не проверяется — поля "fc" нет.
        out["mode"] = "esc";
        out["phase"] = phaseName(view_.phase);
        if (view_.esc_via[0] != '\0') out["via"] = view_.esc_via;
        if (view_.esc_fw[0] != '\0') out["escFw"] = view_.esc_fw;
        // Слоты стенда: знак на слот (+ годен, F не годен, ~ идёт, . ждёт,
        // S образец, - пусто) и отметки с входа в режим. fixed/mismatches —
        // последней отметки.
        if (view_.esc_slots[0] != '\0') out["slots"] = view_.esc_slots;
        out["ok"] = view_.esc_ok;
        out["failed"] = view_.esc_failed;
        if (view_.phase == PrecheckPhase::ESC_PASS || view_.phase == PrecheckPhase::ESC_FAIL) {
            out["fixed"] = view_.fixed;
            out["mismatches"] = view_.mismatches;
        }
        if (view_.message[0] != '\0') out["message"] = view_.message;
        return;
    }
    out["fc"] = ArduPilotChecker::statusName(checker_->result().status);
    out["phase"] = phaseName(view_.phase);
    if (view_.phase == PrecheckPhase::FAIL) {
        out["mismatches"] = view_.mismatches;
    }
    if (view_.fixed > 0) {
        out["fixed"] = view_.fixed;
    }
    if (view_.gps >= 0) {
        out["gps"] = view_.gps > 0;
    }
    if (view_.compass >= 0) {
        out["compass"] = view_.compass > 0;
    }
    if (view_.phase == PrecheckPhase::READING) {
        out["received"] = view_.received;
        out["total"] = view_.total;
    }
    if (view_.message[0] != '\0') {
        out["message"] = view_.message;
    }
    if (usb_->dropped() > 0) {
        out["usbDropped"] = usb_->dropped();
    }
    if (usb_->txDropped() > 0) {
        out["usbTxDropped"] = usb_->txDropped();
    }
    if (retries_ > 0) {
        out["retries"] = retries_;
    }
}
