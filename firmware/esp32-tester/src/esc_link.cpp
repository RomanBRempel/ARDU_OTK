#include "esc_link.h"

#include <driver/gpio.h>
#include <driver/uart.h>
#include <esp_rom_gpio.h>
#include <soc/gpio_sig_map.h>
#include <string.h>

#include "config.h"
#include "otk_util.h"

// ============================================================================
// Через сервисный полётник (USB): MSP v1 → MSP_SET_PASSTHROUGH → 4-way.
// ============================================================================

void EscLinkPassthrough::drain() {
    // Чужое между обменами — MAVLink ArduPilot, хвосты прежних ответов.
    while (usb_.read() >= 0) {
    }
}

int EscLinkPassthrough::readByte(uint32_t deadline_ms) {
    for (;;) {
        const int c = usb_.read();
        if (c >= 0) {
            return c;
        }
        if (static_cast<int32_t>(millis() - deadline_ms) >= 0 || !usb_.isConnected()) {
            return -1;
        }
        // Задача полётника — та, кого USB-хост будит на приёме (main.cpp).
        ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(2));
    }
}

bool EscLinkPassthrough::msp(uint8_t cmd, uint32_t timeout_ms) {
    uint8_t req[8];
    const size_t n = esc::mspRequest(cmd, nullptr, 0, req, sizeof(req));
    drain();
    msp_.reset();
    if (usb_.write(req, n) != n) {
        return false;
    }
    last_tx_ms_ = millis();
    const uint32_t deadline = millis() + timeout_ms;
    for (;;) {
        const int c = readByte(deadline);
        if (c < 0) {
            return false;
        }
        if (msp_.feed(static_cast<uint8_t>(c)) && msp_.cmd() == cmd) {
            return !msp_.error();
        }
    }
}

EscIo EscLinkPassthrough::fourWay(uint8_t cmd, uint16_t addr, const uint8_t *params, uint16_t len,
                                  uint32_t timeout_ms) {
    const size_t n = esc::fourWayRequest(cmd, addr, params, len, frame_, sizeof(frame_));
    if (n == 0) {
        return EscIo::NACK;
    }
    drain();
    fw_.reset();
    if (usb_.write(frame_, n) != n) {
        return EscIo::NO_REPLY;
    }
    last_tx_ms_ = millis();
    const uint32_t deadline = millis() + timeout_ms;
    for (;;) {
        const int c = readByte(deadline);
        if (c < 0) {
            return EscIo::NO_REPLY;
        }
        if (fw_.feed(static_cast<uint8_t>(c)) && fw_.cmd() == cmd) {
            return fw_.ack() == esc::k4wAckOk ? EscIo::OK : EscIo::NACK;
        }
    }
}

bool EscLinkPassthrough::open(String &error) {
    uid_ = String();
    variant_ = String();
    slots_ = 0;
    open_ = false;

    // ArduPilot принимает MSP, только когда по USB 4 с не было MAVLink от
    // станции; полётник после включения ещё и грузится — запрос повторяется
    // раз в ESC_MSP_RETRY_MS до ESC_MSP_CONNECT_MS. Не проверено на стенде.
    const uint32_t started = millis();
    while (otk::since(millis(), started) < ESC_MSP_CONNECT_MS) {
        if (!usb_.isConnected()) {
            error = "FC unplugged";
            return false;
        }
        const uint32_t attempt = millis();
        if (variant_.length() == 0 && msp(esc::kMspFcVariant, 300) && msp_.len() >= 4) {
            char v[5];
            memcpy(v, msp_.data(), 4);
            v[4] = '\0';
            variant_ = v;   // "BTFL" — Betaflight, "ARDU" — ArduPilot
            Serial.printf("[ESC] FC variant %s\n", v);
            // 4-way и раскладку MSP_STATUS тестер знает только у этих двух.
            if (variant_ != "BTFL" && variant_ != "ARDU") {
                error = "FC: not BTFL/ARDU";
                return false;
            }
        }
        if (variant_.length() > 0) {
            if (uid_.length() == 0 && msp(esc::kMspUid, 300) && msp_.len() >= 12) {
                char hex[25];
                esc::toHex(msp_.data(), 12, hex);
                uid_ = hex;
            }
            // Взведённый полётник крутил бы моторы: в passthrough не входить.
            // Не ответил на MSP_STATUS — не мешает (моторы в passthrough не
            // управляются). Раскладка флагов на стенде не проверена.
            bool armed = false;
            if (msp(esc::kMspStatus, 300) && esc::mspStatusArmed(msp_.data(), msp_.len(), armed) && armed) {
                error = "FC armed";
                return false;
            }
            if (msp(esc::kMspSetPassthrough, 500)) {
                slots_ = esc::passthroughSlots(msp_.data(), msp_.len(), ESC_MAX_SLOTS);
                Serial.printf("[ESC] passthrough: %u ESC outputs (reported %u), FC UID %s\n", slots_,
                              msp_.len() >= 1 ? msp_.data()[0] : 0, uid_.length() ? uid_.c_str() : "(none)");
                if (slots_ == 0) {
                    // ArduPilot без SERVO_BLH_MASK, Betaflight без resource MOTOR.
                    error = "FC: no ESC outputs";
                    fourWay(esc::k4wInterfaceExit, 0, nullptr, 1, 300);
                    return false;
                }
                open_ = true;
                return true;
            }
        }
        const uint32_t spent = otk::since(millis(), attempt);
        if (spent < ESC_MSP_RETRY_MS) {
            vTaskDelay(pdMS_TO_TICKS(ESC_MSP_RETRY_MS - spent));
        }
    }
    error = variant_.length() == 0 ? "FC: no MSP reply" : "FC: no passthrough";
    return false;
}

