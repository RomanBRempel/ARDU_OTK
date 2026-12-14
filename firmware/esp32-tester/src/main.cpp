#include <Arduino.h>
#include "config.h"
#include "usb_cdc_host.h"
#include "ardupilot_checker.h"
#include "status_display.h"
#include "otk_store.h"
#include "precheck.h"
#include "otk_protocol.h"
#include "otk_remote.h"
#include "otk_wifi.h"

static UsbCdcHost g_usb_host;
static ArduPilotChecker g_checker;
static StatusDisplay g_display;
static OtkStore g_store;
static Precheck g_precheck;
static OtkProtocol g_protocol;
static OtkWifi g_wifi;
static OtkRemote g_remote;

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

    g_display.begin();
    g_store.begin();
    g_checker.begin();
    g_precheck.begin(g_store, g_checker, g_usb_host);
    g_protocol.begin(g_store, g_precheck);
    g_wifi.begin(g_store, g_precheck);
    g_remote.begin(g_store, g_protocol);

    if (!g_usb_host.begin(USB_CDC_BAUDRATE)) {
        Serial.println("[MAIN] FATAL: USB Host failed to start!");
    }
}

void loop() {
    g_protocol.update();
    g_checker.update(g_usb_host);

    // Во время обновления прошивки сверка не запускается: запись во флеш и
    // чтение тысячи параметров одновременно растягивают обе операции.
    if (!g_protocol.updating()) {
        g_precheck.update();

        // Отправка по Wi‑Fi ждёт, пока тестер читает параметры борта: TCP-обмен
        // со станцией блокирует цикл на секунды, а поток PARAM_VALUE ждать не будет.
        g_wifi.update(g_precheck.view().phase == PrecheckPhase::READING);
    }

    // Команды станции по сети — и во время обновления прошивки: по этому
    // соединению она и идёт.
    g_remote.update(g_wifi.connected());

    g_display.update(g_checker.result(), g_precheck.view());

    // Пока читается таблица параметров, поток PARAM_VALUE идёт без пауз:
    // задержка цикла переполняла бы буфер приёма USB.
    delay(g_precheck.view().phase == PrecheckPhase::READING ? 1 : 10);
}
