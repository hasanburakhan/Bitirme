using System;
using System.Collections.Generic;

namespace VrCommand.Gaze
{
    public enum GazeState { Unknown, Fixation, Saccade }

    public struct GazeVec
    {
        public double X, Y, Z;
        public GazeVec(double x, double y, double z) { X = x; Y = y; Z = z; }
        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
        public GazeVec Normalized { get { double l = Length; return l > 1e-12 ? new GazeVec(X / l, Y / l, Z / l) : new GazeVec(0, 0, 1); } }

        public static double AngleDeg(GazeVec a, GazeVec b)
        {
            double cx = a.Y * b.Z - a.Z * b.Y, cy = a.Z * b.X - a.X * b.Z, cz = a.X * b.Y - a.Y * b.X;
            double cross = Math.Sqrt(cx * cx + cy * cy + cz * cz);
            double dot = a.X * b.X + a.Y * b.Y + a.Z * b.Z;
            return Math.Atan2(cross, dot) * 180.0 / Math.PI;
        }
    }

    public class SaccadeEvent
    {
        public double StartMs, EndMs;
        public double DurationMs => EndMs - StartMs;
        public double AmplitudeDeg, PeakVelocityDegS, MeanVelocityDegS;
        public GazeVec StartDir, EndDir;
        public override string ToString() =>
            $"sakkad {AmplitudeDeg:F1}° {DurationMs:F0} ms, tepe {PeakVelocityDegS:F0} °/s, ort {MeanVelocityDegS:F0} °/s";
    }

    public class FixationEvent
    {
        public double StartMs, EndMs;
        public double DurationMs => EndMs - StartMs;
        public GazeVec MeanDir;
        public double DispersionDeg;
        public override string ToString() => $"fiksasyon {DurationMs:F0} ms, yayılım {DispersionDeg:F2}°";
    }

    public class SaccadeStats
    {
        public int SaccadeCount, FixationCount, Discarded;
        public double PeakVelocityDegS;
        public double SumPeakVelocity, SumDurationMs, SumAmplitudeDeg, SumFixationMs;
        public double FirstMs = double.NaN, LastMs;
        public double MeanPeakVelocityDegS => SaccadeCount > 0 ? SumPeakVelocity / SaccadeCount : 0;
        public double MeanDurationMs => SaccadeCount > 0 ? SumDurationMs / SaccadeCount : 0;
        public double MeanAmplitudeDeg => SaccadeCount > 0 ? SumAmplitudeDeg / SaccadeCount : 0;
        public double MeanFixationMs => FixationCount > 0 ? SumFixationMs / FixationCount : 0;
        public double RatePerMin => !double.IsNaN(FirstMs) && LastMs > FirstMs ? SaccadeCount / ((LastMs - FirstMs) / 60000.0) : 0;
        public override string ToString() =>
            $"{SaccadeCount} sakkad ({RatePerMin:F0}/dk, ort {MeanAmplitudeDeg:F1}° {MeanDurationMs:F0} ms, ort tepe {MeanPeakVelocityDegS:F0} °/s, en yüksek {PeakVelocityDegS:F0} °/s), " +
            $"{FixationCount} fiksasyon (ort {MeanFixationMs:F0} ms), {Discarded} atılan";
    }

    public class SaccadeDetector
    {
        public double VelocityThresholdDegS = 30;
        public double MinFixationMs = 100;
        public double MinAmplitudeDeg = 1.0;
        public double MaxSaccadeMs = 200;
        public double MaxGapMs = 75;
        public int MedianWindow = 3;

        public GazeState State { get; private set; } = GazeState.Unknown;
        public double VelocityDegS { get; private set; }
        public double RawVelocityDegS { get; private set; }
        public SaccadeEvent LastSaccade { get; private set; }
        public FixationEvent LastFixation { get; private set; }
        public readonly SaccadeStats Stats = new SaccadeStats();

        public event Action<SaccadeEvent> SaccadeStarted;
        public event Action<SaccadeEvent> SaccadeEnded;
        public event Action<FixationEvent> FixationStarted;
        public event Action<FixationEvent> FixationEnded;

        bool hasPrev, hasPrev2;
        double prevT, prev2T;
        GazeVec prevDir, prev2Dir;
        readonly List<double> velWin = new List<double>();
        readonly double[] sortBuf = new double[16];

        SaccadeEvent sac;
        double sacVelSum; int sacVelN;
        double belowStartMs = double.NaN;
        bool fixAnnounced;
        double fx, fy, fz; int fn;
        readonly List<GazeVec> fixDirs = new List<GazeVec>();

        public void Reset()
        {
            hasPrev = hasPrev2 = false;
            velWin.Clear();
            sac = null;
            belowStartMs = double.NaN;
            fixAnnounced = false;
            fn = 0; fx = fy = fz = 0; fixDirs.Clear();
            State = GazeState.Unknown;
            VelocityDegS = RawVelocityDegS = 0;
        }

