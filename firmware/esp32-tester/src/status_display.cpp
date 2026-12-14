#include "status_display.h"
#include <stdio.h>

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
        default:                          snprintf(line, len, "REF: -"); break;
    }
}

void StatusDisplay::updateLeds(const FcCheckResult &res, const PrecheckView &pre, uint32_t now) {
    const uint8_t br = RGB_LED_BRIGHTNESS;

    // Итог предпроверки важнее состояния связи: ради него тестер и подключают.
    if (res.status == CheckStatus::ARDUPILOT_OK) {
        if (pre.phase == PrecheckPhase::FAIL || pre.phase == PrecheckPhase::ERROR) {
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, true);
            setDiscreteLed(PIN_LED_WAIT, false);
            setRgb(br, 0, 0);
            return;
        }
        if (pre.phase == PrecheckPhase::WAIT_VERSION || pre.phase == PrecheckPhase::READING) {
            const bool blink = ((now / 250) % 2) == 0;
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, false);
            setDiscreteLed(PIN_LED_WAIT, blink);
            setRgb(0, blink ? br : 0, blink ? br : 0);
            return;
        }
    }

    switch (res.status) {
        case CheckStatus::WAIT_USB: {
            // Медленное мигание синим: ожидание подключения полетного контроллера
            const bool pulse = (now % 1500) < 400;
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, false);
            setDiscreteLed(PIN_LED_WAIT, pulse);
            setRgb(0, 0, pulse ? br : 0);
            break;
        }

        case CheckStatus::PROBING_MAVLINK: {
            // Быстрое мигание желтым: USB подключен, ждем MAVLink HEARTBEAT
            const bool blink = ((now / 150) % 2) == 0;
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, false);
            setDiscreteLed(PIN_LED_WAIT, blink);
            setRgb(blink ? br : 0, blink ? br : 0, 0);
            break;
        }

        case CheckStatus::ARDUPILOT_OK: {
            // Постоянный зеленый: ArduPilot подтвержден
            setDiscreteLed(PIN_LED_OK, true);
            setDiscreteLed(PIN_LED_ERR, false);
            setDiscreteLed(PIN_LED_WAIT, false);
            setRgb(0, br, 0);
            break;
        }

        case CheckStatus::ERR_LINK_LOST: {
            // Частое мигание красным: потеряна связь MAVLink
            const bool blink = ((now / 200) % 2) == 0;
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, blink);
            setDiscreteLed(PIN_LED_WAIT, false);
            setRgb(blink ? br : 0, 0, 0);
            break;
        }

        case CheckStatus::ERR_NOT_CDC:
        case CheckStatus::ERR_NO_MAVLINK:
        case CheckStatus::ERR_NOT_ARDUPILOT:
        default: {
            // Постоянный красный: ошибка проверки (не ArduPilot / нет MAVLink / не CDC)
            setDiscreteLed(PIN_LED_OK, false);
            setDiscreteLed(PIN_LED_ERR, true);
            setDiscreteLed(PIN_LED_WAIT, false);
            setRgb(br, 0, 0);
            break;
        }
    }
}

void StatusDisplay::updateOled(const FcCheckResult &res, const PrecheckView &pre, uint32_t now) {
#if ENABLE_OLED
    if (!oled_ready_) {
        return;
    }

    const bool status_changed = (res.status != last_drawn_status_);
    const bool hb_changed = (res.hb_count != last_drawn_hb_);
    const bool pre_changed = (pre.phase != last_drawn_pre_) || (pre.received != last_drawn_received_);
    if (!status_changed && !hb_changed && !pre_changed && (now - last_oled_ms_ < 250)) {
        return;
    }
    last_oled_ms_ = now;
    last_drawn_status_ = res.status;
    last_drawn_hb_ = res.hb_count;
    last_drawn_pre_ = pre.phase;
    last_drawn_received_ = pre.received;

    oled_.clearDisplay();

    // Верхняя полоса заголовка (инверсная)
    oled_.fillRect(0, 0, OLED_WIDTH, 11, SSD1306_WHITE);
    oled_.setTextColor(SSD1306_BLACK);
    oled_.setTextSize(1);
    oled_.setCursor(3, 2);
    oled_.print("ARDU FC TESTER");

    // Индикатор сердцебиения в правом верхнем углу
    if (res.status == CheckStatus::ARDUPILOT_OK) {
        if ((now - res.last_hb_ms) < 400) {
            oled_.fillCircle(120, 5, 3, SSD1306_BLACK);
        } else {
            oled_.drawCircle(120, 5, 3, SSD1306_BLACK);
        }
    }

    oled_.setTextColor(SSD1306_WHITE);
    char line[32];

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
            uint32_t elapsed_s = (now - res.usb_connected_ms) / 1000;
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
