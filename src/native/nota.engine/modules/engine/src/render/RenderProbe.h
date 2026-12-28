// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

// Per-device-callback flight recorder. Authoring owns storage; each stage has one writer.
// No virtual calls, waits, allocation, file access or reference counting on the audio thread.
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <chrono>
#include <cstdint>
#include <memory>
#include <vector>

namespace nota::detail {

class RenderProbe {
    using Word = std::atomic<uint64_t>;
    using Beat = std::atomic<double>;
    static_assert(Word::is_always_lock_free && Beat::is_always_lock_free);
    using Clock = std::chrono::steady_clock;
    struct Timer {
        uint64_t current = 0;
        Word last{0}, peak{0}, total{0}, blocks{0};
        void commit(uint64_t ns) noexcept {
            last.store(ns, std::memory_order_relaxed);
            if (ns > peak.load(std::memory_order_relaxed)) peak.store(ns, std::memory_order_relaxed);
            total.store(total.load(std::memory_order_relaxed) + ns, std::memory_order_relaxed);
            blocks.store(blocks.load(std::memory_order_relaxed) + 1, std::memory_order_relaxed);
            current = 0;
        }
        void read(double* out) const noexcept {
            out[0] = static_cast<double>(last.load()) / 1000;
            out[1] = static_cast<double>(peak.load()) / 1000;
            out[2] = static_cast<double>(total.load()) / 1000;
            out[3] = static_cast<double>(blocks.load());
        }
    };
    struct Chain {
        int32_t track;
        // The source timer precedes the inserts; last timer is the full chain.
        std::vector<Timer> costs;
    };
    struct Tap {
        int32_t track = 0, stage = 0, device = -1;
        std::unique_ptr<Word[]> audio;
    };
    std::array<Tap, 16> taps_;
    std::unique_ptr<Beat[]> beats_;
    std::vector<Chain> chains_;
    const int32_t count_, capacity_, length_;
    const double sr_;
    uint64_t cursor_ = 0;
    int32_t offset_ = 0, lastXruns_;
    Word reserved_{0}, published_{0}, budgetNs_{0};
    std::atomic<bool> changedRate_{false};
    Timer callback_;
    struct Drop {
        Word count{0};
        Beat beat{0};
        Word frame{0};
    };
    std::array<Drop, 32> history_;
    Word dropHead_{0};

    Chain* find(int32_t id) noexcept {
        auto it = std::lower_bound(
            chains_.begin(), chains_.end(), id, [](const Chain& c, int32_t key) { return c.track < key; });
        return it != chains_.end() && it->track == id ? &*it : nullptr;
    }

  public:
    enum Stage : int32_t { PreFx, PostFx, PostFader, BeforeInsert, AfterInsert, KeyInput };
    bool offlineOnly = false;
    RenderProbe(const int32_t* taps, int32_t count, int32_t frames, double sr, int32_t xruns)
        : count_(count), capacity_(count ? frames + static_cast<int32_t>(sr) : 0), length_(count ? frames : 0), sr_(sr),
          lastXruns_(xruns) {
        if (count) beats_ = std::make_unique<Beat[]>(capacity_);
        for (int i = 0; i < count; ++i)
            taps_[i] = Tap{taps[3 * i], taps[3 * i + 1], taps[3 * i + 2], std::make_unique<Word[]>(capacity_)};
    }
    void addChain(int32_t id, size_t effects) { chains_.push_back({id, std::vector<Timer>(effects + 2)}); }
    void prepare() {
        std::sort(chains_.begin(), chains_.end(), [](const Chain& a, const Chain& b) { return a.track < b.track; });
    }
    bool wants(int32_t id) const noexcept {
        for (int i = 0; i < count_; ++i)
            if (taps_[i].track == id) return true;
        return false;
    }
    bool start(int32_t frames, double rate) noexcept {
        if (rate != sr_) changedRate_.store(true);
        if (changedRate_.load() || frames <= 0 || (count_ && frames > capacity_)) return false;
        reserved_.store(cursor_ + frames, std::memory_order_release);
        offset_ = 0;
        if (!count_) return true;
        auto at = static_cast<int32_t>(cursor_ % capacity_);
        for (int f = 0; f < frames; ++f) {
            for (int i = 0; i < count_; ++i) taps_[i].audio[at].store(0, std::memory_order_release);
            beats_[at].store(0, std::memory_order_release);
            if (++at == capacity_) at = 0;
        }
        return true;
    }
    void offset(int32_t frame) noexcept { offset_ = frame; }
    void timeline(int32_t frame, int32_t frames, double begin, double step) noexcept {
        offset_ = frame;
        if (!count_) return;
        auto at = static_cast<int32_t>((cursor_ + frame) % capacity_);
        for (int f = 0; f < frames; ++f) {
            beats_[at].store(begin + step * f, std::memory_order_release);
            if (++at == capacity_) at = 0;
        }
    }
    void write(int32_t id, int32_t stage, const float* buf, int32_t frames, int32_t device = -1,
        const float* right = nullptr) noexcept {
        for (int i = 0; i < count_; ++i) {
            auto& tap = taps_[i];
            if (tap.track != id || tap.stage != stage || tap.device != device) continue;
            auto at = static_cast<int32_t>((cursor_ + offset_) % capacity_);
            for (int f = 0; f < frames; ++f) {
                const std::array<float, 2> pair =
                    right ? std::array<float, 2>{buf[f], right[f]} : std::array<float, 2>{buf[2 * f], buf[2 * f + 1]};
                tap.audio[at].store(std::bit_cast<uint64_t>(pair), std::memory_order_release);
                if (++at == capacity_) at = 0;
            }
        }
    }
    class ScopedTimer {
        Timer* target_ = nullptr;
        Clock::time_point begin_;

