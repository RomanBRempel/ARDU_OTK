#include "otk_store.h"

#include <ArduinoJson.h>
#include <LittleFS.h>
#include <Preferences.h>
#include <algorithm>
#include <string.h>
#include <vector>

#include "esc_frames.h"
#include "otk_util.h"

namespace {
constexpr const char *kRefFile = "/ref.txt";
constexpr const char *kRefTmp = "/ref.tmp";
constexpr const char *kQueueDir = "/q";
// Отметка пишется сюда и переносится в очередь целиком: файл в /q либо
// полный, либо его нет. Вне /q — недописанный не попадает в счёт очереди.
constexpr const char *kQueueTmp = "/q.tmp";
// Нечитаемые файлы очереди (сбой питания посреди записи до этой правки,
// порча флеша) — сюда, для разбора, а не в вечный хвост очереди.
constexpr const char *kBadDir = "/bad";
constexpr const char *kNvs = "otk";
// Список сервисных бортов: первая строка — отпечаток, дальше UID по строке.
constexpr const char *kSvcFile = "/svc.txt";
constexpr const char *kSvcTmp = "/svc.tmp";
// Набор настроек регуляторов AM32: строка H (id, hash, версия), дальше E по полю.
constexpr const char *kEscFile = "/esc.txt";
constexpr const char *kEscTmp = "/esc.tmp";

// Поля заголовка эталона пишутся через табуляцию: знак табуляции и перевод
// строки в них недопустимы, иначе файл перестанет разбираться.
bool cleanField(const char *s) {
    return s != nullptr && strchr(s, '\t') == nullptr && strchr(s, '\n') == nullptr && strchr(s, '\r') == nullptr;
}

String nextField(String &line) {
    int tab = line.indexOf('\t');
    String field = tab < 0 ? line : line.substring(0, tab);
    line = tab < 0 ? String() : line.substring(tab + 1);
    return field;
}
} // namespace

bool OtkStore::begin() {
    if (!LittleFS.begin(true)) {
        Serial.println("[STORE] LittleFS mount failed");
        return false;
    }
    if (!LittleFS.exists(kQueueDir)) {
        LittleFS.mkdir(kQueueDir);
    }
    LittleFS.remove(kQueueTmp);

    Preferences prefs;
    prefs.begin(kNvs, false);
    boot_id_ = prefs.getUInt("boot", 0) + 1;
    prefs.putUInt("boot", boot_id_);
    next_seq_ = prefs.getUInt("qseq", 1);
    has_key_ = prefs.getBytes("key", key_, sizeof(key_)) == sizeof(key_);
    transport_ = prefs.getString("transport", "usb");
    ssid_ = prefs.getString("ssid", "");
    name_ = prefs.getString("name", "");
    master_id_ = prefs.getString("mid", "");
    master_name_ = prefs.getString("mname", "");
    mode_ = prefs.getString("tmode", "fc");
    if (!isKnownMode(mode_.c_str())) {
        mode_ = "fc";
    }
    mode_set_at_ = prefs.getULong64("tmodeat", 0);
    wifi_password_ = prefs.getString("wpass", "");
    erp_url_ = prefs.getString("erpurl", "");
    erp_token_ = prefs.getString("erptok", "");
    erp_seq_ = prefs.getUInt("erpseq", 0);
    station_ms_ = millis();
    trial_ = prefs.isKey("ssid_old");
    prefs.end();

    loadReference();
    loadServiceList();
    loadEscSettings();

    // Уборка до первого счёта очереди: oldest() уносит нечитаемые файлы в /bad.
    QueuedRecord probe;
    oldest(probe);

    Serial.printf("[STORE] boot=%lu mode=%s reference=%s key=%s queue=%u service=%u\n",
                  static_cast<unsigned long>(boot_id_),
                  mode_.c_str(),
                  has_reference_ ? ref_name_.c_str() : "(none)",
                  has_key_ ? "set" : "none",
                  static_cast<unsigned>(queueSize()),
                  static_cast<unsigned>(svc_uids_.size()));
    return true;
}

// --- Эталон ----------------------------------------------------------------

