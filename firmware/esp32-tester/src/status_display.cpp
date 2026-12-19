#include <string.h>
#include "status_display.h"
#include "otk_util.h"
#include <stdio.h>
#include <ctype.h>

namespace {
void writeOnboardRgb(uint8_t pin, uint8_t r, uint8_t g, uint8_t b) {
#if ENABLE_ONBOARD_RGB
  #if defined(ESP_ARDUINO_VERSION_MAJOR) && (ESP_ARDUINO_VERSION_MAJOR >= 3)
    rgbLedWrite(pin, r, g, b);
  #else
    neopixelWrite(pin, r, g, b);
  #endif
#else
    (void)pin;
    (void)r;
    (void)g;
    (void)b;
#endif
}
} // namespace

void StatusDisplay::begin() {
    if (PIN_LED_OK >= 0) {
        pinMode(PIN_LED_OK, OUTPUT);
        setDiscreteLed(PIN_LED_OK, false);
    }
    if (PIN_LED_ERR >= 0) {
        pinMode(PIN_LED_ERR, OUTPUT);
        setDiscreteLed(PIN_LED_ERR, false);
    }
    if (PIN_LED_WAIT >= 0) {
        pinMode(PIN_LED_WAIT, OUTPUT);
        setDiscreteLed(PIN_LED_WAIT, false);
    }

#if ENABLE_ONBOARD_RGB
  #ifdef RGB_PWR
    pinMode(RGB_PWR, OUTPUT);
    digitalWrite(RGB_PWR, HIGH);
  #endif
    setRgb(0, 0, 0);
#endif

#if ENABLE_OLED
    Wire.begin(PIN_I2C_SDA, PIN_I2C_SCL);
    if (oled_.begin(SSD1306_SWITCHCAPVCC, OLED_I2C_ADDR)) {
        oled_ready_ = true;
        oled_.clearDisplay();
        oled_.setTextColor(SSD1306_WHITE);
        oled_.setTextWrap(false);
        oled_.setTextSize(1);
        oled_.setCursor(10, 20);
        oled_.println("ARDU FC TESTER");
        oled_.setCursor(10, 36);
        oled_.println("Starting USB Host...");
        oled_.display();
        Serial.printf("[OLED] SSD1306 initialized (SDA=%d, SCL=%d, addr=0x%02X)\n",
                      PIN_I2C_SDA, PIN_I2C_SCL, OLED_I2C_ADDR);
    } else {
        oled_ready_ = false;
        Serial.printf("[OLED] SSD1306 not detected at 0x%02X (LED + Serial mode)\n",
                      OLED_I2C_ADDR);
    }
#endif
}

void StatusDisplay::setDiscreteLed(int pin, bool on) {
    if (pin < 0) {
        return;
    }
    const uint8_t level = (LED_ACTIVE_HIGH ? (on ? HIGH : LOW) : (on ? LOW : HIGH));
    digitalWrite(pin, level);
}

void StatusDisplay::setRgb(uint8_t r, uint8_t g, uint8_t b) {
#if ENABLE_ONBOARD_RGB
    if (r == last_r_ && g == last_g_ && b == last_b_) {
        return;
    }
    last_r_ = r;
    last_g_ = g;
    last_b_ = b;
    writeOnboardRgb(PIN_RGB_LED, r, g, b);
#else
    (void)r;
    (void)g;
    (void)b;
#endif
}

void StatusDisplay::update(const FcCheckResult &res, const PrecheckView &pre) {
    const uint32_t now = millis();
    updateLeds(res, pre, now);
    updateOled(res, pre, now);
}

