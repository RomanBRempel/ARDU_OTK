#include "usb_cdc_host.h"
#include <string.h>

namespace {
constexpr uint8_t kUsbDescTypeInterface = 0x04;
constexpr uint8_t kUsbDescTypeEndpoint = 0x05;

constexpr uint8_t kUsbClassCdcComm = 0x02;
constexpr uint8_t kUsbClassCdcData = 0x0A;

constexpr uint8_t kUsbEpDirInMask = 0x80;
constexpr uint8_t kUsbEpXferTypeMask = 0x03;
constexpr uint8_t kUsbEpXferBulk = 0x02;

constexpr uint8_t kCdcReqTypeOut = 0x21; // Host-to-Device | Class | Interface
constexpr uint8_t kCdcReqSetLineCoding = 0x20;
constexpr uint8_t kCdcReqSetControlLineState = 0x22;
} // namespace

bool UsbCdcHost::begin(uint32_t baudrate) {
    if (initialized_) {
        return true;
    }
    baudrate_ = baudrate;

    usb_host_config_t host_config = {};
    host_config.skip_phy_setup = false;
    host_config.intr_flags = ESP_INTR_FLAG_LEVEL1;

    esp_err_t err = usb_host_install(&host_config);
    if (err != ESP_OK) {
        Serial.printf("[USB] usb_host_install failed: 0x%x\n", static_cast<unsigned>(err));
        return false;
    }

    BaseType_t ok_lib = xTaskCreate(
        usbLibTaskTrampoline,
        "usb_host_lib",
        4096,
        this,
        5,
        nullptr
    );
    BaseType_t ok_cli = xTaskCreate(
        clientTaskTrampoline,
        "usb_cdc_cli",
        4096,
        this,
        4,
        nullptr
    );

    if (ok_lib != pdPASS || ok_cli != pdPASS) {
        Serial.println("[USB] Failed to create USB Host tasks");
        return false;
    }

    initialized_ = true;
    Serial.println("[USB] USB Host stack initialized (GPIO19=D-, GPIO20=D+)");
    return true;
}

UsbCdcState UsbCdcHost::state() const {
    return state_;
}

UsbDeviceInfo UsbCdcHost::deviceInfo() const {
    UsbDeviceInfo copy;
    portENTER_CRITICAL(&state_mux_);
    copy = info_;
    portEXIT_CRITICAL(&state_mux_);
    return copy;
}

size_t UsbCdcHost::available() const {
    portENTER_CRITICAL(&ring_mux_);
    size_t count = (rx_head_ + kRxRingSize - rx_tail_) % kRxRingSize;
    portEXIT_CRITICAL(&ring_mux_);
    return count;
}

int UsbCdcHost::read() {
    int byte_out = -1;
    portENTER_CRITICAL(&ring_mux_);
    if (rx_head_ != rx_tail_) {
        byte_out = rx_ring_[rx_tail_];
        rx_tail_ = (rx_tail_ + 1) % kRxRingSize;
    }
    portEXIT_CRITICAL(&ring_mux_);
    return byte_out;
}

size_t UsbCdcHost::write(const uint8_t *data, size_t len) {
    if (!data || len == 0 || len > kTxBufSize) {
        return 0;
    }
    if (state_ != UsbCdcState::CDC_READY || need_close_ || !dev_hdl_ || !tx_xfer_) {
        return 0;
    }

    // Передача одна на устройство. Раньше занятая передача означала молчаливый
    // сброс: из 20 повторных запросов параметров уходил один, из пачки
    // исправлений — часть. Теперь запись ждёт окончания предыдущей (колбэк
    // приходит из задачи клиента USB, у неё приоритет выше) — до kTxWaitMs.
    const uint32_t started = millis();
    for (;;) {
        portENTER_CRITICAL(&state_mux_);
        const bool busy = tx_in_flight_;
        if (!busy) {
            tx_in_flight_ = true;
        }
        portEXIT_CRITICAL(&state_mux_);
        if (!busy) {
            break;
        }
        if (millis() - started >= kTxWaitMs || state_ != UsbCdcState::CDC_READY || need_close_) {
            tx_dropped_ = tx_dropped_ + 1;
            return 0;
        }
        vTaskDelay(1);
    }

    memcpy(tx_xfer_->data_buffer, data, len);
    tx_xfer_->device_handle = dev_hdl_;
    tx_xfer_->bEndpointAddress = info_.ep_out;
    tx_xfer_->num_bytes = len;
    tx_xfer_->callback = txTransferCb;
    tx_xfer_->context = this;
    tx_xfer_->timeout_ms = 1000;

    esp_err_t err = usb_host_transfer_submit(tx_xfer_);
    if (err != ESP_OK) {
        portENTER_CRITICAL(&state_mux_);
        tx_in_flight_ = false;
        portEXIT_CRITICAL(&state_mux_);
        return 0;
    }
    return len;
}