        public void Push(double tMs, GazeVec dir, bool valid)
        {
            if (!valid) { Interrupt(); return; }
            dir = dir.Normalized;
            if (!hasPrev || tMs - prevT > MaxGapMs || tMs <= prevT)
            {
                if (hasPrev && tMs - prevT > MaxGapMs) Interrupt();
                hasPrev = true; hasPrev2 = false; prevT = tMs; prevDir = dir;
                return;
            }
            double raw = hasPrev2 && tMs > prev2T
                ? GazeVec.AngleDeg(prev2Dir, dir) / ((tMs - prev2T) / 1000.0)
                : GazeVec.AngleDeg(prevDir, dir) / ((tMs - prevT) / 1000.0);
            RawVelocityDegS = raw;
            velWin.Add(raw);
            if (velWin.Count > Math.Max(1, MedianWindow)) velWin.RemoveAt(0);
            double v = Median(velWin);
            VelocityDegS = v;

            if (double.IsNaN(Stats.FirstMs)) Stats.FirstMs = tMs;
            Stats.LastMs = tMs;

            if (v > VelocityThresholdDegS)
            {
                if (sac == null)
                {
                    double st = hasPrev2 ? prev2T : prevT;
                    var sd = hasPrev2 ? prev2Dir : prevDir;
                    sac = new SaccadeEvent { StartMs = st, StartDir = sd };
                    sacVelSum = 0; sacVelN = 0;
                    State = GazeState.Saccade;
                    SaccadeStarted?.Invoke(sac);
                }
                sacVelSum += v; sacVelN++;
                if (v > sac.PeakVelocityDegS) sac.PeakVelocityDegS = v;
            }
            else
            {
                if (sac != null) EndSaccade(prevT, prevDir);
                if (double.IsNaN(belowStartMs)) { belowStartMs = prevT; fn = 0; fx = fy = fz = 0; fixDirs.Clear(); fixAnnounced = false; AddFix(prevDir); }
                AddFix(dir);
                if (!fixAnnounced && tMs - belowStartMs >= MinFixationMs)
                {
                    fixAnnounced = true;
                    State = GazeState.Fixation;
                    FixationStarted?.Invoke(new FixationEvent { StartMs = belowStartMs, EndMs = tMs, MeanDir = MeanFix() });
                }
            }
            prev2T = prevT; prev2Dir = prevDir; hasPrev2 = true;
            prevT = tMs; prevDir = dir;
        }

        void AddFix(GazeVec d) { fx += d.X; fy += d.Y; fz += d.Z; fn++; if (fixDirs.Count < 2000) fixDirs.Add(d); }
        GazeVec MeanFix() => fn > 0 ? new GazeVec(fx / fn, fy / fn, fz / fn).Normalized : new GazeVec(0, 0, 1);

        void EndSaccade(double endMs, GazeVec endDir)
        {
            var s = sac;
            sac = null;
            s.EndMs = endMs;
            s.EndDir = endDir;
            s.AmplitudeDeg = GazeVec.AngleDeg(s.StartDir, endDir);
            s.MeanVelocityDegS = sacVelN > 0 ? sacVelSum / sacVelN : 0;
            if (s.AmplitudeDeg < MinAmplitudeDeg || s.DurationMs > MaxSaccadeMs)
            {
                Stats.Discarded++;
                State = fixAnnounced ? GazeState.Fixation : GazeState.Unknown;
                return;
            }
            EndFixation(s.StartMs);
            Stats.SaccadeCount++;
            Stats.SumPeakVelocity += s.PeakVelocityDegS;
            Stats.SumDurationMs += s.DurationMs;
            Stats.SumAmplitudeDeg += s.AmplitudeDeg;
            if (s.PeakVelocityDegS > Stats.PeakVelocityDegS) Stats.PeakVelocityDegS = s.PeakVelocityDegS;
            LastSaccade = s;
            State = GazeState.Unknown;
            SaccadeEnded?.Invoke(s);
        }

        void EndFixation(double endMs)
        {
            if (!fixAnnounced || double.IsNaN(belowStartMs)) { belowStartMs = double.NaN; return; }
            var mean = MeanFix();
            double disp = 0;
            foreach (var d in fixDirs) disp = Math.Max(disp, GazeVec.AngleDeg(mean, d));
            var f = new FixationEvent { StartMs = belowStartMs, EndMs = endMs, MeanDir = mean, DispersionDeg = disp };
            Stats.FixationCount++;
            Stats.SumFixationMs += f.DurationMs;
            LastFixation = f;
            belowStartMs = double.NaN;
            fixAnnounced = false;
            FixationEnded?.Invoke(f);
        }

        void Interrupt()
        {
            double fixEnd = sac != null ? sac.StartMs : prevT;
            if (sac != null) { sac = null; Stats.Discarded++; }
            if (hasPrev) EndFixation(fixEnd);
            hasPrev = hasPrev2 = false;
            velWin.Clear();
            belowStartMs = double.NaN;
            State = GazeState.Unknown;
            VelocityDegS = 0;
        }

        double Median(List<double> l)
        {
            int n = Math.Min(l.Count, sortBuf.Length);
            for (int i = 0; i < n; i++) sortBuf[i] = l[l.Count - n + i];
            Array.Sort(sortBuf, 0, n);
            return n % 2 == 1 ? sortBuf[n / 2] : 0.5 * (sortBuf[n / 2 - 1] + sortBuf[n / 2]);
        }
    }
}
