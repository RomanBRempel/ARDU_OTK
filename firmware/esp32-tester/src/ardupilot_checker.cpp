#include "ardupilot_checker.h"
#include "config.h"
#include "otk_util.h"
#include <MAVLink.h>
#include <stdio.h>
#include <string.h>

namespace {
constexpr uint16_t kMavCmdDoSendBanner = 42428; // ArduPilot MAV_CMD_DO_SEND_BANNER

bool isCopterType(uint8_t t) {
    return t == MAV_TYPE_QUADROTOR || t == MAV_TYPE_HEXAROTOR ||
           t == MAV_TYPE_OCTOROTOR || t == MAV_TYPE_TRICOPTER ||
           t == MAV_TYPE_COAXIAL || t == MAV_TYPE_HELICOPTER ||
           t == MAV_TYPE_DODECAROTOR;
}

bool isPlaneType(uint8_t t) {
    // 1 = Fixed Wing, 19..25 = VTOL (Tailsitter/Tiltrotor/Fixedrotor/Tiltwing)
    return t == MAV_TYPE_FIXED_WING || (t >= 19 && t <= 25);
}

bool isRoverType(uint8_t t) {
    return t == MAV_TYPE_GROUND_ROVER || t == MAV_TYPE_SURFACE_BOAT;
}
} // namespace

void ArduPilotChecker::begin() {
    resetSession();
    last_usb_state_ = UsbCdcState::DISCONNECTED;
    last_logged_status_ = CheckStatus::WAIT_USB;
}

void ArduPilotChecker::resetSession() {
    session_id_++;
    res_ = FcCheckResult{};
    res_.status = CheckStatus::WAIT_USB;
    last_gcs_hb_ms_ = 0;
    last_ver_req_ms_ = 0;
    ver_req_attempts_ = 0;
    banner_requested_ = false;
    summary_logged_ = false;
}

void ArduPilotChecker::update(UsbCdcHost &usb) {
    const uint32_t now = millis();
    const UsbCdcState usb_state = usb.state();

    // Отслеживаем переходы состояния USB Host
    if (usb_state != last_usb_state_) {
        last_usb_state_ = usb_state;

        if (usb_state == UsbCdcState::DISCONNECTED) {
            resetSession();
        } else if (usb_state == UsbCdcState::UNSUPPORTED_DEVICE) {
            resetSession();
            UsbDeviceInfo info = usb.deviceInfo();
            res_.usb_vid = info.vid;
            res_.usb_pid = info.pid;
            res_.status = CheckStatus::ERR_NOT_CDC;
        } else if (usb_state == UsbCdcState::ENUMERATING || usb_state == UsbCdcState::CDC_READY) {
            if (res_.status == CheckStatus::WAIT_USB || res_.status == CheckStatus::ERR_NOT_CDC) {
                resetSession();
                res_.status = CheckStatus::PROBING_MAVLINK;
                res_.usb_connected_ms = now;
            }
            UsbDeviceInfo info = usb.deviceInfo();
            res_.usb_vid = info.vid;
            res_.usb_pid = info.pid;
        }
    }

    if (usb_state == UsbCdcState::CDC_READY) {
        // 1. Читаем все доступные байты и разбираем MAVLink v1/v2
        int c = -1;
        while ((c = usb.read()) >= 0) {
            res_.rx_bytes++;
            processByte(static_cast<uint8_t>(c));
        }

        // 2. Периодически шлем GCS HEARTBEAT, чтобы активировать MAVLink-поток на ПК
        if (otk::since(now, last_gcs_hb_ms_) >= MAVLINK_GCS_HEARTBEAT_INTERVAL_MS) {
            last_gcs_hb_ms_ = now;
            sendGcsHeartbeat(usb);
        }

        // 3. После обнаружения ArduPilot запрашиваем AUTOPILOT_VERSION и баннер прошивки
        if (res_.status == CheckStatus::ARDUPILOT_OK) {
            if (!banner_requested_ && (otk::since(now, last_gcs_hb_ms_) >= 150)) {
                banner_requested_ = true;
                sendCommandLong(usb, kMavCmdDoSendBanner);
            } else if (!res_.has_version &&
                       ver_req_attempts_ < MAVLINK_VERSION_REQ_MAX_ATTEMPTS &&
                       (otk::since(now, last_ver_req_ms_) >= MAVLINK_VERSION_REQ_INTERVAL_MS)) {
                last_ver_req_ms_ = now;
                ver_req_attempts_++;
                if (ver_req_attempts_ % 2 == 1) {
                    // Современный запрос MAV_CMD_REQUEST_MESSAGE(AUTOPILOT_VERSION = 148)
                    sendCommandLong(usb, MAV_CMD_REQUEST_MESSAGE,
                                    static_cast<float>(MAVLINK_MSG_ID_AUTOPILOT_VERSION));
                } else {
                    // Запасной запрос для более старых версий ArduPilot
                    sendCommandLong(usb, MAV_CMD_REQUEST_AUTOPILOT_CAPABILITIES, 1.0f);
                }
            }

            // Проверка потери связи
            if (res_.last_hb_ms != 0 && (otk::since(now, res_.last_hb_ms) >= MAVLINK_LINK_LOST_MS)) {
                res_.status = CheckStatus::ERR_LINK_LOST;
            }
        } else if (res_.status == CheckStatus::PROBING_MAVLINK) {
            if (otk::since(now, res_.usb_connected_ms) >= MAVLINK_DETECT_TIMEOUT_MS) {
                res_.status = CheckStatus::ERR_NO_MAVLINK;
            }
        }
    }

    if (res_.status != last_logged_status_) {
        last_logged_status_ = res_.status;
        Serial.printf("[CHECK] Status -> %s (USB %04X:%04X, rx=%lu bytes)\n",
                      statusName(res_.status), res_.usb_vid, res_.usb_pid,
                      static_cast<unsigned long>(res_.rx_bytes));
        if (res_.status == CheckStatus::ARDUPILOT_OK && !summary_logged_) {
            logSummary();
        }
    }
}