void UsbCdcHost::ringPush(const uint8_t *data, size_t len) {
    portENTER_CRITICAL(&ring_mux_);
    for (size_t i = 0; i < len; ++i) {
        size_t next = (rx_head_ + 1) % kRxRingSize;
        if (next == rx_tail_) {
            // Переполнение буфера — отбрасываем самый старый байт
            rx_tail_ = (rx_tail_ + 1) % kRxRingSize;
            dropped_ = dropped_ + 1;
        }
        rx_ring_[rx_head_] = data[i];
        rx_head_ = next;
    }
    portEXIT_CRITICAL(&ring_mux_);

    // Вызывается из задачи клиента USB (не из прерывания).
    if (rx_notify_ != nullptr && len > 0) {
        xTaskNotifyGive(rx_notify_);
    }
}

void UsbCdcHost::ringClear() {
    portENTER_CRITICAL(&ring_mux_);
    rx_head_ = 0;
    rx_tail_ = 0;
    portEXIT_CRITICAL(&ring_mux_);
}

void UsbCdcHost::usbLibTaskTrampoline(void *arg) {
    static_cast<UsbCdcHost *>(arg)->runUsbLibTask();
}

void UsbCdcHost::clientTaskTrampoline(void *arg) {
    static_cast<UsbCdcHost *>(arg)->runClientTask();
}

void UsbCdcHost::runUsbLibTask() {
    while (true) {
        uint32_t event_flags = 0;
        esp_err_t err = usb_host_lib_handle_events(portMAX_DELAY, &event_flags);
        if (err != ESP_OK) {
            vTaskDelay(pdMS_TO_TICKS(10));
            continue;
        }
        if (event_flags & USB_HOST_LIB_EVENT_FLAGS_NO_CLIENTS) {
            usb_host_device_free_all();
        }
    }
}

void UsbCdcHost::runClientTask() {
    usb_host_client_config_t client_config = {};
    client_config.is_synchronous = false;
    client_config.max_num_event_msg = 8;
    client_config.async.client_event_callback = clientEventCb;
    client_config.async.callback_arg = this;

    esp_err_t err = usb_host_client_register(&client_config, &client_hdl_);
    if (err != ESP_OK) {
        Serial.printf("[USB] usb_host_client_register failed: 0x%x\n", static_cast<unsigned>(err));
        vTaskDelete(nullptr);
        return;
    }

    while (true) {
        usb_host_client_handle_events(client_hdl_, pdMS_TO_TICKS(20));

        if (need_close_) {
            handleCloseDeviceStep();
        } else if (need_open_ && dev_hdl_ == nullptr) {
            need_open_ = false;
            handleOpenDevice(pending_dev_addr_);
        }
    }
}

void UsbCdcHost::clientEventCb(const usb_host_client_event_msg_t *event_msg, void *arg) {
    auto *self = static_cast<UsbCdcHost *>(arg);
    if (!self || !event_msg) {
        return;
    }

    switch (event_msg->event) {
        case USB_HOST_CLIENT_EVENT_NEW_DEV:
            Serial.printf("[USB] New device detected, addr=%u\n", event_msg->new_dev.address);
            if (self->dev_hdl_ == nullptr && !self->need_close_) {
                self->pending_dev_addr_ = event_msg->new_dev.address;
                self->need_open_ = true;
            }
            break;

        case USB_HOST_CLIENT_EVENT_DEV_GONE:
            Serial.println("[USB] Device disconnected");
            self->need_open_ = false;
            if (self->dev_hdl_ != nullptr) {
                self->need_close_ = true;
                self->close_halted_ = false;
                self->close_start_ms_ = millis();
            } else {
                self->state_ = UsbCdcState::DISCONNECTED;
            }
            break;

        default:
            break;
    }
}