bool OtkStore::loadReference() {
    has_reference_ = false;
    params_.clear();
    rules_.clear();

    File f = LittleFS.open(kRefFile, "r");
    if (!f) {
        return false;
    }

    while (f.available()) {
        String line = f.readStringUntil('\n');
        if (line.length() < 2) {
            continue;
        }

        char kind = line[0];
        line = line.substring(2);
        if (kind == 'H') {
            ref_id_ = nextField(line);
            ref_hash_ = nextField(line);
            ref_firmware_ = nextField(line);
            ref_name_ = nextField(line);
        } else if (kind == 'P') {
            String name = nextField(line);
            String bits = nextField(line);
            RefParam p{};
            strncpy(p.name, name.c_str(), sizeof(p.name) - 1);
            if (!otk::hexToFloatBits(bits.c_str(), p.value)) {
                continue;
            }
            params_.push_back(p);
        } else if (kind == 'R') {
            String pattern = nextField(line);
            String controlled = nextField(line);
            RefRule r{};
            strncpy(r.pattern, pattern.c_str(), sizeof(r.pattern) - 1);
            r.controlled = controlled == "1";
            rules_.push_back(r);
        }
        // Строки V/E (раздел регулятора у эталона прошивок 0.24–0.25) пропускаются:
        // настройки AM32 теперь отдельный набор сети.
    }
    f.close();

    // Поиск по имени двоичный: порядок обязан быть побайтовым, как у станции (Ordinal).
    std::sort(params_.begin(), params_.end(),
              [](const RefParam &a, const RefParam &b) { return strcmp(a.name, b.name) < 0; });

    has_reference_ = ref_id_.length() > 0;
    return has_reference_;
}

bool OtkStore::beginReference(const char *id, const char *hash, const char *name, const char *firmware,
                              uint32_t params, uint32_t rules, String &error) {
    if (!cleanField(id) || !cleanField(hash) || !cleanField(name) || !cleanField(firmware) || strlen(id) == 0) {
        error = "недопустимые поля заголовка эталона";
        return false;
    }

    if (upload_) {
        upload_.close();
    }

    upload_ = LittleFS.open(kRefTmp, "w");
    if (!upload_) {
        error = "не удалось открыть файл эталона";
        return false;
    }

    upload_.printf("H\t%s\t%s\t%s\t%s\n", id, hash, firmware, name);
    upload_params_expected_ = params;
    upload_rules_expected_ = rules;
    upload_params_ = 0;
    upload_rules_ = 0;
    return true;
}

bool OtkStore::appendParam(const char *name, const char *bits_hex, String &error) {
    float probe;
    if (!upload_) {
        error = "загрузка эталона не начата";
        return false;
    }
    if (!cleanField(name) || strlen(name) == 0 || strlen(name) > 16 || !otk::hexToFloatBits(bits_hex, probe)) {
        error = String("неверный параметр ") + (name ? name : "");
        return false;
    }

    upload_.printf("P\t%s\t%s\n", name, bits_hex);
    upload_params_++;
    return true;
}

bool OtkStore::appendRule(const char *pattern, bool controlled, String &error) {
    if (!upload_) {
        error = "загрузка эталона не начата";
        return false;
    }
    if (!cleanField(pattern) || strlen(pattern) == 0 || strlen(pattern) > 32) {
        error = String("неверная маска ") + (pattern ? pattern : "");
        return false;
    }

    upload_.printf("R\t%s\t%d\n", pattern, controlled ? 1 : 0);
    upload_rules_++;
    return true;
}

// --- Настройки регуляторов AM32 ----------------------------------------------

void OtkStore::loadEscSettings() {
    esc_id_ = String();
    esc_hash_ = String();
    esc_fw_ = String();
    esc_fields_.clear();

    File f = LittleFS.open(kEscFile, "r");
    if (!f) {
        return;
    }
    while (f.available()) {
        String line = f.readStringUntil('\n');
        if (line.length() < 2) {
            continue;
        }
        const char kind = line[0];
        line = line.substring(2);
        if (kind == 'H') {
            esc_id_ = nextField(line);
            esc_hash_ = nextField(line);
            esc_fw_ = nextField(line);
        } else if (kind == 'E') {
            const long offset = nextField(line).toInt();
            const long value = nextField(line).toInt();
            if (offset >= 0 && offset < esc::kEepromSize && value >= 0 && value <= 255) {
                esc_fields_.push_back(RefEscField{static_cast<uint8_t>(offset), static_cast<uint8_t>(value)});
            }
        }
    }
    f.close();
    std::sort(esc_fields_.begin(), esc_fields_.end(),
              [](const RefEscField &a, const RefEscField &b) { return a.offset < b.offset; });
}

