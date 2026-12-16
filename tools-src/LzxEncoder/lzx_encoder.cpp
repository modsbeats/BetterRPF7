#include "lzx_encoder.h"
#include <algorithm>
#include <cstring>
#include <queue>

namespace {

const int FRAME = 32768;
const int WINDOW = 65536;
const int POS_SLOTS = 32;                       // window 2^16
const int MAIN_SYMS = 256 + POS_SLOTS * 8;      // 512
const int LEN_SYMS = 249;
const int PRE_SYMS = 20;

int g_extra[POS_SLOTS];
int g_base[POS_SLOTS];

void InitTables() {
    static bool done = false;
    if (done) return;
    int j = 0;
    for (int i = 0; i < POS_SLOTS; i += 2) {
        g_extra[i] = j; g_extra[i + 1] = j;
        if (i != 0 && j < 17) j++;
    }
    j = 0;
    for (int i = 0; i < POS_SLOTS; i++) { g_base[i] = j; j += 1 << g_extra[i]; }
    done = true;
}

struct BitWriter {
    std::vector<uint8_t>& out;
    uint32_t acc = 0; int nbits = 0;                 // acc holds nbits (<16) pending bits, MSB first
    explicit BitWriter(std::vector<uint8_t>& o) : out(o) {}
    void Put(uint32_t value, int count) {            // MSB-first, 16-bit little-endian words
        while (count > 0) {
            int space = 16 - nbits;
            int take = count < space ? count : space;
            uint32_t chunk = (value >> (count - take)) & ((1u << take) - 1);
            acc = (acc << take) | chunk; nbits += take; count -= take;
            if (nbits == 16) { out.push_back((uint8_t)(acc & 0xFF)); out.push_back((uint8_t)(acc >> 8)); acc = 0; nbits = 0; }
        }
    }
    void Align() { if (nbits) { acc <<= (16 - nbits); out.push_back((uint8_t)(acc & 0xFF)); out.push_back((uint8_t)(acc >> 8)); acc = 0; nbits = 0; } }
};

// ---- Huffman (complete, length limited by flattening the frequencies)
void BuildLengths(const std::vector<uint32_t>& freqIn, int maxLen, std::vector<uint8_t>& lens) {
    int n = (int)freqIn.size();
    std::vector<uint32_t> freq = freqIn;
    int used = 0; for (auto f : freq) if (f) used++;
    // an LZX tree must be complete: make sure there are at least two symbols
    for (int i = 0; used < 2 && i < n; i++) if (!freq[i]) { freq[i] = 1; used++; }

    for (;;) {
        struct Node { uint64_t w; int l, r; };
        std::vector<Node> nodes;
        typedef std::pair<uint64_t, int> P;
        std::priority_queue<P, std::vector<P>, std::greater<P>> pq;
        for (int i = 0; i < n; i++) if (freq[i]) { nodes.push_back({ freq[i], -1, -1 }); pq.push({ freq[i], (int)nodes.size() - 1 }); }
        std::vector<int> sym; for (int i = 0; i < n; i++) if (freq[i]) sym.push_back(i);
        while (pq.size() > 1) {
            P a = pq.top(); pq.pop(); P b = pq.top(); pq.pop();
            nodes.push_back({ a.first + b.first, a.second, b.second });
            pq.push({ a.first + b.first, (int)nodes.size() - 1 });
        }
        lens.assign(n, 0);
        int root = pq.top().second, maxd = 0;
        std::vector<std::pair<int, int>> st; st.push_back({ root, 0 });
        while (!st.empty()) {
            auto [id, d] = st.back(); st.pop_back();
            if (nodes[id].l < 0) { lens[sym[id]] = (uint8_t)d; maxd = std::max(maxd, d); }
            else { st.push_back({ nodes[id].l, d + 1 }); st.push_back({ nodes[id].r, d + 1 }); }
        }
        if (maxd <= maxLen) return;
        for (auto& f : freq) if (f) f = (f + 1) / 2 ? (f + 1) / 2 : 1;      // flatten and retry
        for (auto& f : freq) if (f == 0) {}                                 // (zeros stay zero)
        bool allOne = true; for (auto f : freq) if (f > 1) allOne = false;
        if (allOne) {                                                       // degenerate: force a balanced tree
            for (auto& f : freq) if (f) f = 1;
        }
    }
}

void MakeCodes(const std::vector<uint8_t>& lens, std::vector<uint32_t>& codes) {
    int n = (int)lens.size(); codes.assign(n, 0);
    uint32_t code = 0;
    for (int len = 1; len <= 16; len++) {
        for (int s = 0; s < n; s++) if (lens[s] == len) codes[s] = code++;
        code <<= 1;
    }
}

// ---- tree header: pretree + delta-coded lengths
void WriteTree(BitWriter& bw, const std::vector<uint8_t>& lens, std::vector<uint8_t>& prev, int start, int end) {
    // 1. turn lengths into pretree symbols (+ extra bits)
    struct Item { int sym; int extra; int ebits; };
    std::vector<Item> items;
    for (int i = start; i < end;) {
        if (lens[i] == 0) {
            int run = 1; while (i + run < end && lens[i + run] == 0) run++;
            if (run >= 4) {
                int take = std::min(run, 51);
                if (take >= 20) items.push_back({ 18, take - 20, 5 });
                else items.push_back({ 17, take - 4, 4 });
                i += take; continue;
            }
        }
        items.push_back({ (prev[i] - lens[i] + 17) % 17, 0, 0 });
        i++;
    }
    std::vector<uint32_t> pf(PRE_SYMS, 0);
    for (auto& it : items) pf[it.sym]++;
    std::vector<uint8_t> pl; BuildLengths(pf, 15, pl);
    std::vector<uint32_t> pc; MakeCodes(pl, pc);
    for (int i = 0; i < PRE_SYMS; i++) bw.Put(pl[i], 4);
    for (auto& it : items) {
        bw.Put(pc[it.sym], pl[it.sym]);
        if (it.ebits) bw.Put(it.extra, it.ebits);
    }
    for (int i = start; i < end; i++) prev[i] = lens[i];
}

struct Sym { uint16_t main; uint16_t len; uint32_t extraVal; uint8_t extraBits; bool hasLen; };

int SlotFor(int formatted) {
    int s = POS_SLOTS - 1;
    while (s > 0 && g_base[s] > formatted) s--;
    return s;
}

} // namespace