bool UsbCdcHost::parseCdcDescriptors(const usb_config_desc_t *cfg_desc, UsbDeviceInfo &info) {
    if (!cfg_desc) {
        return false;
    }

    const uint8_t *raw = reinterpret_cast<const uint8_t *>(cfg_desc);
    const uint16_t total_len = cfg_desc->wTotalLength;

    int8_t cur_intf = -1;
    uint8_t cur_class = 0;
    uint8_t cur_alt = 0;

    uint16_t offset = 0;
    while (offset + 2 <= total_len) {
        uint8_t bLength = raw[offset];
        uint8_t bDescType = raw[offset + 1];
        if (bLength < 2 || (offset + bLength) > total_len) {
            break;
        }

        if (bDescType == kUsbDescTypeInterface && bLength >= 9) {
            cur_intf = static_cast<int8_t>(raw[offset + 2]);
            cur_alt = raw[offset + 3];
            cur_class = raw[offset + 5];

            // Берем первый CDC Comm интерфейс (в композитном USB ArduPilot это MAVLink-порт #1)
            if (cur_alt == 0 && cur_class == kUsbClassCdcComm && info.comm_intf < 0) {
                info.comm_intf = cur_intf;
            }
        } else if (bDescType == kUsbDescTypeEndpoint && bLength >= 7) {
            if (cur_alt == 0 && cur_class == kUsbClassCdcData) {
                // Ищем первый CDC Data интерфейс с Bulk IN и Bulk OUT
                if (info.data_intf < 0 || info.data_intf == cur_intf) {
                    uint8_t ep_addr = raw[offset + 2];
                    uint8_t bm_attr = raw[offset + 3];
                    uint16_t mps = static_cast<uint16_t>(raw[offset + 4]) |
                                   (static_cast<uint16_t>(raw[offset + 5]) << 8);
                    mps &= 0x07FF;

                    if ((bm_attr & kUsbEpXferTypeMask) == kUsbEpXferBulk) {
                        info.data_intf = cur_intf;
                        if (ep_addr & kUsbEpDirInMask) {
                            info.ep_in = ep_addr;
                            info.ep_in_mps = (mps > 0) ? mps : 64;
                        } else {
                            info.ep_out = ep_addr;
                            info.ep_out_mps = (mps > 0) ? mps : 64;
                        }
                    }
                }
            }
        }

        offset += bLength;
    }

    return (info.data_intf >= 0 && info.ep_in != 0 && info.ep_out != 0);
}

