#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>

#include "otk_erp.h"
#include "otk_store.h"
#include "precheck.h"

// Протокол станции ОТК по Serial (UART0): кадры "@OTK <json>*<crc>\n".
// Описание — docs/esp32-tester-protocol.md в репозитории ARDU_OTK.
class OtkProtocol {
public:
    static constexpr int kVersion = 2;

    void begin(OtkStore &store, Precheck &precheck);
    /// Состояние отправки в ERP напрямую — для hello.
    void attachErp(OtkErp &erp) { erp_ = &erp; }
    void update();

    /// Выполняет команду. remote — пришла по сети: ключ сети так не меняется,
    /// он передавался бы открытым текстом.
    void dispatch(JsonDocument &req, JsonDocument &resp, bool remote);

    /// Идёт обновление прошивки: предпроверку не запускать.
    bool updating() const { return fw_active_; }

    /// Канал станции оборвался (remote — сетевой). Обновление, начатое по нему,
    /// прерывается: продолжить его некому, а пока оно числится идущим,
    /// предпроверка стоит.
    void channelDropped(bool remote);

private:
    void handleLine(const char *line, size_t len);
    void send(JsonDocument &resp);

    void cmdHello(JsonDocument &resp);
    bool cmdNext(JsonDocument &req, JsonDocument &resp);
    bool cmdEscRead(JsonDocument &resp);
    bool cmdFwBegin(JsonDocument &req, JsonDocument &resp);
    bool cmdFwData(JsonDocument &req, JsonDocument &resp);
    bool cmdFwEnd(JsonDocument &resp);
    void abortUpdate(const char *reason);
    void checkUpdateTimeout();

    OtkStore *store_ = nullptr;
    Precheck *precheck_ = nullptr;
    OtkErp *erp_ = nullptr;

    static constexpr size_t kLineMax = 4096;
    char line_[kLineMax];
    size_t line_len_ = 0;
    bool line_overflow_ = false;

    bool fw_active_ = false;
    uint32_t fw_size_ = 0;
    uint32_t fw_written_ = 0;
    bool fw_remote_ = false;      // обновление идёт по сети, а не по USB
    uint32_t fw_last_ms_ = 0;     // последний fw_begin/fw_data
    uint32_t restart_at_ms_ = 0;
};