void EscLinkPassthrough::close() {
    if (open_ && usb_.isConnected()) {
        // Полётник возвращается к MSP/MAVLink — иначе он ждал бы 4-way до перезагрузки.
        fourWay(esc::k4wInterfaceExit, 0, nullptr, 1, 300);
    }
    open_ = false;
}

EscIo EscLinkPassthrough::initEsc(uint8_t slot, uint8_t devinfo[4]) {
    const uint8_t motor = slot;   // индекс в 4-way: мотор 1 = 0
    const EscIo io = fourWay(esc::k4wDeviceInitFlash, 0, &motor, 1, 1500);
    if (io != EscIo::OK) {
        return io;
    }
    if (fw_.len() < 4) {
        return EscIo::NACK;
    }
    memcpy(devinfo, fw_.data(), 4);
    return EscIo::OK;
}

EscIo EscLinkPassthrough::read(uint16_t addr, uint8_t *buf, uint16_t len) {
    const uint8_t count = static_cast<uint8_t>(len == 256 ? 0 : len);
    const EscIo io = fourWay(esc::k4wDeviceRead, addr, &count, 1, 1500);
    if (io != EscIo::OK) {
        return io;
    }
    if (fw_.len() != len) {
        return EscIo::NO_REPLY;
    }
    memcpy(buf, fw_.data(), len);
    return EscIo::OK;
}

EscIo EscLinkPassthrough::write(uint16_t addr, const uint8_t *buf, uint16_t len) {
    // Весь блок одним DeviceWrite: загрузчик сам стирает страницу. Запись
    // 192 байт одним кадром на живом регуляторе не проверена на стенде.
    return fourWay(esc::k4wDeviceWrite, addr, buf, len, 3000);
}

void EscLinkPassthrough::resetEsc(uint8_t slot) {
    const uint8_t motor = slot;
    fourWay(esc::k4wDeviceReset, 0, &motor, 1, 1000);
}

void EscLinkPassthrough::idle(uint32_t now) {
    drain();
    if (open_ && otk::since(now, last_tx_ms_) >= ESC_KEEPALIVE_MS) {
        fourWay(esc::k4wTestAlive, 0, nullptr, 1, 300);
    }
}

// ============================================================================
// Прямое подключение: загрузчик AM32 по одному проводу, 19200 8N1.
//
// Почему UART с одним пином, а не bit-bang: UART1 ESP32-S3 через матрицу GPIO
// выводится на тот же пин, что и его приём. Пин — открытый сток с подтяжкой:
// тестер только тянет линию к нулю, «1» даёт подтяжка, и когда отвечает
// регулятор, выходы не спорят. Свои байты возвращаются эхом — EchoFilter их
// сверяет и отбрасывает (заодно это проверка провода). Bit-bang по 52 мкс
// на бит потребовал бы запрещать прерывания на всё время кадра (192 байта —
// 100 мс): Wi‑Fi и USB-хост этого не переносят.
//
// Простой линии — «1»: загрузчик AM32, включённый при «1» на сигнале, остаётся
// в загрузчике; работающая прошивка без сигнала 2 с сама уходит в загрузчик.
// ============================================================================