void UsbCdcHost::handleOpenDevice(uint8_t dev_addr) {
    state_ = UsbCdcState::ENUMERATING;
    ringClear();

    esp_err_t err = usb_host_device_open(client_hdl_, dev_addr, &dev_hdl_);
    if (err != ESP_OK) {
        Serial.printf("[USB] usb_host_device_open failed: 0x%x\n", static_cast<unsigned>(err));
        state_ = UsbCdcState::DISCONNECTED;
        return;
    }

    UsbDeviceInfo parsed{};
    const usb_device_desc_t *dev_desc = nullptr;
    if (usb_host_get_device_descriptor(dev_hdl_, &dev_desc) == ESP_OK && dev_desc) {
        parsed.vid = dev_desc->idVendor;
        parsed.pid = dev_desc->idProduct;
        parsed.dev_class = dev_desc->bDeviceClass;
        Serial.printf("[USB] VID:PID = %04X:%04X (class=0x%02X)\n",
                      parsed.vid, parsed.pid, parsed.dev_class);
    }

    const usb_config_desc_t *cfg_desc = nullptr;
    err = usb_host_get_active_config_descriptor(dev_hdl_, &cfg_desc);
    if (err != ESP_OK || !cfg_desc || !parseCdcDescriptors(cfg_desc, parsed)) {
        Serial.println("[USB] Device does not expose a USB CDC-ACM serial interface");
        portENTER_CRITICAL(&state_mux_);
        info_ = parsed;
        portEXIT_CRITICAL(&state_mux_);
        state_ = UsbCdcState::UNSUPPORTED_DEVICE;
        return;
    }

    portENTER_CRITICAL(&state_mux_);
    info_ = parsed;
    portEXIT_CRITICAL(&state_mux_);

    Serial.printf("[USB] CDC-ACM found: comm_if=%d, data_if=%d, EP_IN=0x%02X(%u), EP_OUT=0x%02X(%u)\n",
                  parsed.comm_intf, parsed.data_intf,
                  parsed.ep_in, parsed.ep_in_mps,
                  parsed.ep_out, parsed.ep_out_mps);

    if (parsed.comm_intf >= 0 && parsed.comm_intf != parsed.data_intf) {
        err = usb_host_interface_claim(client_hdl_, dev_hdl_, parsed.comm_intf, 0);
        if (err == ESP_OK) {
            comm_intf_claimed_ = true;
        } else {
            Serial.printf("[USB] Warning: claim comm_if %d returned 0x%x\n",
                          parsed.comm_intf, static_cast<unsigned>(err));
        }
    }

    err = usb_host_interface_claim(client_hdl_, dev_hdl_, parsed.data_intf, 0);
    if (err != ESP_OK) {
        Serial.printf("[USB] Failed to claim data_if %d: 0x%x\n",
                      parsed.data_intf, static_cast<unsigned>(err));
        state_ = UsbCdcState::UNSUPPORTED_DEVICE;
        return;
    }
    data_intf_claimed_ = true;

    // Выделяем USB-трансферы (размер RX обязан быть кратен ep_in_mps!)
    if (usb_host_transfer_alloc(kCtrlBufSize, 0, &ctrl_xfer_) != ESP_OK ||
        usb_host_transfer_alloc(parsed.ep_in_mps, 0, &rx_xfer_) != ESP_OK ||
        usb_host_transfer_alloc(kTxBufSize, 0, &tx_xfer_) != ESP_OK) {
        Serial.println("[USB] Failed to allocate USB transfers");
        state_ = UsbCdcState::UNSUPPORTED_DEVICE;
        return;
    }

    // Шаг 1 инициализации CDC-ACM: SET_LINE_CODING (115200 8N1)
    // Далее в ctrlTransferCb автоматически вызовется SET_CONTROL_LINE_STATE (DTR=1, RTS=1)
    if (parsed.comm_intf >= 0) {
        if (!submitLineCoding()) {
            // Если устройство не приняло SET_LINE_CODING, пробуем сразу запустить чтение
            state_ = UsbCdcState::CDC_READY;
            submitRxTransfer();
        }
    } else {
        state_ = UsbCdcState::CDC_READY;
        submitRxTransfer();
    }
}

bool UsbCdcHost::submitLineCoding() {
    if (!dev_hdl_ || !ctrl_xfer_) {
        return false;
    }
    uint8_t *buf = ctrl_xfer_->data_buffer;
    const uint16_t intf = static_cast<uint16_t>(info_.comm_intf >= 0 ? info_.comm_intf : 0);

    // 8-байтный USB Setup Packet
    buf[0] = kCdcReqTypeOut;
    buf[1] = kCdcReqSetLineCoding;
    buf[2] = 0x00;
    buf[3] = 0x00;
    buf[4] = static_cast<uint8_t>(intf & 0xFF);
    buf[5] = static_cast<uint8_t>((intf >> 8) & 0xFF);
    buf[6] = 0x07; // wLength = 7
    buf[7] = 0x00;

    // 7-байтная структура cdc_acm_line_coding_t (little-endian)
    buf[8]  = static_cast<uint8_t>(baudrate_ & 0xFF);
    buf[9]  = static_cast<uint8_t>((baudrate_ >> 8) & 0xFF);
    buf[10] = static_cast<uint8_t>((baudrate_ >> 16) & 0xFF);
    buf[11] = static_cast<uint8_t>((baudrate_ >> 24) & 0xFF);
    buf[12] = 0x00; // 1 stop bit
    buf[13] = 0x00; // No parity
    buf[14] = 0x08; // 8 data bits

    ctrl_xfer_->device_handle = dev_hdl_;
    ctrl_xfer_->bEndpointAddress = 0;
    ctrl_xfer_->num_bytes = 8 + 7;
    ctrl_xfer_->callback = ctrlTransferCb;
    ctrl_xfer_->context = this;
    ctrl_xfer_->timeout_ms = 1000;

    ctrl_stage_ = CtrlStage::SET_LINE_CODING;
    ctrl_in_flight_ = true;

    esp_err_t err = usb_host_transfer_submit_control(client_hdl_, ctrl_xfer_);
    if (err != ESP_OK) {
        ctrl_in_flight_ = false;
        ctrl_stage_ = CtrlStage::NONE;
        Serial.printf("[USB] SET_LINE_CODING submit failed: 0x%x\n", static_cast<unsigned>(err));
        return false;
    }
    return true;
}

