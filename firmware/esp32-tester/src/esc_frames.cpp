#include "esc_frames.h"

#include <stdio.h>
#include <string.h>

namespace esc {

// --- CRC -------------------------------------------------------------------

uint16_t crc16Xmodem(const uint8_t *data, size_t len, uint16_t crc) {
    for (size_t i = 0; i < len; ++i) {
        crc ^= static_cast<uint16_t>(data[i]) << 8;
        for (int bit = 0; bit < 8; ++bit) {
            crc = (crc & 0x8000) ? static_cast<uint16_t>((crc << 1) ^ 0x1021) : static_cast<uint16_t>(crc << 1);
        }
    }
    return crc;
}

uint16_t blCrc16(const uint8_t *data, size_t len, uint16_t crc) {
    // Betaflight ByteCrc: сдвиг вправо, полином 0xA001 при несовпадении младших битов.
    for (size_t i = 0; i < len; ++i) {
        uint8_t xb = data[i];
        for (int bit = 0; bit < 8; ++bit) {
            if (((xb & 0x01) ^ (crc & 0x0001)) != 0) {
                crc = static_cast<uint16_t>((crc >> 1) ^ 0xA001);
            } else {
                crc = static_cast<uint16_t>(crc >> 1);
            }
            xb >>= 1;
        }
    }
    return crc;
}

// --- MSP v1 ----------------------------------------------------------------

size_t mspRequest(uint8_t cmd, const uint8_t *data, uint8_t len, uint8_t *out, size_t cap) {
    const size_t total = 6u + len;
    if (out == nullptr || cap < total) {
        return 0;
    }
    out[0] = '$';
    out[1] = 'M';
    out[2] = '<';
    out[3] = len;
    out[4] = cmd;
    uint8_t sum = static_cast<uint8_t>(len ^ cmd);
    for (uint8_t i = 0; i < len; ++i) {
        out[5 + i] = data[i];
        sum ^= data[i];
    }
    out[5 + len] = sum;
    return total;
}

bool mspStatusArmed(const uint8_t *data, size_t len, bool &armed) {
    if (data == nullptr || len < 10) {
        return false;
    }
    const uint32_t flags = static_cast<uint32_t>(data[6]) | (static_cast<uint32_t>(data[7]) << 8) |
                           (static_cast<uint32_t>(data[8]) << 16) | (static_cast<uint32_t>(data[9]) << 24);
    armed = (flags & 1u) != 0;
    return true;
}

uint8_t passthroughSlots(const uint8_t *data, size_t len, uint8_t max_slots) {
    if (data == nullptr || len < 1) {
        return 0;
    }
    return data[0] > max_slots ? max_slots : data[0];
}

void MspParser::reset() {
    st_ = St::IDLE;
    error_ = false;
    len_ = cmd_ = pos_ = sum_ = 0;
}

bool MspParser::feed(uint8_t b) {
    switch (st_) {
        case St::IDLE:
            if (b == '$') st_ = St::M;
            return false;
        case St::M:
            st_ = b == 'M' ? St::DIR : (b == '$' ? St::M : St::IDLE);
            return false;
        case St::DIR:
            if (b == '>' || b == '!') {
                error_ = b == '!';
                st_ = St::LEN;
            } else {
                // Не ответ ("$M<" — эхо запроса, или чужие байты): ищем дальше.
                st_ = b == '$' ? St::M : St::IDLE;
            }
            return false;
        case St::LEN:
            len_ = b;
            sum_ = b;
            st_ = St::CMD;
            return false;
        case St::CMD:
            cmd_ = b;
            sum_ ^= b;
            pos_ = 0;
            st_ = len_ == 0 ? St::SUM : St::DATA;
            return false;
        case St::DATA:
            data_[pos_++] = b;
            sum_ ^= b;
            if (pos_ >= len_) st_ = St::SUM;
            return false;
        case St::SUM:
            st_ = St::IDLE;
            // Неверная сумма — случайное "$M>" внутри MAVLink-кадра: не ответ.
            return b == sum_;
    }
    return false;
}

// --- 4-way interface ---------------------------------------------------------

size_t fourWayRequest(uint8_t cmd, uint16_t addr, const uint8_t *params, uint16_t len, uint8_t *out, size_t cap) {
    if (out == nullptr || len == 0 || len > 256 || cap < 7u + len) {
        return 0;
    }
    out[0] = k4wRequestStart;
    out[1] = cmd;
    out[2] = static_cast<uint8_t>(addr >> 8);
    out[3] = static_cast<uint8_t>(addr & 0xFF);
    out[4] = static_cast<uint8_t>(len == 256 ? 0 : len);
    if (params != nullptr) {
        memcpy(out + 5, params, len);
    } else {
        memset(out + 5, 0, len);
    }
    const uint16_t crc = crc16Xmodem(out, 5u + len);
    out[5 + len] = static_cast<uint8_t>(crc >> 8);
    out[6 + len] = static_cast<uint8_t>(crc & 0xFF);
    return 7u + len;
}

bool FourWayParser::feed(uint8_t b) {
    if (n_ == 0 && b != k4wReplyStart) {
        return false;
    }
    buf_[n_++] = b;
    // Команды 4-way — 0x30..0x3F: иное после 0x2E — ложное начало. Иначе случайный
    // байт длины заставил бы ждать до 256 байт, пропуская настоящий ответ.
    if (n_ == 2 && (buf_[1] < 0x30 || buf_[1] > 0x3F)) {
        resync();
        return false;
    }
    return tryFrame();
}

bool FourWayParser::tryFrame() {
    for (;;) {
        if (n_ < 5) {
            return false;
        }
        const size_t data_len = buf_[4] == 0 ? 256 : buf_[4];
        const size_t total = 5 + data_len + 3;
        if (n_ < total) {
            return false;
        }
        const uint16_t crc = crc16Xmodem(buf_, total - 2);
        if ((buf_[total - 2] == (crc >> 8)) && (buf_[total - 1] == (crc & 0xFF))) {
            n_ = 0;   // кадр отдан; буфер действителен до следующего feed
            return true;
        }
        resync();
    }
}

void FourWayParser::resync() {
    // Ложное начало: следующий 0x2E в принятом может быть настоящим кадром.
    size_t start = 1;
    while (start < n_ && buf_[start] != k4wReplyStart) {
        start++;
    }
    memmove(buf_, buf_ + start, n_ - start);
    n_ -= start;
}

// --- Загрузчик ---------------------------------------------------------------

const uint8_t kBlBootInit[kBlBootInitLen] = {
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x0D, 'B', 'L', 'H', 'e', 'l', 'i', 0xF4, 0x7D,
};

bool blParseBootInfo(const uint8_t *reply, size_t len, uint8_t devinfo[4]) {
    // Betaflight BL_ConnectEx: BootMsg "471x", SIGNATURE_001, SIGNATURE_002,
    // версия, страницы, ack. Сверяются первые три знака и ack.
    if (reply == nullptr || len < kBlBootInfoLen) {
        return false;
    }
    if (reply[0] != '4' || reply[1] != '7' || reply[2] != '1' || reply[8] != kBlAck) {
        return false;
    }
    devinfo[0] = reply[5];   // младший байт сигнатуры: у AM32 — 0x06
    devinfo[1] = reply[4];   // старший: код флеша (0x1F/0x35/0x2B/0x51)
    devinfo[2] = reply[3];
    devinfo[3] = 4;          // imARM_BLB — как в devinfo ответа DeviceInitFlash
    return true;
}

size_t blFrame(const uint8_t *body, size_t len, uint8_t *out, size_t cap) {
    if (out == nullptr || cap < len + 2) {
        return 0;
    }
    if (out != body) {
        memmove(out, body, len);
    }
    const uint16_t crc = blCrc16(out, len);
    out[len] = static_cast<uint8_t>(crc & 0xFF);
    out[len + 1] = static_cast<uint8_t>(crc >> 8);
    return len + 2;
}

size_t blSetAddress(uint16_t addr, uint8_t *out, size_t cap) {
    const uint8_t body[4] = {kBlSetAddress, 0x00, static_cast<uint8_t>(addr >> 8), static_cast<uint8_t>(addr & 0xFF)};
    return blFrame(body, sizeof(body), out, cap);
}

size_t blReadFlash(uint16_t len, uint8_t *out, size_t cap) {
    if (len == 0 || len > 256) return 0;
    const uint8_t body[2] = {kBlReadFlash, static_cast<uint8_t>(len == 256 ? 0 : len)};
    return blFrame(body, sizeof(body), out, cap);
}

size_t blSetBuffer(uint16_t len, uint8_t *out, size_t cap) {
    if (len == 0 || len > 256) return 0;
    const uint8_t body[4] = {kBlSetBuffer, 0x00, static_cast<uint8_t>(len == 256 ? 1 : 0),
                             static_cast<uint8_t>(len == 256 ? 0 : len)};
    return blFrame(body, sizeof(body), out, cap);
}

size_t blProgFlash(uint8_t *out, size_t cap) {
    const uint8_t body[2] = {kBlProgFlash, 0x01};
    return blFrame(body, sizeof(body), out, cap);
}

size_t blRun(uint8_t *out, size_t cap) {
    const uint8_t body[2] = {kBlRun, 0x00};
    return blFrame(body, sizeof(body), out, cap);
}

bool blCheckData(const uint8_t *buf, size_t data_len) {
    const uint16_t crc = blCrc16(buf, data_len);
    return buf[data_len] == (crc & 0xFF) && buf[data_len + 1] == (crc >> 8);
}

int EchoFilter::feed(uint8_t b) {
    if (pos_ >= len_) {
        return 1;
    }
    if (bad_ || sent_[pos_] != b) {
        bad_ = true;
        return -1;
    }
    pos_++;
    return 0;
}

// --- EEPROM AM32 -------------------------------------------------------------

uint16_t legacyEepromAddr(uint8_t flash_code) {
    switch (flash_code) {
        case 0x1F: return 0x7C00;
        case 0x35: return 0xF800;
        case 0x51: return 0x7800;
        case 0x2B: return 0x7E00;
        default:   return 0;
    }
}

namespace {
// 🔴 Та же таблица, что Am32Eeprom в ARDU_OTK.Shared: имя уходит в отметку и
// станция сопоставляет его со своим. Источник — AM32 Inc/eeprom.h (EEprom_t).
// Зарезервированные байты, мелодия (tune, 48–175) и хвост CAN не названы —
// для них "ESC.byte<N>".
struct Field {
    uint8_t offset;
    const char *name;
};
const Field kFields[] = {
    {1, "eeprom_version"},
    {3, "version_major"},
    {4, "version_minor"},
    {5, "max_ramp"},
    {6, "minimum_duty_cycle"},
    {7, "disable_stick_calibration"},
    {8, "absolute_voltage_cutoff"},
    {9, "current_p"},
    {10, "current_i"},
    {11, "current_d"},
    {12, "active_brake_power"},
    {13, "brake_on_zero_throttle"},
    {14, "demag_comp"},
    {17, "dir_reversed"},
    {18, "bi_direction"},
    {19, "use_sine_start"},
    {20, "comp_pwm"},
    {21, "variable_pwm"},
    {22, "stuck_rotor_protection"},
    {23, "advance_level"},
    {24, "pwm_frequency"},
    {25, "startup_power"},
    {26, "motor_kv"},
    {27, "motor_poles"},
    {28, "brake_on_stop"},
    {29, "stall_protection"},
    {30, "beep_volume"},
    {31, "telemetry_on_interval"},
    {32, "servo_low_threshold"},
    {33, "servo_high_threshold"},
    {34, "servo_neutral"},
    {35, "servo_dead_band"},
    {36, "low_voltage_cut_off"},
    {37, "low_cell_volt_cutoff"},
    {38, "rc_car_reverse"},
    {39, "use_hall_sensors"},
    {40, "sine_mode_changeover_thottle_level"},   // опечатка «thottle» — как в eeprom.h
    {41, "drag_brake_strength"},
    {42, "driving_brake_strength"},
    {43, "limits_temperature"},
    {44, "limits_current"},
    {45, "sine_mode_power"},
    {46, "input_type"},
    {47, "auto_advance"},
    {176, "can_can_node"},
    {177, "can_esc_index"},
    {178, "can_require_arming"},
    {179, "can_telem_rate"},
    {180, "can_require_zero_throttle"},
    {181, "can_filter_hz"},
    {182, "can_debug_rate"},
    {183, "can_term_enable"},
};
} // namespace

const char *fieldName(uint16_t offset) {
    for (const Field &f : kFields) {
        if (f.offset == offset) {
            return f.name;
        }
    }
    return nullptr;
}

void fieldLabel(uint16_t offset, char *out, size_t cap) {
    const char *name = fieldName(offset);
    if (name != nullptr) {
        snprintf(out, cap, "ESC.%s", name);
    } else {
        snprintf(out, cap, "ESC.byte%u", static_cast<unsigned>(offset));
    }
}

bool parseVersion(const char *text, uint8_t &major, uint8_t &minor) {
    if (text == nullptr) {
        return false;
    }
    unsigned a = 0, b = 0;
    int digits_a = 0, digits_b = 0;
    const char *p = text;
    while (*p >= '0' && *p <= '9' && digits_a < 4) { a = a * 10 + static_cast<unsigned>(*p - '0'); p++; digits_a++; }
    if (digits_a == 0 || *p != '.') return false;
    p++;
    while (*p >= '0' && *p <= '9' && digits_b < 4) { b = b * 10 + static_cast<unsigned>(*p - '0'); p++; digits_b++; }
    if (digits_b == 0 || *p != '\0' || a > 255 || b > 255) return false;
    major = static_cast<uint8_t>(a);
    minor = static_cast<uint8_t>(b);
    return true;
}

void toHex(const uint8_t *data, size_t len, char *out) {
    static const char kDigits[] = "0123456789ABCDEF";
    for (size_t i = 0; i < len; ++i) {
        out[2 * i] = kDigits[data[i] >> 4];
        out[2 * i + 1] = kDigits[data[i] & 0x0F];
    }
    out[2 * len] = '\0';
}

} // namespace esc
