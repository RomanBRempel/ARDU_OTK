#pragma once

#include <Arduino.h>

// ============================================================================
// Конфигурация тестера полетного контроллера ArduPilot (только ESP32-S3)
// ============================================================================

// --- OLED дисплей SSD1306 (128x64, I2C) ---
// Установите 0, если OLED-дисплей не используется (при 1 и отсутствии экрана
// прошивка автоматически продолжит работу только со светодиодами и Serial).
#define ENABLE_OLED 1
#define OLED_WIDTH 128
#define OLED_HEIGHT 64
#define OLED_I2C_ADDR 0x3C

// I2C пины для OLED (не пересекаются с USB GPIO19/20)
#define PIN_I2C_SDA 8
#define PIN_I2C_SCL 9

// --- Внешние дискретные светодиоды (через резистор 220-330 Ом на GND) ---
// Установите -1, чтобы отключить конкретный светодиод.
#define PIN_LED_OK   4   // Зеленый: ArduPilot обнаружен и отвечает
#define PIN_LED_ERR  5   // Красный: ошибка (не ArduPilot / нет MAVLink / не CDC)
#define PIN_LED_WAIT 6   // Синий/желтый: ожидание USB или опрос MAVLink
#define LED_ACTIVE_HIGH 1

// --- Встроенный адресный RGB светодиод (WS2812 на ESP32-S3-DevKitC-1) ---
// Установите 0, если на вашей плате нет встроенного WS2812.
#define ENABLE_ONBOARD_RGB 1
#define RGB_LED_BRIGHTNESS 32
#ifndef PIN_RGB_LED
  #ifdef RGB_BUILTIN
    #define PIN_RGB_LED RGB_BUILTIN
  #else
    #define PIN_RGB_LED 48  // ESP32-S3-DevKitC-1 v1.1 (на некоторых клонах GPIO 38)
  #endif
#endif

// --- Параметры USB CDC-ACM и MAVLink ---
#define USB_CDC_BAUDRATE 115200

// Таймаут ожидания первого MAVLink HEARTBEAT после подключения USB (мс).
// Учтено время холодного старта STM32/ChibiOS (обычно 3-6 секунд).
#define MAVLINK_DETECT_TIMEOUT_MS 10000

// Таймаут потери связи после успешного обнаружения ArduPilot (мс).
#define MAVLINK_LINK_LOST_MS 4000

// Интервал отправки GCS HEARTBEAT со стороны ESP32 (мс).
#define MAVLINK_GCS_HEARTBEAT_INTERVAL_MS 1000

// Интервал повторного запроса AUTOPILOT_VERSION пока версия не получена (мс).
#define MAVLINK_VERSION_REQ_INTERVAL_MS 1500
#define MAVLINK_VERSION_REQ_MAX_ATTEMPTS 6

// Системный ID и ID компонента нашего тестера (как GCS)
#define TESTER_MAVLINK_SYSID 255
#define TESTER_MAVLINK_COMPID MAV_COMP_ID_MISSIONPLANNER

// --- Предпроверка по эталону станции ОТК ---
// Версия прошивки тестера: станция видит её в ответе hello и по ней решает,
// нужно ли обновление. Сборка релиза задаёт её равной версии ARDU_OTK
// (PLATFORMIO_BUILD_FLAGS=-DTESTER_FW_VERSION=\"1.2.3\").
#ifndef TESTER_FW_VERSION
#define TESTER_FW_VERSION "0.0.0-dev"
#endif

// Сколько ждать AUTOPILOT_VERSION (UID платы) перед чтением параметров (мс).
#define PRECHECK_VERSION_WAIT_MS 10000

// Пауза в потоке PARAM_VALUE, после которой недостающие имена дозапрашиваются по индексу (мс).
#define PRECHECK_PARAM_STALL_MS 1000

// Сколько раундов дозапроса без прогресса допускается, прежде чем чтение признаётся неудачным.
#define PRECHECK_MAX_IDLE_ROUNDS 8

// Общий предел чтения таблицы параметров (мс).
#define PRECHECK_READ_TIMEOUT_MS 90000

// Наибольшее число параметров борта, которое тестер держит в памяти.
#define PRECHECK_MAX_PARAMS 2500