void ArduPilotChecker::processByte(uint8_t c) {
    static mavlink_message_t msg;
    static mavlink_status_t status;

    if (!mavlink_parse_char(MAVLINK_COMM_0, c, &msg, &status)) {
        return;
    }

    if (sink_ != nullptr) {
        sink_(msg, sink_ctx_);
    }

    switch (msg.msgid) {
        case MAVLINK_MSG_ID_HEARTBEAT: {
            mavlink_heartbeat_t hb;
            mavlink_msg_heartbeat_decode(&msg, &hb);

            // Игнорируем HEARTBEAT от других GCS или эхо собственного sysid
            if (hb.type == MAV_TYPE_GCS || msg.sysid == TESTER_MAVLINK_SYSID) {
                break;
            }

            // Периферия за полётником (радиомодем, OSD, камера, подвес) шлёт свой
            // HEARTBEAT с MAV_AUTOPILOT_INVALID, и ArduPilot пересылает его в USB.
            // Засчитанный как полётник, он на миг делал статус «не ArduPilot» —
            // сверка обрывалась с «FC link lost», — а запросы параметров уходили
            // по его sysid/compid. Засчитывается только автопилот.
            if (hb.autopilot == MAV_AUTOPILOT_INVALID) {
                break;
            }

            // Опознанный автопилот — тот, с кем работаем, пока длится подключение.
            if (res_.status == CheckStatus::ARDUPILOT_OK &&
                (msg.sysid != res_.sysid || msg.compid != res_.compid)) {
                break;
            }

            res_.sysid = msg.sysid;
            res_.compid = msg.compid;
            res_.mav_type = hb.type;
            res_.autopilot = hb.autopilot;
            res_.base_mode = hb.base_mode;
            res_.custom_mode = hb.custom_mode;
            res_.system_status = hb.system_status;
            res_.mavlink_version = hb.mavlink_version;
            res_.armed = (hb.base_mode & MAV_MODE_FLAG_SAFETY_ARMED) != 0;
            res_.hb_count++;
            res_.last_hb_ms = millis();

            if (hb.autopilot == MAV_AUTOPILOT_ARDUPILOTMEGA) {
                res_.status = CheckStatus::ARDUPILOT_OK;
            } else {
                res_.status = CheckStatus::ERR_NOT_ARDUPILOT;
            }
            break;
        }

        case MAVLINK_MSG_ID_AUTOPILOT_VERSION: {
            mavlink_autopilot_version_t ver;
            mavlink_msg_autopilot_version_decode(&msg, &ver);

            res_.has_version = true;
            res_.board_version = ver.board_version;
            res_.flight_sw_version = ver.flight_sw_version;
            formatFwVersion(ver.flight_sw_version);

            memset(res_.fw_custom_raw, 0, sizeof(res_.fw_custom_raw));
            memcpy(res_.fw_custom_raw, ver.flight_custom_version, 8);

            formatBoardUid(ver.uid2, sizeof(ver.uid2), ver.uid, res_.board_uid, sizeof(res_.board_uid));
            Serial.printf("[MAV] Board UID: %s\n", res_.board_uid[0] ? res_.board_uid : "(none)");

            // flight_custom_version в ArduPilot содержит первые 8 символов git-хэша
            memset(res_.git_hash, 0, sizeof(res_.git_hash));
            for (size_t i = 0; i < 8; ++i) {
                char ch = static_cast<char>(ver.flight_custom_version[i]);
                res_.git_hash[i] = (ch >= 32 && ch <= 126) ? ch : '\0';
            }

            Serial.printf("[MAV] AUTOPILOT_VERSION: %s (git: %s, board: 0x%08lX)\n",
                          res_.fw_version_str, res_.git_hash,
                          static_cast<unsigned long>(res_.board_version));
            break;
        }

        case MAVLINK_MSG_ID_STATUSTEXT: {
            mavlink_statustext_t st;
            mavlink_msg_statustext_decode(&msg, &st);

            char text[51];
            memcpy(text, st.text, 50);
            text[50] = '\0';

            Serial.printf("[MAV][STATUSTEXT sev=%u] %s\n", st.severity, text);

            // Сохраняем первую строку баннера прошивки (например "ArduCopter V4.5.7 (...)")
            if (res_.banner[0] == '\0' &&
                (strstr(text, "Ardu") != nullptr || strstr(text, "Copter") != nullptr ||
                 strstr(text, "Plane") != nullptr || strstr(text, "Rover") != nullptr ||
                 strstr(text, "Sub") != nullptr || strstr(text, "Heli") != nullptr ||
                 strstr(text, "AP:") != nullptr)) {
                strncpy(res_.banner, text, sizeof(res_.banner) - 1);
                res_.banner[sizeof(res_.banner) - 1] = '\0';
            }
            break;
        }

        default:
            break;
    }
}

