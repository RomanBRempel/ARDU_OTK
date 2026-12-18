#pragma once

#include <Arduino.h>
#include "ardupilot_checker.h"
#include "precheck.h"
#include "config.h"

#if ENABLE_OLED
#include <Wire.h>
#include <Adafruit_GFX.h>
#include <Adafruit_SSD1306.h>
#endif

class StatusDisplay {
public:
    void begin();
    void update(const FcCheckResult &res, const PrecheckView &pre);

private:
    void setDiscreteLed(int pin, bool on);
    void setRgb(uint8_t r, uint8_t g, uint8_t b);
    void updateLeds(const FcCheckResult &res, const PrecheckView &pre, uint32_t now);
    void updateOled(const FcCheckResult &res, const PrecheckView &pre, uint32_t now);
    static void precheckLine(const PrecheckView &pre, char *line, size_t len);

    uint8_t last_r_ = 255;
    uint8_t last_g_ = 255;
    uint8_t last_b_ = 255;

    bool oled_ready_ = false;
    uint32_t last_oled_ms_ = 0;
    CheckStatus last_drawn_status_ = CheckStatus::WAIT_USB;
    uint32_t last_drawn_hb_ = 0;
    PrecheckPhase last_drawn_pre_ = PrecheckPhase::IDLE;
    uint16_t last_drawn_received_ = 0;
    char last_drawn_mode_[4] = "";
    uint16_t last_drawn_rev_ = 0;

#if ENABLE_OLED
    Adafruit_SSD1306 oled_{OLED_WIDTH, OLED_HEIGHT, &Wire, -1};
#endif
};
