using System;
using System.Collections.Generic;
using System.Text;

namespace VrCommand.Iot
{
    public static class LedIdentCode
    {
        public const int Bits = 3;
        public const int MaxCodes = 1 << Bits;
        public const double MarkerU = 4, GapU = 1, ShortU = 1, LongU = 2.5, EndU = 5;

        public static int[] Sequence(int code, int unitMs)
        {
            if (code < 0 || code >= MaxCodes) throw new ArgumentOutOfRangeException(nameof(code));
            var l = new List<int> { Ms(MarkerU, unitMs) };
            for (int b = Bits - 1; b >= 0; b--)
            {
                l.Add(Ms(GapU, unitMs));
                l.Add(Ms(((code >> b) & 1) == 1 ? LongU : ShortU, unitMs));
            }
            l.Add(Ms(EndU, unitMs));
            return l.ToArray();
        }

        public static int CycleMs(int code, int unitMs) { int s = 0; foreach (int x in Sequence(code, unitMs)) s += x; return s; }

        static int Ms(double u, int unitMs) => (int)Math.Round(u * unitMs);
    }

    public sealed class LedIdentDecoder
    {
        public readonly int Width, Height, UnitMs;
        public double HistoryMs = 6000;
        public double Decay = 0.985;
        public int MinContrast = 25;
        public int Confirmations = 1;

        public int HotX { get; private set; } = -1;
        public int HotY { get; private set; } = -1;
        public int Contrast { get; private set; }
        public int FrameCount => frames.Count;

        struct Frame { public double T; public byte[] Px; }
        struct Run { public bool On; public double Ms; public bool Complete; }

        readonly List<Frame> frames = new List<Frame>();
        readonly Stack<byte[]> pool = new Stack<byte[]>();
        readonly float[] acc;
        byte[] prev;

        public LedIdentDecoder(int width, int height, int unitMs)
        {
            if (width < 3 || height < 3) throw new ArgumentException("ROI en az 3x3 olmalı");
            Width = width; Height = height; UnitMs = Math.Max(20, unitMs);
            acc = new float[width * height];
        }

        public void Reset()
        {
            foreach (var f in frames) pool.Push(f.Px);
            frames.Clear();
            Array.Clear(acc, 0, acc.Length);
            prev = null;
            HotX = HotY = -1; Contrast = 0;
        }

        public void Push(double tMs, byte[] gray)
        {
            if (gray == null || gray.Length < Width * Height) throw new ArgumentException("gri kare boyutu yanlış");
            var px = pool.Count > 0 ? pool.Pop() : new byte[Width * Height];
            Buffer.BlockCopy(gray, 0, px, 0, Width * Height);
            float decay = (float)Decay;
            if (prev != null)
                for (int i = 0; i < acc.Length; i++) acc[i] = acc[i] * decay + Math.Abs(px[i] - prev[i]);
            prev = px;
            frames.Add(new Frame { T = tMs, Px = px });
            int drop = 0;
            while (drop < frames.Count - 2 && tMs - frames[drop].T > HistoryMs) drop++;
            for (int i = 0; i < drop; i++) if (!ReferenceEquals(frames[i].Px, prev)) pool.Push(frames[i].Px);
            if (drop > 0) frames.RemoveRange(0, drop);
        }

        public bool TryDecode(out int code, out string info)
        {
            code = -1;
            if (frames.Count < 8) { info = "kare az"; return false; }

            float best = -1; int bx = -1, by = -1;
            for (int y = 1; y < Height - 1; y++)
                for (int x = 1; x < Width - 1; x++)
                {
                    int i = y * Width + x;
                    float s = acc[i - Width - 1] + acc[i - Width] + acc[i - Width + 1]
                            + acc[i - 1] + acc[i] + acc[i + 1]
                            + acc[i + Width - 1] + acc[i + Width] + acc[i + Width + 1];
                    if (s > best) { best = s; bx = x; by = y; }
                }
            HotX = bx; HotY = by;

            int n = frames.Count;
            var v = new int[n];
            int mn = 255, mx = 0;
            for (int k = 0; k < n; k++)
            {
                var p = frames[k].Px;
                int i = by * Width + bx, s = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++) s += p[i + dy * Width + dx];
                v[k] = s / 9;
                if (v[k] < mn) mn = v[k];
                if (v[k] > mx) mx = v[k];
            }
            Contrast = mx - mn;
            if (Contrast < MinContrast) { info = $"karşıtlık düşük ({Contrast} < {MinContrast})"; return false; }

            int thr = (mn + mx) / 2;
            var runs = new List<Run>();
            bool cur = v[0] > thr;
            double start = frames[0].T;
            bool first = true;
            for (int k = 1; k < n; k++)
            {
                bool on = v[k] > thr;
                if (on == cur) continue;
                double t = frames[k].T;
                runs.Add(new Run { On = cur, Ms = t - start, Complete = !first });
                first = false;
                cur = on; start = t;
            }
            runs.Add(new Run { On = cur, Ms = frames[n - 1].T - start, Complete = false });

            double u = UnitMs;
            int found = -1, count = 0;
            for (int i = runs.Count - 1; i >= 0; i--)
            {
                int c = Match(runs, i, u);
                if (c < 0) continue;
                if (found < 0) { found = c; count = 1; }
                else if (c == found) count++;
                else break;
            }
            if (found >= 0 && count >= Math.Max(1, Confirmations))
            {
                code = found;
                info = $"kod {found} ({count} döngü, karşıtlık {Contrast})";
                return true;
            }
            info = found >= 0 ? $"kod {found} görüldü, onay bekleniyor ({count}/{Confirmations})"
                              : $"desen yok (karşıtlık {Contrast}, {runs.Count} koşu)";
            return false;
        }

        static int Match(List<Run> r, int i, double u)
        {
            int need = 2 + 2 * LedIdentCode.Bits;
            if (i + need - 1 >= r.Count) return -1;
            var m = r[i];
            if (!m.On || !m.Complete || m.Ms < 3.25 * u || m.Ms > 6 * u) return -1;
            int code = 0;
            for (int b = 0; b < LedIdentCode.Bits; b++)
            {
                var gap = r[i + 1 + 2 * b];
                var bit = r[i + 2 + 2 * b];
                if (gap.On || !gap.Complete || gap.Ms < 0.3 * u || gap.Ms > 2.5 * u) return -1;
                if (!bit.On || !bit.Complete || bit.Ms < 0.4 * u || bit.Ms >= 3.25 * u) return -1;
                code = (code << 1) | (bit.Ms >= 1.75 * u ? 1 : 0);
            }
            var end = r[i + need - 1];
            if (end.On || end.Ms < 3 * u) return -1;
            if (end.Complete && end.Ms > 8 * u) return -1;
            return code;
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append(frames.Count).Append(" kare, sıcak nokta (").Append(HotX).Append(',').Append(HotY).Append("), karşıtlık ").Append(Contrast);
            return sb.ToString();
        }
    }
}