void ArduPilotChecker::formatBoardUid(const uint8_t *uid2, size_t len, uint64_t uid, char *out, size_t out_len) {
    // 🔴 Тот же формат, что AutopilotVersionMessage.FormatBoardUid на станции:
    // по этой строке станция и тестер узнают один и тот же борт.
    size_t n = len;
    while (n > 0 && uid2[n - 1] == 0) {
        n--;
    }

    out[0] = '\0';
    if (n > 0) {
        size_t pos = 0;
        for (size_t i = 0; i < n && pos + 2 < out_len; ++i) {
            pos += snprintf(out + pos, out_len - pos, "%02X", uid2[i]);
        }
        return;
    }

    if (uid != 0) {
        snprintf(out, out_len, "%016llX", static_cast<unsigned long long>(uid));
    }
}

bool ArduPilotChecker::send(UsbCdcHost &usb, const mavlink_message_t &msg) {
    if (!usb.isConnected()) {
        return false;
    }

    uint8_t buf[MAVLINK_MAX_PACKET_LEN];
    uint16_t len = mavlink_msg_to_send_buffer(buf, &msg);
    return usb.write(buf, len) == len;
}

void ArduPilotChecker::sendGcsHeartbeat(UsbCdcHost &usb) {
    mavlink_message_t msg;
    uint8_t buf[MAVLINK_MAX_PACKET_LEN];

    mavlink_msg_heartbeat_pack(
        TESTER_MAVLINK_SYSID,
        TESTER_MAVLINK_COMPID,
        &msg,
        MAV_TYPE_GCS,
        MAV_AUTOPILOT_INVALID,
        0,
        0,
        MAV_STATE_ACTIVE
    );

    uint16_t len = mavlink_msg_to_send_buffer(buf, &msg);
    usb.write(buf, len);
}

