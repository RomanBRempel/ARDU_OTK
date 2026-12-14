#pragma once

#include <Arduino.h>
#include <ArduinoJson.h>

#include "otk_store.h"

namespace otk {

/// Подписанная отметка из очереди в форме станции (PrecheckSync.ToJson без источника).
/// false — подписать нельзя (нет ключа или времени); причина в error.
bool buildSignedRecord(OtkStore &store, const QueuedRecord &rec, JsonObject out, String &error);

} // namespace otk
