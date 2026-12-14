#pragma once

#include <Arduino.h>
#include <stddef.h>
#include <stdint.h>

// Общие примитивы протокола станции ОТК (docs/esp32-tester-protocol.md в ARDU_OTK).
namespace otk {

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
