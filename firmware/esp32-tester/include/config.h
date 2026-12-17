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
