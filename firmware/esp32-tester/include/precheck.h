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
    ERROR,          // Проверка не выполнена (нет UID, связь, недочитанные параметры)
    SERVICE,        // Сервисный борт: ждём данные GPS и компаса (параметры не читаются)
    SERVICE_PASS,   // Сервис: GPS и компас подключены и шлют данные
    SERVICE_FAIL,   // Сервис: нет данных GPS или компаса
    // Режим ESC (EscCheck): регулятор AM32 через полётник или прямой провод.
    ESC_CONNECT,    // Канал до регулятора: вход в passthrough / линия
    ESC_WAIT,       // Все слоты пусты: ждём регулятор (с питанием)
    ESC_CHECK,      // Какой-то слот проверяется: чтение, сверка, запись, перечитывание
    ESC_PASS,       // Все проверенные слоты годны (в том числе после исправления)
    ESC_FAIL,       // Среди проверенных слотов есть не годный
    ESC_ERROR       // Проверка не выполнена (канал, нет раздела регулятора в эталоне)
};

inline bool isEscPhase(PrecheckPhase phase) {
    return phase >= PrecheckPhase::ESC_CONNECT && phase <= PrecheckPhase::ESC_ERROR;
}

class EscCheck;

struct PrecheckView {
    PrecheckPhase phase = PrecheckPhase::IDLE;
    uint16_t received = 0;
    uint16_t total = 0;
    uint16_t mismatches = 0;
    uint16_t fixed = 0;      // Параметров, которые тестер записал в борт из эталона
    int8_t gps = -1;         // Итог сервисной проверки: 1 — есть, 0 — нет, -1 — не проверялся
    int8_t compass = -1;
    char message[40] = "";
    char mode[4] = "fc";     // Режим тестера, заданный сейчас (OtkStore::mode) — для OLED
    char esc_via[8] = "";    // Режим ESC: канал "fc" / "direct"
    char esc_fw[8] = "";     // Режим ESC: версия AM32 последнего регулятора
    char esc_slots[9] = "";  // Режим ESC: знак на слот (SlotTracker::glyph), пусто — канала нет
    uint16_t esc_ok = 0;     // Режим ESC: отметок «годен» с входа в режим
    uint16_t esc_failed = 0; // Режим ESC: отметок «не годен» с входа в режим
    uint16_t rev = 0;        // Режим ESC: растёт при каждой смене состояния — OLED перерисовывается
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
    void begin(OtkStore &store, ArduPilotChecker &checker, UsbCdcHost &usb, EscCheck &esc);
    void update();
    const PrecheckView &view() const { return view_; }

    /// Идёт режим ESC: проверка полётника стоит, MAVLink не разбирается и не
    /// шлётся, задача полётника отдаёт USB регулятору (EscCheck::step).
    bool escActive() const { return modeIs("esc"); }
    EscCheck *esc() const { return esc_; }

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

    // Режим, в котором идёт проверка подключённого устройства. Берётся из
    // OtkStore::mode между проверками: смена режима во время проверки
    // действует со следующего подключения.
    void latchMode(bool force);
    bool modeIs(const char *mode) const { return active_mode_ == mode; }
    // Борт проверяется сервисно: режим GPS — любой, режим FC — из списка сервисных.
    bool wantsService(const FcCheckResult &res) const;

    // Сервисная проверка (режим GPS или борт из списка сервисных, OtkStore::isServiceUid).
    void startService(uint32_t now);
    void updateService(uint32_t now);
    void onServiceMessage(const mavlink_message_t &msg);
    void requestServiceStreams();
    bool serviceGpsOk() const;
    bool serviceCompassOk() const;
    void finishService();

    OtkStore *store_ = nullptr;
    ArduPilotChecker *checker_ = nullptr;
    UsbCdcHost *usb_ = nullptr;
    EscCheck *esc_ = nullptr;

    PrecheckView view_{};
    String active_mode_ = "fc";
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

    // Что пришло за окно сервисной проверки.
    struct ServiceState {
        bool sys_status = false;        // пришёл SYS_STATUS
        uint32_t present = 0, health = 0;
        bool gps_msg = false;           // пришёл GPS_RAW_INT
        uint8_t gps_fix = 0;            // лучший fix_type за окно
        bool mag_msg = false;           // пришло поле магнитометра (RAW_IMU / SCALED_IMU*)
        bool mag_nonzero = false;
        bool mag_changed = false;
        int16_t mag_first[3] = {0, 0, 0};
        uint32_t last_request_ms = 0;
    };
    ServiceState svc_{};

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
