// vram_moved.h against a kernel of the test's own: which statistics are asked for, the two figures of the vram line, their
// windows, and an adapter or a process that gives no answer.
#pragma once

namespace vmovtest {

// Three segments: 0 is the card's memory, 1 and 2 the PC's. MB.
struct Kernel {
  LUID luid{0x1234, 0};
  uint64_t demoted[5] = {}, committed[3] = {}, nonLocal = 0;
  bool group = true, segments = true;
  int adapterAsked = 0;
};
Kernel g_k;

NTSTATUS APIENTRY Query(const D3DKMT_QUERYSTATISTICS* in) {
  constexpr NTSTATUS kInvalid = static_cast<NTSTATUS>(0xC000000DL);
  auto* q = const_cast<D3DKMT_QUERYSTATISTICS*>(in);  // the result is written into it, as the real one does
  if (q->AdapterLuid.LowPart != g_k.luid.LowPart) return kInvalid;
  auto& r = q->QueryResult;
  switch (q->Type) {
    case D3DKMT_QUERYSTATISTICS_ADAPTER:
      ++g_k.adapterAsked;
      r.AdapterInformation.NbSegments = 3;
      return 0;
    case D3DKMT_QUERYSTATISTICS_SEGMENT: {
      const ULONG id = q->QuerySegment.SegmentId;
      r.SegmentInformation.Aperture = id > 0;
      return 0;
    }
    case D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT: {
      const ULONG id = q->QueryProcessSegment.SegmentId;
      if (!g_k.segments || !q->hProcess || id > 2) return kInvalid;
      r.ProcessSegmentInformation.BytesCommitted = g_k.committed[id] << 20;
      return 0;
    }
    case D3DKMT_QUERYSTATISTICS_PROCESS_SEGMENT_GROUP: {
      const bool local = q->QueryProcessSegmentGroup == D3DKMT_MEMORY_SEGMENT_GROUP_LOCAL;
      if (!g_k.group || !q->hProcess) return kInvalid;
      auto& g = r.ProcessSegmentGroupInformation;
      g.Usage = (local ? 9000 : g_k.nonLocal) << 20;
      for (int i = 0; i < 5; ++i) g.Demoted[i] = local ? g_k.demoted[i] << 20 : 7ull << 20;
      return 0;
    }
    default: return kInvalid;
  }
}

void Second(vrammoved::Tracker& t) { t.Second(&Query, g_k.luid, GetCurrentProcess()); }

void Run() {
  using vrammoved::Tracker;
  g_k = Kernel();
  Tracker t;
  Check(t.TakeLine() == "; moved out by Windows: demoted n/a, beyond non-local n/a", "vram moved: nothing asked yet reads n/a, not 0");

  // In the menu: 330 MB of the PC's memory in the two system segments, 300 of them non-local usage. The 30 are always there.
  g_k.committed[0] = 9000, g_k.committed[1] = 310, g_k.committed[2] = 20, g_k.nonLocal = 300;
  Second(t);
  Check(t.TakeLine() == "; moved out by Windows: demoted 0 MB (most 0), beyond non-local 0 MB (most 0)",
        "vram moved: what is always there does not count; the card's own segment and the non-local group's demoted are left out");

  // Windows moves 800 MB out for one second and 500 stay out.
  g_k.demoted[1] = 100, g_k.demoted[2] = 700, g_k.committed[1] = 1110;
  Second(t);
  g_k.demoted[1] = 0, g_k.demoted[2] = 500, g_k.committed[1] = 810;
  Second(t);
  Check(t.TakeLine() == "; moved out by Windows: demoted 500 MB (most 800), beyond non-local 500 MB (most 800)",
        "vram moved: the newest second and the most since the last line, over all priority classes and system segments");
  Second(t);
  Check(t.TakeLine() == "; moved out by Windows: demoted 500 MB (most 500), beyond non-local 500 MB (most 500)",
        "vram moved: the next line's most begins anew, what is always there is remembered");

  // Memory DCS itself puts beside the card is non-local usage: not moved out. More usage than committed is no negative number.
  g_k.demoted[2] = 0, g_k.committed[1] = 1310, g_k.nonLocal = 1300;
  Second(t);
  const std::string own = t.TakeLine();
  g_k.nonLocal = 5000;
  Second(t);
  Check(own == "; moved out by Windows: demoted 0 MB (most 0), beyond non-local 0 MB (most 0)" &&
            t.TakeLine() == "; moved out by Windows: demoted 0 MB (most 0), beyond non-local 0 MB (most 0)",
        "vram moved: DCS's own non-local memory does not count, and nothing goes below 0");

  // One of the two without an answer leaves the other; the segment list is asked for once an adapter.
  const int asked = g_k.adapterAsked;
  g_k.segments = false, g_k.demoted[2] = 64;
  Second(t);
  const std::string half = t.TakeLine();
  g_k.group = false;
  Second(t);
  Check(half == "; moved out by Windows: demoted 64 MB (most 64), beyond non-local n/a" &&
            t.TakeLine() == "; moved out by Windows: demoted n/a, beyond non-local n/a" && asked == 1 && g_k.adapterAsked == 1,
        "vram moved: a figure without an answer reads n/a and leaves the other alone");

  // DCS's adapter after the first one: nothing of the other card stays.
  g_k = Kernel();
  g_k.luid.LowPart = 0x5678;
  g_k.committed[1] = 2000, g_k.nonLocal = 100, g_k.demoted[2] = 3;
  Second(t);
  Check(g_k.adapterAsked == 1 && t.TakeLine() == "; moved out by Windows: demoted 3 MB (most 3), beyond non-local 0 MB (most 0)",
        "vram moved: another adapter begins anew");
}

}  // namespace vmovtest
