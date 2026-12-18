#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>

#include "esc_link.h"
#include "otk_store.h"
#include "precheck.h"
#include "usb_cdc_host.h"

// Режим ESC: регулятор AM32 на линии — прочитать EEPROM, сверить с разделом
// «Регулятор» эталона, исправить расхождения, перечитать, подписанная отметка.
//
//   ESC_CONNECT  канал: USB-устройство есть — через полётник (passthrough),
//                USB пуст — прямой провод (ESC_DIRECT_PIN);
//   ESC_WAIT     опрос регулятора раз в ESC_POLL_MS;
//   ESC_CHECK    чтение, сверка, запись, перечитывание — одним шагом;
//   ESC_PASS / ESC_FAIL — итог; регулятор перезапускается (DeviceReset) и до
//                его пропажи с линии на ESC_GONE_MS повторно не проверяется.
//
// Работает в задаче полётника. step() — без otk::Guard: обмен блокирующий, до
// секунд; общее состояние (хранилище, снимок для индикатора, esc_read) — под ним.
class EscCheck {
public:
    void begin(OtkStore &store, UsbCdcHost &usb, PrecheckView &view);

    /// Вход в режим ESC и выход из него (Precheck::latchMode, под Guard, задача полётника).
    void start();
    void stop();

    /// Шаг работы: вызывается задачей полётника вне Guard, пока режим ESC.
    void step();

    /// esc_read: снять EEPROM регулятора без сверки, записи и отметки. Под Guard.
    /// requestRead возвращает номер, по которому readFinished узнаёт итог.
    uint32_t requestRead();
    bool readFinished(uint32_t ticket) const { return read_seq_ >= ticket; }
    bool readResult(JsonDocument &resp, String &error) const;

private:
    void closeLink();
    void setPhase(PrecheckPhase phase, const char *message);
    void setWaiting();
    void onAbsent(uint32_t now);
    void onPresent(const uint8_t devinfo[4], uint32_t now);
    void runCheck(const uint8_t devinfo[4]);
    void checkError(const char *message);
    EscIo readEeprom(const uint8_t devinfo[4], uint8_t *block, uint16_t &addr);
    void doRead(const uint8_t devinfo[4]);
    void finishRead(bool ok, const char *error);
    void failReadIfDue(uint32_t now);
    String boardUid() const;

    OtkStore *store_ = nullptr;
    UsbCdcHost *usb_ = nullptr;
    PrecheckView *view_ = nullptr;

    EscLinkPassthrough *pass_ = nullptr;
    EscLinkDirect direct_;
    EscLink *link_ = nullptr;

    bool active_ = false;
    uint32_t open_failed_ms_ = 0;   // 0 — не было неудачи
    uint32_t last_poll_ms_ = 0;
    uint8_t no_reply_ = 0;

    // Тот же регулятор не проверяется повторно, пока не пропал на ESC_GONE_MS.
    bool checked_ = false;
    uint32_t reset_ms_ = 0;
    uint32_t absent_since_ms_ = 0;  // 0 — не пропадал
    uint8_t error_count_ = 0;       // ошибок обмена с этим регулятором подряд

    // esc_read (под Guard).
    bool read_pending_ = false;
    uint32_t read_started_ms_ = 0;
    uint32_t read_seq_ = 0;
    bool read_ok_ = false;
    String read_error_;
    String read_devinfo_;
    String read_fw_;
    uint8_t read_eeprom_version_ = 0;
    String read_hex_;
    String read_via_;
};
