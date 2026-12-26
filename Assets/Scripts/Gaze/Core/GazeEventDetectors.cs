using System;
using System.Collections.Generic;

namespace VrCommand.Gaze
{

    public class BlinkEvent
    {
        public double StartMs, EndMs;
        public double DurationMs => EndMs - StartMs;
        public double MinOpenness;
        public bool Long;
        public override string ToString() => $"{(Long ? "göz kapalı" : "kırpma")} {DurationMs:F0} ms, en düşük {MinOpenness:F2}";
    }

    public class BlinkSegmenter
    {
        public double ClosedThreshold = 0.35, OpenThreshold = 0.5;
        public double MinBlinkMs = 30;
        public double MaxBlinkMs = 500;
        public double MaxGapMs = 250;

        public bool Closed { get; private set; }
        public int Count { get; private set; }
        public double SumDurationMs { get; private set; }
        public event Action<BlinkEvent> BlinkEnded;

        double closedSince, lastT = double.NaN, minOpen;

        public void Push(double tMs, double openL, double openR, bool valid)
        {
            if (!valid) return;
            if (!double.IsNaN(lastT) && tMs - lastT > MaxGapMs && Closed) Closed = false;
            lastT = tMs;
            if (!Closed)
            {
                if (openL < ClosedThreshold && openR < ClosedThreshold) { Closed = true; closedSince = tMs; minOpen = Math.Min(openL, openR); }
                return;
            }
            minOpen = Math.Min(minOpen, Math.Min(openL, openR));
            if (openL > OpenThreshold && openR > OpenThreshold)
            {
                Closed = false;
                double dur = tMs - closedSince;
                if (dur < MinBlinkMs) return;
                var e = new BlinkEvent { StartMs = closedSince, EndMs = tMs, MinOpenness = minOpen, Long = dur > MaxBlinkMs };
                if (!e.Long) { Count++; SumDurationMs += dur; }
                BlinkEnded?.Invoke(e);
            }
        }
    }

    public class PursuitEvent
    {
        public double StartMs, EndMs;
        public double DurationMs => EndMs - StartMs;
        public double AmplitudeDeg;
        public double PathDeg;
        public double MeanVelocityDegS => DurationMs > 0 ? AmplitudeDeg / (DurationMs / 1000.0) : 0;
        public GazeVec StartDir, EndDir;
        public override string ToString() => $"takip {AmplitudeDeg:F1}° {DurationMs:F0} ms, ort {MeanVelocityDegS:F1} °/s";
    }

    public class PursuitDetector
    {
        public double WindowMs = 100;
        public double MinVelocityDegS = 4;
        public double MaxVelocityDegS = 30;
        public double MinDurationMs = 150;
        public double MaxGapMs = 75;
        public double TrimDeg = 0.3;

        public bool InPursuit => cur != null && curAnnounced;
        public double NetVelocityDegS { get; private set; }
        public int Count { get; private set; }
        public event Action<PursuitEvent> PursuitEnded;

        readonly List<(double t, GazeVec d)> win = new List<(double, GazeVec)>();
        PursuitEvent cur;
        bool curAnnounced;
        GazeVec lastDir;

        public void Reset() { EndCurrent(); win.Clear(); NetVelocityDegS = 0; }

        public void Push(double tMs, GazeVec dir, bool valid, bool inSaccade)
        {
            if (!valid || inSaccade || (win.Count > 0 && tMs - win[win.Count - 1].t > MaxGapMs)) { Reset(); if (!valid || inSaccade) return; }
            dir = dir.Normalized;
            win.Add((tMs, dir));
            while (win.Count > 2 && tMs - win[1].t >= WindowMs) win.RemoveAt(0);
            double span = tMs - win[0].t;
            if (span < WindowMs * 0.8) return;
            double v = GazeVec.AngleDeg(win[0].d, dir) / (span / 1000.0);
            NetVelocityDegS = v;
            bool candidate = v >= MinVelocityDegS && v < MaxVelocityDegS;
            if (candidate)
            {
                if (cur == null)
                {
                    int s0 = 0;
                    for (int i = 1; i < win.Count; i++) { if (GazeVec.AngleDeg(win[0].d, win[i].d) > TrimDeg) break; s0 = i; }
                    cur = new PursuitEvent { StartMs = win[s0].t, StartDir = win[s0].d };
                    curAnnounced = false;
                    lastDir = win[s0].d;
                    for (int i = s0 + 1; i < win.Count; i++) { cur.PathDeg += GazeVec.AngleDeg(lastDir, win[i].d); lastDir = win[i].d; }
                }
                else { cur.PathDeg += GazeVec.AngleDeg(lastDir, dir); lastDir = dir; }
                cur.EndMs = tMs; cur.EndDir = dir;
                if (cur.DurationMs >= MinDurationMs) curAnnounced = true;
            }
            else
            {
                if (cur != null)
                {
                    for (int i = win.Count - 1; i >= 0; i--)
                    {
                        if (win[i].t > cur.EndMs) continue;
                        if (GazeVec.AngleDeg(win[i].d, cur.EndDir) > TrimDeg || win[i].t <= cur.StartMs) break;
                        if (win[i].t < cur.EndMs) { cur.EndMs = win[i].t; }
                    }
                    cur.EndDir = DirAt(cur.EndMs, cur.EndDir);
                }
                EndCurrent();
            }
        }

        GazeVec DirAt(double t, GazeVec fallback) { foreach (var w in win) if (w.t == t) return w.d; return fallback; }

        void EndCurrent()
        {
            var c = cur;
            cur = null;
            if (c == null || !curAnnounced) return;
            curAnnounced = false;
            c.AmplitudeDeg = GazeVec.AngleDeg(c.StartDir, c.EndDir);
            Count++;
            PursuitEnded?.Invoke(c);
        }
    }
}
