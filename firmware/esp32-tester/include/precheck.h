#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>
#include <MAVLink.h>
#include <vector>

#include "ardupilot_checker.h"
#include "otk_store.h"
#include "usb_cdc_host.h"

enum class PrecheckPhase : uint8_t {
    IDLE = 0,       // Полётника нет или он ещё не опознан
    NO_REFERENCE,   // Эталон не загружен — сверять не с чем
    WAIT_VERSION,   // Ждём AUTOPILOT_VERSION: без UID отметку не к чему привязать
    READING,        // Читаем таблицу параметров
    PASS,           // Борт совпал с эталоном
    FAIL,           // Есть расхождения
    ERROR           // Проверка не выполнена (нет UID, связь, недочитанные параметры)
};

struct PrecheckView {
    PrecheckPhase phase = PrecheckPhase::IDLE;
    uint16_t received = 0;
    uint16_t total = 0;
    uint16_t mismatches = 0;
    uint16_t fixed = 0;      // Параметров, которые тестер записал в борт из эталона
    char message[40] = "";
};

// Сигнал индикатора. Одна причина — один сигнал, и наоборот: оператор у стенда
// читает причину по цвету без станции. Таблица — docs/esp32-tester-protocol.md,
// «Индикатор»; код уходит станции (поле check.led) и там называется словами.
enum class LedBlink : uint8_t { STEADY, SLOW, FAST };

struct LedSignal {
    const char *code;   // Например "magenta" — то же имя знает станция (TesterCheck)
    uint8_t r, g, b;    // Доли яркости 0..4
    LedBlink blink;
};

LedSignal ledSignal(const FcCheckResult &res, const PrecheckView &pre);

// Предпроверка: та же сверка, что TesterReference.Evaluate на станции
// (docs/esp32-tester-protocol.md, раздел «Сверка на тестере»).
class Precheck {
public:
    void begin(OtkStore &store, ArduPilotChecker &checker, UsbCdcHost &usb);
    void update();
    const PrecheckView &view() const { return view_; }

    /// Состояние полётника и итог сверки для станции — то же, что значат
    /// светодиод и OLED: станция показывает причину красного индикатора.
    void describe(JsonObject out) const;

    /// Строка прошивки в формате станции (SerialVehicleLink.HandleAutopilotVersion).
    static String firmwareString(const FcCheckResult &res);

    /// Маска '*'/'?' без учёта регистра ASCII — как TesterReference.GlobMatch.
    static bool globMatch(const char *pattern, const char *name);

    /// Сравнение значения эталона с бортом — как ReferenceParamFile.ValuesEqual.
    static bool valuesEqual(float reference, float actual, uint8_t type);

private:
    struct BoardParam {
        char name[17];
        float value;
        uint8_t type;
        bool got;
    };

    static void onMessageThunk(const mavlink_message_t &msg, void *ctx);
    void onMessage(const mavlink_message_t &msg);
    void reset();
    void fail(const char *message);
    void failOnStatus(CheckStatus status);
    void requestList();
    void requestMissing();
    bool writeNextFix(uint32_t now);
    void evaluate();
    bool isControlled(const char *name) const;

    OtkStore *store_ = nullptr;
    ArduPilotChecker *checker_ = nullptr;
    UsbCdcHost *usb_ = nullptr;

    PrecheckView view_{};
    uint32_t session_ = 0;
    uint32_t phase_started_ms_ = 0;
    uint32_t last_rx_ms_ = 0;
    uint16_t received_at_last_round_ = 0;
    uint8_t idle_rounds_ = 0;
    uint8_t list_requests_ = 0;
    std::vector<BoardParam> board_;

    // Расходящиеся параметры тестер записывает в борт значениями эталона и
    // сверяет таблицу заново — один раз за подключение, чтобы не писать по кругу
    // параметр, который борт не принимает.
    struct Fix {
        char name[17];
        float value;
        float old;
        uint8_t type;
    };
    std::vector<Fix> fixes_;
    bool fix_round_ = false;

    // Повтор сверки после ошибки, когда полётник на связи (update).
    static constexpr uint8_t kRetries = 3;
    static constexpr uint32_t kRetryDelayMs = 3000;
    uint8_t retries_ = 0;
    uint32_t error_ms_ = 0;

    // Запись эталона в борт — по одному параметру за такт (writeNextFix).
    static constexpr uint32_t kFixIntervalMs = 15;
    size_t fix_next_ = 0;
    uint32_t last_fix_ms_ = 0;
    bool fixing_ = false;
};