void ArduPilotChecker::sendCommandLong(UsbCdcHost &usb, uint16_t cmd, float p1, float p2) {
    if (res_.sysid == 0) {
        return;
    }

    mavlink_message_t msg;
    uint8_t buf[MAVLINK_MAX_PACKET_LEN];

    mavlink_msg_command_long_pack(
        TESTER_MAVLINK_SYSID,
        TESTER_MAVLINK_COMPID,
        &msg,
        res_.sysid,
        res_.compid,
        cmd,
        0, // confirmation
        p1, p2, 0.0f, 0.0f, 0.0f, 0.0f, 0.0f
    );

    uint16_t len = mavlink_msg_to_send_buffer(buf, &msg);
    usb.write(buf, len);
}

void ArduPilotChecker::formatFwVersion(uint32_t sw_ver) {
    res_.fw_major = static_cast<uint8_t>((sw_ver >> 24) & 0xFF);
    res_.fw_minor = static_cast<uint8_t>((sw_ver >> 16) & 0xFF);
    res_.fw_patch = static_cast<uint8_t>((sw_ver >> 8) & 0xFF);
    res_.fw_type  = static_cast<uint8_t>(sw_ver & 0xFF);

    const char *suffix = "";
    switch (res_.fw_type) {
        case FIRMWARE_VERSION_TYPE_DEV:      suffix = "-dev"; break;
        case FIRMWARE_VERSION_TYPE_ALPHA:    suffix = "-alpha"; break;
        case FIRMWARE_VERSION_TYPE_BETA:     suffix = "-beta"; break;
        case FIRMWARE_VERSION_TYPE_RC:       suffix = "-rc"; break;
        case FIRMWARE_VERSION_TYPE_OFFICIAL: suffix = ""; break;
        default:                             suffix = ""; break;
    }

    snprintf(res_.fw_version_str, sizeof(res_.fw_version_str), "%u.%u.%u%s",
             res_.fw_major, res_.fw_minor, res_.fw_patch, suffix);
}

void ArduPilotChecker::logSummary() {
    summary_logged_ = true;
    Serial.println("========================================");
    Serial.println("  ARDUPILOT FLIGHT CONTROLLER DETECTED  ");
    Serial.println("========================================");
    Serial.printf("  USB VID:PID : %04X:%04X\n", res_.usb_vid, res_.usb_pid);
    Serial.printf("  SysID/Comp  : %u / %u\n", res_.sysid, res_.compid);
    Serial.printf("  Autopilot   : %s (%u)\n", autopilotName(res_.autopilot), res_.autopilot);
    Serial.printf("  Vehicle     : %s (%u)\n", mavTypeName(res_.mav_type), res_.mav_type);
    Serial.printf("  Mode        : %s (%lu)\n",
                  flightModeName(res_.mav_type, res_.custom_mode),
                  static_cast<unsigned long>(res_.custom_mode));
    Serial.printf("  State       : %s (%s)\n",
                  systemStatusName(res_.system_status),
                  res_.armed ? "ARMED" : "DISARMED");
    Serial.println("========================================");
}

const char *ArduPilotChecker::statusName(CheckStatus status) {
    switch (status) {
        case CheckStatus::WAIT_USB:          return "WAIT_USB";
        case CheckStatus::PROBING_MAVLINK:   return "PROBING_MAVLINK";
        case CheckStatus::ARDUPILOT_OK:      return "ARDUPILOT_OK";
        case CheckStatus::ERR_NOT_CDC:       return "ERR_NOT_CDC";
        case CheckStatus::ERR_NO_MAVLINK:    return "ERR_NO_MAVLINK";
        case CheckStatus::ERR_NOT_ARDUPILOT: return "ERR_NOT_ARDUPILOT";
        case CheckStatus::ERR_LINK_LOST:     return "ERR_LINK_LOST";
        default:                             return "UNKNOWN";
    }
}

