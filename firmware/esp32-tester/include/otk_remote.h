#pragma once

#include <Arduino.h>
#include <WiFi.h>

#include "otk_protocol.h"
#include "otk_store.h"

// Управление тестером со станции по сети (docs/esp32-tester-protocol.md,
// «Управление по сети»). Те же команды, что по USB, но каждая подписана
// ключом сети: тестер слушает TCP в цеховой сети, и без подписи перенастроить
// его мог бы кто угодно.
//
// При подключении тестер первой строкой выдаёт случайное число соединения.
// Запрос: "<json>*<hmac>", hmac = HMAC-SHA256(ключ, число + "\n" + json) в hex.
// Номер запроса (seq) в соединении только растёт, поэтому перехваченный
// запрос нельзя повторить ни в этом соединении, ни в следующем.
class OtkRemote {
public:
    static constexpr uint16_t kPort = 47822;

    void begin(OtkStore &store, OtkProtocol &protocol);

    /// connected — Wi‑Fi поднят и канал wifi включён.
    void update(bool connected);

private:
    void accept();
    void handleLine();
    void reply(JsonDocument &resp);
    void drop();

    OtkStore *store_ = nullptr;
    OtkProtocol *protocol_ = nullptr;
    WiFiServer server_{kPort};
    WiFiClient client_;
    bool listening_ = false;

    char nonce_[33] = "";
    int64_t last_seq_ = -1;
    uint32_t last_rx_ms_ = 0;

    static constexpr size_t kLineMax = 4096;
    char line_[kLineMax];
    size_t line_len_ = 0;
    bool overflow_ = false;
};
