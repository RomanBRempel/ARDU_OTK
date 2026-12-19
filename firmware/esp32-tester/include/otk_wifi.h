#pragma once

#include <Arduino.h>
#include <WiFi.h>
#include <WiFiUdp.h>

#include "otk_erp.h"
#include "otk_store.h"
#include "precheck.h"

// Тестер в Wi‑Fi (docs/esp32-tester-protocol.md, «Тестер в сети»).
//
// Тестер в канале wifi держит сеть всегда: станции управляют им по сети
// (OtkRemote). Раз в kAnnounceMs он рассылает о себе запрос {"op":"probe",...}
// с именем, прошивкой, эталоном и очередью — по нему станции ведут список
// тестеров, — и станция отвечает ему лично маяком с адресом и временем.
// Отметки по одной уходят на её TCP-порт командой push; из очереди отметка
// вычёркивается только после ответа «принято».
class OtkWifi {
public:
    enum class State : uint8_t { OFF, CONNECTING, IDLE, SEARCHING, READY, BACKOFF };

    void begin(OtkStore &store, const Precheck &precheck);

    /// busy — тестер занят чтением параметров борта: сеть подождёт.
    void update(bool busy);

    State state() const { return state_; }

    /// Подключён к сети: можно принимать команды станции.
    bool connected() const;

    /// Отправка в ERP напрямую, когда станций нет (otk_erp.h).
    OtkErp &erp() { return erp_; }

private:
    void stop();
    void enter(State next);
    void listenBeacons();
    void sendProbe();
    void handleTrial(uint32_t now);
    bool pushOne();

    OtkStore *store_ = nullptr;
    const Precheck *precheck_ = nullptr;
    State state_ = State::OFF;
    uint32_t state_ms_ = 0;
    uint32_t probe_ms_ = 0;
    uint32_t station_seen_ms_ = 0;
    uint32_t queue_check_ms_ = 0;
    uint32_t join_started_ms_ = 0;
    size_t queue_ = 0;

    String ssid_;
    String password_;
    String tag_;
    IPAddress station_;
    uint16_t station_port_ = 0;
    OtkErp erp_;
    WiFiUDP udp_;
    bool udp_open_ = false;
};
