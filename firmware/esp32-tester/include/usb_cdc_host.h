#pragma once

#include <Arduino.h>
#include <stdint.h>
#include <stddef.h>
#include "freertos/FreeRTOS.h"
#include "freertos/task.h"
#include "usb/usb_host.h"

enum class UsbCdcState : uint8_t {
    DISCONNECTED = 0,
    ENUMERATING,
    CDC_READY,
    UNSUPPORTED_DEVICE
};

struct UsbDeviceInfo {
    uint16_t vid = 0;
    uint16_t pid = 0;
    uint8_t dev_class = 0;
    int8_t comm_intf = -1;
    int8_t data_intf = -1;
    uint8_t ep_in = 0;
    uint16_t ep_in_mps = 0;
    uint8_t ep_out = 0;
    uint16_t ep_out_mps = 0;
};

class UsbCdcHost {
public:
    UsbCdcHost() = default;

    // Запускает USB Host стек ESP-IDF и фоновые задачи FreeRTOS
    bool begin(uint32_t baudrate = 115200);

    // Текущее состояние USB-подключения
    UsbCdcState state() const;
    bool isConnected() const { return state() == UsbCdcState::CDC_READY; }

    // Информация о подключенном USB-устройстве (VID/PID, эндпоинты)
    UsbDeviceInfo deviceInfo() const;

    // Неблокирующее чтение принятых байтов из кольцевого буфера
    size_t available() const;

    /// Байт, потерянных из-за переполнения буфера приёма с запуска: потеря
    /// режет кадры MAVLink, и тестер может принять её за обрыв связи.
    uint32_t dropped() const { return dropped_; }

    /// Сообщений полётнику, не отправленных за kTxWaitMs: USB занят или завис.
    uint32_t txDropped() const { return tx_dropped_; }

    /// Задача, которую будить, когда пришли байты: разбор MAVLink идёт по
    /// событию, а не опросом в цикле.
    void setRxNotify(TaskHandle_t task) { rx_notify_ = task; }
    int read();

    // Асинхронная отправка данных в Bulk OUT эндпоинт полетного контроллера
    size_t write(const uint8_t *data, size_t len);

private:
    enum class CtrlStage : uint8_t {
        NONE = 0,
        SET_LINE_CODING,
        SET_CONTROL_LINE_STATE
    };

    static constexpr size_t kRxRingSize = 16384;
    static constexpr size_t kTxBufSize = 512;
    static constexpr uint32_t kTxWaitMs = 100;
    static constexpr size_t kCtrlBufSize = 64;

    static void usbLibTaskTrampoline(void *arg);
    static void clientTaskTrampoline(void *arg);
    static void clientEventCb(const usb_host_client_event_msg_t *event_msg, void *arg);
    static void ctrlTransferCb(usb_transfer_t *transfer);
    static void rxTransferCb(usb_transfer_t *transfer);
    static void txTransferCb(usb_transfer_t *transfer);

    void runUsbLibTask();
    void runClientTask();

    void handleOpenDevice(uint8_t dev_addr);
    void handleCloseDeviceStep();
    bool parseCdcDescriptors(const usb_config_desc_t *cfg_desc, UsbDeviceInfo &info);

    bool submitLineCoding();
    bool submitControlLineState(bool dtr, bool rts);
    bool submitRxTransfer();

    void ringPush(const uint8_t *data, size_t len);
    void ringClear();

    uint32_t baudrate_ = 115200;
    bool initialized_ = false;

    usb_host_client_handle_t client_hdl_ = nullptr;
    usb_device_handle_t dev_hdl_ = nullptr;

    volatile UsbCdcState state_ = UsbCdcState::DISCONNECTED;
    UsbDeviceInfo info_{};

    volatile bool need_open_ = false;
    volatile uint8_t pending_dev_addr_ = 0;
    volatile bool need_close_ = false;
    bool close_halted_ = false;
    uint32_t close_start_ms_ = 0;

    bool comm_intf_claimed_ = false;
    bool data_intf_claimed_ = false;

    usb_transfer_t *ctrl_xfer_ = nullptr;
    usb_transfer_t *rx_xfer_ = nullptr;
    usb_transfer_t *tx_xfer_ = nullptr;

    volatile CtrlStage ctrl_stage_ = CtrlStage::NONE;
    volatile bool ctrl_in_flight_ = false;
    volatile bool rx_in_flight_ = false;
    volatile bool tx_in_flight_ = false;

    // Потокобезопасный кольцевой буфер приема
    mutable portMUX_TYPE ring_mux_ = portMUX_INITIALIZER_UNLOCKED;
    mutable portMUX_TYPE state_mux_ = portMUX_INITIALIZER_UNLOCKED;
    uint8_t rx_ring_[kRxRingSize] = {};
    volatile uint32_t dropped_ = 0;
    volatile uint32_t tx_dropped_ = 0;
    TaskHandle_t rx_notify_ = nullptr;
    volatile size_t rx_head_ = 0;
    volatile size_t rx_tail_ = 0;
};