bool OtkStore::beginEscSettings(const char *id, const char *hash, const char *fw, uint32_t count, String &error) {
    if (fw == nullptr) {
        fw = "";
    }
    if (!cleanField(id) || !cleanField(hash) || !cleanField(fw) || strlen(id) > 40 || strlen(hash) > 64) {
        error = "недопустимые поля заголовка набора регулятора";
        return false;
    }
    uint8_t major = 0, minor = 0;
    if (fw[0] != '\0' && !esc::parseVersion(fw, major, minor)) {
        error = "версия AM32 — major.minor";
        return false;
    }
    if (count > esc::kEepromSize) {
        error = "полей регулятора больше 192";
        return false;
    }
    if (id[0] == '\0' && (count != 0 || fw[0] != '\0')) {
        error = "набор регулятора без id";
        return false;
    }
    esc_upload_ = true;
    upload_esc_id_ = id;
    upload_esc_hash_ = hash;
    upload_esc_fw_ = fw;
    upload_esc_expected_ = count;
    upload_esc_ = 0;
    memset(upload_esc_seen_, 0, sizeof(upload_esc_seen_));
    return true;
}

bool OtkStore::appendEscField(int32_t offset, int32_t value, uint32_t &received, String &error) {
    received = upload_esc_;
    if (!esc_upload_) {
        error = "загрузка набора регулятора не начата";
        return false;
    }
    if (offset < 0 || offset >= esc::kEepromSize || value < 0 || value > 255) {
        error = "поле регулятора — смещение 0..191 и значение 0..255";
        return false;
    }
    const uint8_t bit = static_cast<uint8_t>(1u << (offset % 8));
    if ((upload_esc_seen_[offset / 8] & bit) != 0) {
        if (upload_esc_values_[offset] == value) {
            return true;   // повтор кадра
        }
        error = String("поле регулятора ") + offset + " пришло дважды с разными значениями";
        return false;
    }
    if (upload_esc_ >= upload_esc_expected_) {
        error = "полей регулятора больше, чем объявлено";
        return false;
    }
    upload_esc_seen_[offset / 8] |= bit;
    upload_esc_values_[offset] = static_cast<uint8_t>(value);
    received = ++upload_esc_;
    return true;
}

bool OtkStore::commitEscSettings(String &error) {
    if (!esc_upload_) {
        error = "загрузка набора регулятора не начата";
        return false;
    }
    esc_upload_ = false;
    if (upload_esc_ != upload_esc_expected_) {
        error = "набор регулятора пришёл не полностью";
        return false;
    }

    if (upload_esc_id_.length() == 0) {
        // Набор в сети очищен.
        LittleFS.remove(kEscFile);
    } else {
        // 🔴 Как эталон: прежний набор заменяется только целым новым.
        File f = LittleFS.open(kEscTmp, "w");
        if (!f) {
            error = "набор регулятора не сохранён";
            return false;
        }
        f.printf("H\t%s\t%s\t%s\n", upload_esc_id_.c_str(), upload_esc_hash_.c_str(), upload_esc_fw_.c_str());
        for (int offset = 0; offset < esc::kEepromSize; ++offset) {
            if ((upload_esc_seen_[offset / 8] & (1u << (offset % 8))) != 0) {
                f.printf("E\t%d\t%u\n", offset, static_cast<unsigned>(upload_esc_values_[offset]));
            }
        }
        f.close();
        LittleFS.remove(kEscFile);
        if (!LittleFS.rename(kEscTmp, kEscFile)) {
            error = "набор регулятора не сохранён";
            return false;
        }
    }

    loadEscSettings();
    if (esc_id_ != upload_esc_id_ || esc_fields_.size() != upload_esc_expected_) {
        error = "сохранённый набор регулятора не читается";
        return false;
    }
    Serial.printf("[STORE] ESC settings '%s': %u fields (AM32 %s)\n", esc_id_.length() ? esc_id_.c_str() : "-",
                  static_cast<unsigned>(esc_fields_.size()), esc_fw_.length() ? esc_fw_.c_str() : "-");
    return true;
}

