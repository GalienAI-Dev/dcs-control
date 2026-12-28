// What Windows moved out of the card's memory, for the end of the vram line (perf_mon.h; worker thread, once a second).
//
// When programs want more video memory than the card has, Windows puts part of it into the PC's memory, where the card
// reads it over the bus, and may leave it there once there is room again. DXGI's usage can go on counting it as local, so
// the line's first figures do not show it. Microsoft documents neither of these two for the purpose, so both are logged:
//   demoted           what D3DKMT counts as demoted from this process's local memory, all priority classes
//   beyond non-local  this process's memory in the segments that are system memory, above its non-local usage, less the
//                     smallest difference seen: some is always there. The idea is Tequila's (render/strayed.rs, after
//                     Darner; GPL-3.0-or-later), which reads the first part from the Shared Usage performance counter.
// Only statistics are read: no D3D call, nothing of DCS's changed.
#pragma once

namespace vrammoved {

using QueryFn = NTSTATUS(APIENTRY*)(const D3DKMT_QUERYSTATISTICS*);
constexpr uint64_t kNone = ~0ull;  // not answered

struct Reading {
  uint64_t demoted = kNone, shared = kNone, nonLocal = kNone;
};

// The adapter's segments that are system memory (they stay the same while the adapter is there).
std::vector<ULONG> SystemSegments(QueryFn qs, LUID luid) {
  std::vector<ULONG> out;
  D3DKMT_QUERYSTATISTICS a{};
  a.Type = D3DKMT_QUERYSTATISTICS_ADAPTER;
  a.AdapterLuid = luid;
  if (qs(&a) != 0) return out;
  const ULONG n = a.QueryResult.AdapterInformation.NbSegments;
  for (ULONG i = 0; i < n && i < 64; ++i) {
    D3DKMT_QUERYSTATISTICS q{};
    q.Type = D3DKMT_QUERYSTATISTICS_SEGMENT;
    q.AdapterLuid = luid;
    q.QuerySegment.SegmentId = i;
    if (qs(&q) == 0 && q.QueryResult.SegmentInformation.Aperture) out.push_back(i);
  }
  return out;
}

Reading Read(QueryFn qs, LUID luid, HANDLE process, const std::vector<ULONG>& sysSegs) {
  Reading r;
  D3DKMT_QUERYSTATISTICS q{};
  const auto ask = [&](D3DKMT_QUERYSTATISTICS_TYPE type) {
    q = {};
    q.Type = type;
    q.AdapterLuid = luid;
    q.hProcess = process;
  };
  ask(D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP);
  q.QueryProcessSegmentGroup = D3DKMT_MEMORY_SEGMENT_GROUP_LOCAL;
  if (qs(&q) == 0) {
    r.demoted = 0;
    for (const uint64_t d : q.QueryResult.ProcessSegmentGroupInformation.Demoted) r.demoted += d;
  }
  ask(D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP);
  q.QueryProcessSegmentGroup = D3DKMT_MEMORY_SEGMENT_GROUP_NON_LOCAL;
  if (qs(&q) == 0) r.nonLocal = q.QueryResult.ProcessSegmentGroupInformation.Usage;
  uint64_t shared = 0;
  for (const ULONG i : sysSegs) {
    ask(D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT);
    q.QueryProcessSegment.SegmentId = i;
    if (qs(&q) != 0) return r;  // a part of the sum is no sum
    shared += q.QueryResult.ProcessSegmentInformation.BytesCommitted;
  }
  if (!sysSegs.empty()) r.shared = shared;
  return r;
}

// One figure over the seconds since the last line: the newest answer and the largest.
struct Figure {
  uint64_t now = kNone, most = 0;
  void Add(uint64_t v) {
    if (v == kNone) return;
    now = v;
    most = (std::max)(most, v);
  }
  std::string Text() const {
    if (now == kNone) return "n/a";
    char b[64];
    snprintf(b, sizeof(b), "%.0f MB (most %.0f)", now / 1048576.0, most / 1048576.0);
    return b;
  }
};

struct Tracker {
  LUID luid{};
  std::vector<ULONG> sysSegs;
  uint64_t least = kNone;  // the smallest shared - non-local on this adapter
  Figure demoted, beyond;

  void Add(const Reading& r) {
    demoted.Add(r.demoted);
    if (r.shared == kNone || r.nonLocal == kNone) return;
    const uint64_t more = r.shared > r.nonLocal ? r.shared - r.nonLocal : 0;
    least = (std::min)(least, more);
    beyond.Add(more - least);
  }
  // Another adapter than the last time: everything begins anew.
  void Second(QueryFn qs, LUID now, HANDLE process) {
    if (!qs) return;
    if (now.LowPart != luid.LowPart || now.HighPart != luid.HighPart) *this = Tracker(), luid = now;
    if (sysSegs.empty()) sysSegs = SystemSegments(qs, luid);
    Add(Read(qs, luid, process, sysSegs));
  }
  // The text for the end of the line; the next line's seconds begin here.
  std::string TakeLine() {
    const std::string text = "; moved out by Windows: demoted " + demoted.Text() + ", beyond non-local " + beyond.Text();
    demoted = beyond = Figure();
    return text;
  }
};

}  // namespace vrammoved
