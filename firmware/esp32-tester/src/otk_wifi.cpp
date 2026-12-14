#include "otk_wifi.h"

#include <ArduinoJson.h>

#include "otk_records.h"
#include "otk_util.h"

namespace {
constexpr uint16_t kBeaconPort = 47820;            // PrecheckSync.BeaconPort
constexpr uint32_t kConnectTimeoutMs = 20000;
constexpr uint32_t kProbeIntervalMs = 3000;
constexpr uint32_t kSearchTimeoutMs = 30000;
constexpr uint32_t kBackoffMs = 10000;
constexpr uint32_t kStationLifetimeMs = 60000;
constexpr uint32_t kQueueCheckMs = 2000;
constexpr uint32_t kTcpConnectMs = 2000;
constexpr uint32_t kTcpReplyMs = 5000;

const char *stateName(OtkWifi::State s) {
    switch (s) {
        case OtkWifi::State::OFF: return "off";
        case OtkWifi::State::CONNECTING: return "connecting";
        case OtkWifi::State::IDLE: return "idle";
        case OtkWifi::State::SEARCHING: return "searching station";
        case OtkWifi::State::READY: return "ready";
        case OtkWifi::State::BACKOFF: return "backoff";
    }
    return "?";
}
} // namespace

void OtkWifi::begin(OtkStore &store) {
    store_ = &store;
}

void OtkWifi::enter(State next) {
    if (state_ != next) {
        Serial.printf("[WIFI] %s -> %s\n", stateName(state_), stateName(next));
    }
    state_ = next;
    state_ms_ = millis();
}

void OtkWifi::stop() {
    if (udp_open_) {
        udp_.stop();
        udp_open_ = false;
    }
    WiFi.disconnect(true);
    WiFi.mode(WIFI_OFF);
    station_port_ = 0;
    enter(State::OFF);
}

void OtkWifi::update(bool busy) {
    const uint32_t now = millis();
    const bool wanted = store_->transport() == "wifi" && store_->hasKey() && store_->ssid().length() > 0;

    // Канал выключен или сеть сменили на станции — переподключение с нуля.
    if (!wanted || store_->ssid() != ssid_ || store_->wifiPassword() != password_) {
        if (state_ != State::OFF) {
            stop();
        }
        ssid_ = store_->ssid();
        password_ = store_->wifiPassword();
        if (!wanted) {
            return;
        }
    }

    if (now - queue_check_ms_ >= kQueueCheckMs) {
        queue_check_ms_ = now;
        queue_ = store_->queueSize();
    }

    // Сеть нужна, когда есть что отдать или часы ещё не сверены со станцией.
    const bool needed = queue_ > 0 || !store_->timeSynced();

    if (state_ != State::OFF && state_ != State::CONNECTING && state_ != State::BACKOFF &&
        WiFi.status() != WL_CONNECTED) {
        station_port_ = 0;
        enter(State::CONNECTING);
    }

    switch (state_) {
        case State::OFF:
            if (!needed) {
                return;
            }
            WiFi.mode(WIFI_STA);
            WiFi.setAutoReconnect(true);
            WiFi.begin(ssid_.c_str(), password_.length() ? password_.c_str() : nullptr);
            tag_ = otk::networkTag(store_->key());
            enter(State::CONNECTING);
            return;

        case State::CONNECTING:
            if (WiFi.status() == WL_CONNECTED) {
                Serial.printf("[WIFI] connected, ip %s\n", WiFi.localIP().toString().c_str());
                if (!udp_open_) {
                    udp_open_ = udp_.begin(kBeaconPort) == 1;
                }
                enter(needed ? State::SEARCHING : State::IDLE);
            } else if (now - state_ms_ >= kConnectTimeoutMs) {
                Serial.printf("[WIFI] cannot join '%s'\n", ssid_.c_str());
                WiFi.disconnect(false);
                enter(State::BACKOFF);
            }
            return;

        case State::BACKOFF:
            if (now - state_ms_ >= kBackoffMs) {
                if (WiFi.status() == WL_CONNECTED) {
                    enter(needed ? State::SEARCHING : State::IDLE);
                } else {
                    WiFi.begin(ssid_.c_str(), password_.length() ? password_.c_str() : nullptr);
                    enter(State::CONNECTING);
                }
            }
            return;

        case State::IDLE:
            listenBeacons();
            if (needed) {
                enter(station_port_ != 0 && now - station_seen_ms_ < kStationLifetimeMs ? State::READY
                                                                                        : State::SEARCHING);
            }
            return;

        case State::SEARCHING:
            listenBeacons();
            if (station_port_ != 0) {
                enter(State::READY);
                return;
            }
            if (now - probe_ms_ >= kProbeIntervalMs) {
                sendProbe();
            }
            if (now - state_ms_ >= kSearchTimeoutMs) {
                Serial.println("[WIFI] no station answered");
                enter(State::BACKOFF);
            }
            return;

        case State::READY:
            listenBeacons();
            if (queue_ == 0) {
                enter(State::IDLE);
                return;
            }
            if (busy) {
                return;
            }
            if (pushOne()) {
                queue_ = store_->queueSize();
            } else {
                station_port_ = 0;
                enter(State::BACKOFF);
            }
            return;
    }
}