const char *ArduPilotChecker::mavTypeName(uint8_t type) {
    switch (type) {
        case MAV_TYPE_GENERIC:          return "Generic";
        case MAV_TYPE_FIXED_WING:       return "Fixed Wing";
        case MAV_TYPE_QUADROTOR:        return "Quadrotor";
        case MAV_TYPE_COAXIAL:          return "Coaxial";
        case MAV_TYPE_HELICOPTER:       return "Helicopter";
        case MAV_TYPE_ANTENNA_TRACKER:  return "Tracker";
        case MAV_TYPE_GROUND_ROVER:     return "Rover";
        case MAV_TYPE_SURFACE_BOAT:     return "Boat";
        case MAV_TYPE_SUBMARINE:        return "Submarine";
        case MAV_TYPE_HEXAROTOR:        return "Hexarotor";
        case MAV_TYPE_OCTOROTOR:        return "Octorotor";
        case MAV_TYPE_TRICOPTER:        return "Tricopter";
        case 19:
        case 20:
        case 21:
        case 22:
        case 23:
        case 24:
        case 25:                        return "VTOL";
        case MAV_TYPE_DODECAROTOR:      return "Dodecarotor";
        default:                        return "Other";
    }
}

const char *ArduPilotChecker::autopilotName(uint8_t autopilot) {
    switch (autopilot) {
        case MAV_AUTOPILOT_ARDUPILOTMEGA: return "ArduPilot";
        case MAV_AUTOPILOT_PX4:           return "PX4";
        case MAV_AUTOPILOT_GENERIC:       return "Generic";
        case MAV_AUTOPILOT_PPZ:           return "Paparazzi";
        case MAV_AUTOPILOT_UDB:           return "UDB";
        case MAV_AUTOPILOT_FP:            return "FlexiPilot";
        case MAV_AUTOPILOT_OPENPILOT:     return "OpenPilot";
        default:                          return "Unknown";
    }
}

const char *ArduPilotChecker::systemStatusName(uint8_t sys_status) {
    switch (sys_status) {
        case MAV_STATE_UNINIT:          return "UNINIT";
        case MAV_STATE_BOOT:            return "BOOT";
        case MAV_STATE_CALIBRATING:     return "CALIB";
        case MAV_STATE_STANDBY:         return "STANDBY";
        case MAV_STATE_ACTIVE:          return "ACTIVE";
        case MAV_STATE_CRITICAL:        return "CRITICAL";
        case MAV_STATE_EMERGENCY:       return "EMERG";
        case MAV_STATE_POWEROFF:        return "POWEROFF";
        default:                        return "UNKNOWN";
    }
}

const char *ArduPilotChecker::flightModeName(uint8_t mav_type, uint32_t mode) {
    if (isCopterType(mav_type)) {
        switch (mode) {
            case 0:  return "STABILIZE";
            case 1:  return "ACRO";
            case 2:  return "ALT_HOLD";
            case 3:  return "AUTO";
            case 4:  return "GUIDED";
            case 5:  return "LOITER";
            case 6:  return "RTL";
            case 7:  return "CIRCLE";
            case 9:  return "LAND";
            case 11: return "DRIFT";
            case 13: return "SPORT";
            case 15: return "AUTOTUNE";
            case 16: return "POSHOLD";
            case 17: return "BRAKE";
            case 21: return "SMART_RTL";
            default: return "COPTER_MODE";
        }
    }
    if (isPlaneType(mav_type)) {
        switch (mode) {
            case 0:  return "MANUAL";
            case 1:  return "CIRCLE";
            case 2:  return "STABILIZE";
            case 5:  return "FBWA";
            case 6:  return "FBWB";
            case 7:  return "CRUISE";
            case 8:  return "AUTOTUNE";
            case 10: return "AUTO";
            case 11: return "RTL";
            case 12: return "LOITER";
            case 15: return "GUIDED";
            case 17: return "QSTABILIZE";
            case 18: return "QHOVER";
            case 19: return "QLOITER";
            case 20: return "QLAND";
            case 21: return "QRTL";
            default: return "PLANE_MODE";
        }
    }
    if (isRoverType(mav_type)) {
        switch (mode) {
            case 0:  return "MANUAL";
            case 1:  return "ACRO";
            case 3:  return "STEERING";
            case 4:  return "HOLD";
            case 5:  return "LOITER";
            case 10: return "AUTO";
            case 11: return "RTL";
            case 12: return "SMART_RTL";
            case 15: return "GUIDED";
            default: return "ROVER_MODE";
        }
    }
    return "CUSTOM";
}
