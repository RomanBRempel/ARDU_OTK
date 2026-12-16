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
//
// Новое соединение сначала ждёт в стороне (одно, kAuthTimeoutMs): действующее
// уступает ему место только после первой верно подписанной строки. Иначе любой
// в цеховой сети одним TCP-подключением обрывал бы сеанс станции — и обновление
// прошивки посреди записи.
class OtkRemote {
public:
    static constexpr uint16_t kPort = 47822;

    void begin(OtkStore &store, OtkProtocol &protocol);

    /// connected — Wi‑Fi поднят и канал wifi включён.
    void update(bool connected);

private:
    static constexpr size_t kLineMax = 4096;

    struct Session {
        WiFiClient client;
        bool open = false;
        char nonce[33] = "";
        int64_t last_seq = -1;
        uint32_t last_rx_ms = 0;
        char line[kLineMax];
        size_t line_len = 0;
        bool overflow = false;
    };

    void accept();
    void pump(Session &s);
    void handleLine(Session &s);
    void reply(Session &s, JsonDocument &resp);
    void drop(Session &s);

    OtkStore *store_ = nullptr;
    OtkProtocol *protocol_ = nullptr;
    WiFiServer server_{kPort};
    bool listening_ = false;

    Session sessions_[2];
    Session *active_ = &sessions_[0];   // подписанный сеанс станции
    Session *pending_ = &sessions_[1];  // новое соединение до первой подписанной строки
};
