#pragma once

#include <Arduino.h>
#include <stdint.h>
#include "usb_cdc_host.h"
#include <MAVLink.h>

enum class CheckStatus : uint8_t {
    WAIT_USB = 0,       // Ожидание подключения полетного контроллера по USB
    PROBING_MAVLINK,    // USB CDC-ACM подключен, ждем MAVLink HEARTBEAT
    ARDUPILOT_OK,       // Подтвержден ArduPilot (MAV_AUTOPILOT_ARDUPILOTMEGA)
    ERR_NOT_CDC,        // Подключено USB-устройство без интерфейса CDC-ACM
    ERR_NO_MAVLINK,     // USB CDC-ACM есть, но MAVLink HEARTBEAT не получен за таймаут
    ERR_NOT_ARDUPILOT,  // MAVLink есть, но прошивка НЕ ArduPilot (например PX4)
    ERR_LINK_LOST       // Потерян HEARTBEAT при активном USB-соединении
};

struct FcCheckResult {
    CheckStatus status = CheckStatus::WAIT_USB;

    // USB данные
    uint16_t usb_vid = 0;
    uint16_t usb_pid = 0;
    uint32_t usb_connected_ms = 0;

    // MAVLink HEARTBEAT
    uint8_t sysid = 0;
    uint8_t compid = 0;
    uint8_t mav_type = 0;
    uint8_t autopilot = 0;
    uint8_t base_mode = 0;
    uint32_t custom_mode = 0;
    uint8_t system_status = 0;
    uint8_t mavlink_version = 0;
    bool armed = false;
    uint32_t hb_count = 0;
    uint32_t last_hb_ms = 0;
    uint32_t rx_bytes = 0;

    // AUTOPILOT_VERSION
    bool has_version = false;
    uint8_t fw_major = 0;
    uint8_t fw_minor = 0;
    uint8_t fw_patch = 0;
    uint8_t fw_type = 0;
    char fw_version_str[24] = "";
    char git_hash[12] = "";
    uint32_t board_version = 0;
    uint32_t flight_sw_version = 0;

    // Восемь байт flight_custom_version как прислал борт (до первого нуля), без замен.
    char fw_custom_raw[9] = "";

    // UID платы в формате станции ОТК (AutopilotVersionMessage.FormatBoardUid):
    // uid2 без хвостовых нулей в hex, иначе uid (16 hex), иначе пусто.
    char board_uid[40] = "";

    // Баннер прошивки из STATUSTEXT (например, "ArduCopter V4.5.7 (abc123)")
    char banner[52] = "";
};

class ArduPilotChecker {
public:
    void begin();
    void update(UsbCdcHost &usb);

    const FcCheckResult &result() const { return res_; }

    /// Номер сессии связи с полётником: растёт при каждом новом подключении USB.
    uint32_t sessionId() const { return session_id_; }

    /// Получатель всех принятых MAVLink-сообщений (для предпроверки).
    using MessageSink = void (*)(const mavlink_message_t &msg, void *ctx);
    void setMessageSink(MessageSink sink, void *ctx) { sink_ = sink; sink_ctx_ = ctx; }

    /// Отправляет готовое сообщение полётнику. false — нет связи.
    bool send(UsbCdcHost &usb, const mavlink_message_t &msg);

    static const char *statusName(CheckStatus status);
    static const char *mavTypeName(uint8_t type);
    static const char *autopilotName(uint8_t autopilot);
    static const char *systemStatusName(uint8_t sys_status);
    static const char *flightModeName(uint8_t mav_type, uint32_t custom_mode);

private:
    void resetSession();
    void processByte(uint8_t c);
    void sendGcsHeartbeat(UsbCdcHost &usb);
    void sendCommandLong(UsbCdcHost &usb, uint16_t cmd, float p1 = 0.0f, float p2 = 0.0f);
    void formatFwVersion(uint32_t sw_ver);
    static void formatBoardUid(const uint8_t *uid2, size_t len, uint64_t uid, char *out, size_t out_len);
    void logSummary();

    FcCheckResult res_{};
    UsbCdcState last_usb_state_ = UsbCdcState::DISCONNECTED;
    CheckStatus last_logged_status_ = CheckStatus::WAIT_USB;

    uint32_t last_gcs_hb_ms_ = 0;
    uint32_t last_ver_req_ms_ = 0;
    uint8_t ver_req_attempts_ = 0;
    bool banner_requested_ = false;
    bool summary_logged_ = false;
    uint32_t session_id_ = 0;
    MessageSink sink_ = nullptr;
    void *sink_ctx_ = nullptr;
};
