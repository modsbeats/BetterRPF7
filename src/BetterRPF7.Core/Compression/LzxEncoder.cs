namespace BetterRPF7.Core.Compression;

/// <summary>
/// Managed LZX encoder (window 2^16) that emits the Xbox 360 XMem chunk stream. Port of tools-src/LzxEncoder, tested
/// against the native decoder that reads real Xbox 360 archives. It needs no xcompress.dll and is the fallback whenever
/// the x86 helper is missing or fails. Every 32 KB frame is one verbatim block with its own Huffman trees and matches
/// never cross frame borders, so the stream is also valid for decoders that reset per chunk.
/// </summary>
public static class LzxEncoder
{
    private const int Frame = 32768, Window = 65536, PosSlots = 32, MainSyms = 256 + PosSlots * 8, LenSyms = 249, PreSyms = 20;
    private static readonly int[] Extra = new int[PosSlots];
    private static readonly int[] Base = new int[PosSlots];

    static LzxEncoder()
    {
        int j = 0;
        for (int i = 0; i < PosSlots; i += 2) { Extra[i] = j; Extra[i + 1] = j; if (i != 0 && j < 17) j++; }
        j = 0;
        for (int i = 0; i < PosSlots; i++) { Base[i] = j; j += 1 << Extra[i]; }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> _out;
        private uint _acc; private int _n;
        public BitWriter(List<byte> o) { _out = o; }
        public void Put(uint value, int count)
        {
            while (count > 0)
            {
                int space = 16 - _n, take = Math.Min(count, space);
                uint chunk = (value >> (count - take)) & ((1u << take) - 1);
                _acc = (_acc << take) | chunk; _n += take; count -= take;
                if (_n == 16) { _out.Add((byte)(_acc & 0xFF)); _out.Add((byte)(_acc >> 8)); _acc = 0; _n = 0; }
            }
        }
        public void Align()
        {
            if (_n == 0) return;
            _acc <<= 16 - _n; _out.Add((byte)(_acc & 0xFF)); _out.Add((byte)(_acc >> 8)); _acc = 0; _n = 0;
        }
    }

    // complete, length-limited Huffman by flattening frequencies until the depth fits
    private static byte[] BuildLengths(uint[] freqIn, int maxLen)
    {
        int n = freqIn.Length;
        var freq = (uint[])freqIn.Clone();
        int used = freq.Count(f => f != 0);
        for (int i = 0; used < 2 && i < n; i++) if (freq[i] == 0) { freq[i] = 1; used++; }     // LZX trees must be complete

        while (true)
        {
            var w = new List<ulong>(); var l = new List<int>(); var r = new List<int>(); var sym = new List<int>();
            var pq = new PriorityQueue<int, (ulong, int)>();
            for (int i = 0; i < n; i++)
                if (freq[i] != 0) { w.Add(freq[i]); l.Add(-1); r.Add(-1); sym.Add(i); pq.Enqueue(w.Count - 1, (freq[i], w.Count - 1)); }
            while (pq.Count > 1)
            {
                var a = pq.Dequeue(); var b = pq.Dequeue();
                w.Add(w[a] + w[b]); l.Add(a); r.Add(b);
                pq.Enqueue(w.Count - 1, (w[^1], w.Count - 1));
            }
            var lens = new byte[n];
            int root = pq.Dequeue(), maxd = 0;
            var st = new Stack<(int, int)>(); st.Push((root, 0));
            while (st.Count > 0)
            {
                var (id, d) = st.Pop();
                if (l[id] < 0) { lens[sym[id]] = (byte)d; maxd = Math.Max(maxd, d); }
                else { st.Push((l[id], d + 1)); st.Push((r[id], d + 1)); }
            }
            if (maxd <= maxLen) return lens;
            bool allOne = true;
            for (int i = 0; i < n; i++) if (freq[i] != 0) { freq[i] = Math.Max(1, (freq[i] + 1) / 2); if (freq[i] > 1) allOne = false; }
            if (allOne) for (int i = 0; i < n; i++) if (freq[i] != 0) freq[i] = 1;
        }
    }

    private static uint[] MakeCodes(byte[] lens)
    {
        var codes = new uint[lens.Length]; uint code = 0;
        for (int len = 1; len <= 16; len++)
        {
            for (int s = 0; s < lens.Length; s++) if (lens[s] == len) codes[s] = code++;
            code <<= 1;
        }
        return codes;
    }

    private static void WriteTree(BitWriter bw, byte[] lens, byte[] prev, int start, int end)
    {
        var items = new List<(int sym, int extra, int ebits)>();
        for (int i = start; i < end;)
        {
            if (lens[i] == 0)
            {
                int run = 1; while (i + run < end && lens[i + run] == 0) run++;
                if (run >= 4)
                {
                    int take = Math.Min(run, 51);
                    items.Add(take >= 20 ? (18, take - 20, 5) : (17, take - 4, 4));
                    i += take; continue;
                }
            }
            items.Add(((prev[i] - lens[i] + 17) % 17, 0, 0)); i++;
        }
        var pf = new uint[PreSyms];
        foreach (var it in items) pf[it.sym]++;
        var pl = BuildLengths(pf, 15); var pc = MakeCodes(pl);
        for (int i = 0; i < PreSyms; i++) bw.Put(pl[i], 4);
        foreach (var it in items) { bw.Put(pc[it.sym], pl[it.sym]); if (it.ebits != 0) bw.Put((uint)it.extra, it.ebits); }
        for (int i = start; i < end; i++) prev[i] = lens[i];
    }