void OtkWifi::sendProbe() {
    probe_ms_ = millis();
    if (!udp_open_) {
        return;
    }

    JsonDocument doc;
    doc["v"] = 1;
    doc["op"] = "probe";
    doc["tag"] = tag_;
    String text;
    serializeJson(doc, text);

    udp_.beginPacket(IPAddress(255, 255, 255, 255), kBeaconPort);
    udp_.write(reinterpret_cast<const uint8_t *>(text.c_str()), text.length());
    udp_.endPacket();
}

void OtkWifi::listenBeacons() {
    if (!udp_open_) {
        return;
    }

    while (int size = udp_.parsePacket()) {
        char buffer[1024];
        const int len = udp_.read(buffer, sizeof(buffer) - 1);
        if (len <= 0 || size > static_cast<int>(sizeof(buffer) - 1)) {
            continue;
        }
        buffer[len] = '\0';

        JsonDocument doc;
        if (deserializeJson(doc, buffer, len) != DeserializationError::Ok) {
            continue;
        }

        // Маяк чужой сети и запросы других тестеров не интересны.
        if (tag_ != (doc["tag"] | "") || String(doc["op"] | "") != "beacon") {
            continue;
        }

        const uint16_t port = doc["port"] | 0;
        if (port == 0) {
            continue;
        }

        const bool fresh = station_port_ == 0;
        station_ = udp_.remoteIP();
        station_port_ = port;
        station_seen_ms_ = millis();

        const uint64_t unix_ms = doc["unixMs"] | static_cast<uint64_t>(0);
        if (unix_ms != 0 && !store_->timeSynced()) {
            store_->syncTime(unix_ms);
            Serial.println("[WIFI] clock synced from station");
        }

        if (fresh) {
            Serial.printf("[WIFI] station %s:%u\n", station_.toString().c_str(), port);
        }
    }
}

bool OtkWifi::pushOne() {
    QueuedRecord rec;
    if (!store_->oldest(rec)) {
        queue_ = 0;
        return true;
    }

    JsonDocument request;
    request["op"] = "push";
    request["tag"] = tag_;
    String error;
    if (!otk::buildSignedRecord(*store_, rec, request["record"].to<JsonObject>(), error)) {
        Serial.printf("[WIFI] record %s not signed: %s\n", rec.id.c_str(), error.c_str());
        return false;
    }

    WiFiClient client;
    if (!client.connect(station_, station_port_, kTcpConnectMs)) {
        Serial.printf("[WIFI] station %s:%u unreachable\n", station_.toString().c_str(), station_port_);
        return false;
    }

    serializeJson(request, client);
    client.print('\n');
    client.setTimeout(kTcpReplyMs / 1000);
    const String line = client.readStringUntil('\n');
    client.stop();

    JsonDocument reply;
    if (deserializeJson(reply, line) != DeserializationError::Ok || !(reply["ok"] | false)) {
        Serial.printf("[WIFI] record %s rejected: %s\n", rec.id.c_str(),
                      reply["error"].is<const char *>() ? reply["error"].as<const char *>() : "no reply");
        return false;
    }

    store_->remove(rec.id);
    Serial.printf("[WIFI] record %s delivered\n", rec.id.c_str());
    return true;
}