bool OtkStore::commitReference(String &error) {
    if (!upload_) {
        error = "загрузка эталона не начата";
        return false;
    }
    upload_.close();

    if (upload_params_ != upload_params_expected_ || upload_rules_ != upload_rules_expected_) {
        LittleFS.remove(kRefTmp);
        error = "эталон пришёл не полностью";
        return false;
    }

    // 🔴 Прежний эталон заменяется только целым новым: оборванная загрузка его не портит.
    LittleFS.remove(kRefFile);
    if (!LittleFS.rename(kRefTmp, kRefFile)) {
        error = "не удалось сохранить эталон";
        return false;
    }

    if (!loadReference()) {
        error = "сохранённый эталон не читается";
        return false;
    }

    Serial.printf("[STORE] reference '%s' loaded: %u params, %u rules\n",
                  ref_name_.c_str(), static_cast<unsigned>(params_.size()), static_cast<unsigned>(rules_.size()));
    return true;
}

// --- Сервисные борта -------------------------------------------------------

namespace {
// UID в форме станции (ServiceBoardRecord.NormalizeUid): hex в верхнем регистре.
bool validServiceUid(const char *uid) {
    const size_t len = uid == nullptr ? 0 : strlen(uid);
    if (len == 0 || len > 39) {
        return false;
    }
    for (size_t i = 0; i < len; ++i) {
        const char c = uid[i];
        if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F'))) {
            return false;
        }
    }
    return true;
}
} // namespace

void OtkStore::loadServiceList() {
    svc_hash_ = String();
    svc_uids_.clear();

    File f = LittleFS.open(kSvcFile, "r");
    if (!f) {
        return;
    }
    String hash = f.readStringUntil('\n');
    hash.trim();
    std::vector<String> uids;
    while (f.available() && uids.size() < kMaxServiceUids) {
        String uid = f.readStringUntil('\n');
        uid.trim();
        if (validServiceUid(uid.c_str())) {
            uids.push_back(uid);
        }
    }
    f.close();

    std::sort(uids.begin(), uids.end(), [](const String &a, const String &b) { return strcmp(a.c_str(), b.c_str()) < 0; });
    svc_hash_ = hash;
    svc_uids_ = std::move(uids);
}

bool OtkStore::isServiceUid(const char *uid) const {
    if (uid == nullptr || uid[0] == '\0') {
        return false;
    }
    auto it = std::lower_bound(svc_uids_.begin(), svc_uids_.end(), uid,
                               [](const String &a, const char *b) { return strcmp(a.c_str(), b) < 0; });
    return it != svc_uids_.end() && strcmp(it->c_str(), uid) == 0;
}

bool OtkStore::beginServiceList(const char *hash, uint32_t count, String &error) {
    if (!cleanField(hash) || strlen(hash) > 64) {
        error = "отпечаток списка — одной строкой";
        return false;
    }
    if (count > kMaxServiceUids) {
        error = "сервисных бортов больше, чем держит тестер (512)";
        return false;
    }
    svc_upload_ = true;
    svc_upload_hash_ = hash;
    svc_upload_expected_ = count;
    svc_upload_uids_.clear();
    svc_upload_uids_.reserve(count);
    return true;
}

bool OtkStore::appendServiceUid(const char *uid, String &error) {
    if (!svc_upload_) {
        error = "загрузка списка сервисных бортов не начата";
        return false;
    }
    if (!validServiceUid(uid)) {
        error = String("UID не hex: ") + (uid ? uid : "");
        return false;
    }
    // Станция шлёт список по возрастанию. Повтор кадра (ответ потерялся, станция
    // повторила запрос) приносит уже принятые UID — они пропускаются.
    if (!svc_upload_uids_.empty()) {
        const int order = strcmp(uid, svc_upload_uids_.back().c_str());
        if (order <= 0) {
            if (std::binary_search(svc_upload_uids_.begin(), svc_upload_uids_.end(), String(uid),
                                   [](const String &a, const String &b) { return strcmp(a.c_str(), b.c_str()) < 0; })) {
                return true;
            }
            error = "список сервисных бортов не по возрастанию";
            return false;
        }
    }
    if (svc_upload_uids_.size() >= svc_upload_expected_) {
        error = "UID больше, чем объявлено";
        return false;
    }
    svc_upload_uids_.push_back(String(uid));
    return true;
}