void StatusDisplay::precheckLine(const PrecheckView &pre, char *line, size_t len) {
    switch (pre.phase) {
        case PrecheckPhase::NO_REFERENCE: snprintf(line, len, "REF: not loaded"); break;
        case PrecheckPhase::WAIT_VERSION: snprintf(line, len, "REF: waiting UID"); break;
        case PrecheckPhase::READING:      snprintf(line, len, "REF: read %u/%u", pre.received, pre.total); break;
        case PrecheckPhase::PASS:         snprintf(line, len, "REF: PASS"); break;
        case PrecheckPhase::FAIL:         snprintf(line, len, "REF: FAIL (%u)", pre.mismatches); break;
        case PrecheckPhase::ERROR:        snprintf(line, len, "REF: %.16s", pre.message); break;
        case PrecheckPhase::SERVICE:      snprintf(line, len, "SVC: GPS+MAG wait"); break;
        case PrecheckPhase::SERVICE_PASS:
        case PrecheckPhase::SERVICE_FAIL:
            snprintf(line, len, "SVC GPS:%s MAG:%s", pre.gps > 0 ? "yes" : "no", pre.compass > 0 ? "yes" : "no");
            break;
        case PrecheckPhase::ESC_CONNECT:  snprintf(line, len, "ESC: %.16s", pre.message[0] ? pre.message : "connect"); break;
        // Фаза ESC — сводка по слотам; message — что идёт сейчас или последняя ошибка слота.
        case PrecheckPhase::ESC_WAIT:     snprintf(line, len, "ESC: %.16s", pre.message[0] ? pre.message : "wait"); break;
        case PrecheckPhase::ESC_CHECK:    snprintf(line, len, "ESC: %.16s", pre.message[0] ? pre.message : "check"); break;
        case PrecheckPhase::ESC_PASS:     snprintf(line, len, "ESC ok %.14s", pre.message); break;
        case PrecheckPhase::ESC_FAIL:     snprintf(line, len, "ESC FAIL %.13s", pre.message); break;
        case PrecheckPhase::ESC_ERROR:    snprintf(line, len, "ESC: %.16s", pre.message); break;
        default:                          snprintf(line, len, "REF: -"); break;
    }
}

// Сигнал выбирает ledSignal (precheck.cpp) — та же таблица, по которой станция
// называет причину словами: индикатор и станция не могут разойтись.
void StatusDisplay::updateLeds(const FcCheckResult &res, const PrecheckView &pre, uint32_t now) {
    const LedSignal signal = ledSignal(res, pre);
    bool on = true;
    if (signal.blink == LedBlink::SLOW) {
        on = (now % 1000) < 500;
    } else if (signal.blink == LedBlink::FAST) {
        on = ((now / 120) % 2) == 0;
    }

    const uint16_t br = RGB_LED_BRIGHTNESS;
    setRgb(on ? br * signal.r / 4 : 0, on ? br * signal.g / 4 : 0, on ? br * signal.b / 4 : 0);

    // Дискретные светодиоды (если распаяны) различают меньше; основной индикатор — RGB.
    const bool good = strncmp(signal.code, "green", 5) == 0;
    const bool waiting = signal.code[0] == 'c' || signal.code[0] == 'y' || signal.code[0] == 'b';
    setDiscreteLed(PIN_LED_OK, good && on);
    setDiscreteLed(PIN_LED_ERR, !good && !waiting && on);
    setDiscreteLed(PIN_LED_WAIT, waiting && on);
}