// --- Сервисная проверка (борт из списка сервисных станции) ---
// Окно, за которое GPS и компас должны прислать данные (мс). Оба пришли
// раньше — проверка заканчивается сразу.
#define SERVICE_CHECK_WINDOW_MS 10000

// Как часто повторять запрос потоков GPS_RAW_INT, SYS_STATUS и RAW_IMU, пока
// они не пошли (мс), и с каким интервалом их просить (мкс).
#define SERVICE_STREAM_REQUEST_MS 2000
#define SERVICE_STREAM_INTERVAL_US 200000

// --- Регуляторы AM32 (режим ESC) ---
// Слотов стенда — не больше стольких выходов моторов сервисного полётника.
// Сколько их на самом деле, тестер берёт из ответа MSP_SET_PASSTHROUGH (число
// моторов в микшере Betaflight / бит в SERVO_BLH_MASK ArduPilot), не из настройки.
#define ESC_MAX_SLOTS 8

// Прямое подключение сигнального провода регулятора (без полётника), разъём «ESC».
// GPIO 7: свободен на ESP32-S3-DevKitC-1 (не strapping, не USB 19/20, не UART0
// 43/44, не I2C OLED 8/9, не светодиоды 4/5/6/48, не PSRAM 35–37), выведен на
// разъём J1 рядом с 4/5/6. Схема: GPIO 7 — 1 кОм — сигнал регулятора, подтяжка
// 10 кОм к 3,3 В на стороне регулятора; земля общая. Один провод на приём и
// передачу — см. EscLinkDirect (esc_link.cpp).
#define ESC_DIRECT_PIN 7
#define ESC_DIRECT_BAUD 19200

// Вход в passthrough: MSP_SET_PASSTHROUGH повторяется раз в ESC_MSP_RETRY_MS,
// пока не истечёт ESC_MSP_CONNECT_MS. ArduPilot принимает MSP, только если по USB
// 4 с не было MAVLink от тестера, — в режиме ESC тестер MAVLink не шлёт.
// Не проверено на стенде.
#define ESC_MSP_CONNECT_MS 6000
#define ESC_MSP_RETRY_MS 1000
// Пауза перед новой попыткой войти в passthrough после неудачи (мс).
#define ESC_CONNECT_RETRY_MS 3000

// Обход слотов (DeviceInitFlash / BootInit по очереди) начинается не чаще
// раза в ESC_POLL_MS.
#define ESC_POLL_MS 1000
// Повторов команды обмена с регулятором при ошибке связи (CRC, таймаут).
#define ESC_IO_TRIES 3
// Все слоты пусты столько мс — подсказка на OLED «power?».
#define ESC_POWER_HINT_MS 10000
// Пауза в обмене 4-way, после которой шлётся InterfaceTestAlive: ArduPilot
// выходит из passthrough без обмена. Не проверено на стенде.
#define ESC_KEEPALIVE_MS 500

// Проверенный регулятор повторно не проверяется, пока слот не пропустил
// ESC_GONE_MISSES опросов подряд и с первого пропуска не прошло ESC_GONE_MS.
// После DeviceReset регулятор перезапускается и сам пропадает на время
// перезапуска — первые ESC_REBOOT_GRACE_MS отсутствие не считается.
// Не проверено на стенде.
#define ESC_GONE_MS 2000
#define ESC_GONE_MISSES 2
#define ESC_REBOOT_GRACE_MS 4000

// Сколько тестер ждёт регулятор по команде esc_read (у станции срок 20 с).
#define ESC_READ_TIMEOUT_MS 18000

// Отметки прямо в ERP (otk_erp.cpp, docs/esp32-tester-protocol.md, «Отправка в ERP
// напрямую»): ни одна станция сети не отвечала ERP_FALLBACK_MS — тестер с
// токеном ERP шлёт неотправленные отметки сам, пачками до ERP_BATCH, не чаще раза
// в ERP_RETRY_MS после неудачи. Отметки остаются в очереди до станции.
#define ERP_FALLBACK_MS (10UL * 60UL * 1000UL)
#define ERP_RETRY_MS (5UL * 60UL * 1000UL)
#define ERP_BATCH 20
#define ERP_HTTP_TIMEOUT_MS 20000