namespace {
constexpr uart_port_t kUart = UART_NUM_1;
constexpr uint32_t kGapMs = 20;   // тишина после ответа — ответ закончился
} // namespace

bool EscLinkDirect::open(String &error) {
    if (open_) {
        return true;
    }
    uart_config_t cfg = {};
    cfg.baud_rate = ESC_DIRECT_BAUD;
    cfg.data_bits = UART_DATA_8_BITS;
    cfg.parity = UART_PARITY_DISABLE;
    cfg.stop_bits = UART_STOP_BITS_1;
    cfg.flow_ctrl = UART_HW_FLOWCTRL_DISABLE;
    cfg.source_clk = UART_SCLK_APB;
    if (uart_driver_install(kUart, 1024, 0, 0, nullptr, 0) != ESP_OK ||
        uart_param_config(kUart, &cfg) != ESP_OK ||
        uart_set_pin(kUart, ESC_DIRECT_PIN, ESC_DIRECT_PIN, UART_PIN_NO_CHANGE, UART_PIN_NO_CHANGE) != ESP_OK) {
        uart_driver_delete(kUart);
        error = "ESC pin: UART failed";
        return false;
    }
    // uart_set_pin оставил пин только входом (RX назначен последним): вернуть
    // ему выход TX, открытым стоком, и подтяжку.
    gpio_set_pull_mode(static_cast<gpio_num_t>(ESC_DIRECT_PIN), GPIO_PULLUP_ONLY);
    gpio_set_direction(static_cast<gpio_num_t>(ESC_DIRECT_PIN), GPIO_MODE_INPUT_OUTPUT_OD);
    esp_rom_gpio_connect_out_signal(ESC_DIRECT_PIN, U1TXD_OUT_IDX, false, false);
    esp_rom_gpio_connect_in_signal(ESC_DIRECT_PIN, U1RXD_IN_IDX, false);
    open_ = true;
    echo_bad_ = false;
    Serial.printf("[ESC] direct line on GPIO %d, %d baud\n", ESC_DIRECT_PIN, ESC_DIRECT_BAUD);
    return true;
}

void EscLinkDirect::close() {
    if (!open_) {
        return;
    }
    uart_driver_delete(kUart);
    // Пин отпущен: вход с подтяжкой, линия в «1», полётнику (если его подключат) не мешает.
    gpio_reset_pin(static_cast<gpio_num_t>(ESC_DIRECT_PIN));
    gpio_set_direction(static_cast<gpio_num_t>(ESC_DIRECT_PIN), GPIO_MODE_INPUT);
    gpio_set_pull_mode(static_cast<gpio_num_t>(ESC_DIRECT_PIN), GPIO_PULLUP_ONLY);
    open_ = false;
}

int EscLinkDirect::exchange(const uint8_t *frame, size_t len, uint8_t *reply, size_t want, uint32_t timeout_ms) {
    uart_flush_input(kUart);
    esc::EchoFilter echo;
    echo.expect(frame, len);
    uart_write_bytes(kUart, reinterpret_cast<const char *>(frame), len);

    // Эхо приходит, пока кадр передаётся (~0,52 мс на байт); затем ответ.
    const uint32_t started = millis();
    const uint32_t echo_deadline_ms = static_cast<uint32_t>(len) + 30;
    uint32_t last_rx = 0;
    size_t got = 0;
    while (!echo.echoDone() || got < want) {
        const uint32_t now = millis();
        const uint32_t limit = echo.echoDone() ? echo_deadline_ms + timeout_ms : echo_deadline_ms;
        if (otk::since(now, started) >= limit) {
            break;
        }
        if (got > 0 && otk::since(now, last_rx) >= kGapMs) {
            break;   // ответ короче ожидаемого и закончился
        }
        uint8_t b;
        if (uart_read_bytes(kUart, &b, 1, pdMS_TO_TICKS(2)) != 1) {
            continue;
        }
        const int kind = echo.feed(b);
        if (kind < 0) {
            echo_bad_ = true;
            return -1;
        }
        if (kind > 0) {
            reply[got++] = b;
            last_rx = millis();
        }
    }
    if (!echo.echoDone()) {
        echo_bad_ = true;
        return -1;
    }
    echo_bad_ = false;
    return static_cast<int>(got);
}

