#include "esc_slots.h"

namespace esc {

namespace {
uint32_t since(uint32_t now, uint32_t then) { return now - then; }

bool isDone(SlotState s) {
    return s == SlotState::PASS || s == SlotState::FAIL || s == SlotState::SAMPLE;
}
} // namespace

void SlotTracker::reset(uint8_t count, uint32_t now) {
    count_ = count > kMaxSlots ? kMaxSlots : count;
    for (Slot &s : slots_) {
        s = Slot{};
    }
    all_empty_ = true;
    empty_since_ms_ = now;
}

bool SlotTracker::anyOccupied() const {
    for (uint8_t i = 0; i < count_; ++i) {
        if (slots_[i].state != SlotState::EMPTY) {
            return true;
        }
    }
    return false;
}

void SlotTracker::updateEmptySince(uint32_t now) {
    const bool empty = !anyOccupied();
    if (empty && !all_empty_) {
        empty_since_ms_ = now;
    }
    all_empty_ = empty;
}

bool SlotTracker::onScan(uint8_t slot, bool present, uint32_t now) {
    if (slot >= count_) {
        return false;
    }
    Slot &s = slots_[slot];
    if (present) {
        s.misses = 0;
        s.first_miss_ms = 0;
        updateEmptySince(now);
        return s.state == SlotState::EMPTY || s.state == SlotState::WAITING;
    }

    if (isDone(s.state)) {
        // Перезапуск после DeviceReset — не пропажа.
        if (since(now, s.done_ms) < grace_ms_) {
            s.misses = 0;
            return false;
        }
        if (s.misses == 0) {
            s.first_miss_ms = now;
        }
        if (s.misses < 255) {
            s.misses++;
        }
        if (s.misses >= min_misses_ && since(now, s.first_miss_ms) >= gone_ms_) {
            s = Slot{};
        }
    } else if (s.state == SlotState::WAITING) {
        // Не проверенный и пропавший — просто пустой.
        s = Slot{};
    }
    updateEmptySince(now);
    return false;
}

void SlotTracker::markWaiting(uint8_t slot) {
    if (slot < count_ && !isDone(slots_[slot].state)) {
        slots_[slot].state = SlotState::WAITING;
        all_empty_ = false;
    }
}

void SlotTracker::begin(uint8_t slot) {
    if (slot < count_) {
        slots_[slot].state = SlotState::CHECKING;
        all_empty_ = false;
    }
}

void SlotTracker::finish(uint8_t slot, SlotState result, uint32_t now) {
    if (slot < count_ && isDone(result)) {
        Slot &s = slots_[slot];
        s.state = result;
        s.done_ms = now;
        s.misses = 0;
        s.first_miss_ms = 0;
        all_empty_ = false;
    }
}

void SlotTracker::abort(uint8_t slot) {
    if (slot < count_) {
        slots_[slot] = Slot{};
    }
}

SlotsSummary SlotTracker::summary() const {
    bool fail = false, pass = false;
    for (uint8_t i = 0; i < count_; ++i) {
        switch (slots_[i].state) {
            case SlotState::CHECKING: return SlotsSummary::CHECKING;
            case SlotState::FAIL:     fail = true; break;
            case SlotState::PASS:     pass = true; break;
            default:                  break;
        }
    }
    if (fail) {
        return SlotsSummary::FAIL;
    }
    return pass ? SlotsSummary::PASS : SlotsSummary::WAIT;
}

bool SlotTracker::allEmptyFor(uint32_t now, uint32_t ms) const {
    return !anyOccupied() && since(now, empty_since_ms_) >= ms;
}

char SlotTracker::glyph(SlotState state) {
    switch (state) {
        case SlotState::PASS:     return '+';
        case SlotState::FAIL:     return 'F';
        case SlotState::CHECKING: return '~';
        case SlotState::WAITING:  return '.';
        case SlotState::SAMPLE:   return 'S';
        case SlotState::EMPTY:
        default:                  return '-';
    }
}

void SlotTracker::glyphs(char *out) const {
    for (uint8_t i = 0; i < count_; ++i) {
        out[i] = glyph(slots_[i].state);
    }
    out[count_] = '\0';
}

} // namespace esc