bool OtkStore::commitServiceList(String &error) {
    if (!svc_upload_) {
        error = "загрузка списка сервисных бортов не начата";
        return false;
    }
    svc_upload_ = false;
    if (svc_upload_uids_.size() != svc_upload_expected_) {
        svc_upload_uids_.clear();
        error = "список сервисных бортов пришёл не полностью";
        return false;
    }

    // 🔴 Как эталон: прежний список заменяется только целым новым.
    File f = LittleFS.open(kSvcTmp, "w");
    if (!f) {
        error = "список не сохранён";
        return false;
    }
    f.print(svc_upload_hash_);
    f.print('\n');
    for (const String &uid : svc_upload_uids_) {
        f.print(uid);
        f.print('\n');
    }
    f.close();
    LittleFS.remove(kSvcFile);
    if (!LittleFS.rename(kSvcTmp, kSvcFile)) {
        error = "список не сохранён";
        return false;
    }

    svc_hash_ = svc_upload_hash_;
    svc_uids_ = std::move(svc_upload_uids_);
    svc_upload_uids_.clear();
    Serial.printf("[STORE] service list: %u boards\n", static_cast<unsigned>(svc_uids_.size()));
    return true;
}

// --- Ключ и канал ----------------------------------------------------------

bool OtkStore::setKey(const uint8_t *key32) {
    Preferences prefs;
    prefs.begin(kNvs, false);
    bool ok = prefs.putBytes("key", key32, 32) == 32;
    prefs.end();
    if (ok) {
        memcpy(key_, key32, sizeof(key_));
        has_key_ = true;
    }
    return ok;
}

bool OtkStore::setTransport(const char *mode, const char *ssid, const char *password) {
    Preferences prefs;
    prefs.begin(kNvs, false);
    bool ok = prefs.putString("transport", mode) > 0;
    // Пустая строка в NVS не пишется (putString возвращает 0), поэтому сеть
    // и пароль стираются ключом, а не записью пустого значения.
    if (ok && ssid && *ssid) {
        ok = prefs.putString("ssid", ssid) > 0;
    } else {
        prefs.remove("ssid");
    }
    if (ok && password && *password) {
        ok = prefs.putString("wpass", password) > 0;
    } else {
        prefs.remove("wpass");
    }
    prefs.end();
    if (ok) {
        transport_ = mode;
        ssid_ = ssid ? ssid : "";
        wifi_password_ = password ? password : "";
    }
    return ok;
}

bool OtkStore::setWifiTrial(const char *ssid, const char *password) {
    // Откатываться есть куда, только если тестер уже был в Wi‑Fi. Прежняя сеть
    // при повторной смене не перезаписывается: откат всегда к последней рабочей.
    const bool can_revert = transport_ == "wifi" && ssid_.length() > 0;
    if (can_revert && !trial_) {
        Preferences prefs;
        prefs.begin(kNvs, false);
        bool ok = prefs.putString("ssid_old", ssid_) > 0;
        if (ok && wifi_password_.length() > 0) {
            ok = prefs.putString("wpass_old", wifi_password_) > 0;
        } else {
            prefs.remove("wpass_old");
        }
        prefs.end();
        if (!ok) {
            return false;
        }
        trial_ = true;
    }
    return setTransport("wifi", ssid, password);
}

void OtkStore::confirmWifiTrial() {
    if (!trial_) {
        return;
    }
    Preferences prefs;
    prefs.begin(kNvs, false);
    prefs.remove("ssid_old");
    prefs.remove("wpass_old");
    prefs.end();
    trial_ = false;
}

bool OtkStore::revertWifiTrial() {
    if (!trial_) {
        return false;
    }
    Preferences prefs;
    prefs.begin(kNvs, true);
    const String ssid = prefs.getString("ssid_old", "");
    const String password = prefs.getString("wpass_old", "");
    prefs.end();
    const bool ok = setTransport("wifi", ssid.c_str(), password.c_str());
    confirmWifiTrial();
    return ok;
}

bool OtkStore::setMaster(const char *id, const char *name) {
    const bool other_master = !master_id_.equalsIgnoreCase((id && *id) ? id : "");
    Preferences prefs;
    prefs.begin(kNvs, false);
    bool ok = true;
    if (other_master) {
        prefs.remove("tmodeat");
    }
    if (id && *id) {
        ok = prefs.putString("mid", id) > 0 && prefs.putString("mname", name ? name : "") > 0;
    } else {
        prefs.remove("mid");
        prefs.remove("mname");
    }
    prefs.end();
    if (ok) {
        master_id_ = (id && *id) ? id : "";
        master_name_ = (id && *id && name) ? name : "";
    }
    if (other_master) {
        mode_set_at_ = 0;
    }
    return ok;
}

