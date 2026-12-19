#pragma once

// Кадры обмена с регулятором AM32 — чистые функции без Arduino: их собирает
// и проверяет [env:native] (test/test_esc_frames). Транспорт (USB полётника,
// одиночный провод) — в esc_link.h, порядок проверки — в esc_check.h.
//
// Источники (сверены по исходникам, на железе тестера не проверены):
//   MSP v1           — Betaflight msp_serial.c, ArduPilot AP_MSP / AP_BLHeli.
//   4-way interface  — Betaflight serial_4way.c, ArduPilot AP_BLHeli.cpp.
//   загрузчик BLHeli — Betaflight serial_4way_avrootloader.c (BL_*), AM32-bootloader main.c.
//   EEPROM AM32      — AM32 Inc/eeprom.h (EEprom_t, 192 байта).

#include <stddef.h>
#include <stdint.h>

namespace esc {

// --- CRC -------------------------------------------------------------------

/// CRC16 XMODEM (полином 0x1021, начальное 0): контроль кадров 4-way.
uint16_t crc16Xmodem(const uint8_t *data, size_t len, uint16_t crc = 0);

/// CRC16 загрузчика BLHeli/AM32 (полином 0xA001, младшим битом вперёд,
/// начальное 0 — CRC-16/ARC): контроль кадров прямого подключения.
uint16_t blCrc16(const uint8_t *data, size_t len, uint16_t crc = 0);

// --- MSP v1 ----------------------------------------------------------------

constexpr uint8_t kMspApiVersion = 1;
constexpr uint8_t kMspFcVariant = 2;
constexpr uint8_t kMspStatus = 101;
constexpr uint8_t kMspUid = 160;
constexpr uint8_t kMspSetPassthrough = 245;

/// Ответ MSP_STATUS: u16 cycleTime, u16 i2cErrors, u16 sensors, u32 flightModeFlags…
/// Бит 0 флагов — ARM (Betaflight msp.c, ArduPilot AP_MSP_Telem_Backend).
/// false — ответ короче 10 байт, о взводе судить нельзя.
bool mspStatusArmed(const uint8_t *data, size_t len, bool &armed);

/// Число регуляторов из ответа MSP_SET_PASSTHROUGH, не больше max_slots.
uint8_t passthroughSlots(const uint8_t *data, size_t len, uint8_t max_slots);

/// Запрос "$M<" len cmd data xor. 0 — не помещается в out.
size_t mspRequest(uint8_t cmd, const uint8_t *data, uint8_t len, uint8_t *out, size_t cap);

/// Разбор ответа MSP v1 по байту. Всё до "$M>" / "$M!" (MAVLink полётника,
/// мусор после переподключения) пропускается; кадр с неверной контрольной
/// суммой отбрасывается, поиск продолжается со следующего байта.
class MspParser {
public:
    void reset();
    /// true — принят целый кадр (cmd/data/len/error действительны до следующего feed).
    bool feed(uint8_t b);
    uint8_t cmd() const { return cmd_; }
    uint8_t len() const { return len_; }
    const uint8_t *data() const { return data_; }
    /// Полётник ответил "$M!": команда не поддерживается.
    bool error() const { return error_; }

private:
    enum class St : uint8_t { IDLE, M, DIR, LEN, CMD, DATA, SUM };
    St st_ = St::IDLE;
    bool error_ = false;
    uint8_t len_ = 0, cmd_ = 0, pos_ = 0, sum_ = 0;
    uint8_t data_[255] = {};
};

// --- 4-way interface ---------------------------------------------------------

constexpr uint8_t k4wRequestStart = 0x2F;
constexpr uint8_t k4wReplyStart = 0x2E;
constexpr uint8_t k4wTestAlive = 0x30;
constexpr uint8_t k4wInterfaceExit = 0x34;
constexpr uint8_t k4wDeviceReset = 0x35;
constexpr uint8_t k4wDeviceInitFlash = 0x37;
constexpr uint8_t k4wDeviceRead = 0x3A;
constexpr uint8_t k4wDeviceWrite = 0x3B;
constexpr uint8_t k4wAckOk = 0x00;

/// Наибольший кадр 4-way: заголовок 5 + 256 данных + ack + CRC 2.
constexpr size_t k4wMaxFrame = 5 + 256 + 3;

/// Запрос 0x2F cmd addrH addrL len data… crcH crcL; len 1..256 (256 уходит как 0).
/// Команда без данных всё равно несёт один байт (0): интерфейс читает len
/// байт, и len = 0 означал бы 256. 0 — не помещается или len вне 1..256.
size_t fourWayRequest(uint8_t cmd, uint16_t addr, const uint8_t *params, uint16_t len, uint8_t *out, size_t cap);

/// Разбор ответа 0x2E cmd addrH addrL len data… ack crcH crcL по байту.
/// Чужие байты до 0x2E пропускаются; кадр с неверной CRC отбрасывается, и
/// поиск начала продолжается с байта после его 0x2E.
class FourWayParser {
public:
    void reset() { n_ = 0; }
    bool feed(uint8_t b);
    uint8_t cmd() const { return buf_[1]; }
    uint16_t addr() const { return static_cast<uint16_t>((buf_[2] << 8) | buf_[3]); }
    uint16_t len() const { return buf_[4] == 0 ? 256 : buf_[4]; }
    const uint8_t *data() const { return buf_ + 5; }
    uint8_t ack() const { return buf_[5 + len()]; }

private:
    bool tryFrame();
    void resync();
    uint8_t buf_[k4wMaxFrame] = {};
    size_t n_ = 0;
};

// --- Загрузчик (прямое подключение) ----------------------------------------

constexpr uint8_t kBlAck = 0x30;            // brSUCCESS
constexpr uint8_t kBlRun = 0x00;            // CMD_RUN (RestartBootloader в Betaflight)
constexpr uint8_t kBlProgFlash = 0x01;      // CMD_PROG_FLASH
constexpr uint8_t kBlReadFlash = 0x03;      // CMD_READ_FLASH_SIL
constexpr uint8_t kBlSetBuffer = 0xFE;      // CMD_SET_BUFFER
constexpr uint8_t kBlSetAddress = 0xFF;     // CMD_SET_ADDRESS

/// Приветствие BootInit: 12×0x00, 0x0D, "BLHeli", 0xF4 0x7D (хвост — готовая CRC, не считается).
constexpr size_t kBlBootInitLen = 21;
extern const uint8_t kBlBootInit[kBlBootInitLen];

/// Ответ на BootInit: "471", пин, код флеша, 0x06, версия, страницы, ack 0x30.
constexpr size_t kBlBootInfoLen = 9;

/// Разбор ответа на BootInit в devinfo как у 4-way (DeviceInitFlash):
/// [0] = 0x06 (младший байт сигнатуры), [1] = код флеша, [2] = пин, [3] = 4 (imARM_BLB).
bool blParseBootInfo(const uint8_t *reply, size_t len, uint8_t devinfo[4]);

/// Кадр загрузчика: тело и CRC младшим байтом вперёд. 0 — не помещается.
size_t blFrame(const uint8_t *body, size_t len, uint8_t *out, size_t cap);

/// Кадры команд загрузчика (с CRC). Возвращают длину кадра.
size_t blSetAddress(uint16_t addr, uint8_t *out, size_t cap);
size_t blReadFlash(uint16_t len, uint8_t *out, size_t cap);     // len 1..256
size_t blSetBuffer(uint16_t len, uint8_t *out, size_t cap);     // len 1..256
size_t blProgFlash(uint8_t *out, size_t cap);
size_t blRun(uint8_t *out, size_t cap);

/// Данные с CRC в конце (ответ на чтение): true — CRC сошлась.
bool blCheckData(const uint8_t *buf, size_t data_len);

/// Отбрасывание эха на одном проводе: всё, что тестер передал, сразу
/// возвращается на его приём. Эхо сверяется побайтно: расхождение значит,
/// что на линии одновременно говорил регулятор (или линия неисправна).
class EchoFilter {
public:
    /// Ждать эхо этих байт (указатель должен жить до конца эха).
    void expect(const uint8_t *sent, size_t len) { sent_ = sent; len_ = len; pos_ = 0; bad_ = false; }
    /// 1 — байт ответа, 0 — байт эха, -1 — эхо не совпало.
    int feed(uint8_t b);
    bool echoDone() const { return pos_ >= len_; }
    bool bad() const { return bad_; }

private:
    const uint8_t *sent_ = nullptr;
    size_t len_ = 0, pos_ = 0;
    bool bad_ = false;
};

// --- EEPROM AM32 -------------------------------------------------------------

constexpr uint16_t kEepromSize = 192;
/// Магический адрес начала EEPROM для загрузчика AM32 ≥ v2.
constexpr uint16_t kEepromMagicAddr = 0x0020;
constexpr uint8_t kOffEepromVersion = 1;
constexpr uint8_t kOffFwMajor = 3;
constexpr uint8_t kOffFwMinor = 4;

/// Адрес EEPROM для старого загрузчика (NACK на 0x0020) по коду флеша; 0 — неизвестен.
uint16_t legacyEepromAddr(uint8_t flash_code);

/// Регулятор — AM32/ARM BLB: devinfo[0] = 0x06.
inline bool isAm32(const uint8_t devinfo[4]) { return devinfo[0] == 0x06; }

/// Имя поля EEprom_t (snake_case как в AM32 eeprom.h; вложенные — через "_":
/// limits_temperature, servo_low_threshold, can_can_node…) или nullptr.
const char *fieldName(uint16_t offset);

/// Имя поля для отметки: "ESC.motor_kv"; неизвестное — "ESC.byte<N>".
void fieldLabel(uint16_t offset, char *out, size_t cap);

/// "major.minor" → числа. false — не тот формат.
bool parseVersion(const char *text, uint8_t &major, uint8_t &minor);

/// Шестнадцатеричная запись байт в верхнем регистре (out — 2*len+1).
void toHex(const uint8_t *data, size_t len, char *out);

} // namespace esc