    private struct Sym { public ushort Main, Len; public uint ExtraVal; public byte ExtraBits; public bool HasLen; }

    private static int SlotFor(int formatted) { int s = PosSlots - 1; while (s > 0 && Base[s] > formatted) s--; return s; }

    /// <summary>Compresses <paramref name="data"/> into an XMem/LZX stream, or null when it cannot be represented.</summary>
    public static byte[]? Encode(byte[] data)
    {
        int size = data.Length;
        if (size == 0) return null;
        var output = new List<byte>(size / 2 + 64);

        const int HBits = 16;
        var head = new int[1 << HBits]; Array.Fill(head, -1);
        var prevPos = new int[size]; Array.Fill(prevPos, -1);
        uint Hash(int p) => unchecked((uint)((data[p] << 8) ^ (data[p + 1] << 4) ^ data[p + 2]) * 2654435761u) >> (32 - HBits);

        var mainPrev = new byte[MainSyms]; var lenPrev = new byte[LenSyms];
        bool first = true;

        for (int fstart = 0; fstart < size; fstart += Frame)
        {
            int flen = Math.Min(Frame, size - fstart), fend = fstart + flen;
            var syms = new List<Sym>(flen);
            var mainFreq = new uint[MainSyms]; var lenFreq = new uint[LenSyms];
            void Insert(int q) { if (q + 2 < size) { uint h = Hash(q); prevPos[q] = head[h]; head[h] = q; } }

            int p = fstart;
            while (p < fend)
            {
                int bestLen = 0, bestOff = 0;
                if (p + 2 < size && fend - p >= 3)
                {
                    int cand = head[Hash(p)], depth = 48, maxLen = Math.Min(257, fend - p);
                    while (cand >= 0 && depth-- > 0)
                    {
                        int off = p - cand;
                        if (off > Window - 3) break;
                        if (bestLen == 0 || data[cand + bestLen] == data[p + bestLen])
                        {
                            int l = 0; while (l < maxLen && data[cand + l] == data[p + l]) l++;
                            if (l > bestLen) { bestLen = l; bestOff = off; if (l == maxLen) break; }
                        }
                        cand = prevPos[cand];
                    }
                }
                if (bestLen >= 3)
                {
                    int formatted = bestOff + 2, slot = SlotFor(formatted), lenHeader = Math.Min(bestLen - 2, 7);
                    var s = new Sym { Main = (ushort)(256 + (slot << 3) + lenHeader), HasLen = lenHeader == 7, ExtraBits = (byte)Extra[slot], ExtraVal = (uint)(formatted - Base[slot]) };
                    s.Len = s.HasLen ? (ushort)(bestLen - 9) : (ushort)0;
                    syms.Add(s); mainFreq[s.Main]++; if (s.HasLen) lenFreq[s.Len]++;
                    for (int k = 0; k < bestLen; k++) Insert(p + k);
                    p += bestLen;
                }
                else { syms.Add(new Sym { Main = data[p] }); mainFreq[data[p]]++; Insert(p); p++; }
            }

            var mainLens = BuildLengths(mainFreq, 16); var lenLens = BuildLengths(lenFreq, 16);
            var mainCodes = MakeCodes(mainLens); var lenCodes = MakeCodes(lenLens);

            var frame = new List<byte>(flen);
            var bw = new BitWriter(frame);
            if (first) { bw.Put(0, 1); first = false; }                  // no E8 translation
            bw.Put(1, 3);                                                 // verbatim block
            bw.Put((uint)((flen >> 8) & 0xFFFF), 16); bw.Put((uint)(flen & 0xFF), 8);
            WriteTree(bw, mainLens, mainPrev, 0, 256);
            WriteTree(bw, mainLens, mainPrev, 256, MainSyms);
            WriteTree(bw, lenLens, lenPrev, 0, LenSyms);
            foreach (var s in syms)
            {
                bw.Put(mainCodes[s.Main], mainLens[s.Main]);
                if (s.HasLen) bw.Put(lenCodes[s.Len], lenLens[s.Len]);
                if (s.ExtraBits != 0) bw.Put(s.ExtraVal, s.ExtraBits);
            }
            bw.Align();

            if (flen == Frame)
            {
                if (frame.Count > 0xFEFF) return null;
                output.Add((byte)(frame.Count >> 8)); output.Add((byte)frame.Count);
            }
            else
            {
                output.Add(0xFF); output.Add((byte)(flen >> 8)); output.Add((byte)flen);
                output.Add((byte)(frame.Count >> 8)); output.Add((byte)frame.Count);
            }
            output.AddRange(frame);
        }
        return output.ToArray();
    }
}