bool OtkStore::isKnownMode(const char *mode) {
    return mode && (strcmp(mode, "fc") == 0 || strcmp(mode, "esc") == 0 || strcmp(mode, "gps") == 0);
}

bool OtkStore::setMode(const char *mode, uint64_t set_at) {
    if (!isKnownMode(mode)) {
        return false;
    }
    Preferences prefs;
    prefs.begin(kNvs, false);
    const bool ok = prefs.putString("tmode", mode) > 0 && prefs.putULong64("tmodeat", set_at) > 0;
    prefs.end();
    if (ok) {
        mode_ = mode;
        mode_set_at_ = set_at;
    }
    return ok;
}

bool OtkStore::setName(const char *name) {
    Preferences prefs;
    prefs.begin(kNvs, false);
    bool ok = true;
    if (name && *name) {
        ok = prefs.putString("name", name) > 0;
    } else {
        prefs.remove("name");
    }
    prefs.end();
    if (ok) {
        name_ = name ? name : "";
    }
    return ok;
}

// --- Время -----------------------------------------------------------------

void OtkStore::syncTime(uint64_t unix_ms) {
    epoch_at_boot_ms_ = static_cast<int64_t>(unix_ms) - static_cast<int64_t>(millis());
    time_synced_ = true;
}

bool OtkStore::nowUnixMs(uint64_t &out) const {
    return unixAtUptime(millis(), out);
}

bool OtkStore::unixAtUptime(uint32_t uptime_ms, uint64_t &out) const {
    if (!time_synced_) {
        return false;
    }
    out = static_cast<uint64_t>(epoch_at_boot_ms_ + static_cast<int64_t>(uptime_ms));
    return true;
}

// --- Очередь ---------------------------------------------------------------

bool OtkStore::enqueue(QueuedRecord &rec) {
    rec.seq = next_seq_++;
    Preferences prefs;
    prefs.begin(kNvs, false);
    prefs.putUInt("qseq", next_seq_);
    prefs.end();

    JsonDocument doc;
    doc["id"] = rec.id;
    doc["boardUid"] = rec.boardUid;
    doc["referenceId"] = rec.referenceId;
    doc["referenceHash"] = rec.referenceHash;
    doc["firmware"] = rec.firmware;
    doc["boardType"] = rec.boardType;
    doc["verdict"] = rec.verdict;
    doc["detail"] = rec.detail;
    if (rec.masterId.length() > 0) {
        doc["masterId"] = rec.masterId;
        doc["masterName"] = rec.masterName;
    }
    if (rec.mode != "params") {
        doc["mode"] = rec.mode;
    }
    if (rec.gps >= 0) {
        doc["gps"] = rec.gps;
    }
    if (rec.compass >= 0) {
        doc["compass"] = rec.compass;
    }
    doc["bootId"] = rec.bootId;
    doc["uptimeMs"] = rec.uptimeMs;
    doc["unixMs"] = rec.unixMs;
    doc["seq"] = rec.seq;

    String path = String(kQueueDir) + "/" + rec.id + ".json";
    File f = LittleFS.open(kQueueTmp, "w");
    if (!f) {
        return false;
    }
    const size_t written = serializeJson(doc, f);
    f.close();
    if (written == 0 || !LittleFS.rename(kQueueTmp, path)) {
        LittleFS.remove(kQueueTmp);
        return false;
    }
    return true;
}

size_t OtkStore::queueSize() {
    size_t count = 0;
    File dir = LittleFS.open(kQueueDir);
    if (!dir) {
        return 0;
    }
    for (File f = dir.openNextFile(); f; f = dir.openNextFile()) {
        count++;
    }
    return count;
}

