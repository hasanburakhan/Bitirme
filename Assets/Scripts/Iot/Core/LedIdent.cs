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

        public static int MaxCycleMs(int unitMs) => CycleMs(MaxCodes - 1, unitMs);

        public static bool IsOn(int[] seq, int cycleMs, double tMs)
        {
            double p = tMs % cycleMs;
            if (p < 0) p += cycleMs;
            for (int i = 0; i < seq.Length; i++)
            {
                if (p < seq[i]) return i % 2 == 0;
                p -= seq[i];
            }
            return false;
        }

        static int Ms(double u, int unitMs) => (int)Math.Round(u * unitMs);
    }

    public sealed class LedIdentDecoder
    {
        public readonly int Width, Height, UnitMs;
        public double HistoryMs = 6000;
        public double Decay = 0.985;
        public double DecayHalfLifeMs = 1500;
        public double ThresholdWindowMs = 0;
        public double HighThresholdFraction = 0.60;
        public double LowThresholdFraction = 0.40;
        public int MinContrast = 25;
        public int Confirmations = 1;
        public bool UseCorrelation = true;
        public double MinCorrelation = 0.78;
        public double MinCorrelationMargin = 0.15;
        public double MinCorrelationSpanMs = 0;
        public int[] ActiveCodes;

        public int HotX { get; private set; } = -1;
        public int HotY { get; private set; } = -1;
        public int Contrast { get; private set; }
        public double BestScore { get; private set; }
        public double Confidence { get; private set; }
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
            HotX = HotY = -1; Contrast = 0; BestScore = 0; Confidence = 0;
        }

        public void Push(double tMs, byte[] gray)
        {
            if (gray == null || gray.Length < Width * Height) throw new ArgumentException("gri kare boyutu yanlış");
            if (frames.Count > 0 && tMs <= frames[frames.Count - 1].T) return;
            var px = pool.Count > 0 ? pool.Pop() : new byte[Width * Height];
            Buffer.BlockCopy(gray, 0, px, 0, Width * Height);
            float decay = DecayHalfLifeMs > 0 && frames.Count > 0
                ? (float)Math.Pow(0.5, Math.Max(0.0, Math.Min(1000.0, tMs - frames[frames.Count - 1].T)) / DecayHalfLifeMs)
                : (float)Decay;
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
            int n = frames.Count;
            if (n < 8) { info = "kare az"; return false; }

            double winMs = ThresholdWindowMs > 0
                ? ThresholdWindowMs
                : Math.Max(2000.0, (Math.Max(1, Confirmations) + 1.2) * LedIdentCode.MaxCycleMs(UnitMs));
            double latestT = frames[n - 1].T;
            int winStart = 0;
            while (winStart < n - 1 && latestT - frames[winStart].T > winMs) winStart++;
            int m = n - winStart;
            if (m < 8) { info = "kare az"; return false; }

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

            var v = new int[m];
            int mn = 255, mx = 0;
            for (int k = 0; k < m; k++)
            {
                var p = frames[winStart + k].Px;
                int i = by * Width + bx, s = 0;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++) s += p[i + dy * Width + dx];
                v[k] = s / 9;
                if (v[k] < mn) mn = v[k];
                if (v[k] > mx) mx = v[k];
            }
            Contrast = mx - mn;
            if (Contrast < MinContrast)
            {
                BestScore = 0;
                Confidence = MinContrast > 0 ? 0.15 * Math.Min(1.0, (double)Contrast / MinContrast) : 0;
                info = $"karşıtlık düşük ({Contrast} < {MinContrast})";
                return false;
            }

            double lowFrac = Math.Max(0.05, Math.Min(0.49, LowThresholdFraction));
            double highFrac = Math.Max(lowFrac + 0.05, Math.Min(0.95, HighThresholdFraction));
            double lowThr = mn + Contrast * lowFrac;
            double highThr = mn + Contrast * highFrac;
            double midThr = mn + Contrast * 0.5;

            var runs = new List<Run>();
            bool cur = v[0] > midThr;
            double start = frames[winStart].T;
            bool first = true;
            for (int k = 1; k < m; k++)
            {
                bool next = cur ? (v[k] >= lowThr) : (v[k] > highThr);
                if (next == cur) continue;
                double t = frames[winStart + k].T;
                runs.Add(new Run { On = cur, Ms = t - start, Complete = !first });
                first = false;
                cur = next;
                start = t;
            }
            runs.Add(new Run { On = cur, Ms = latestT - start, Complete = false });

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
            if (found >= 0 && count >= Math.Max(1, Confirmations) && IsActiveCode(found))
            {
                code = found;
                BestScore = 1.0;
                Confidence = 1.0;
                info = $"kod {found} ({count} döngü, karşıtlık {Contrast})";
                return true;
            }
            if (UseCorrelation && TryDecodeCorrelation(winStart, m, v, out int corrCode, out double corrBest, out double second, out double spanMs, out double reqSpanMs))
            {
                code = corrCode;
                BestScore = Math.Max(0.0, corrBest);
                Confidence = 1.0;
                info = $"kod {code} (korelasyon {corrBest:F2}, fark {corrBest - second:F2}, karşıtlık {Contrast})";
                return true;
            }
            if (UseCorrelation)
            {
                info = found >= 0 ? $"kod {found} görüldü, onay bekleniyor ({count}/{Confirmations})"
                                  : $"desen yok (karşıtlık {Contrast}, kor {BestScore:F2})";
            }
            else
            {
                Confidence = found >= 0 ? Math.Min(0.95, (double)count / Math.Max(1, Confirmations)) : 0.25;
                info = found >= 0 ? $"kod {found} görüldü, onay bekleniyor ({count}/{Confirmations})"
                                  : $"desen yok (karşıtlık {Contrast}, {runs.Count} koşu)";
            }
            return false;
        }

        bool IsActiveCode(int c)
        {
            if (ActiveCodes == null || ActiveCodes.Length == 0) return true;
            for (int i = 0; i < ActiveCodes.Length; i++) if (ActiveCodes[i] == c) return true;
            return false;
        }

        bool TryDecodeCorrelation(int winStart, int m, int[] v, out int bestCode, out double best, out double second, out double spanMs, out double reqSpanMs)
        {
            bestCode = -1; best = -1.0; second = -1.0;
            double tStart = frames[winStart].T;
            spanMs = frames[winStart + m - 1].T - tStart;
            reqSpanMs = MinCorrelationSpanMs > 0
                ? MinCorrelationSpanMs
                : Math.Max(1.05, Math.Max(1, Confirmations) * 1.05) * LedIdentCode.MaxCycleMs(UnitMs);
            if (spanMs < reqSpanMs)
            {
                BestScore = 0;
                Confidence = 0.20 + 0.45 * Math.Max(0.0, Math.Min(1.0, spanMs / reqSpanMs));
                return false;
            }

            double mean = 0;
            for (int k = 0; k < m; k++) mean += v[k];
            mean /= m;
            double sumSq = 0;
            for (int k = 0; k < m; k++) { double d = v[k] - mean; sumSq += d * d; }
            double norm = Math.Sqrt(sumSq);
            if (norm < 1e-6)
            {
                BestScore = 0; Confidence = 0;
                return false;
            }
            var z = new double[m];
            for (int k = 0; k < m; k++) z[k] = (v[k] - mean) / norm;

            double step = Math.Max(10.0, UnitMs * 0.25);
            for (int c = 0; c < LedIdentCode.MaxCodes; c++)
            {
                var seq = LedIdentCode.Sequence(c, UnitMs);
                int cyc = LedIdentCode.CycleMs(c, UnitMs);
                double codeBest = -1.0;
                for (double phi = 0; phi < cyc; phi += step)
                {
                    double sumOn = 0;
                    int n1 = 0;
                    for (int k = 0; k < m; k++)
                    {
                        if (LedIdentCode.IsOn(seq, cyc, (frames[winStart + k].T - tStart) + phi))
                        {
                            sumOn += z[k];
                            n1++;
                        }
                    }
                    if (n1 == 0 || n1 == m) continue;
                    double denom = Math.Sqrt(n1 * (1.0 - (double)n1 / m));
                    if (denom <= 1e-9) continue;
                    double r = sumOn / denom;
                    if (r > codeBest) codeBest = r;
                }
                if (codeBest > best) { second = best; best = codeBest; bestCode = c; }
                else if (codeBest > second) { second = codeBest; }
            }

            BestScore = Math.Max(0.0, best);
            Confidence = Math.Max(0.0, Math.Min(1.0, (BestScore - 0.30) / Math.Max(0.05, MinCorrelation - 0.30)));
            return bestCode >= 0 && best >= MinCorrelation && (best - second) >= MinCorrelationMargin && IsActiveCode(bestCode);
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