EscIo EscLinkDirect::expectAck(const uint8_t *frame, size_t len, uint32_t timeout_ms) {
    const int got = exchange(frame, len, reply_, 1, timeout_ms);
    if (got < 0) {
        return EscIo::NO_REPLY;
    }
    if (got == 0) {
        return EscIo::NO_REPLY;
    }
    return reply_[0] == esc::kBlAck ? EscIo::OK : EscIo::NACK;
}

EscIo EscLinkDirect::setAddress(uint16_t addr) {
    const size_t n = esc::blSetAddress(addr, frame_, sizeof(frame_));
    return expectAck(frame_, n, 100);
}

EscIo EscLinkDirect::initEsc(uint8_t slot, uint8_t devinfo[4]) {
    (void)slot;   // на прямом проводе один регулятор
    const int got = exchange(esc::kBlBootInit, esc::kBlBootInitLen, reply_, esc::kBlBootInfoLen, 200);
    if (got < 0) {
        return EscIo::NO_REPLY;   // своё эхо не вернулось: линия замкнута или не тот пин
    }
    // Нет ответа — регулятора нет на линии, он без питания или не в загрузчике.
    return esc::blParseBootInfo(reply_, static_cast<size_t>(got), devinfo) ? EscIo::OK : EscIo::NACK;
}

EscIo EscLinkDirect::read(uint16_t addr, uint8_t *buf, uint16_t len) {
    if (len == 0 || len > 256) {
        return EscIo::NACK;
    }
    const EscIo io = setAddress(addr);
    if (io != EscIo::OK) {
        return io;
    }
    // Ответ: данные, CRC (младшим вперёд) и, по Betaflight BL_ReadBuf, ack 0x30.
    // ack необязателен: C#-клиент ESC_Configurator его не ждёт. Не проверено на стенде.
    const size_t n = esc::blReadFlash(len, frame_, sizeof(frame_));
    const int got = exchange(frame_, n, reply_, static_cast<size_t>(len) + 3, 500);
    if (got < static_cast<int>(len) + 2) {
        return EscIo::NO_REPLY;
    }
    if (!esc::blCheckData(reply_, len)) {
        return EscIo::NO_REPLY;
    }
    if (got > static_cast<int>(len) + 2 && reply_[len + 2] != esc::kBlAck) {
        return EscIo::NACK;
    }
    memcpy(buf, reply_, len);
    return EscIo::OK;
}

EscIo EscLinkDirect::write(uint16_t addr, const uint8_t *buf, uint16_t len) {
    if (len == 0 || len > 256) {
        return EscIo::NACK;
    }
    EscIo io = setAddress(addr);
    if (io != EscIo::OK) {
        return io;
    }
    // CMD_SET_BUFFER: Betaflight (BL_SendCMDSetBuffer) ответа не ждёт, клиент
    // ESC_Configurator ждёт 0x30 — принимаем оба случая. Не проверено на стенде.
    size_t n = esc::blSetBuffer(len, frame_, sizeof(frame_));
    const int got = exchange(frame_, n, reply_, 1, 30);
    if (got < 0) {
        return EscIo::NO_REPLY;
    }
    if (got == 1 && reply_[0] != esc::kBlAck) {
        return EscIo::NACK;
    }
    // Данные с CRC — подтверждение 0x30.
    n = esc::blFrame(buf, len, frame_, sizeof(frame_));
    io = expectAck(frame_, n, 500);
    if (io != EscIo::OK) {
        return io;
    }
    // CMD_PROG_FLASH: стирание страницы и запись — дольше прочих. Блок 192 байт
    // одной записью и срок 2 с не проверены на стенде.
    n = esc::blProgFlash(frame_, sizeof(frame_));
    return expectAck(frame_, n, 2000);
}

void EscLinkDirect::resetEsc(uint8_t slot) {
    (void)slot;
    // CMD_RUN: из загрузчика в прошивку; ответа нет.
    const size_t n = esc::blRun(frame_, sizeof(frame_));
    exchange(frame_, n, reply_, 0, 0);
}
