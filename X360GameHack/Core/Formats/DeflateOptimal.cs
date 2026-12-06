using System;
using System.Collections.Generic;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// A deflate (RFC 1951) encoder that packs tighter than zlib -9. For every position it finds the nearest match of every length,
    /// then solves the cheapest way through the data as a shortest path, with each symbol's bit cost taken from the previous pass's
    /// Huffman codes; the passes repeat while they gain. The result is cut into blocks where separate Huffman tables save bits, each
    /// block is solved again with its own costs, and it is written with length-limited (package-merge) codes. Own design - the idea of
    /// iterated optimal parsing is the one published with Zopfli; no code from it is used.
    /// Why: MW2 / MW3 / Ghosts keep raw files zlib-packed in fixed slots, and the game's own packer beats zlib -9 on big files, so an
    /// edit repacked with zlib often does not fit back even unchanged.
    /// </summary>
    internal static class DeflateOptimal
    {
        private const int Window = 32768, MinMatch = 3, MaxMatch = 258, MaxChain = 8192;

        private static readonly int[] LenBase = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258 };
        private static readonly int[] LenExtra = { 0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0 };
        private static readonly int[] DistBase = { 1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577 };
        private static readonly int[] DistExtra = { 0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13 };
        private static readonly int[] ClOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        private static readonly byte[] LenCode = new byte[MaxMatch + 1];       // length -> 0..28 (symbol 257 + code)
        private static readonly byte[] DistCode = new byte[Window + 1];        // distance -> 0..29

        static DeflateOptimal()
        {
            for (int c = 0; c < 29; c++)
                for (int l = LenBase[c]; l < LenBase[c] + (1 << LenExtra[c]) && l <= MaxMatch; l++) LenCode[l] = (byte)c;
            LenCode[MaxMatch] = 28;
            for (int c = 0; c < 30; c++)
                for (int d = DistBase[c]; d < DistBase[c] + (1 << DistExtra[c]) && d <= Window; d++) DistCode[d] = (byte)c;
        }

        /// <summary>A zlib stream (78 DA, deflate, Adler-32) of <paramref name="data"/>.</summary>
        public static byte[] Zlib(byte[] data, int passes = 15)
        {
            var w = new BitWriter();
            w.Bits(0x78, 8); w.Bits(0xDA, 8);
            Encode(data, w, passes);
            w.Align();
            uint a = CodFastFile.Adler32(data);
            w.Bits((int)(a >> 24), 8); w.Bits((int)(a >> 16) & 0xFF, 8); w.Bits((int)(a >> 8) & 0xFF, 8); w.Bits((int)a & 0xFF, 8);
            return w.ToArray();
        }

        /// <summary>The raw deflate stream of <paramref name="data"/>.</summary>
        public static byte[] Deflate(byte[] data, int passes = 15)
        {
            var w = new BitWriter();
            Encode(data, w, passes);
            w.Align();
            return w.ToArray();
        }

        // ------------------------------------------------------------------ matches

        /// <summary>For each position, steps of (longest length, distance): lengths from the previous step's + 1 up to it use that distance
        /// (the nearest one that reaches that length).</summary>
        private sealed class Matches
        {
            public int[] Start;          // position -> first step index (Start[n] = step count)
            public ushort[] Len, Dist;
        }

        private static Matches FindMatches(byte[] d)
        {
            int n = d.Length;
            var m = new Matches { Start = new int[n + 1] };
            var len = new List<ushort>(n * 2); var dist = new List<ushort>(n * 2);
            var head = new int[1 << 16];
            for (int k = 0; k < head.Length; k++) head[k] = -1;
            var prev = new int[n];
            for (int i = 0; i < n; i++)
            {
                m.Start[i] = len.Count;
                if (i + MinMatch > n) { prev[i] = -1; continue; }
                int h = Hash(d, i);
                int maxLen = Math.Min(MaxMatch, n - i), best = MinMatch - 1, chain = MaxChain;
                for (int p = head[h]; p >= 0 && i - p <= Window && chain-- > 0; p = prev[p])
                {
                    if (d[p + best] != d[i + best] || d[p] != d[i] || d[p + 1] != d[i + 1] || d[p + 2] != d[i + 2]) continue;
                    int l = 3;
                    while (l < maxLen && d[p + l] == d[i + l]) l++;
                    if (l > best)
                    {
                        len.Add((ushort)l); dist.Add((ushort)(i - p));
                        best = l;
                        if (l == maxLen) break;
                    }
                }
                prev[i] = head[h]; head[h] = i;
            }
            m.Start[n] = len.Count;
            m.Len = len.ToArray(); m.Dist = dist.ToArray();
            return m;
        }

        private static int Hash(byte[] d, int i) => (int)(((uint)(d[i] << 16 | d[i + 1] << 8 | d[i + 2]) * 2654435761u) >> 16);

        // ------------------------------------------------------------------ costs and the shortest path

        /// <summary>One symbol of the parse: a literal (Dist 0, Len = the byte) or a match.</summary>
        private struct Sym { public ushort Len, Dist; }

        private sealed class Costs
        {
            public double[] Lit = new double[286], Dist = new double[30];
            public static Costs Fixed()
            {
                var c = new Costs();
                for (int s = 0; s < 286; s++) c.Lit[s] = s < 144 ? 8 : s < 256 ? 9 : s < 280 ? 7 : 8;
                for (int s = 0; s < 30; s++) c.Dist[s] = 5;
                return c;
            }
            /// <summary>Entropy costs from symbol counts (a symbol never seen costs as much as the rarest possible one).</summary>
            public static Costs From(double[] lit, double[] dist)
            {
                var c = new Costs();
                Fill(lit, c.Lit); Fill(dist, c.Dist);
                return c;
            }
            /// <summary>Costs = the real code lengths the counts give (closer than entropy for small blocks); unused symbols 2 bits over the longest.</summary>
            public static Costs Lengths(double[] lit, double[] dist)
            {
                var c = new Costs();
                FillLengths(lit, c.Lit); FillLengths(dist, c.Dist);
                return c;
            }
            private static void FillLengths(double[] f, double[] cost)
            {
                var q = new int[f.Length]; for (int s = 0; s < f.Length; s++) q[s] = f[s] > 0 ? Math.Max(1, (int)Math.Round(f[s] * 16)) : 0;
                var l = HuffmanLengths(q, 15); int max = 1; foreach (int x in l) max = Math.Max(max, x);
                for (int s = 0; s < f.Length; s++) cost[s] = l[s] > 0 ? l[s] : max + 2;
            }
            private static void Fill(double[] f, double[] cost)
            {
                double sum = 0; foreach (var x in f) sum += x;
                double lsum = sum > 0 ? Math.Log(sum, 2) : 0;
                for (int s = 0; s < f.Length; s++) cost[s] = f[s] > 0 ? Math.Max(0, lsum - Math.Log(f[s], 2)) : lsum;
            }
        }

        /// <summary>The cheapest parse of d[from..to) under <paramref name="c"/> (matches may reach back before <paramref name="from"/>).</summary>
        private static List<Sym> Parse(byte[] d, Matches m, int from, int to, Costs c, double[] cost, int[] pickLen, int[] pickDist)
        {
            var lenCost = new double[MaxMatch + 1];
            for (int l = MinMatch; l <= MaxMatch; l++) lenCost[l] = c.Lit[257 + LenCode[l]] + LenExtra[LenCode[l]];
            var distCost = new double[30];
            for (int k = 0; k < 30; k++) distCost[k] = c.Dist[k] + DistExtra[k];
            cost[to] = 0;
            for (int i = to - 1; i >= from; i--)
            {
                double best = c.Lit[d[i]] + cost[i + 1]; int bl = 1, bd = 0;
                int lo = MinMatch, limit = to - i;
                for (int s = m.Start[i]; s < m.Start[i + 1] && lo <= limit; s++)
                {
                    int hi = Math.Min(m.Len[s], limit), dd = m.Dist[s];
                    double dc = distCost[DistCode[dd]];
                    for (int l = lo; l <= hi; l++)
                    {
                        double v = lenCost[l] + dc + cost[i + l];
                        if (v < best) { best = v; bl = l; bd = dd; }
                    }
                    lo = m.Len[s] + 1;
                }
                cost[i] = best; pickLen[i] = bl; pickDist[i] = bd;
            }
            var syms = new List<Sym>();
            for (int i = from; i < to;)
            {
                if (pickDist[i] == 0) { syms.Add(new Sym { Len = d[i], Dist = 0 }); i++; }
                else { syms.Add(new Sym { Len = (ushort)pickLen[i], Dist = (ushort)pickDist[i] }); i += pickLen[i]; }
            }
            return syms;
        }

        /// <summary>Lazy matching as zlib does it: take the longest match unless the next byte starts a longer one.</summary>
        private static List<Sym> LazyParse(byte[] d, Matches m, int from, int to)
        {
            var syms = new List<Sym>();
            int Longest(int i, out int dist)
            {
                dist = 0; int s1 = m.Start[i + 1] - 1;
                if (s1 < m.Start[i]) return 0;
                int l = Math.Min(m.Len[s1], to - i); dist = m.Dist[s1];
                if (l < MinMatch) { dist = 0; return 0; }
                return l;
            }
            for (int i = from; i < to;)
            {
                int l = Longest(i, out int dd);
                if (l >= MinMatch && i + 1 < to)
                {
                    int l2 = Longest(i + 1, out _);
                    if (l2 > l) { syms.Add(new Sym { Len = d[i], Dist = 0 }); i++; continue; }
                }
                if (l >= MinMatch) { syms.Add(new Sym { Len = (ushort)l, Dist = (ushort)dd }); i += l; }
                else { syms.Add(new Sym { Len = d[i], Dist = 0 }); i++; }
            }
            return syms;
        }

        private static void Count(List<Sym> syms, int a, int b, double[] lit, double[] dist)
        {
            Array.Clear(lit, 0, lit.Length); Array.Clear(dist, 0, dist.Length);
            for (int k = a; k < b; k++)
            {
                var s = syms[k];
                if (s.Dist == 0) lit[s.Len]++;
                else { lit[257 + LenCode[s.Len]]++; dist[DistCode[s.Dist]]++; }
            }
            lit[256] = 1;
        }

        /// <summary>The best parse of d[from..to) found in <paramref name="passes"/> passes (each pass costs symbols by the last one's counts).</summary>
        private static List<Sym> BestParse(byte[] d, Matches m, int from, int to, int passes, double[] cost, int[] pickLen, int[] pickDist, Costs start)
        {
            var lit = new double[286]; var dist = new double[30];
            List<Sym> best = null; long bestBits = long.MaxValue;
            var c = start ?? Costs.Fixed();
            double[] lastLit = null, lastDist = null; int stale = 0;
            var rnd = new Random(1);
            // zlib's own way (longest match, but wait one byte when the next match is longer) as a candidate: small files sometimes
            // come out a byte or two smaller that way than from a parse costed on estimates
            var lazy = LazyParse(d, m, from, to);
            { long lb = BlockBits(lazy, 0, lazy.Count, out _); if (lb < bestBits) { bestBits = lb; best = lazy; } }
            for (int pass = 0; pass < passes; pass++)
            {
                var syms = Parse(d, m, from, to, c, cost, pickLen, pickDist);
                long bits = BlockBits(syms, 0, syms.Count, out _);
                if (bits < bestBits) { bestBits = bits; best = syms; stale = 0; } else stale++;
                // the same counts once more as real code lengths (the cost model a small block really pays)
                Count(syms, 0, syms.Count, lit, dist);
                var byLen = Parse(d, m, from, to, Costs.Lengths(lit, dist), cost, pickLen, pickDist);
                long lenBits = BlockBits(byLen, 0, byLen.Count, out _);
                if (lenBits < bestBits) { bestBits = lenBits; best = byLen; stale = 0; }
                if (stale >= 4) break;
                Count(syms, 0, syms.Count, lit, dist);
                if (lastLit != null && stale > 0)
                {
                    // no gain: blend in the previous counts, and after a second miss shake them a little to leave the local minimum
                    for (int k = 0; k < lit.Length; k++) lit[k] += lastLit[k] * 0.5;
                    for (int k = 0; k < dist.Length; k++) dist[k] += lastDist[k] * 0.5;
                    if (stale > 1) { for (int k = 0; k < lit.Length; k++) if (rnd.Next(3) == 0) lit[k] = lit[rnd.Next(lit.Length)]; }
                }
                lastLit = (double[])lit.Clone(); lastDist = (double[])dist.Clone();
                c = Costs.From(lit, dist);
            }
            return best;
        }

        // ------------------------------------------------------------------ blocks

        private static void Encode(byte[] d, BitWriter w, int passes)
        {
            int n = d.Length;
            if (n == 0) { w.Bits(1, 1); w.Bits(1, 2); w.Bits(0, 7); return; }   // one fixed block holding only end-of-block (zlib's own 03 00)
            var m = FindMatches(d);
            var cost = new double[n + 1]; var pickLen = new int[n + 1]; var pickDist = new int[n + 1];
            var whole = BestParse(d, m, 0, n, passes, cost, pickLen, pickDist, null);

            // where to cut: symbol indexes, then byte positions
            var cuts = new List<int>();
            Split(whole, 0, whole.Count, cuts, 0);
            cuts.Sort();
            var bounds = new List<int> { 0 };
            int pos = 0, si = 0;
            foreach (int cut in cuts)
            {
                for (; si < cut; si++) pos += whole[si].Dist == 0 ? 1 : whole[si].Len;
                if (pos > bounds[bounds.Count - 1] && pos < n) bounds.Add(pos);
            }
            bounds.Add(n);

            // each block solved again with its own costs; kept only when it is not worse than the matching piece of the whole parse
            var lit = new double[286]; var dist = new double[30];
            var blocks = new List<List<Sym>>();
            int wi = 0, wpos = 0;
            for (int b = 0; b + 1 < bounds.Count; b++)
            {
                int from = bounds[b], to = bounds[b + 1];
                var piece = new List<Sym>();
                while (wi < whole.Count && wpos < to) { var s = whole[wi++]; piece.Add(s); wpos += s.Dist == 0 ? 1 : s.Len; }
                if (bounds.Count > 2)
                {
                    Count(piece, 0, piece.Count, lit, dist);
                    var own = BestParse(d, m, from, to, Math.Max(3, passes / 2), cost, pickLen, pickDist, Costs.From(lit, dist));
                    if (own != null && BlockBits(own, 0, own.Count, out _) < BlockBits(piece, 0, piece.Count, out _)) piece = own;
                }
                blocks.Add(piece);
            }
            // a piece of the whole parse may run past its bound by part of a match only if bounds came from symbol cuts (they do), so the
            // pieces tile the data exactly; checked here so a wrong cut can never write a broken stream
            long total = 0; foreach (var bl in blocks) foreach (var s in bl) total += s.Dist == 0 ? 1 : s.Len;
            if (total != n) throw new InvalidOperationException("Internal packer error: blocks cover " + total + " of " + n + " bytes.");

            for (int b = 0; b < blocks.Count; b++)
            {
                int from = bounds[b], to = bounds[b + 1];
                WriteBlock(w, d, from, to, blocks[b], b == blocks.Count - 1);
            }
        }

        /// <summary>Cuts syms[a..b) where two blocks cost fewer bits than one, recursively (tries 31 evenly spaced cut points).</summary>
        private static void Split(List<Sym> syms, int a, int b, List<int> cuts, int depth)
        {
            if (b - a < 256 || depth > 10) return;
            long whole = BlockBits(syms, a, b, out _);
            long best = whole; int at = -1;
            for (int k = 1; k < 32; k++)
            {
                int c = a + (int)((long)(b - a) * k / 32);
                long v = BlockBits(syms, a, c, out _) + BlockBits(syms, c, b, out _);
                if (v < best) { best = v; at = c; }
            }
            if (at < 0 || whole - best < 64) return;   // not worth a second table
            // refine around the best coarse point
            int step = Math.Max(1, (b - a) / 32 / 8);
            for (int c = Math.Max(a + 1, at - (b - a) / 32); c < Math.Min(b - 1, at + (b - a) / 32); c += step)
            {
                long v = BlockBits(syms, a, c, out _) + BlockBits(syms, c, b, out _);
                if (v < best) { best = v; at = c; }
            }
            cuts.Add(at);
            Split(syms, a, at, cuts, depth + 1);
            Split(syms, at, b, cuts, depth + 1);
        }

        /// <summary>Bits of syms[a..b) as one block, the cheaper of a dynamic and a fixed one (stored is judged when writing).</summary>
        private static long BlockBits(List<Sym> syms, int a, int b, out bool useFixed)
        {
            var lit = new int[286]; var dist = new int[30]; long extra = 0;
            for (int k = a; k < b; k++)
            {
                var s = syms[k];
                if (s.Dist == 0) lit[s.Len]++;
                else { int lc = LenCode[s.Len], dc = DistCode[s.Dist]; lit[257 + lc]++; dist[dc]++; extra += LenExtra[lc] + DistExtra[dc]; }
            }
            lit[256]++;
            var ll = HuffmanLengths(lit, 15); var dl = HuffmanLengths(dist, 15); PatchDistances(dl);
            long dyn = 3 + HeaderBits(ll, dl, out _) + extra, fix = 3 + extra;
            for (int s = 0; s < 286; s++) { dyn += (long)lit[s] * ll[s]; fix += (long)lit[s] * (s < 144 ? 8 : s < 256 ? 9 : s < 280 ? 7 : 8); }
            for (int s = 0; s < 30; s++) { dyn += (long)dist[s] * dl[s]; fix += (long)dist[s] * 5; }
            useFixed = fix <= dyn;
            return Math.Min(dyn, fix);
        }

        private static void WriteBlock(BitWriter w, byte[] d, int from, int to, List<Sym> syms, bool last)
        {
            long bits = BlockBits(syms, 0, syms.Count, out bool useFixed);
            long stored = 0; for (int left = to - from; ;) { int piece = Math.Min(65535, left); stored += 3 + 7 + 32 + 8L * piece; left -= piece; if (left <= 0) break; }
            if (stored < bits)
            {
                for (int at = from; ;)
                {
                    int piece = Math.Min(65535, to - at);
                    bool fin = last && at + piece >= to;
                    w.Bits(fin ? 1 : 0, 1); w.Bits(0, 2); w.Align();
                    w.Bits(piece & 0xFF, 8); w.Bits(piece >> 8, 8); w.Bits(~piece & 0xFF, 8); w.Bits((~piece >> 8) & 0xFF, 8);
                    for (int k = 0; k < piece; k++) w.Bits(d[at + k], 8);
                    at += piece;
                    if (at >= to) break;
                }
                return;
            }
            int[] ll, dl;
            w.Bits(last ? 1 : 0, 1);
            if (useFixed)
            {
                w.Bits(1, 2);
                ll = new int[288]; for (int s = 0; s < 288; s++) ll[s] = s < 144 ? 8 : s < 256 ? 9 : s < 280 ? 7 : 8;
                dl = new int[30]; for (int s = 0; s < 30; s++) dl[s] = 5;
            }
            else
            {
                w.Bits(2, 2);
                var lit = new int[286]; var dist = new int[30];
                foreach (var s in syms) { if (s.Dist == 0) lit[s.Len]++; else { lit[257 + LenCode[s.Len]]++; dist[DistCode[s.Dist]]++; } }
                lit[256]++;
                ll = HuffmanLengths(lit, 15); dl = HuffmanLengths(dist, 15); PatchDistances(dl);
                WriteHeader(w, ll, dl);
            }
            var lc = Codes(ll); var dc = Codes(dl);
            foreach (var s in syms)
            {
                if (s.Dist == 0) { w.Bits(lc[s.Len], ll[s.Len]); continue; }
                int l = LenCode[s.Len], k = DistCode[s.Dist];
                w.Bits(lc[257 + l], ll[257 + l]); w.Bits(s.Len - LenBase[l], LenExtra[l]);
                w.Bits(dc[k], dl[k]); w.Bits(s.Dist - DistBase[k], DistExtra[k]);
            }
            w.Bits(lc[256], ll[256]);
        }

        /// <summary>At least two distance codes, so every inflater accepts the table (one code alone, or none, trips some decoders).</summary>
        private static void PatchDistances(int[] dl)
        {
            int used = 0; foreach (int l in dl) if (l > 0) used++;
            if (used >= 2) return;
            if (used == 0) { dl[0] = 1; dl[1] = 1; return; }
            if (dl[0] == 0) dl[0] = 1; else dl[1] = 1;
        }

        // ------------------------------------------------------------------ dynamic block header

        private static int HeaderBits(int[] ll, int[] dl, out int[] plan)
        {
            int best = int.MaxValue; plan = null;
            for (int flags = 0; flags < 8; flags++)
            {
                var rle = Rle(ll, dl, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
                int bits = RleBits(rle, out _);
                if (bits < best) { best = bits; plan = new[] { flags }; }
            }
            return best;
        }

        /// <summary>The code-length sequence of both tables as (symbol 0..18, extra) pairs.</summary>
        private static List<int[]> Rle(int[] ll, int[] dl, bool use16, bool use17, bool use18)
        {
            int hlit = 286; while (hlit > 257 && ll[hlit - 1] == 0) hlit--;
            int hdist = 30; while (hdist > 1 && dl[hdist - 1] == 0) hdist--;
            var seq = new int[hlit + hdist];
            Array.Copy(ll, 0, seq, 0, hlit); Array.Copy(dl, 0, seq, hlit, hdist);
            var o = new List<int[]>();
            o.Add(new[] { hlit, hdist });   // first item carries the counts
            for (int i = 0; i < seq.Length;)
            {
                int v = seq[i], run = 1;
                while (i + run < seq.Length && seq[i + run] == v) run++;
                i += run;
                if (v == 0)
                {
                    while (use18 && run >= 11) { int r = Math.Min(run, 138); o.Add(new[] { 18, r - 11 }); run -= r; }
                    while (use17 && run >= 3) { int r = Math.Min(run, 10); o.Add(new[] { 17, r - 3 }); run -= r; }
                    while (run-- > 0) o.Add(new[] { 0, 0 });
                }
                else
                {
                    o.Add(new[] { v, 0 }); run--;
                    while (use16 && run >= 3) { int r = Math.Min(run, 6); o.Add(new[] { 16, r - 3 }); run -= r; }
                    while (run-- > 0) o.Add(new[] { v, 0 });
                }
            }
            return o;
        }

        private static int RleBits(List<int[]> rle, out int[] clLens)
        {
            var f = new int[19];
            for (int k = 1; k < rle.Count; k++) f[rle[k][0]]++;
            clLens = HuffmanLengths(f, 7);
            // zlib refuses an incomplete code-length code: with a single symbol in use, give a second one a 1-bit code too
            int used = 0; foreach (int l in clLens) if (l > 0) used++;
            if (used == 1) { if (clLens[0] == 0) clLens[0] = 1; else clLens[8] = 1; }
            int hclen = 19; while (hclen > 4 && clLens[ClOrder[hclen - 1]] == 0) hclen--;
            int bits = 5 + 5 + 4 + 3 * hclen;
            for (int k = 1; k < rle.Count; k++) { int s = rle[k][0]; bits += clLens[s] + (s == 16 ? 2 : s == 17 ? 3 : s == 18 ? 7 : 0); }
            return bits;
        }

        private static void WriteHeader(BitWriter w, int[] ll, int[] dl)
        {
            HeaderBits(ll, dl, out int[] plan);
            int flags = plan[0];
            var rle = Rle(ll, dl, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0);
            RleBits(rle, out int[] clLens);
            int hlit = rle[0][0], hdist = rle[0][1];
            int hclen = 19; while (hclen > 4 && clLens[ClOrder[hclen - 1]] == 0) hclen--;
            w.Bits(hlit - 257, 5); w.Bits(hdist - 1, 5); w.Bits(hclen - 4, 4);
            for (int k = 0; k < hclen; k++) w.Bits(clLens[ClOrder[k]], 3);
            var cc = Codes(clLens);
            for (int k = 1; k < rle.Count; k++)
            {
                int s = rle[k][0];
                w.Bits(cc[s], clLens[s]);
                if (s == 16) w.Bits(rle[k][1], 2); else if (s == 17) w.Bits(rle[k][1], 3); else if (s == 18) w.Bits(rle[k][1], 7);
            }
        }

        // ------------------------------------------------------------------ Huffman

        private sealed class Node { public long W; public int Leaf = -1; public Node A, B; }

        /// <summary>Optimal code lengths no longer than <paramref name="maxBits"/> (package-merge).</summary>
        internal static int[] HuffmanLengths(int[] freq, int maxBits)
        {
            var lens = new int[freq.Length];
            var leaves = new List<Node>();
            for (int s = 0; s < freq.Length; s++) if (freq[s] > 0) leaves.Add(new Node { W = freq[s], Leaf = s });
            if (leaves.Count == 0) return lens;
            if (leaves.Count == 1) { lens[leaves[0].Leaf] = 1; return lens; }
            leaves.Sort((x, y) => x.W != y.W ? x.W.CompareTo(y.W) : x.Leaf.CompareTo(y.Leaf));
            var cur = new List<Node>(leaves);
            for (int level = 1; level < maxBits; level++)
            {
                var packs = new List<Node>(cur.Count / 2);
                for (int k = 0; k + 1 < cur.Count; k += 2) packs.Add(new Node { W = cur[k].W + cur[k + 1].W, A = cur[k], B = cur[k + 1] });
                var merged = new List<Node>(leaves.Count + packs.Count);
                int i = 0, j = 0;
                while (i < leaves.Count || j < packs.Count)
                    merged.Add(j >= packs.Count || (i < leaves.Count && leaves[i].W <= packs[j].W) ? leaves[i++] : packs[j++]);
                cur = merged;
            }
            int take = 2 * leaves.Count - 2;
            var stack = new Stack<Node>();
            for (int k = 0; k < take; k++)
            {
                stack.Push(cur[k]);
                while (stack.Count > 0)
                {
                    var x = stack.Pop();
                    if (x.Leaf >= 0) lens[x.Leaf]++;
                    else { stack.Push(x.A); stack.Push(x.B); }
                }
            }
            return lens;
        }

        /// <summary>Canonical codes for <paramref name="lens"/>, bit-reversed for LSB-first writing.</summary>
        private static int[] Codes(int[] lens)
        {
            int max = 0; foreach (int l in lens) max = Math.Max(max, l);
            var count = new int[max + 2]; foreach (int l in lens) if (l > 0) count[l]++;
            var next = new int[max + 2]; int code = 0;
            for (int bits = 1; bits <= max; bits++) { code = (code + count[bits - 1]) << 1; next[bits] = code; }
            var codes = new int[lens.Length];
            for (int s = 0; s < lens.Length; s++)
            {
                int l = lens[s]; if (l == 0) continue;
                int c = next[l]++, r = 0;
                for (int b = 0; b < l; b++) { r = (r << 1) | (c & 1); c >>= 1; }
                codes[s] = r;
            }
            return codes;
        }

        private sealed class BitWriter
        {
            private readonly List<byte> _out = new List<byte>();
            private ulong _buf; private int _n;
            public void Bits(int value, int count)
            {
                if (count == 0) return;
                _buf |= ((ulong)(uint)value & ((1UL << count) - 1)) << _n; _n += count;
                while (_n >= 8) { _out.Add((byte)_buf); _buf >>= 8; _n -= 8; }
            }
            public void Align() { if (_n > 0) Bits(0, 8 - _n); }
            public byte[] ToArray() => _out.ToArray();
        }
    }
}
