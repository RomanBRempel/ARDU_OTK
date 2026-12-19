#pragma once

#include <Arduino.h>
#include <FS.h>
#include <vector>

// Параметр компактного эталона: имя и значение (float32 ровно как у станции).
struct RefParam {
    char name[17];
    float value;
};

// Правило для имён борта вне эталона: маска и «контролируется ли».
struct RefRule {
    char pattern[33];
    bool controlled;
};

// Контролируемый байт EEPROM регулятора AM32 из набора настроек сети
// (не часть эталона борта, решение 2026-12-18): смещение в EEprom_t (0..191) и значение. Имена полей тестер знает сам (esc_frames.h).
struct RefEscField {
    uint8_t offset;
    uint8_t value;
};

// Отметка в очереди на выдачу станции. Подписывается в момент выдачи (команда next).
struct QueuedRecord {
    String id;
    String boardUid;
    String referenceId;
    String referenceHash;
    String firmware;
    String boardType;
    String verdict;
    String detail;
    String masterId;   // мастер тестера в момент проверки; пусто — не закреплён
    String masterName;
    // Вид проверки (PrecheckModes на станции): "params" — сверка с эталоном,
    // "service" — сервисная проверка GPS и компаса без эталона, "esc" —
    // регулятор AM32 по набору настроек сети.
    String mode = "params";
    int8_t gps = -1;      // итог сервисной проверки: 1 — есть, 0 — нет, -1 — не проверялся
    int8_t compass = -1;
    uint32_t bootId = 0;
    uint32_t uptimeMs = 0;
    uint64_t unixMs = 0; // 0 — в момент проверки время не было известно
    uint32_t seq = 0;
};

// Постоянное состояние тестера: эталон (LittleFS), ключ и канал (NVS), очередь отметок (LittleFS).
class OtkStore {
public:
    bool begin();

    // --- Эталон ---
    bool hasReference() const { return has_reference_; }
    const String &refId() const { return ref_id_; }
    const String &refHash() const { return ref_hash_; }
    const String &refName() const { return ref_name_; }
    const String &refFirmware() const { return ref_firmware_; }
    const std::vector<RefParam> &params() const { return params_; }
    const std::vector<RefRule> &rules() const { return rules_; }
    bool beginReference(const char *id, const char *hash, const char *name, const char *firmware,
                        uint32_t params, uint32_t rules, String &error);
    bool appendParam(const char *name, const char *bits_hex, String &error);
    bool appendRule(const char *pattern, bool controlled, String &error);
    bool commitReference(String &error);

    // --- Настройки регуляторов AM32 ---
    // Действующий набор сети (EscSettingsRecord на станции), отдельно от эталона
    // борта: id — редакция, hash — EscSettings.Hash станции, оба попадают в отметку.
    const String &escId() const { return esc_id_; }
    const String &escHash() const { return esc_hash_; }
    /// Контролируемые байты EEPROM по возрастанию смещения.
    const std::vector<RefEscField> &escFields() const { return esc_fields_; }
    /// Наименьшая версия AM32 ("2.18"; пусто — версию не проверять).
    const String &escFirmware() const { return esc_fw_; }
    /// Набор есть: режиму ESC есть с чем сверять.
    bool hasEscSettings() const { return esc_id_.length() > 0 && (!esc_fields_.empty() || esc_fw_.length() > 0); }
    /// Набор действует только целиком (commitEscSettings). Пустой id и count 0 —
    /// набор в сети очищен: тестер остаётся без набора.
    bool beginEscSettings(const char *id, const char *hash, const char *fw, uint32_t count, String &error);
    /// Поле набора. Повтор того же поля с тем же значением (станция повторила
    /// кадр, ответ потерялся) пропускается. received — сколько полей принято всего.
    bool appendEscField(int32_t offset, int32_t value, uint32_t &received, String &error);
    uint32_t escUploaded() const { return upload_esc_; }
    bool commitEscSettings(String &error);

    // --- Сервисные борта ---
    // Список UID полётников в сервисе от станции (ServiceBoardRecord.ActiveUids):
    // такой борт тестер не сверяет с эталоном, а проверяет у него GPS и компас.
    static constexpr size_t kMaxServiceUids = 512;  // ServiceBoardRecord.MaxActive
    const String &serviceHash() const { return svc_hash_; }
    size_t serviceCount() const { return svc_uids_.size(); }
    bool isServiceUid(const char *uid) const;
    bool beginServiceList(const char *hash, uint32_t count, String &error);
    bool appendServiceUid(const char *uid, String &error);
    bool commitServiceList(String &error);

    // --- Ключ и канал ---
    bool hasKey() const { return has_key_; }
    const uint8_t *key() const { return key_; }
    bool setKey(const uint8_t *key32);
    const String &transport() const { return transport_; }
    bool setTransport(const char *mode, const char *ssid, const char *password);

