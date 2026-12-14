#pragma once

#include <Arduino.h>
#include "freertos/FreeRTOS.h"
#include "freertos/semphr.h"

// Тестер работает задачами FreeRTOS (main.cpp): полётник, порт станции,
// Wi‑Fi, индикатор — каждая просыпается по своему событию. Общее состояние
// (хранилище, проверка полётника, сверка) меняется только под этой
// блокировкой. Она рекурсивная: команда станции, взятая под блокировкой,
// может вызвать код, который берёт её сам.
namespace otk {

inline SemaphoreHandle_t stateLock() {
    static SemaphoreHandle_t lock = xSemaphoreCreateRecursiveMutex();
    return lock;
}

class Guard {
public:
    Guard() { xSemaphoreTakeRecursive(stateLock(), portMAX_DELAY); }
    ~Guard() { xSemaphoreGiveRecursive(stateLock()); }
    Guard(const Guard &) = delete;
    Guard &operator=(const Guard &) = delete;
};

// Отпускает блокировку на время сетевого обмена (секунды): задача полётника
// всё это время должна разбирать MAVLink. Только внутри одного Guard.
class Unguard {
public:
    Unguard() { xSemaphoreGiveRecursive(stateLock()); }
    ~Unguard() { xSemaphoreTakeRecursive(stateLock(), portMAX_DELAY); }
    Unguard(const Unguard &) = delete;
    Unguard &operator=(const Unguard &) = delete;
};

} // namespace otk
