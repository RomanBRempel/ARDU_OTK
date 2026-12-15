#pragma once

#include <Arduino.h>
#include <stddef.h>
#include <stdint.h>

// Общие примитивы протокола станции ОТК (docs/esp32-tester-protocol.md в ARDU_OTK).
namespace otk {

/// Сколько миллисекунд прошло от since до now. Отметка позже now — 0.
///
/// 🔴 Все отсчёты времени — только через неё. Цикл задачи берёт now = millis()
/// в начале, а отметки (HEARTBEAT, ответ станции) ставит millis() по ходу
/// разбора. Отметка выходит на 1–2 мс позже now, и беззнаковое now - since
/// давало ~4 млрд мс: «связь с полётником потеряна» посреди чтения
/// параметров, хотя HEARTBEAT шёл без перерыва.
inline uint32_t since(uint32_t now, uint32_t since_ms) {
    const int32_t d = static_cast<int32_t>(now - since_ms);
    return d > 0 ? static_cast<uint32_t>(d) : 0;
}

/// CRC-32 IEEE 802.3 (как zlib): контроль кадра @OTK.
uint32_t crc32(const uint8_t *data, size_t len);

/// HMAC-SHA256 в base64. false — ошибка mbedTLS.
bool hmacSha256Base64(const uint8_t *key, size_t key_len,
                      const uint8_t *data, size_t len,
                      String &out);

/// Метка сети в маяках станций: первые 8 байт HMAC-SHA256(ключ, "ardu-otk/beacon/v1"),
/// 16 hex-знаков в верхнем регистре (PrecheckSync.NetworkTag на станции).
String networkTag(const uint8_t *key32);

/// Случайный UUID v4 в виде "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx" (нижний регистр).
String uuid4();

/// Время UTC в формате подписи станции: "yyyy-MM-ddTHH:mm:ss.fffZ".
String formatUtc(uint64_t unix_ms);

/// MAC тестера "AA:BB:CC:DD:EE:FF" — ключ устройства в отметках.
String deviceMac();

/// Шестнадцатеричная строка в байты. false — неверная длина или знак.
bool hexToBytes(const char *hex, uint8_t *out, size_t out_len);

/// Битовое представление float32 из 8 hex-знаков. false — неверный формат.
bool hexToFloatBits(const char *hex, float &out);

} // namespace otk