bool UsbCdcHost::submitControlLineState(bool dtr, bool rts) {
    if (!dev_hdl_ || !ctrl_xfer_) {
        return false;
    }
    uint8_t *buf = ctrl_xfer_->data_buffer;
    const uint16_t intf = static_cast<uint16_t>(info_.comm_intf >= 0 ? info_.comm_intf : 0);
    const uint16_t wValue = (dtr ? 0x0001 : 0x0000) | (rts ? 0x0002 : 0x0000);

    buf[0] = kCdcReqTypeOut;
    buf[1] = kCdcReqSetControlLineState;
    buf[2] = static_cast<uint8_t>(wValue & 0xFF);
    buf[3] = static_cast<uint8_t>((wValue >> 8) & 0xFF);
    buf[4] = static_cast<uint8_t>(intf & 0xFF);
    buf[5] = static_cast<uint8_t>((intf >> 8) & 0xFF);
    buf[6] = 0x00; // wLength = 0
    buf[7] = 0x00;

    ctrl_xfer_->device_handle = dev_hdl_;
    ctrl_xfer_->bEndpointAddress = 0;
    ctrl_xfer_->num_bytes = 8;
    ctrl_xfer_->callback = ctrlTransferCb;
    ctrl_xfer_->context = this;
    ctrl_xfer_->timeout_ms = 1000;

    ctrl_stage_ = CtrlStage::SET_CONTROL_LINE_STATE;
    ctrl_in_flight_ = true;

    esp_err_t err = usb_host_transfer_submit_control(client_hdl_, ctrl_xfer_);
    if (err != ESP_OK) {
        ctrl_in_flight_ = false;
        ctrl_stage_ = CtrlStage::NONE;
        Serial.printf("[USB] SET_CONTROL_LINE_STATE submit failed: 0x%x\n", static_cast<unsigned>(err));
        return false;
    }
    return true;
}

bool UsbCdcHost::submitRxTransfer() {
    if (!dev_hdl_ || !rx_xfer_ || need_close_ || rx_in_flight_) {
        return false;
    }

    rx_xfer_->device_handle = dev_hdl_;
    rx_xfer_->bEndpointAddress = info_.ep_in;
    rx_xfer_->num_bytes = info_.ep_in_mps;
    rx_xfer_->callback = rxTransferCb;
    rx_xfer_->context = this;
    rx_xfer_->timeout_ms = 0; // Ждем пакет без таймаута

    rx_in_flight_ = true;
    esp_err_t err = usb_host_transfer_submit(rx_xfer_);
    if (err != ESP_OK) {
        rx_in_flight_ = false;
        return false;
    }
    return true;
}

