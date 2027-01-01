#pragma once

// Слоты стенда регуляторов — чистая логика без Arduino: её собирает и
// проверяет [env:native] (test/test_esc_frames). Обмен — esc_link.h, порядок
// проверки — esc_check.h.
//
// Слот — выход мотора сервисного полётника (до 8) или прямой провод (1).
// Тестер обходит слоты по очереди (линия 4-way одна) и для каждого помнит:
//   EMPTY    — регулятор не отвечает (нет, без питания, снят);
//   WAITING  — отвечает, но не проверен (нет раздела регулятора в эталоне);
//   CHECKING — идёт чтение, сверка, запись;
//   PASS / FAIL — проверен, отметка записана;
//   SAMPLE   — снят для станции (esc_read): образец, эталоном не переписывается.
// Итог (PASS/FAIL/SAMPLE) держится, пока регулятор отвечает. Слот становится
// EMPTY, когда не ответил minMisses раз подряд и прошло goneMs с первого
// пропуска; следующий регулятор в этом слоте проверяется заново. Первые
// graceMs после итога пропуски не считаются: регулятор после DeviceReset
// перезапускается и на это время пропадает сам.

#include <stddef.h>
#include <stdint.h>

namespace esc {

enum class SlotState : uint8_t { EMPTY, WAITING, CHECKING, PASS, FAIL, SAMPLE };

/// Сводка по всем слотам — для индикатора и фазы, которую видит станция.
enum class SlotsSummary : uint8_t {
    WAIT,       // все слоты пусты или ждут: подключите регулятор и питание
    CHECKING,   // хотя бы один слот проверяется
    PASS,       // все проверенные годны
    FAIL        // среди проверенных есть не годный
};

class SlotTracker {
public:
    static constexpr uint8_t kMaxSlots = 8;

    SlotTracker(uint32_t gone_ms, uint32_t grace_ms, uint8_t min_misses)
        : gone_ms_(gone_ms), grace_ms_(grace_ms), min_misses_(min_misses) {}

    /// Новый канал (или его потеря при count = 0): все слоты пусты.
    void reset(uint8_t count, uint32_t now);

    uint8_t count() const { return count_; }
    SlotState state(uint8_t slot) const { return slot < count_ ? slots_[slot].state : SlotState::EMPTY; }

    /// Итог опроса слота. true — регулятор ответил и не проверен (EMPTY или
    /// WAITING): его пора проверять. Пропуск может перевести итог в EMPTY.
    bool onScan(uint8_t slot, bool present, uint32_t now);

    void markWaiting(uint8_t slot);
    void begin(uint8_t slot);
    /// Итог: PASS, FAIL или SAMPLE. now — начало отсрочки на перезапуск.
    void finish(uint8_t slot, SlotState result, uint32_t now);
    /// Ошибка обмена посреди проверки: отметки нет, слот проверится заново.
    void abort(uint8_t slot);

    SlotsSummary summary() const;
    /// Все слоты пусты (не отвечают) непрерывно хотя бы ms — нет питания?
    bool allEmptyFor(uint32_t now, uint32_t ms) const;

    /// Знак слота для OLED: '+' годен, 'F' не годен, '~' идёт, '.' ждёт,
    /// 'S' снят образцом, '-' пусто.
    static char glyph(SlotState state);
    /// Строка знаков по слотам, out — не меньше kMaxSlots + 1.
    void glyphs(char *out) const;

private:
    struct Slot {
        SlotState state = SlotState::EMPTY;
        uint8_t misses = 0;
        uint32_t first_miss_ms = 0;
        uint32_t done_ms = 0;
    };

    void updateEmptySince(uint32_t now);
    bool anyOccupied() const;

    uint32_t gone_ms_, grace_ms_;
    uint8_t min_misses_;
    uint8_t count_ = 0;
    Slot slots_[kMaxSlots];
    bool all_empty_ = true;
    uint32_t empty_since_ms_ = 0;
};

} // namespace esc