void StatusDisplay::updateOled(const FcCheckResult &res, const PrecheckView &pre, uint32_t now) {
#if ENABLE_OLED
    if (!oled_ready_) {
        return;
    }

    const bool status_changed = (res.status != last_drawn_status_);
    const bool hb_changed = (res.hb_count != last_drawn_hb_);
    const bool pre_changed = (pre.phase != last_drawn_pre_) || (pre.received != last_drawn_received_);
    // Смена состояния рисуется сразу; счётчики (HEARTBEAT, принятые параметры)
    // — не чаще 4 раз в секунду. Полная перерисовка по I2C занимает ~90 мс:
    // на каждом принятом параметре цикл замедлялся так, что буфер USB
    // переполнялся посреди чтения таблицы и вместе с байтами терял HEARTBEAT.
    const bool mode_changed = strcmp(pre.mode, last_drawn_mode_) != 0;
    const bool phase_changed = status_changed || mode_changed || (pre.phase != last_drawn_pre_) ||
                               (pre.rev != last_drawn_rev_);
    if (!phase_changed && (!(hb_changed || pre_changed) || otk::since(now, last_oled_ms_) < 250)) {
        return;
    }
    last_oled_ms_ = now;
    last_drawn_status_ = res.status;
    last_drawn_hb_ = res.hb_count;
    last_drawn_pre_ = pre.phase;
    last_drawn_received_ = pre.received;
    strncpy(last_drawn_mode_, pre.mode, sizeof(last_drawn_mode_) - 1);
    last_drawn_rev_ = pre.rev;

    oled_.clearDisplay();

    // Верхняя полоса заголовка (инверсная)
    oled_.fillRect(0, 0, OLED_WIDTH, 11, SSD1306_WHITE);
    oled_.setTextColor(SSD1306_BLACK);
    oled_.setTextSize(1);
    oled_.setCursor(3, 2);
    oled_.print("ARDU FC TESTER");

    // Режим тестера — постоянно, справа в заголовке: FC / ESC / GPS.
    char mode[4];
    for (size_t i = 0; i < sizeof(mode); ++i) {
        mode[i] = static_cast<char>(toupper(static_cast<unsigned char>(pre.mode[i])));
    }
    mode[sizeof(mode) - 1] = '\0';
    oled_.setCursor(96, 2);
    oled_.print(mode);

    // Индикатор сердцебиения в правом верхнем углу
    if (res.status == CheckStatus::ARDUPILOT_OK) {
        if (otk::since(now, res.last_hb_ms) < 400) {
            oled_.fillCircle(120, 5, 3, SSD1306_BLACK);
        } else {
            oled_.drawCircle(120, 5, 3, SSD1306_BLACK);
        }
    }

    oled_.setTextColor(SSD1306_WHITE);
    char line[32];

    // Режим ESC: полётник тестер не проверяет, показывать его состояние незачем.
    //   ESC AM32 via FC
    //   1+ 2F 3. 4~ 5- 6- 7- 8-     слоты: + годен, F не годен, ~ идёт, . ждёт, S образец, - пусто
    //   ESC: 3 write                что делается / причина / power?
    //   ok 5 / fail 1               отметок с входа в режим
    if (isEscPhase(pre.phase)) {
        oled_.setCursor(0, 16);
        snprintf(line, sizeof(line), "ESC AM32 via %s",
                 strcmp(pre.esc_via, "fc") == 0 ? "FC" : strcmp(pre.esc_via, "direct") == 0 ? "wire" : "-");
        oled_.println(line);
        // Слоты — по 16 точек на слот: 8 слотов на всю ширину 128.
        const size_t slots = strlen(pre.esc_slots);
        for (size_t i = 0; i < slots; ++i) {
            oled_.setCursor(static_cast<int16_t>(i * 16), 28);
            snprintf(line, sizeof(line), "%u%c", static_cast<unsigned>(i + 1), pre.esc_slots[i]);
            oled_.print(line);
        }
        oled_.setCursor(0, 40);
        if (pre.phase == PrecheckPhase::ESC_WAIT && pre.message[0] == '\0') {
            oled_.println("ESC: connect + power");
        } else {
            precheckLine(pre, line, sizeof(line));
            oled_.println(line);
        }
        oled_.setCursor(0, 52);
        snprintf(line, sizeof(line), "ok %u / fail %u", pre.esc_ok, pre.esc_failed);
        oled_.println(line);
        oled_.display();
        return;
    }

    switch (res.status) {
        case CheckStatus::WAIT_USB:
            oled_.setCursor(0, 18);
            oled_.println("Status: WAITING USB");
            oled_.setCursor(0, 32);
            oled_.println("Connect ArduPilot FC");
            oled_.setCursor(0, 44);
            oled_.println("to ESP USB-OTG port");
            break;

        case CheckStatus::PROBING_MAVLINK: {
            uint32_t elapsed_s = otk::since(now, res.usb_connected_ms) / 1000;
            oled_.setCursor(0, 16);
            snprintf(line, sizeof(line), "USB %04X:%04X", res.usb_vid, res.usb_pid);
            oled_.println(line);

            oled_.setCursor(0, 28);
            oled_.println("Waiting MAVLink...");

            oled_.setCursor(0, 40);
            snprintf(line, sizeof(line), "Time: %lus / %us",
                     static_cast<unsigned long>(elapsed_s),
                     static_cast<unsigned>(MAVLINK_DETECT_TIMEOUT_MS / 1000));
            oled_.println(line);

            oled_.setCursor(0, 52);
            snprintf(line, sizeof(line), "RX bytes: %lu", static_cast<unsigned long>(res.rx_bytes));
            oled_.println(line);
            break;
        }

        case CheckStatus::ARDUPILOT_OK:
            oled_.setCursor(0, 14);
            snprintf(line, sizeof(line), "ARDUPILOT: OK (ID:%u)", res.sysid);
            oled_.println(line);

            oled_.setCursor(0, 24);
            snprintf(line, sizeof(line), "Type: %s", ArduPilotChecker::mavTypeName(res.mav_type));
            oled_.println(line);

            oled_.setCursor(0, 34);
            if (res.has_version) {
                snprintf(line, sizeof(line), "Ver : %s", res.fw_version_str);
            } else if (res.banner[0] != '\0') {
                snprintf(line, sizeof(line), "%.21s", res.banner);
            } else {
                snprintf(line, sizeof(line), "Ver : requesting...");
            }
            oled_.println(line);

            // Строка режима уступила место предпроверке: на стапеле важен вердикт.
            oled_.setCursor(0, 44);
            precheckLine(pre, line, sizeof(line));
            oled_.println(line);

            oled_.setCursor(0, 54);
            snprintf(line, sizeof(line), "%s  HB:%lu",
                     res.armed ? "ARMED" : ArduPilotChecker::systemStatusName(res.system_status),
                     static_cast<unsigned long>(res.hb_count));
            oled_.println(line);
            break;

        case CheckStatus::ERR_NOT_CDC:
            oled_.setCursor(0, 16);
            oled_.println("CHECK FAILED!");
            oled_.setCursor(0, 28);
            oled_.println("Not USB CDC-ACM");
            oled_.setCursor(0, 42);
            snprintf(line, sizeof(line), "USB %04X:%04X", res.usb_vid, res.usb_pid);
            oled_.println(line);
            break;

        case CheckStatus::ERR_NO_MAVLINK:
            oled_.setCursor(0, 16);
            oled_.println("CHECK FAILED!");
            oled_.setCursor(0, 28);
            oled_.println("No MAVLink HEARTBEAT");
            oled_.setCursor(0, 40);
            snprintf(line, sizeof(line), "USB %04X:%04X", res.usb_vid, res.usb_pid);
            oled_.println(line);
            oled_.setCursor(0, 52);
            snprintf(line, sizeof(line), "RX bytes: %lu", static_cast<unsigned long>(res.rx_bytes));
            oled_.println(line);
            break;

        case CheckStatus::ERR_NOT_ARDUPILOT:
            oled_.setCursor(0, 16);
            oled_.println("NOT ARDUPILOT!");
            oled_.setCursor(0, 28);
            snprintf(line, sizeof(line), "FW: %s (%u)",
                     ArduPilotChecker::autopilotName(res.autopilot), res.autopilot);
            oled_.println(line);
            oled_.setCursor(0, 40);
            snprintf(line, sizeof(line), "Type: %s", ArduPilotChecker::mavTypeName(res.mav_type));
            oled_.println(line);
            oled_.setCursor(0, 52);
            snprintf(line, sizeof(line), "USB %04X:%04X", res.usb_vid, res.usb_pid);
            oled_.println(line);
            break;

        case CheckStatus::ERR_LINK_LOST:
            oled_.setCursor(0, 16);
            oled_.println("LINK LOST!");
            oled_.setCursor(0, 28);
            oled_.println("No HEARTBEAT > 4s");
            oled_.setCursor(0, 42);
            snprintf(line, sizeof(line), "Last HB cnt: %lu", static_cast<unsigned long>(res.hb_count));
            oled_.println(line);
            break;
    }

    oled_.display();
#else
    (void)res;
    (void)now;
#endif
}
