// Юнит-тесты кадров обмена с регулятором AM32 (esc_frames.cpp) на ПК:
// pio test -e native. Эталонные значения посчитаны независимо от прошивки
// (CRC — по каталогу CRC RevEng: XMODEM и ARC, проверочная строка "123456789").

#include <string.h>
#include <unity.h>

#include "esc_frames.h"

void setUp() {}
void tearDown() {}

static const uint8_t kCheck[] = {'1', '2', '3', '4', '5', '6', '7', '8', '9'};

// --- CRC ---------------------------------------------------------------------

void test_crc_xmodem_check_vector() {
    TEST_ASSERT_EQUAL_HEX16(0x31C3, esc::crc16Xmodem(kCheck, sizeof(kCheck)));
}

void test_bl_crc_check_vector() {
    // CRC-16/ARC: полином 0xA001 отражённый, начальное 0 — как ByteCrc в
    // Betaflight и Crc16.Compute в ESC_Configurator (Am32.Protocol).
    TEST_ASSERT_EQUAL_HEX16(0xBB3D, esc::blCrc16(kCheck, sizeof(kCheck)));
}

void test_bl_crc_incremental() {
    const uint16_t part = esc::blCrc16(kCheck, 4);
    TEST_ASSERT_EQUAL_HEX16(0xBB3D, esc::blCrc16(kCheck + 4, sizeof(kCheck) - 4, part));
}

// --- MSP ---------------------------------------------------------------------

