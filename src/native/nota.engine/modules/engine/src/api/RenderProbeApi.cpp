// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Nota DAW Team and contributors. See AUTHORS and LICENSES/.

#include "api/ApiImpl.h"
#include "model/Graph.h"
#include "model/MainAudioPlan.h"
#include "nota/engine/Diagnostics.h"
#include "render/RenderProbe.h"
#include <cmath>

namespace nota {
float Engine::Diagnostics::monitorGain(int32_t track, int32_t write, float value) const {
    auto p = impl_.lock();
    if (!p || track == p->runtime.masterTrackId()) return -1.f;
    auto t = p->runtime.trackForMidiInput(track);
    if (!t || !t->liveHeld) return -1.f;
    if (write && std::isfinite(value) && value >= 0 && value <= 1)
        t->liveHeld->monitorGain.store(value, std::memory_order_relaxed);
    return t->liveHeld->monitorGain.load(std::memory_order_relaxed);
}
bool Engine::Diagnostics::configureProbe(
    const int32_t* taps, int32_t count, double seconds, bool profile, bool offline) {
    auto p = impl_.lock();
    if (!p || count < 0 || count > (offline ? 16 : 4) || (count && !taps)) return false;
    auto& rt = p->runtime;
    if (!count && !profile) {
        rt.probes.replace(nullptr);
        return true;
    }
    const auto& g = rt.probeGraph();
    const double sr = rt.probeSampleRate();
    if (!std::isfinite(sr) || sr < 8000 || sr > 384000 || !std::isfinite(seconds) || seconds < 1 || seconds > 120)
        return false;
    const auto frames = static_cast<int32_t>(std::ceil(sr * seconds));
    if (count && (frames + sr) * (count + 1) * 8 > 256.0 * 1024 * 1024) return false;
    for (int i = 0; i < count; ++i) {
        auto t = rt.trackForMidiInput(taps[3 * i]);
        const int stage = taps[3 * i + 1], fx = taps[3 * i + 2];
        if (!t || stage < 0 || stage > detail::RenderProbe::KeyInput) return false;
        if (stage >= detail::RenderProbe::BeforeInsert ? fx < 0 || static_cast<size_t>(fx) >= t->devices.size()
                                                       : fx != -1)
            return false;
    }
    auto recorder = std::make_unique<detail::RenderProbe>(taps, count, frames, sr, rt.xrunCount());
    recorder->offlineOnly = offline;
    if (profile) {
        for (const auto& t : g.tracks) recorder->addChain(t->id(), t->devices.size());
        if (g.masterTrack) recorder->addChain(g.masterTrack->id(), g.masterTrack->devices.size());
        recorder->prepare();
    }
    rt.probes.replace(std::move(recorder));
    return true;
}

int32_t Engine::Diagnostics::readProbe(int32_t slot, float* stereo, int32_t frames, double* stamps) const {
    auto p = impl_.lock();
    auto* probe = p ? p->runtime.probes.current() : nullptr;
    return probe && stereo && stamps ? probe->read(slot, stereo, frames, stamps) : 0;
}

bool Engine::Diagnostics::probeRow(int32_t kind, int32_t track, int32_t index, double* out) const {
    auto p = impl_.lock();
    if (!p || !out) return false;
    const auto& rt = p->runtime;
    if (kind >= 8) return rt.playbackStats.query(kind, index, out);
    if (kind < 5) {
        auto* probe = rt.probes.current();
        return probe && probe->query(kind, track, index, out);
    }
    auto t = rt.trackForMidiInput(track);
    if (!t) return false;
    if (kind == 7) {
        if (index == -1 && t->instrument) {
            out[0] = t->instrument->latencySamples();
            return true;
        }
        if (index < 0 || static_cast<size_t>(index) >= t->devices.size()) return false;
        const auto& dev = t->devices[static_cast<size_t>(index)];
        if (!dev) return false;
        out[0] = dev->latencySamples();
        return true;
    }
    const auto& plan = rt.probeGraph().mainAudio;
    if (plan && track != rt.masterTrackId()) {
        for (const auto& node : plan->nodes)
            if (node.id == track) {
                if (kind == 5) {
                    out[0] = node.ownLatency;
                    out[1] = node.effectLatency;
                    out[2] = node.inputLatency;
                    out[3] = node.outputLatency;
                    out[4] = node.ownDelay ? node.ownDelay->delay() : 0;
                    out[5] = plan->masterLatency;
                    out[6] = plan->valid ? 1 : -1;
                    out[7] = static_cast<double>(node.edges.size());
                    return true;
                }
                if (kind != 6 || index < 0 || static_cast<size_t>(index) >= node.edges.size()) return false;
                const auto& edge = node.edges[static_cast<size_t>(index)];
                out[0] = edge.to < plan->nodes.size() ? plan->nodes[edge.to].id : rt.masterTrackId();
                out[1] = edge.sendBus;
                out[2] = edge.delaySamples;
                return true;
            }
        return false;
    }
    if (kind != 5) return false;
    const auto latency = rt.devices().trackLatency(*t);
    const auto flatDelay = [](const detail::Track& leaf) {
        return leaf.pdc && !(leaf.frozen() && leaf.frozenBuf) ? leaf.pdc->delay() : 0;
    };
    const bool master = track == rt.masterTrackId();
    const int32_t flat = master ? 0 : flatDelay(*t);
    // Master inserts follow the alignment point. They are never themselves part of its input delay.
    int32_t masterInput = plan ? plan->masterLatency : 0;
    if (!plan && master) {
        for (const auto& leaf : rt.probeGraph().tracks)
            masterInput = std::max(masterInput, rt.devices().trackLatency(*leaf) + flatDelay(*leaf));
    }
    out[0] = t->instrument ? t->instrument->latencySamples() : 0;
    out[1] = latency - out[0];
    out[2] = master ? masterInput : out[0];
    out[3] = masterInput + latency + flat;
    out[4] = flat;
    out[5] = master ? masterInput : latency + flat;
    out[6] = plan ? (plan->valid ? 1 : -1) : 0;
    return true;
}
} // namespace nota
