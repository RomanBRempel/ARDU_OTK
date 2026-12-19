#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>

#include "config.h"
#include "esc_link.h"
#include "esc_slots.h"
#include "otk_store.h"
#include "precheck.h"
#include "usb_cdc_host.h"

// Режим ESC: регуляторы AM32 на стенде — прочитать EEPROM, сверить с набором
// настроек сети (не эталон борта, решение 2026-12-18), исправить расхождения, перечитать, подписанная отметка
// на каждый регулятор.
//
//   ESC_CONNECT  канал: USB-устройство есть — через сервисный полётник
//                (passthrough, слотов = моторов, до 8), USB пуст — прямой провод
//                (ESC_DIRECT_PIN, один слот);
//   ESC_SCAN     обход слотов по очереди (линия 4-way одна): один слот за step();
//   ESC_CHECK    регулятор ответил и не проверен — чтение, сверка, запись,
//                перечитывание, DeviceReset, отметка — тем же шагом.
// Состояние слотов — esc::SlotTracker (esc_slots.h): итог держится, пока
// регулятор отвечает; пропал — следующий в этом слоте проверится заново.
// Фаза для индикатора и станции — сводка по слотам (SlotTracker::summary).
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

    /// esc_read: снять EEPROM регулятора без сверки, записи и отметки — первого
    /// ответившего AM32 при обходе слотов. Под Guard.
    /// requestRead возвращает номер, по которому readFinished узнаёт итог.
    uint32_t requestRead();
    bool readFinished(uint32_t ticket) const { return read_seq_ >= ticket; }
    bool readResult(JsonDocument &resp, String &error) const;

private:
    void closeLink(uint32_t now);
    bool openLink(EscLink *want, uint32_t now);
    void scanSlot(uint8_t slot, uint32_t now);
    void runCheck(uint8_t slot, const uint8_t devinfo[4]);
    void recordNotAm32(uint8_t slot, const uint8_t devinfo[4], const char *why);
    bool saveRecord(uint8_t slot, const uint8_t devinfo[4], const String &fw, const String &ref_id,
                    const String &ref_hash, JsonDocument &detail, size_t fixed, size_t differs);
    void slotError(uint8_t slot, const char *what);
    EscIo readEeprom(const uint8_t devinfo[4], uint8_t *block, uint16_t &addr);
    EscIo readTries(uint16_t addr, uint8_t *block);
    EscIo writeTries(uint16_t addr, const uint8_t *block);
    void doRead(uint8_t slot, const uint8_t devinfo[4]);
    void finishRead(bool ok, const char *error);
    void failReadIfDue(uint32_t now);
    bool hasReference() const;
    String boardUid() const;

    // Снимок для OLED и станции: фаза — сводка по слотам, если канал открыт и
    // набор есть; иначе причина. work — что делается сейчас («3 write»).
    void publish(const char *work = "");
    void setChannelState(PrecheckPhase phase, const char *message);

    OtkStore *store_ = nullptr;
    UsbCdcHost *usb_ = nullptr;
    PrecheckView *view_ = nullptr;

    EscLinkPassthrough *pass_ = nullptr;
    EscLinkDirect direct_;
    EscLink *link_ = nullptr;

    bool active_ = false;
    uint32_t open_failed_ms_ = 0;   // 0 — не было неудачи
    uint8_t no_reply_ = 0;          // опросов подряд, на которые канал не ответил

    esc::SlotTracker slots_{ESC_GONE_MS, ESC_REBOOT_GRACE_MS, ESC_GONE_MISSES};
    uint8_t next_slot_ = 0;
    uint32_t scan_started_ms_ = 0;  // 0 — обход ещё не начинался

    // Канал не открыт: фаза и причина для OLED (ESC_CONNECT / ESC_ERROR).
    PrecheckPhase channel_phase_ = PrecheckPhase::ESC_CONNECT;
    String channel_message_;
    // Последняя ошибка обмена со слотом («3: read failed») — видна, пока
    // слоты ждут; сбрасывается следующей отметкой.
    String slot_note_;
    uint16_t ok_count_ = 0;
    uint16_t fail_count_ = 0;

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
    uint8_t read_slot_ = 0;
};
