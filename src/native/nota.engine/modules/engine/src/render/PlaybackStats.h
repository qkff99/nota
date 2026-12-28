// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>

namespace nota::detail {

// One device writer. The control thread can skip a changing row, never stalls the callback.
class PlaybackStats {
    static_assert(std::atomic<double>::is_always_lock_free && std::atomic<uint64_t>::is_always_lock_free);
    using Values = std::array<double, 8>;
    struct Row {
        std::atomic<uint64_t> sequence{0};
        std::array<std::atomic<double>, 8> values{};
        void publish(const Values& input) noexcept {
            const auto v = sequence.load(std::memory_order_relaxed);
            sequence.store(v + 1, std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_release);
            for (size_t i = 0; i < input.size(); ++i) values[i].store(input[i], std::memory_order_relaxed);
            sequence.store(v + 2, std::memory_order_release);
        }
        bool read(double* out) const noexcept {
            const auto v = sequence.load(std::memory_order_acquire);
            if (!v || (v & 1)) return false;
            for (size_t i = 0; i < values.size(); ++i) out[i] = values[i].load(std::memory_order_relaxed);
            std::atomic_thread_fence(std::memory_order_acquire);
            return sequence.load(std::memory_order_relaxed) == v;
        }
    };
    Row current_, totals_;
    std::array<Row, 16> late_{};
    uint64_t blocks_ = 0, switches_ = 0, misses_ = 0;
    bool previousParallel_ = false;
    double peakUs_ = 0;

  public:
    void finish(double beat, double us, double budget, int workers, int capacity, bool parallel, bool rolling,
        bool enabled) noexcept {
        if (previousParallel_ != parallel) ++switches_;
        previousParallel_ = parallel;
        if (us > peakUs_) peakUs_ = us;
        const Values block{static_cast<double>(++blocks_), beat, us, budget, static_cast<double>(workers),
            static_cast<double>(capacity), parallel ? 1.0 : 0.0, rolling ? 1.0 : 0.0};
        if (us > budget) late_[misses_++ % late_.size()].publish(block);
        current_.publish(block);
        totals_.publish({static_cast<double>(blocks_), static_cast<double>(switches_), static_cast<double>(misses_),
            peakUs_, enabled ? 1.0 : 0.0});
    }
    bool query(int kind, int index, double* out) const noexcept {
        if (kind == 8) return current_.read(out);
        if (kind == 9) return totals_.read(out);
        return kind == 10 && index >= 0 && static_cast<size_t>(index) < late_.size() &&
               late_[static_cast<size_t>(index)].read(out);
    }
};
} // namespace nota::detail
