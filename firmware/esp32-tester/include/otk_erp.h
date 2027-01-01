#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>

#include "otk_store.h"

// Отметки прямо в ERP, когда ни одной станции сети нет (решение 2026-12-19;
// docs/esp32-tester-protocol.md, «Отправка в ERP напрямую»).
//
// Обычный путь отметки — станция (push по Wi‑Fi, next/ack по кабелю), она же
// пересылает её в ERP. Тестер в цехе без станции копил бы отметки, и слесарь с
// ботом их не видел бы. Поэтому тестер с токеном ERP (блок «Тестеры ОТК» в ERP,
// токен кладёт станция по кабелю), не слыша станций ERP_FALLBACK_MS, сам шлёт
// неотправленные отметки POST /api/otk/ingest/tester-prechecks. Отметка из
// очереди при этом не уходит: станция получит её как обычно, ERP повтор по GUID
// отбрасывает. Отправленное помечает курсор erpSeq.
class OtkErp {
public:
    void begin(OtkStore &store) { store_ = &store; }

    /// Вызывается из цикла Wi‑Fi под блокировкой; на время HTTPS отпускает её.
    /// online — тестер в сети Wi‑Fi; station_lost — станций не слышно ERP_FALLBACK_MS;
    /// busy — тестер читает параметры борта, отправка подождёт.
    void update(bool online, bool station_lost, bool busy);

    /// Для hello: url, tokenSet, pending (не отправлено напрямую), active
    /// (станций нет — шлёт сам), sentAt (UTC мс последней принятой пачки), error.
    void describe(JsonObject out);

private:
    bool ensureTime(uint32_t now);
    bool sendBatch();

    OtkStore *store_ = nullptr;
    bool active_ = false;
    bool sntp_started_ = false;
    uint32_t try_ms_ = 0;
    bool failed_ = false;
    bool idle_ = false;
    uint64_t sent_at_ = 0;
    String error_;
    String token_seen_;   // токен сменили — пауза после ошибки не ждёт
};