void test_msp_request_passthrough() {
    uint8_t out[16];
    const size_t n = esc::mspRequest(esc::kMspSetPassthrough, nullptr, 0, out, sizeof(out));
    const uint8_t expected[] = {'$', 'M', '<', 0x00, 245, 245};
    TEST_ASSERT_EQUAL(sizeof(expected), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(expected, out, n);
}

void test_msp_request_with_data() {
    uint8_t out[16];
    const uint8_t data[] = {0x10, 0x20};
    const size_t n = esc::mspRequest(7, data, 2, out, sizeof(out));
    const uint8_t expected[] = {'$', 'M', '<', 2, 7, 0x10, 0x20, static_cast<uint8_t>(2 ^ 7 ^ 0x10 ^ 0x20)};
    TEST_ASSERT_EQUAL(sizeof(expected), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(expected, out, n);
    TEST_ASSERT_EQUAL(0, esc::mspRequest(7, data, 2, out, 7));   // не помещается
}

static bool feedAll(esc::MspParser &p, const uint8_t *data, size_t len) {
    bool got = false;
    for (size_t i = 0; i < len; ++i) {
        if (p.feed(data[i])) {
            got = true;
        }
    }
    return got;
}

void test_msp_reply_after_garbage_and_mavlink() {
    // Перед ответом — мусор, MAVLink v2 HEARTBEAT (0xFD…) с "$M" внутри и эхо
    // запроса "$M<": парсер находит только "$M>" с верной суммой.
    const uint8_t stream[] = {
        0x00, 0x55, 0xFF,
        0xFD, 0x09, 0x00, 0x00, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, '$', 'M', 0x00, 0x00, 0x02, 0x03, 0x51, 0x04, 0x03, 0x1C, 0x7F,
        '$', 'M', '<', 0x00, 245, 245,
        '$', 'M', '>', 0x01, 245, 0x04, static_cast<uint8_t>(0x01 ^ 245 ^ 0x04),
    };
    esc::MspParser p;
    p.reset();
    TEST_ASSERT_TRUE(feedAll(p, stream, sizeof(stream)));
    TEST_ASSERT_EQUAL_UINT8(245, p.cmd());
    TEST_ASSERT_EQUAL_UINT8(1, p.len());
    TEST_ASSERT_EQUAL_UINT8(4, p.data()[0]);
    TEST_ASSERT_FALSE(p.error());
}

void test_msp_reply_variant() {
    const uint8_t sum = static_cast<uint8_t>(4 ^ 2 ^ 'B' ^ 'T' ^ 'F' ^ 'L');
    const uint8_t stream[] = {'x', '$', '$', 'M', '>', 4, 2, 'B', 'T', 'F', 'L', sum};
    esc::MspParser p;
    p.reset();
    TEST_ASSERT_TRUE(feedAll(p, stream, sizeof(stream)));
    TEST_ASSERT_EQUAL_UINT8(2, p.cmd());
    TEST_ASSERT_EQUAL_MEMORY("BTFL", p.data(), 4);
}

void test_msp_bad_checksum_rejected() {
    const uint8_t stream[] = {'$', 'M', '>', 0x01, 245, 0x04, 0x00};
    esc::MspParser p;
    p.reset();
    TEST_ASSERT_FALSE(feedAll(p, stream, sizeof(stream)));
}

void test_msp_error_reply() {
    const uint8_t stream[] = {'$', 'M', '!', 0x00, 160, 160};
    esc::MspParser p;
    p.reset();
    TEST_ASSERT_TRUE(feedAll(p, stream, sizeof(stream)));
    TEST_ASSERT_TRUE(p.error());
    TEST_ASSERT_EQUAL_UINT8(160, p.cmd());
}

// --- 4-way -------------------------------------------------------------------

void test_four_way_request_init_flash() {
    uint8_t out[16];
    const uint8_t motor = 0;
    const size_t n = esc::fourWayRequest(esc::k4wDeviceInitFlash, 0, &motor, 1, out, sizeof(out));
    // CRC XMODEM от 2F 37 00 00 01 00 = 0xA800.
    const uint8_t expected[] = {0x2F, 0x37, 0x00, 0x00, 0x01, 0x00, 0xA8, 0x00};
    TEST_ASSERT_EQUAL(sizeof(expected), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(expected, out, n);
}

void test_four_way_request_read_eeprom() {
    uint8_t out[16];
    const uint8_t count = 192;
    const size_t n = esc::fourWayRequest(esc::k4wDeviceRead, 0x0020, &count, 1, out, sizeof(out));
    TEST_ASSERT_EQUAL(8, n);
    TEST_ASSERT_EQUAL_HEX8(0x3A, out[1]);
    TEST_ASSERT_EQUAL_HEX8(0x00, out[2]);
    TEST_ASSERT_EQUAL_HEX8(0x20, out[3]);
    TEST_ASSERT_EQUAL_HEX8(0x01, out[4]);
    TEST_ASSERT_EQUAL_HEX8(192, out[5]);
    const uint16_t crc = esc::crc16Xmodem(out, 6);
    TEST_ASSERT_EQUAL_HEX8(crc >> 8, out[6]);
    TEST_ASSERT_EQUAL_HEX8(crc & 0xFF, out[7]);
}

void test_four_way_request_256_and_limits() {
    static uint8_t out[esc::k4wMaxFrame];
    static uint8_t data[256];
    memset(data, 0xA5, sizeof(data));
    const size_t n = esc::fourWayRequest(esc::k4wDeviceWrite, 0x7C00, data, 256, out, sizeof(out));
    TEST_ASSERT_EQUAL(263, n);
    TEST_ASSERT_EQUAL_HEX8(0x00, out[4]);   // 256 уходит как 0
    TEST_ASSERT_EQUAL(0, esc::fourWayRequest(esc::k4wDeviceWrite, 0, data, 0, out, sizeof(out)));
    TEST_ASSERT_EQUAL(0, esc::fourWayRequest(esc::k4wDeviceWrite, 0, data, 257, out, sizeof(out)));
}

void test_four_way_reply_parse_with_garbage() {
    // Ответ DeviceInitFlash: devinfo 06 1F 00 04, ack 0; CRC = 0x8DF9.
    const uint8_t stream[] = {
        0x00, 0x2E, 0x99,                                     // мусор и ложное начало
        0x2E, 0x37, 0x00, 0x00, 0x04, 0x06, 0x1F, 0x00, 0x04, 0x00, 0x8D, 0xF9,
    };
    esc::FourWayParser p;
    p.reset();
    bool got = false;
    for (uint8_t b : stream) {
        if (p.feed(b)) {
            got = true;
            break;
        }
    }
    TEST_ASSERT_TRUE(got);
    TEST_ASSERT_EQUAL_HEX8(0x37, p.cmd());
    TEST_ASSERT_EQUAL(4, p.len());
    TEST_ASSERT_EQUAL_HEX8(0x06, p.data()[0]);
    TEST_ASSERT_EQUAL_HEX8(0x1F, p.data()[1]);
    TEST_ASSERT_EQUAL_HEX8(0x00, p.ack());
}

void test_four_way_reply_bad_crc_rejected() {
    const uint8_t stream[] = {0x2E, 0x37, 0x00, 0x00, 0x04, 0x06, 0x1F, 0x00, 0x04, 0x00, 0x8D, 0xF8};
    esc::FourWayParser p;
    p.reset();
    bool got = false;
    for (uint8_t b : stream) {
        got = got || p.feed(b);
    }
    TEST_ASSERT_FALSE(got);
}

void test_four_way_reply_nack() {
    uint8_t frame[16] = {0x2E, 0x37, 0x00, 0x00, 0x01, 0x00, 0x08};
    const uint16_t crc = esc::crc16Xmodem(frame, 7);
    frame[7] = static_cast<uint8_t>(crc >> 8);
    frame[8] = static_cast<uint8_t>(crc & 0xFF);
    esc::FourWayParser p;
    p.reset();
    bool got = false;
    for (int i = 0; i < 9; ++i) {
        got = got || p.feed(frame[i]);
    }
    TEST_ASSERT_TRUE(got);
    TEST_ASSERT_EQUAL_HEX8(0x08, p.ack());
}

// --- Загрузчик ---------------------------------------------------------------

void test_bl_boot_init_frame() {
    TEST_ASSERT_EQUAL(21, esc::kBlBootInitLen);
    for (int i = 0; i < 12; ++i) {
        TEST_ASSERT_EQUAL_HEX8(0x00, esc::kBlBootInit[i]);
    }
    TEST_ASSERT_EQUAL_HEX8(0x0D, esc::kBlBootInit[12]);
    TEST_ASSERT_EQUAL_MEMORY("BLHeli", esc::kBlBootInit + 13, 6);
    TEST_ASSERT_EQUAL_HEX8(0xF4, esc::kBlBootInit[19]);
    TEST_ASSERT_EQUAL_HEX8(0x7D, esc::kBlBootInit[20]);
}

void test_bl_boot_info_parse() {
    // AM32-bootloader: deviceInfo = "471", пин, 0x1F, 0x06, 0x06, 0x01, ack 0x30.
    const uint8_t reply[] = {'4', '7', '1', 0x00, 0x1F, 0x06, 0x06, 0x01, 0x30};
    uint8_t devinfo[4];
    TEST_ASSERT_TRUE(esc::blParseBootInfo(reply, sizeof(reply), devinfo));
    TEST_ASSERT_EQUAL_HEX8(0x06, devinfo[0]);
    TEST_ASSERT_EQUAL_HEX8(0x1F, devinfo[1]);
    TEST_ASSERT_TRUE(esc::isAm32(devinfo));
    const uint8_t bad[] = {'4', '7', '2', 0x00, 0x1F, 0x06, 0x06, 0x01, 0x30};
    TEST_ASSERT_FALSE(esc::blParseBootInfo(bad, sizeof(bad), devinfo));
    TEST_ASSERT_FALSE(esc::blParseBootInfo(reply, 8, devinfo));
}

void test_bl_command_frames() {
    uint8_t out[8];
    // SET_ADDRESS 0x0020: FF 00 00 20 + CRC ARC 0xCC31 младшим вперёд.
    size_t n = esc::blSetAddress(0x0020, out, sizeof(out));
    const uint8_t addr[] = {0xFF, 0x00, 0x00, 0x20, 0x31, 0xCC};
    TEST_ASSERT_EQUAL(sizeof(addr), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(addr, out, n);

    // READ_FLASH 192: 03 C0 + CRC 0xA000.
    n = esc::blReadFlash(192, out, sizeof(out));
    const uint8_t rd[] = {0x03, 0xC0, 0x00, 0xA0};
    TEST_ASSERT_EQUAL(sizeof(rd), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(rd, out, n);

    // RUN: 00 00 + CRC 0x0000.
    n = esc::blRun(out, sizeof(out));
    const uint8_t run[] = {0x00, 0x00, 0x00, 0x00};
    TEST_ASSERT_EQUAL(sizeof(run), n);
    TEST_ASSERT_EQUAL_HEX8_ARRAY(run, out, n);

    n = esc::blSetBuffer(192, out, sizeof(out));
    TEST_ASSERT_EQUAL(6, n);
    TEST_ASSERT_EQUAL_HEX8(0xFE, out[0]);
    TEST_ASSERT_EQUAL_HEX8(0x00, out[2]);
    TEST_ASSERT_EQUAL_HEX8(192, out[3]);
    n = esc::blSetBuffer(256, out, sizeof(out));
    TEST_ASSERT_EQUAL_HEX8(0x01, out[2]);
    TEST_ASSERT_EQUAL_HEX8(0x00, out[3]);

    n = esc::blProgFlash(out, sizeof(out));
    TEST_ASSERT_EQUAL(4, n);
    TEST_ASSERT_EQUAL_HEX8(0x01, out[0]);
    TEST_ASSERT_EQUAL_HEX8(0x01, out[1]);
}

void test_bl_check_data() {
    uint8_t buf[11];
    memcpy(buf, kCheck, 9);
    buf[9] = 0x3D;   // 0xBB3D младшим вперёд
    buf[10] = 0xBB;
    TEST_ASSERT_TRUE(esc::blCheckData(buf, 9));
    buf[10] = 0xBC;
    TEST_ASSERT_FALSE(esc::blCheckData(buf, 9));
}

void test_echo_filter_drops_echo() {
    uint8_t frame[8];
    const size_t n = esc::blSetAddress(0x0020, frame, sizeof(frame));
    esc::EchoFilter echo;
    echo.expect(frame, n);
    for (size_t i = 0; i < n; ++i) {
        TEST_ASSERT_EQUAL(0, echo.feed(frame[i]));
    }
    TEST_ASSERT_TRUE(echo.echoDone());
    TEST_ASSERT_EQUAL(1, echo.feed(0x30));   // ответ регулятора
    TEST_ASSERT_FALSE(echo.bad());
}

void test_echo_filter_mismatch() {
    const uint8_t sent[] = {0x03, 0xC0, 0x00, 0xA0};
    esc::EchoFilter echo;
    echo.expect(sent, sizeof(sent));
    TEST_ASSERT_EQUAL(0, echo.feed(0x03));
    TEST_ASSERT_EQUAL(-1, echo.feed(0x30));   // регулятор заговорил поверх эха
    TEST_ASSERT_TRUE(echo.bad());
    TEST_ASSERT_FALSE(echo.echoDone());
}

// --- EEPROM ------------------------------------------------------------------

void test_field_labels() {
    char name[48];
    esc::fieldLabel(26, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.motor_kv", name);
    esc::fieldLabel(17, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.dir_reversed", name);
    esc::fieldLabel(36, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.low_voltage_cut_off", name);
    esc::fieldLabel(43, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.limits_temperature", name);
    esc::fieldLabel(44, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.limits_current", name);
    esc::fieldLabel(15, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.byte15", name);
    esc::fieldLabel(100, name, sizeof(name));
    TEST_ASSERT_EQUAL_STRING("ESC.byte100", name);
}

void test_legacy_address_and_version() {
    TEST_ASSERT_EQUAL_HEX16(0x7C00, esc::legacyEepromAddr(0x1F));
    TEST_ASSERT_EQUAL_HEX16(0xF800, esc::legacyEepromAddr(0x35));
    TEST_ASSERT_EQUAL_HEX16(0x7800, esc::legacyEepromAddr(0x51));
    TEST_ASSERT_EQUAL_HEX16(0x7E00, esc::legacyEepromAddr(0x2B));
    TEST_ASSERT_EQUAL_HEX16(0x0000, esc::legacyEepromAddr(0x00));

    uint8_t major = 0, minor = 0;
    TEST_ASSERT_TRUE(esc::parseVersion("2.18", major, minor));
    TEST_ASSERT_EQUAL_UINT8(2, major);
    TEST_ASSERT_EQUAL_UINT8(18, minor);
    TEST_ASSERT_FALSE(esc::parseVersion("2", major, minor));
    TEST_ASSERT_FALSE(esc::parseVersion("2.18.1", major, minor));
    TEST_ASSERT_FALSE(esc::parseVersion("", major, minor));
}

int main(int, char **) {
    UNITY_BEGIN();
    RUN_TEST(test_crc_xmodem_check_vector);
    RUN_TEST(test_bl_crc_check_vector);
    RUN_TEST(test_bl_crc_incremental);
    RUN_TEST(test_msp_request_passthrough);
    RUN_TEST(test_msp_request_with_data);
    RUN_TEST(test_msp_reply_after_garbage_and_mavlink);
    RUN_TEST(test_msp_reply_variant);
    RUN_TEST(test_msp_bad_checksum_rejected);
    RUN_TEST(test_msp_error_reply);
    RUN_TEST(test_four_way_request_init_flash);
    RUN_TEST(test_four_way_request_read_eeprom);
    RUN_TEST(test_four_way_request_256_and_limits);
    RUN_TEST(test_four_way_reply_parse_with_garbage);
    RUN_TEST(test_four_way_reply_bad_crc_rejected);
    RUN_TEST(test_four_way_reply_nack);
    RUN_TEST(test_bl_boot_init_frame);
    RUN_TEST(test_bl_boot_info_parse);
    RUN_TEST(test_bl_command_frames);
    RUN_TEST(test_bl_check_data);
    RUN_TEST(test_echo_filter_drops_echo);
    RUN_TEST(test_echo_filter_mismatch);
    RUN_TEST(test_field_labels);
    RUN_TEST(test_legacy_address_and_version);
    return UNITY_END();
}
