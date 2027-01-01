#pragma once

#include <Arduino.h>

#include "esc_frames.h"
#include "usb_cdc_host.h"

// Транспорт до регулятора AM32. Сверка, запись и отметка (EscCheck) одни для
// обоих способов; разный только путь байтов:
//   EscLinkPassthrough — через сервисный полётник по USB: MSP_SET_PASSTHROUGH,
//                        дальше 4-way interface (Betaflight или ArduPilot);
//   EscLinkDirect      — сигнальный провод регулятора прямо на ESC_DIRECT_PIN,
//                        протокол загрузчика BLHeli/AM32, 19200 8N1, один провод.
//
// Все вызовы блокирующие (до секунд) — только из задачи полётника, вне otk::Guard.

enum class EscIo : uint8_t {
    OK,        // ответ получен, подтверждён
    NACK,      // ответ есть, но отказ (для опроса — регулятора на линии нет)
    NO_REPLY   // канал не ответил: полётник вышел из passthrough, линия неисправна
};

class EscLink {
public:
    virtual ~EscLink() = default;

    /// "fc" — через полётник, "direct" — прямое подключение (в отметку, поле @esc).
    virtual const char *via() const = 0;

    /// Подготовить канал. false — не вышло, причина (по-английски, для OLED) в error.
    virtual bool open(String &error) = 0;
    virtual void close() = 0;

    /// Слотов на канале: выходов моторов полётника (из ответа MSP_SET_PASSTHROUGH,
    /// не больше ESC_MAX_SLOTS) или 1 у прямого провода. Действительно после open().
    virtual uint8_t slots() const = 0;

    /// Опрос регулятора в слоте: OK — ответил, devinfo — 4 байта как у
    /// DeviceInitFlash. read/write дальше относятся к последнему опрошенному слоту.
    virtual EscIo initEsc(uint8_t slot, uint8_t devinfo[4]) = 0;
    virtual EscIo read(uint16_t addr, uint8_t *buf, uint16_t len) = 0;
    virtual EscIo write(uint16_t addr, const uint8_t *buf, uint16_t len) = 0;
    /// Регулятор в слоте — из загрузчика в прошивку.
    virtual void resetEsc(uint8_t slot) = 0;
    /// Между обменами: поддержать канал (keepalive), выбросить чужие байты.
    virtual void idle(uint32_t now) { (void)now; }

    /// UID сервисного полётника (MSP_UID, 24 hex) — только для "fc"; пусто — нет.
    virtual const String &fcUid() const { return empty_; }

protected:
    String empty_;
};

class EscLinkPassthrough : public EscLink {
public:
    explicit EscLinkPassthrough(UsbCdcHost &usb) : usb_(usb) {}
    const char *via() const override { return "fc"; }
    bool open(String &error) override;
    void close() override;
    uint8_t slots() const override { return slots_; }
    EscIo initEsc(uint8_t slot, uint8_t devinfo[4]) override;
    EscIo read(uint16_t addr, uint8_t *buf, uint16_t len) override;
    EscIo write(uint16_t addr, const uint8_t *buf, uint16_t len) override;
    void resetEsc(uint8_t slot) override;
    void idle(uint32_t now) override;
    const String &fcUid() const override { return uid_; }
    const String &variant() const { return variant_; }

private:
    void drain();
    bool msp(uint8_t cmd, uint32_t timeout_ms);
    EscIo fourWay(uint8_t cmd, uint16_t addr, const uint8_t *params, uint16_t len, uint32_t timeout_ms);
    int readByte(uint32_t deadline_ms);

    UsbCdcHost &usb_;
    esc::MspParser msp_;
    esc::FourWayParser fw_;
    uint8_t frame_[esc::k4wMaxFrame];
    String uid_;
    String variant_;
    uint8_t slots_ = 0;
    bool open_ = false;
    uint32_t last_tx_ms_ = 0;
};

class EscLinkDirect : public EscLink {
public:
    const char *via() const override { return "direct"; }
    bool open(String &error) override;
    void close() override;
    uint8_t slots() const override { return 1; }
    EscIo initEsc(uint8_t slot, uint8_t devinfo[4]) override;
    EscIo read(uint16_t addr, uint8_t *buf, uint16_t len) override;
    EscIo write(uint16_t addr, const uint8_t *buf, uint16_t len) override;
    void resetEsc(uint8_t slot) override;

    /// Последний обмен не вернул своё эхо: линия замкнута или не на том пине.
    bool echoBad() const { return echo_bad_; }

private:
    // Передать кадр, отбросить его эхо и принять want байт ответа за timeout_ms.
    // Возвращает число принятых байт ответа; -1 — эхо не вернулось или не совпало.
    int exchange(const uint8_t *frame, size_t len, uint8_t *reply, size_t want, uint32_t timeout_ms);
    EscIo expectAck(const uint8_t *frame, size_t len, uint32_t timeout_ms);
    EscIo setAddress(uint16_t addr);

    bool open_ = false;
    bool echo_bad_ = false;
    uint8_t frame_[260];
    uint8_t reply_[260];
};