void UsbCdcHost::ctrlTransferCb(usb_transfer_t *transfer) {
    auto *self = static_cast<UsbCdcHost *>(transfer->context);
    if (!self) {
        return;
    }
    self->ctrl_in_flight_ = false;

    if (self->need_close_) {
        self->ctrl_stage_ = CtrlStage::NONE;
        return;
    }

    CtrlStage completed = self->ctrl_stage_;
    self->ctrl_stage_ = CtrlStage::NONE;

    if (transfer->status != USB_TRANSFER_STATUS_COMPLETED) {
        Serial.printf("[USB] CDC control stage %u status=%d (continuing)\n",
                      static_cast<unsigned>(completed), static_cast<int>(transfer->status));
    }

    if (completed == CtrlStage::SET_LINE_CODING) {
        if (!self->submitControlLineState(true, true)) {
            self->state_ = UsbCdcState::CDC_READY;
            self->submitRxTransfer();
        }
    } else if (completed == CtrlStage::SET_CONTROL_LINE_STATE) {
        Serial.println("[USB] CDC-ACM configured (115200 8N1, DTR=1, RTS=1) -> READY");
        self->state_ = UsbCdcState::CDC_READY;
        self->submitRxTransfer();
    }
}

void UsbCdcHost::rxTransferCb(usb_transfer_t *transfer) {
    auto *self = static_cast<UsbCdcHost *>(transfer->context);
    if (!self) {
        return;
    }
    self->rx_in_flight_ = false;

    if (transfer->status == USB_TRANSFER_STATUS_COMPLETED && transfer->actual_num_bytes > 0) {
        self->ringPush(transfer->data_buffer, static_cast<size_t>(transfer->actual_num_bytes));
    }

    if (self->state_ == UsbCdcState::CDC_READY && !self->need_close_) {
        self->submitRxTransfer();
    }
}

void UsbCdcHost::txTransferCb(usb_transfer_t *transfer) {
    auto *self = static_cast<UsbCdcHost *>(transfer->context);
    if (!self) {
        return;
    }
    portENTER_CRITICAL(&self->state_mux_);
    self->tx_in_flight_ = false;
    portEXIT_CRITICAL(&self->state_mux_);
}

void UsbCdcHost::handleCloseDeviceStep() {
    if (!dev_hdl_) {
        need_close_ = false;
        state_ = UsbCdcState::DISCONNECTED;
        return;
    }

    // Сначала останавливаем и сбрасываем активные Bulk-эндпоинты
    if (!close_halted_) {
        close_halted_ = true;
        if (info_.ep_in != 0) {
            usb_host_endpoint_halt(dev_hdl_, info_.ep_in);
            usb_host_endpoint_flush(dev_hdl_, info_.ep_in);
        }
        if (info_.ep_out != 0) {
            usb_host_endpoint_halt(dev_hdl_, info_.ep_out);
            usb_host_endpoint_flush(dev_hdl_, info_.ep_out);
        }
    }

    // Ждем завершения колбэков отмененных трансферов (макс 500 мс)
    const bool any_in_flight = ctrl_in_flight_ || rx_in_flight_ || tx_in_flight_;
    if (any_in_flight && (millis() - close_start_ms_ < 500)) {
        return;
    }

    if (ctrl_xfer_) {
        usb_host_transfer_free(ctrl_xfer_);
        ctrl_xfer_ = nullptr;
    }
    if (rx_xfer_) {
        usb_host_transfer_free(rx_xfer_);
        rx_xfer_ = nullptr;
    }
    if (tx_xfer_) {
        usb_host_transfer_free(tx_xfer_);
        tx_xfer_ = nullptr;
    }

    if (data_intf_claimed_ && info_.data_intf >= 0) {
        usb_host_interface_release(client_hdl_, dev_hdl_, info_.data_intf);
        data_intf_claimed_ = false;
    }
    if (comm_intf_claimed_ && info_.comm_intf >= 0) {
        usb_host_interface_release(client_hdl_, dev_hdl_, info_.comm_intf);
        comm_intf_claimed_ = false;
    }

    usb_host_device_close(client_hdl_, dev_hdl_);
    dev_hdl_ = nullptr;

    portENTER_CRITICAL(&state_mux_);
    info_ = UsbDeviceInfo{};
    tx_in_flight_ = false;
    portEXIT_CRITICAL(&state_mux_);

    ctrl_in_flight_ = false;
    rx_in_flight_ = false;
    ctrl_stage_ = CtrlStage::NONE;
    need_close_ = false;
    close_halted_ = false;
    ringClear();
    state_ = UsbCdcState::DISCONNECTED;
    Serial.println("[USB] Cleanup complete, waiting for next device");
}
