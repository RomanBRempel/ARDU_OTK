#pragma once

#include <Arduino.h>
#include <WiFi.h>
#include <WiFiUdp.h>

#include "otk_store.h"

// Доставка отметок станции ОТК по Wi‑Fi (docs/esp32-precheck.md, «Сеть станций»).
//
// Тестер ищет станцию своей сети по маякам: шлёт широковещательный запрос
// {"op":"probe","tag"} на порт маяков, станция отвечает ему лично маяком с
// адресом и временем. Затем отметки по одной уходят на её TCP-порт командой
// push; из очереди отметка вычёркивается только после ответа «принято».
class OtkWifi {
public:
    enum class State : uint8_t { OFF, CONNECTING, IDLE, SEARCHING, READY, BACKOFF };

    void begin(OtkStore &store);

    /// busy — тестер занят чтением параметров борта: сеть подождёт.
    void update(bool busy);

    State state() const { return state_; }

private:
    void stop();
    void enter(State next);
    void listenBeacons();
    void sendProbe();
    bool pushOne();

    OtkStore *store_ = nullptr;
    State state_ = State::OFF;
    uint32_t state_ms_ = 0;
    uint32_t probe_ms_ = 0;
    uint32_t station_seen_ms_ = 0;
    uint32_t queue_check_ms_ = 0;
    size_t queue_ = 0;

    String ssid_;
    String password_;
    String tag_;
    IPAddress station_;
    uint16_t station_port_ = 0;
    WiFiUDP udp_;
    bool udp_open_ = false;
};
