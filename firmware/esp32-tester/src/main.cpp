#include <Arduino.h>
#include "config.h"
#include "usb_cdc_host.h"
#include "ardupilot_checker.h"
#include "status_display.h"
#include "otk_lock.h"
#include "otk_store.h"
#include "precheck.h"
#include "esc_check.h"
#include "otk_protocol.h"
#include "otk_remote.h"
#include "otk_wifi.h"

// Тестер — набор задач FreeRTOS, каждая просыпается по своему событию:
//
//   fc       — байты от полётника (уведомление от USB-хоста): разбор MAVLink,
//              проверка полётника, сверка. Высший приоритет среди своих:
//              поток PARAM_VALUE не ждёт. В режиме ESC — обмен с регулятором
//              AM32 (EscCheck), MAVLink не разбирается и не шлётся.
//   station  — прерывание приёма UART порта станции (onReceive): команды.
//   net      — Wi‑Fi: сигнал о себе, отметки станции, команды по сети.
//              Может блокироваться на TCP секундами — никого не держит.
//   display  — светодиод и OLED по своему такту, со снимка состояния.
//
// Раньше всё это шло одним циклом loop(): перерисовка OLED по I2C (~90 мс) и
// обмен по Wi‑Fi задерживали разбор MAVLink, буфер USB переполнялся, и вместе
// с байтами терялся HEARTBEAT — тестер принимал это за обрыв связи.
//
// Общее состояние — под otk::Guard (otk_lock.h).

static UsbCdcHost g_usb_host;
static ArduPilotChecker g_checker;
static StatusDisplay g_display;
static OtkStore g_store;
static Precheck g_precheck;
static EscCheck g_esc;
static OtkProtocol g_protocol;
static OtkWifi g_wifi;
static OtkRemote g_remote;

static TaskHandle_t g_fc_task = nullptr;
static TaskHandle_t g_station_task = nullptr;

namespace {

// Приоритеты: задачи USB-хоста — 5 и 4 (usb_cdc_host.cpp), они наполняют буфер.
constexpr UBaseType_t kFcPriority = 3;
constexpr UBaseType_t kStationPriority = 3;
constexpr UBaseType_t kNetPriority = 2;
constexpr UBaseType_t kDisplayPriority = 1;

void fcTask(void *) {
    for (;;) {
        // Будит USB-хост, когда пришли байты; таймаут — для отсчётов времени
        // (повтор запросов, потеря HEARTBEAT) без новых байтов.
        ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(20));

        bool esc = false;
        {
            otk::Guard guard;
            // В режиме ESC байты USB — ответы MSP/4-way: разбор MAVLink их бы
            // съел, а HEARTBEAT тестера закрыл бы ArduPilot вход в passthrough.
            if (!g_precheck.escActive()) {
                g_checker.update(g_usb_host);
            }
            // Во время обновления прошивки сверка не запускается: запись во флеш
            // и чтение тысячи параметров одновременно растягивают обе операции.
            if (!g_protocol.updating()) {
                g_precheck.update();
                esc = g_precheck.escActive();
            }
        }
        // Обмен с регулятором блокирующий (до секунд) — вне блокировки: станция,
        // сеть и индикатор всё это время работают. Состояние EscCheck берёт её сам.
        if (esc) {
            g_esc.step();
        }
    }
}

void stationTask(void *) {
    for (;;) {
        // Будит прерывание приёма UART; таймаут — для перезапуска после обновления.
        ulTaskNotifyTake(pdTRUE, pdMS_TO_TICKS(100));
        g_protocol.update();
    }
}

void netTask(void *) {
    for (;;) {
        {
            otk::Guard guard;
            // Сеть больше не мешает чтению параметров: обмен идёт без блокировки.
            g_wifi.update(false);
        }
        g_remote.update(g_wifi.connected());
        vTaskDelay(pdMS_TO_TICKS(20));
    }
}

void displayTask(void *) {
    TickType_t wake = xTaskGetTickCount();
    for (;;) {
        FcCheckResult res;
        PrecheckView pre;
        {
            otk::Guard guard;
            res = g_checker.result();
            pre = g_precheck.view();
        }
        g_display.update(res, pre);
        vTaskDelayUntil(&wake, pdMS_TO_TICKS(50));
    }
}

void start(TaskFunction_t fn, const char *name, uint32_t stack, UBaseType_t priority, TaskHandle_t *handle, BaseType_t core) {
    if (xTaskCreatePinnedToCore(fn, name, stack, nullptr, priority, handle, core) != pdPASS) {
        Serial.printf("[MAIN] FATAL: task %s not started\n", name);
    }
}

} // namespace

void setup() {
    // Кадр протокола станции с куском прошивки — до ~3 КБ: штатного буфера в 256 байт мало.
    Serial.setRxBufferSize(8192);
    Serial.begin(115200);
    delay(300);

    Serial.println();
    Serial.println("============================================");
    Serial.println("  ESP32 ArduPilot USB Flight Controller Test");
    Serial.printf("  firmware %s\n", TESTER_FW_VERSION);
    Serial.println("============================================");

    otk::stateLock();
    g_display.begin();
    g_store.begin();
    g_checker.begin();
    g_precheck.begin(g_store, g_checker, g_usb_host, g_esc);
    g_protocol.begin(g_store, g_precheck);
    g_wifi.begin(g_store, g_precheck);
    g_protocol.attachErp(g_wifi.erp());
    g_remote.begin(g_store, g_protocol);

    // Полётник и станция — на ядре 1, Wi‑Fi со своим стеком — на ядре 0.
    start(fcTask, "otk_fc", 8192, kFcPriority, &g_fc_task, 1);
    start(stationTask, "otk_station", 8192, kStationPriority, &g_station_task, 1);
    start(netTask, "otk_net", 8192, kNetPriority, nullptr, 0);
    start(displayTask, "otk_display", 4096, kDisplayPriority, nullptr, 1);

    g_usb_host.setRxNotify(g_fc_task);
    Serial.onReceive([] {
        if (g_station_task != nullptr) {
            xTaskNotifyGive(g_station_task);
        }
    });

    if (!g_usb_host.begin(USB_CDC_BAUDRATE)) {
        Serial.println("[MAIN] FATAL: USB Host failed to start!");
    }
}

void loop() {
    // Вся работа — в задачах (см. выше); задача Arduino не нужна.
    vTaskDelete(nullptr);
}