bool LzxEncodeXMem(const uint8_t* data, size_t size, std::vector<uint8_t>& out) {
    InitTables();
    out.clear();
    if (size == 0) return false;

    // hash chains over the whole input (window 64 KB)
    const int HBITS = 16;
    std::vector<int> head(1 << HBITS, -1), prevPos(size, -1);
    auto Hash = [&](size_t p) { return (uint32_t)((data[p] << 8 ^ data[p + 1] << 4 ^ data[p + 2]) * 2654435761u >> (32 - HBITS)); };

    std::vector<uint8_t> mainPrev(MAIN_SYMS, 0), lenPrev(LEN_SYMS, 0);
    bool first = true;

    for (size_t fstart = 0; fstart < size; fstart += FRAME) {
        int flen = (int)std::min<size_t>(FRAME, size - fstart);
        size_t fend = fstart + flen;

        // ---- parse the frame into symbols (greedy, hash chain depth 48)
        std::vector<Sym> syms; syms.reserve(flen);
        std::vector<uint32_t> mainFreq(MAIN_SYMS, 0), lenFreq(LEN_SYMS, 0);
        size_t p = fstart;
        auto Insert = [&](size_t q) { if (q + 2 < size) { uint32_t h = Hash(q); prevPos[q] = head[h]; head[h] = (int)q; } };
        while (p < fend) {
            int bestLen = 0, bestOff = 0;
            if (p + 2 < size && fend - p >= 3) {
                int cand = head[Hash(p)], depth = 48;
                int maxLen = (int)std::min<size_t>(257, fend - p);
                while (cand >= 0 && depth-- > 0) {
                    int off = (int)(p - cand);
                    if (off > WINDOW - 3) break;
                    if (data[cand + bestLen] == data[p + bestLen] || bestLen == 0) {
                        int l = 0; while (l < maxLen && data[cand + l] == data[p + l]) l++;
                        if (l > bestLen) { bestLen = l; bestOff = off; if (l == maxLen) break; }
                    }
                    cand = prevPos[cand];
                }
            }
            if (bestLen >= 3) {
                int formatted = bestOff + 2;
                int slot = SlotFor(formatted);
                int lenHeader = bestLen - 2 < 7 ? bestLen - 2 : 7;
                Sym s; s.main = (uint16_t)(256 + (slot << 3) + lenHeader);
                s.hasLen = lenHeader == 7; s.len = s.hasLen ? (uint16_t)(bestLen - 9) : 0;
                s.extraBits = (uint8_t)g_extra[slot]; s.extraVal = (uint32_t)(formatted - g_base[slot]);
                syms.push_back(s); mainFreq[s.main]++; if (s.hasLen) lenFreq[s.len]++;
                for (int k = 0; k < bestLen; k++) Insert(p + k);
                p += bestLen;
            } else {
                Sym s; s.main = data[p]; s.hasLen = false; s.len = 0; s.extraBits = 0; s.extraVal = 0;
                syms.push_back(s); mainFreq[s.main]++;
                Insert(p); p++;
            }
        }

        // ---- build trees
        std::vector<uint8_t> mainLens, lenLens;
        BuildLengths(mainFreq, 16, mainLens);
        BuildLengths(lenFreq, 16, lenLens);
        std::vector<uint32_t> mainCodes, lenCodes;
        MakeCodes(mainLens, mainCodes); MakeCodes(lenLens, lenCodes);

        // ---- write the frame
        std::vector<uint8_t> frame;
        BitWriter bw(frame);
        if (first) { bw.Put(0, 1); first = false; }                       // no E8 translation
        bw.Put(1, 3);                                                      // verbatim block
        bw.Put((flen >> 8) & 0xFFFF, 16); bw.Put(flen & 0xFF, 8);          // 24-bit block size = frame size
        WriteTree(bw, mainLens, mainPrev, 0, 256);
        WriteTree(bw, mainLens, mainPrev, 256, MAIN_SYMS);
        WriteTree(bw, lenLens, lenPrev, 0, LEN_SYMS);
        for (auto& s : syms) {
            bw.Put(mainCodes[s.main], mainLens[s.main]);
            if (s.hasLen) bw.Put(lenCodes[s.len], lenLens[s.len]);
            if (s.extraBits) bw.Put(s.extraVal, s.extraBits);
        }
        bw.Align();

        // ---- XMem chunk header + payload
        if (flen == FRAME) {
            if ((frame.size() >> 8) == 0xFF || frame.size() > 0xFEFF) return false;
            out.push_back((uint8_t)(frame.size() >> 8)); out.push_back((uint8_t)frame.size());
        } else {
            out.push_back(0xFF);
            out.push_back((uint8_t)(flen >> 8)); out.push_back((uint8_t)flen);
            out.push_back((uint8_t)(frame.size() >> 8)); out.push_back((uint8_t)frame.size());
        }
        out.insert(out.end(), frame.begin(), frame.end());
    }
    return true;
}