      public:
        ScopedTimer(RenderProbe* owner, int32_t track, int32_t device) noexcept {
            if (owner && !owner->chains_.empty()) {
                auto* c = owner->find(track);
                if (c && static_cast<size_t>(device + 1) < c->costs.size() - 1) {
                    target_ = &c->costs[static_cast<size_t>(device + 1)];
                    begin_ = Clock::now();
                }
            }
        }
        ~ScopedTimer() noexcept {
            if (target_)
                target_->current += std::chrono::duration_cast<std::chrono::nanoseconds>(Clock::now() - begin_).count();
        }
    };
    void finish(int32_t frames, int32_t xruns, double beat, uint64_t ns) noexcept {
        // Worker barrier is complete. Aggregate disjoint counters exactly once per callback.
        for (auto& c : chains_) {
            uint64_t sum = 0;
            for (size_t i = 0; i + 1 < c.costs.size(); ++i) {
                auto& cost = c.costs[i];
                sum += cost.current;
                cost.commit(cost.current);
            }
            c.costs.back().commit(sum);
        }
        callback_.commit(ns);
        budgetNs_.store(static_cast<uint64_t>(frames * 1e9 / sr_), std::memory_order_relaxed);
        cursor_ += frames;
        if (xruns != lastXruns_) {
            const auto idx = dropHead_.load(std::memory_order_relaxed);
            auto& d = history_[idx % history_.size()];
            d.beat.store(beat);
            d.frame.store(cursor_);
            d.count.store(static_cast<uint64_t>(xruns));
            dropHead_.store(idx + 1, std::memory_order_release);
            lastXruns_ = xruns;
        }
        published_.store(cursor_, std::memory_order_release);
    }
    // One second of spare cells protects reads up to the configured duration. Atomic
    // stereo frames plus the reservation check reject a reader overtaken by the writer.
    int read(int32_t slot, float* out, int32_t request, double* stamps) const noexcept {
        if (slot < 0 || slot >= count_ || request < 1 || changedRate_.load()) return 0;
        const auto end = published_.load(std::memory_order_acquire);
        const auto n = static_cast<int32_t>(std::min<uint64_t>(end, std::min(request, length_)));
        if (!n) return 0;
        const auto first = end - n;
        auto at = static_cast<int32_t>(first % capacity_);
        stamps[0] = beats_[at].load(std::memory_order_acquire);
        stamps[1] = beats_[(end - 1) % capacity_].load(std::memory_order_acquire);
        stamps[2] = static_cast<double>(first);
        stamps[3] = sr_;
        for (int i = 0; i < n; ++i) {
            const auto pair =
                std::bit_cast<std::array<float, 2>>(taps_[slot].audio[at].load(std::memory_order_acquire));
            out[2 * i] = pair[0];
            out[2 * i + 1] = pair[1];
            if (++at == capacity_) at = 0;
        }
        return reserved_.load(std::memory_order_acquire) - first > static_cast<uint64_t>(capacity_) ? -1 : n;
    }
    bool query(int32_t kind, int32_t id, int32_t index, double* out) noexcept {
        if (kind == 0) {
            out[0] = count_;
            out[1] = length_;
            out[2] = sr_;
            out[3] = static_cast<double>(published_.load());
            out[4] = changedRate_.load() ? 1 : 0;
            out[5] = chains_.empty() ? 0 : 1;
            return true;
        }
        if (kind == 1 && index >= 0 && index < count_) {
            out[0] = taps_[index].track;
            out[1] = taps_[index].stage;
            out[2] = taps_[index].device;
            return true;
        }
        if (kind == 2) {
            callback_.read(out);
            out[4] = static_cast<double>(budgetNs_.load()) / 1000;
            return true;
        }
        if (kind == 3) {
            auto* c = find(id);
            if (!c || index < -2 || index >= static_cast<int32_t>(c->costs.size()) - 2) return false;
            (index == -2 ? c->costs.back() : c->costs[static_cast<size_t>(index + 1)]).read(out);
            return true;
        }
        if (kind == 4) {
            const auto head = dropHead_.load();
            if (index < 0 || static_cast<size_t>(index) >= std::min<size_t>(head, history_.size())) return false;
            const auto& d = history_[(head - 1 - index) % history_.size()];
            out[0] = static_cast<double>(d.count.load());
            out[1] = d.beat.load();
            out[2] = static_cast<double>(d.frame.load());
            return true;
        }
        return false;
    }
};

// One render reader. Keep the one callback-owned snapshot alive across replacement.
// Authoring serializes replace/current. Reclamation never runs in render().
class ProbeHost {
    std::unique_ptr<RenderProbe> owned_, retired_;
    std::atomic<RenderProbe*> published_{nullptr}, active_{nullptr};

  public:
    RenderProbe* current() const noexcept { return owned_.get(); }
    void replace(std::unique_ptr<RenderProbe> next) noexcept {
        published_.store(next.get());
        const auto live = active_.load();
        if (live == owned_.get()) retired_ = std::move(owned_);
        else if (live != retired_.get())
            retired_.reset();
        owned_ = std::move(next);
    }
    RenderProbe* begin(int32_t frames, double rate, bool offline = false) noexcept {
        auto* p = published_.load();
        if (!p) return nullptr;
        active_.store(p);
        if (published_.load() != p || p->offlineOnly != offline || !p->start(frames, rate)) {
            active_.store(nullptr);
            return nullptr;
        }
        return p;
    }
    void end() noexcept { active_.store(nullptr); }
};
} // namespace nota::detail