bool OtkStore::readRecord(File &f, QueuedRecord &rec) {
    JsonDocument doc;
    if (deserializeJson(doc, f) != DeserializationError::Ok) {
        return false;
    }
    rec.id = doc["id"].as<String>();
    rec.boardUid = doc["boardUid"].as<String>();
    rec.referenceId = doc["referenceId"].as<String>();
    rec.referenceHash = doc["referenceHash"].as<String>();
    rec.firmware = doc["firmware"].as<String>();
    rec.boardType = doc["boardType"].as<String>();
    rec.verdict = doc["verdict"].as<String>();
    rec.detail = doc["detail"].as<String>();
    rec.masterId = doc["masterId"] | "";
    rec.masterName = doc["masterName"] | "";
    // Записи прежних прошивок полей вида не несут: это сверки параметров.
    rec.mode = doc["mode"] | "params";
    rec.gps = doc["gps"] | static_cast<int8_t>(-1);
    rec.compass = doc["compass"] | static_cast<int8_t>(-1);
    rec.bootId = doc["bootId"] | 0u;
    rec.uptimeMs = doc["uptimeMs"] | 0u;
    rec.unixMs = doc["unixMs"] | static_cast<uint64_t>(0);
    rec.seq = doc["seq"] | 0u;
    return rec.id.length() > 0;
}

bool OtkStore::oldest(QueuedRecord &rec) {
    File dir = LittleFS.open(kQueueDir);
    if (!dir) {
        return false;
    }

    bool found = false;
    std::vector<String> broken;
    for (File f = dir.openNextFile(); f; f = dir.openNextFile()) {
        QueuedRecord candidate;
        if (!readRecord(f, candidate)) {
            broken.push_back(f.name());
            continue;
        }
        if (!found || candidate.seq < rec.seq) {
            rec = candidate;
            found = true;
        }
    }
    dir.close();

    // Нечитаемый файл никто не подтвердит (ack): оставленный в /q, он навсегда
    // держал бы счёт очереди выше нуля. Переносится после обхода — каталог
    // не меняется, пока его читают.
    if (!broken.empty() && !LittleFS.exists(kBadDir)) {
        LittleFS.mkdir(kBadDir);
    }
    for (const String &name : broken) {
        const String from = String(kQueueDir) + "/" + name;
        const String to = String(kBadDir) + "/" + name;
        LittleFS.remove(to);
        const bool moved = LittleFS.rename(from, to) || LittleFS.remove(from);
        Serial.printf("[STORE] unreadable queue file %s %s\n", name.c_str(), moved ? "moved to /bad" : "NOT removed");
    }
    return found;
}

bool OtkStore::oldestAfter(uint32_t after, QueuedRecord &rec) {
    File dir = LittleFS.open(kQueueDir);
    if (!dir) {
        return false;
    }
    bool found = false;
    for (File f = dir.openNextFile(); f; f = dir.openNextFile()) {
        QueuedRecord candidate;
        if (!readRecord(f, candidate) || candidate.seq <= after) {
            continue;   // нечитаемые убирает oldest()
        }
        if (!found || candidate.seq < rec.seq) {
            rec = candidate;
            found = true;
        }
    }
    dir.close();
    return found;
}

size_t OtkStore::countAfter(uint32_t after) {
    File dir = LittleFS.open(kQueueDir);
    if (!dir) {
        return 0;
    }
    size_t count = 0;
    for (File f = dir.openNextFile(); f; f = dir.openNextFile()) {
        QueuedRecord candidate;
        if (readRecord(f, candidate) && candidate.seq > after) {
            ++count;
        }
    }
    dir.close();
    return count;
}

bool OtkStore::setErp(const char *url, const char *token) {
    if (url == nullptr) {
        url = "";
    }
    if (token == nullptr || url[0] == '\0') {
        token = "";
    }
    const size_t url_len = strlen(url);
    if (url_len > 120 || strlen(token) > 128 || (url_len > 0 && strncmp(url, "https://", 8) != 0) ||
        (url_len > 0 && token[0] == '\0')) {
        return false;
    }
    Preferences prefs;
    prefs.begin(kNvs, false);
    prefs.putString("erpurl", url);
    prefs.putString("erptok", token);
    prefs.end();
    erp_url_ = url;
    erp_token_ = token;
    return true;
}

void OtkStore::setErpSeq(uint32_t seq) {
    if (seq == erp_seq_) {
        return;
    }
    Preferences prefs;
    prefs.begin(kNvs, false);
    prefs.putUInt("erpseq", seq);
    prefs.end();
    erp_seq_ = seq;
}

bool OtkStore::remove(const String &id) {
    if (id.length() == 0 || id.indexOf('/') >= 0) {
        return false;
    }
    return LittleFS.remove(String(kQueueDir) + "/" + id + ".json");
}