    /// Сеть Wi‑Fi сменили по сети: прежняя запоминается, и если к новой тестер
    /// не подключится, он вернётся к прежней — иначе удалённый тестер пришлось
    /// бы везти к станции. trial — смена ещё не подтверждена подключением.
    bool setWifiTrial(const char *ssid, const char *password);
    bool wifiTrial() const { return trial_; }
    void confirmWifiTrial();
    bool revertWifiTrial();
    const String &ssid() const { return ssid_; }
    /// Имя тестера, данное станцией; пусто — показывается MAC.
    const String &name() const { return name_; }
    bool setName(const char *name);
    /// Мастер, за которым закреплён тестер; пусто — не закреплён. Вписывается в отметки.
    const String &masterId() const { return master_id_; }
    const String &masterName() const { return master_name_; }
    /// Смена мастера обнуляет время режима (modeSetAt): режим выбирает мастер, и
    /// выбор нового мастера должен дойти, даже если сделан раньше выбора прежнего.
    bool setMaster(const char *id, const char *name);

    // --- Режим тестера ---
    // Что тестер делает с подключённым устройством; выбирает слесарь (бот ERP)
    // или станция вручную. "fc" — сверка параметров полётника с эталоном (по
    // умолчанию; UID из списка сервисных — сервисная проверка), "gps" — сервисная
    // проверка GPS и компаса любого полётника, "esc" — регуляторы AM32.
    static bool isKnownMode(const char *mode);
    const String &mode() const { return mode_; }
    /// Когда режим выбран (UTC, мс); 0 — не выбирался или сменился мастер.
    /// Станция шлёт режим, только если её выбор новее: иначе две станции с
    /// разными сведениями перебрасывали бы тестер по кругу.
    uint64_t modeSetAt() const { return mode_set_at_; }
    bool setMode(const char *mode, uint64_t set_at);
    const String &wifiPassword() const { return wifi_password_; }

    // --- Отправка в ERP напрямую ---
    // Адрес ERP (https://…) и токен тестера, выданный ERP (блок «Тестеры ОТК»).
    // Задаются только по кабелю: токен в сеть открытым текстом не уходит.
    const String &erpUrl() const { return erp_url_; }
    bool hasErpToken() const { return erp_token_.length() > 0; }
    const String &erpToken() const { return erp_token_; }
    /// Пустой url — отправка в ERP выключена (токен стирается).
    bool setErp(const char *url, const char *token);
    /// Номер (seq) последней отметки, принятой ERP напрямую: отметки с seq
    /// больше — ещё не отправлены. Отметки остаются в очереди до станции.
    uint32_t erpSeq() const { return erp_seq_; }
    void setErpSeq(uint32_t seq);
    /// Станция сети дала о себе знать (маяк, команда по кабелю или по сети).
    void noteStation() { station_ms_ = millis(); }
    /// Сколько мс станций не слышно (с загрузки — с момента загрузки).
    uint32_t sinceStation() const { return millis() - station_ms_; }

    // --- Время ---
    uint32_t bootId() const { return boot_id_; }
    void syncTime(uint64_t unix_ms);
    bool timeSynced() const { return time_synced_; }
    /// Текущее время UTC; false — в этой загрузке время не сообщали.
    bool nowUnixMs(uint64_t &out) const;
    /// Время UTC для момента uptime_ms этой загрузки; false — неизвестно.
    bool unixAtUptime(uint32_t uptime_ms, uint64_t &out) const;

    // --- Очередь ---
    bool enqueue(QueuedRecord &rec);
    size_t queueSize();
    bool oldest(QueuedRecord &rec);
    /// Самая старая отметка с seq больше after; false — таких нет.
    bool oldestAfter(uint32_t after, QueuedRecord &rec);
    /// Сколько отметок с seq больше after.
    size_t countAfter(uint32_t after);
    bool remove(const String &id);

private:
    bool loadReference();
    void loadServiceList();
    void loadEscSettings();
    static bool readRecord(File &f, QueuedRecord &rec);

    bool has_reference_ = false;
    String ref_id_, ref_hash_, ref_name_, ref_firmware_;
    std::vector<RefParam> params_;
    std::vector<RefRule> rules_;

    String esc_id_, esc_hash_, esc_fw_;
    std::vector<RefEscField> esc_fields_;
    // Незавершённая загрузка набора регулятора.
    bool esc_upload_ = false;
    String upload_esc_id_, upload_esc_hash_, upload_esc_fw_;

    String svc_hash_;
    std::vector<String> svc_uids_;   // по возрастанию, побайтово — поиск двоичный
    // Незавершённая загрузка списка сервисных бортов.
    bool svc_upload_ = false;
    String svc_upload_hash_;
    uint32_t svc_upload_expected_ = 0;
    std::vector<String> svc_upload_uids_;

    // Незавершённая загрузка эталона.
    File upload_;
    uint32_t upload_params_expected_ = 0, upload_rules_expected_ = 0;
    uint32_t upload_params_ = 0, upload_rules_ = 0;
    uint32_t upload_esc_expected_ = 0, upload_esc_ = 0;
    uint8_t upload_esc_seen_[24] = {};     // битовая маска принятых смещений 0..191
    uint8_t upload_esc_values_[192] = {};

    bool has_key_ = false;
    uint8_t key_[32] = {};
    String transport_ = "usb";
    String ssid_;
    String name_;
    String master_id_;
    String master_name_;
    String erp_url_;
    String erp_token_;
    uint32_t erp_seq_ = 0;
    uint32_t station_ms_ = 0;
    String mode_ = "fc";
    uint64_t mode_set_at_ = 0;
    String wifi_password_;
    bool trial_ = false;

    uint32_t boot_id_ = 0;
    bool time_synced_ = false;
    int64_t epoch_at_boot_ms_ = 0;

    uint32_t next_seq_ = 1;
};
