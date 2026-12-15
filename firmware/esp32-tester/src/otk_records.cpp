#include "otk_records.h"

#include "otk_util.h"

namespace {
constexpr const char *kFormatTag = "ardu-otk-precheck/1";           // PrecheckSignature.FormatTag
constexpr const char *kFormatTagMaster = "ardu-otk-precheck/2";     // PrecheckSignature.FormatTagWithMaster
} // namespace

namespace otk {

bool buildSignedRecord(OtkStore &store, const QueuedRecord &rec, JsonObject out, String &error) {
    if (!store.hasKey()) {
        error = "ключ сети не задан: отметку нечем подписать";
        return false;
    }

    // Время проверки: записанное, вычисленное по этой загрузке или неизвестное.
    uint64_t checked_ms = rec.unixMs;
    if (checked_ms == 0 && rec.bootId == store.bootId()) {
        store.unixAtUptime(rec.uptimeMs, checked_ms);
    }
    String detail = rec.detail;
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

    const String checked = otk::formatUtc(checked_ms);
    const String device = otk::deviceMac();

    // 🔴 Каноническая форма — PrecheckSignature.Canonical на станции, байт в байт.
    String canonical;
    canonical.reserve(512 + detail.length());
    const bool with_master = rec.masterId.length() > 0;
    canonical += with_master ? kFormatTagMaster : kFormatTag; canonical += '\n';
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
    if (with_master) {
        r["masterId"] = rec.masterId;
        r["masterName"] = rec.masterName;
    }
    return true;
}

} // namespace otk
