#include "otk_records.h"

#include "otk_util.h"

namespace {
constexpr const char *kFormatTag = "ardu-otk-precheck/1";           // PrecheckSignature.FormatTag
constexpr const char *kFormatTagMaster = "ardu-otk-precheck/2";     // PrecheckSignature.FormatTagWithMaster
constexpr const char *kFormatTagMode = "ardu-otk-precheck/3";       // PrecheckSignature.FormatTagWithMode

// Итог датчика в канонической форме: "1", "0" или пусто — не проверялся.
const char *flagText(int8_t value) {
    return value > 0 ? "1" : value == 0 ? "0" : "";
}

void putFlag(JsonObject r, const char *name, int8_t value) {
    if (value < 0) {
        r[name] = nullptr;
    } else {
        r[name] = value > 0;
    }
}

// Время проверки: записанное, вычисленное по этой загрузке или неизвестное —
// тогда время выдачи и пометка @time в detail. Одно правило для станции и ERP:
// одна и та же отметка приходит в ERP обоими путями с тем же временем.
bool resolveChecked(OtkStore &store, const QueuedRecord &rec, uint64_t &checked_ms, String &detail, String &error) {
    checked_ms = rec.unixMs;
    if (checked_ms == 0 && rec.bootId == store.bootId()) {
        store.unixAtUptime(rec.uptimeMs, checked_ms);
    }
    detail = rec.detail;
    if (checked_ms == 0) {
        if (!store.nowUnixMs(checked_ms)) {
            error = "время не задано: пришлите unixMs";
            return false;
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
    return true;
}
} // namespace

namespace otk {

bool buildSignedRecord(OtkStore &store, const QueuedRecord &rec, JsonObject out, String &error) {
    if (!store.hasKey()) {
        error = "ключ сети не задан: отметку нечем подписать";
        return false;
    }

    uint64_t checked_ms = 0;
    String detail;
    if (!resolveChecked(store, rec, checked_ms, detail, error)) {
        return false;
    }

    const String checked = otk::formatUtc(checked_ms);
    const String device = otk::deviceMac();

    // 🔴 Каноническая форма — PrecheckSignature.Canonical на станции, байт в байт.
    String canonical;
    canonical.reserve(512 + detail.length());
    // PrecheckSignature.NeedsModeFormat: формат /3 — у всякой отметки не вида
    // «params» или с итогом датчика; обычные сверки — /1 и /2, как прежде.
    const bool with_mode = rec.mode != "params" || rec.gps >= 0 || rec.compass >= 0;
    const bool with_master = with_mode || rec.masterId.length() > 0;
    canonical += with_mode ? kFormatTagMode : with_master ? kFormatTagMaster : kFormatTag; canonical += '\n';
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
    if (with_master) {
        canonical += rec.masterId; canonical += '\n';
        canonical += rec.masterName; canonical += '\n';
    }
    if (with_mode) {
        canonical += rec.mode; canonical += '\n';
        canonical += flagText(rec.gps); canonical += '\n';
        canonical += flagText(rec.compass); canonical += '\n';
    }
    canonical += detail;

    String signature;
    if (!otk::hmacSha256Base64(store.key(), 32,
                               reinterpret_cast<const uint8_t *>(canonical.c_str()), canonical.length(),
                               signature)) {
        error = "подпись не вычислена";
        return false;
    }

    JsonObject r = out;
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
    if (rec.masterId.length() > 0) {
        r["masterId"] = rec.masterId;
        r["masterName"] = rec.masterName;
    }
    if (with_mode) {
        r["mode"] = rec.mode;
        putFlag(r, "gps", rec.gps);
        putFlag(r, "compass", rec.compass);
    }
    return true;
}

bool buildErpPrecheck(OtkStore &store, const QueuedRecord &rec, JsonObject out, String &error) {
    uint64_t checked_ms = 0;
    String detail;
    if (!resolveChecked(store, rec, checked_ms, detail, error)) {
        return false;
    }

    // Поля — как ErpPrecheck станции (ARDU_OTK.Shared/Erp/ErpContracts.cs).
    JsonObject r = out;
    r["id"] = rec.id;
    r["board_uid"] = rec.boardUid;
    r["source"] = "esp32";
    r["device_id"] = otk::deviceMac();
    r["verdict"] = rec.verdict;
    r["checked_at"] = otk::formatUtc(checked_ms);
    auto optional = [&r](const char *name, const String &value) {
        if (value.length() > 0) {
            r[name] = value;
        } else {
            r[name] = nullptr;
        }
    };
    optional("reference_id", rec.referenceId);
    optional("reference_hash", rec.referenceHash);
    optional("firmware", rec.firmware);
    optional("board_type", rec.boardType);
    optional("detail", detail);
    optional("master_id", rec.masterId);
    optional("master_name", rec.masterName);
    r["mode"] = rec.mode;
    if (rec.gps >= 0) {
        r["gps"] = rec.gps > 0;
    }
    if (rec.compass >= 0) {
        r["compass"] = rec.compass > 0;
    }
    return true;
}

} // namespace otk
