using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using ViveSR.anipal.Eye;
using VrCommand.Gaze;

[DefaultExecutionOrder(110)]
public class GazeSessionRecorder : MonoBehaviour
{
    [Header("Ayarlar (vr_command.json → gazeRecording ezer)")]
    public KeyCode toggleKey = KeyCode.F9;
    public KeyCode markerKey = KeyCode.F10;
    public string folder = "";
    public bool hudIndicator = true;
    public float raycastDistance = 20f;

    [Header("Durum (salt okunur)")]
    [SerializeField] bool recording;
    [SerializeField] string sessionDir = "-";
    [SerializeField] int samplesWritten;
    [SerializeField] int eventsWritten;
    [SerializeField] string currentTarget = "-";
    [SerializeField] string source = "-";

    public static GazeSessionRecorder Instance { get; private set; }
    public bool Recording => recording;
    public string SessionDir => sessionDir;

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    readonly ConcurrentQueue<EyeData_v2> queue = new ConcurrentQueue<EyeData_v2>();
    volatile bool capture;
    volatile int queueDropped;

    SaccadeDetector det;
    PursuitDetector pursuit;
    BlinkSegmenter blinks;
    GazeRecordingConfig cfg;

    StreamWriter samplesW, eventsW;
    DateTime startedLocal;
    float startedUnity, nextFlush;
    int lastSeq = int.MinValue;
    double t0 = double.NaN, lastT = double.NaN;

    struct FrameCtx
    {
        public float unityTime; public int unityFrame;
        public Vector3 headPos; public Quaternion headRot;
        public bool rayValid, rayHeld; public Vector3 rayO, rayD;
        public string target; public bool hasHit; public Vector3 hit; public float hitDist;
        public bool onFeed; public Vector2 feedUV; public string view;
    }
    FrameCtx ctx;

    readonly List<(double t, string target)> recentTargets = new List<(double, string)>();
    string dwellTarget; double dwellStart, dwellLast;

    int nSamples, nValid, nDroppedFrames, nPupilL, nPupilR, nEyesClosed, nMarkers;
    double sumPupilL, sumPupilR, sumFixMs, sumPursuitMs, sumPursuitVel;
    class TargetAcc { public double dwellMs, fixationMs; public int visits, fixations; }
    readonly Dictionary<string, TargetAcc> targets = new Dictionary<string, TargetAcc>();

    TextMesh hudText;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindObjectOfType<GazeSessionRecorder>() != null) return;
        if (!AppConfig.Data.gazeRecording.enabled) return;
        new GameObject("GazeSessionRecorder").AddComponent<GazeSessionRecorder>();
    }

    void Awake()
    {
        Instance = this;
        cfg = AppConfig.Data.gazeRecording;
        if (!string.IsNullOrEmpty(cfg.toggleKey))
        {
            if (Enum.TryParse(cfg.toggleKey, true, out KeyCode k)) toggleKey = k;
            else Debug.LogWarning($"[GözKaydı] toggleKey '{cfg.toggleKey}' tanınmadı, {toggleKey} kullanılıyor");
        }
        if (!string.IsNullOrEmpty(cfg.folder)) folder = cfg.folder;
        hudIndicator = cfg.hudIndicator;
        if (cfg.raycastDistance > 0) raycastDistance = cfg.raycastDistance;
    }

    void OnEnable()
    {
        FaceTracking.RawSample += OnRawSample;
        BlinkDetector.DeliberateBlink += OnDeliberate;
        BlinkDetector.DoubleBlink += OnDouble;
        BlinkDetector.LongBlink += OnLong;
    }

    void OnDisable()
    {
        FaceTracking.RawSample -= OnRawSample;
        BlinkDetector.DeliberateBlink -= OnDeliberate;
        BlinkDetector.DoubleBlink -= OnDouble;
        BlinkDetector.LongBlink -= OnLong;
        StopRecording();
    }

    void OnApplicationQuit() { StopRecording(); }
    void OnDestroy() { if (Instance == this) Instance = null; }

    void Start() { Debug.Log($"[GözKaydı] hazır: {toggleKey} = kaydı başlat/durdur, {markerKey} = işaret koy"); }

    void OnRawSample(EyeData_v2 d)
    {
        if (!capture) return;
        if (queue.Count > 4000) { queueDropped++; return; }
        queue.Enqueue(d);
    }

    void OnDeliberate() { if (recording) CommandEvent("deliberate_blink"); }
    void OnDouble() { if (recording) CommandEvent("double_blink"); }
    void OnLong() { if (recording) CommandEvent("long_blink"); }

    void Update()
    {
        if (Input.GetKeyDown(toggleKey)) { if (recording) StopRecording(); else StartRecording(); }
        if (recording && Input.GetKeyDown(markerKey))
        {
            nMarkers++;
            CommandEvent("marker", "#" + nMarkers);
            Debug.Log($"[GözKaydı] işaret #{nMarkers}");
        }
    }

    void LateUpdate()
    {
        if (!recording) return;
        ComputeFrameCtx();

        if (!FaceTracking.eye_callback_registered)
        {
            source = "GetEyeData_v2";
            if (SRanipal_Eye_Framework.Status == SRanipal_Eye_Framework.FrameworkStatus.WORKING)
            {
                var d = new EyeData_v2();
                if (SRanipal_Eye_API.GetEyeData_v2(ref d) == ViveSR.Error.WORK) queue.Enqueue(d);
            }
        }
        else source = "callback";

        while (queue.TryDequeue(out var s)) ProcessSample(s);

        float now = Time.unscaledTime;
        if (now >= nextFlush)
        {
            nextFlush = now + 1f;
            samplesW?.Flush();
            eventsW?.Flush();
        }
        if (hudText != null)
        {
            int sec = (int)(now - startedUnity);
            hudText.text = $"● KAYIT {sec / 60:00}:{sec % 60:00}";
        }
    }

    public void StartRecording()
    {
        if (recording) return;
        try
        {
            string root = !string.IsNullOrEmpty(folder) ? folder
                : Application.isEditor ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "recordings", "gaze"))
                : Path.Combine(Application.persistentDataPath, "gaze_sessions");
            if (!Path.IsPathRooted(root)) root = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", root));
            startedLocal = DateTime.Now;
            string dir = Path.Combine(root, startedLocal.ToString("yyyyMMdd_HHmmss", Inv));
            Directory.CreateDirectory(dir);
            var enc = new UTF8Encoding(false);
            samplesW = new StreamWriter(Path.Combine(dir, "samples.csv"), false, enc, 1 << 16);
            eventsW = new StreamWriter(Path.Combine(dir, "events.csv"), false, enc, 1 << 14);
            samplesW.WriteLine(SampleHeader);
            eventsW.WriteLine(EventHeader);
            sessionDir = dir;
        }
        catch (Exception e)
        {
            Debug.LogError("[GözKaydı] kayıt klasörü açılamadı: " + e.Message);
            CloseWriters();
            return;
        }

        var sc = AppConfig.Data.saccade;
        det = new SaccadeDetector { VelocityThresholdDegS = sc.velocityThreshold, MinFixationMs = sc.minFixationMs, MinAmplitudeDeg = sc.minAmplitudeDeg };
        pursuit = new PursuitDetector { MinVelocityDegS = cfg.pursuitMinVelocity, MaxVelocityDegS = sc.velocityThreshold, MinDurationMs = cfg.pursuitMinMs };
        blinks = new BlinkSegmenter { MaxBlinkMs = cfg.maxBlinkMs };
        var bd = FindObjectOfType<BlinkDetector>();
        if (bd != null) { blinks.ClosedThreshold = bd.closedThreshold; blinks.OpenThreshold = bd.openThreshold; }
        det.SaccadeEnded += OnSaccade;
        det.FixationEnded += OnFixation;
        pursuit.PursuitEnded += OnPursuit;
        blinks.BlinkEnded += OnBlink;

        nSamples = nValid = nDroppedFrames = nPupilL = nPupilR = nEyesClosed = nMarkers = 0;
        sumPupilL = sumPupilR = sumFixMs = sumPursuitMs = sumPursuitVel = 0;
        samplesWritten = eventsWritten = 0;
        queueDropped = 0;
        targets.Clear();
        recentTargets.Clear();
        dwellTarget = null;
        lastSeq = int.MinValue;
        t0 = lastT = double.NaN;
        while (queue.TryDequeue(out _)) { }

        startedUnity = Time.unscaledTime;
        nextFlush = startedUnity + 1f;
        recording = true;
        capture = true;

        if (hudIndicator)
        {
            var hud = HeadHud.Ensure();
            hudText = hud.CreateText("GazeRecIndicator", -22f, 17f, TextAnchor.MiddleLeft, 1.0f);
            hudText.color = new Color(1f, 0.2f, 0.2f, 1f);
            hudText.text = "● KAYIT 00:00";
        }
        Debug.Log("[GözKaydı] başladı → " + sessionDir);
    }

    public void StopRecording()
    {
        if (!recording) return;
        capture = false;
        while (queue.TryDequeue(out var s)) ProcessSample(s);
        if (!double.IsNaN(lastT))
        {
            det.Push(lastT + 1, default, false);
            pursuit.Reset();
            CloseDwell();
        }
        recording = false;
        try { WriteSummary(); } catch (Exception e) { Debug.LogError("[GözKaydı] session.json yazılamadı: " + e.Message); }
        CloseWriters();
        if (hudText != null) { Destroy(hudText.gameObject); hudText = null; }
        Debug.Log($"[GözKaydı] bitti: {samplesWritten} örnek, {eventsWritten} olay, {det.Stats} → {sessionDir}");
    }

    void CloseWriters()
    {
        try { samplesW?.Dispose(); } catch { }
        try { eventsW?.Dispose(); } catch { }
        samplesW = eventsW = null;
    }

    void ComputeFrameCtx()
    {
        ctx.unityTime = Time.unscaledTime;
        ctx.unityFrame = Time.frameCount;
        ctx.headPos = FaceTracking.head_position;
        ctx.headRot = FaceTracking.head_rotation;
        var feed = GazeOnCameraFeed.Instance;
        ctx.rayValid = feed != null && feed.GazeRayValid;
        ctx.rayHeld = ctx.rayValid && feed.GazeHeld;
        ctx.rayO = ctx.rayValid ? feed.GazeOrigin : Vector3.zero;
        ctx.rayD = ctx.rayValid ? feed.GazeDirection : Vector3.zero;
        ctx.onFeed = ctx.rayValid && feed.HasGaze;
        ctx.feedUV = ctx.onFeed ? feed.GazeTexUV : Vector2.zero;
        ctx.view = feed != null ? feed.CurrentViewName : "";
        ctx.hasHit = false;
        ctx.target = "-";
        if (!ctx.rayValid) return;

        GazeButton button = null;
        if (Physics.Raycast(new Ray(ctx.rayO, ctx.rayD), out RaycastHit h, raycastDistance))
        {
            ctx.hasHit = true;
            ctx.hit = h.point;
            ctx.hitDist = h.distance;
            button = h.collider.GetComponentInParent<GazeButton>();
            if (button != null && button.gameObject.activeInHierarchy) ctx.target = "hud:" + button.Label.Replace('\n', ' ');
            else if (!ctx.onFeed) ctx.target = "obj:" + h.collider.gameObject.name;
        }
        if (ctx.target == "-" && ctx.onFeed) ctx.target = "feed:" + ctx.view;
        currentTarget = ctx.target;
    }

    const string SampleHeader =
        "t_ms,t_rel_ms,frame_seq,unity_time,unity_frame,no_user," +
        "mask_L,mask_R,mask_C,gaze_valid," +
        "openness_L,openness_R,pupil_mm_L,pupil_mm_R,pupil_pos_L_x,pupil_pos_L_y,pupil_pos_R_x,pupil_pos_R_y," +
        "origin_L_x,origin_L_y,origin_L_z,origin_R_x,origin_R_y,origin_R_z,origin_C_x,origin_C_y,origin_C_z," +
        "dir_L_x,dir_L_y,dir_L_z,dir_R_x,dir_R_y,dir_R_z,dir_C_x,dir_C_y,dir_C_z," +
        "convergence_mm,convergence_valid," +
        "head_pos_x,head_pos_y,head_pos_z,head_rot_x,head_rot_y,head_rot_z,head_rot_w," +
        "ray_valid,ray_held,ray_origin_x,ray_origin_y,ray_origin_z,ray_dir_x,ray_dir_y,ray_dir_z," +
        "target,hit_x,hit_y,hit_z,hit_dist,feed_u,feed_v,view," +
        "ivt_state,velocity_deg_s,pursuit,eyes_closed";

    readonly StringBuilder sb = new StringBuilder(1024);

    void ProcessSample(EyeData_v2 d)
    {
        if (d.frame_sequence == lastSeq) return;
        if (lastSeq != int.MinValue && d.frame_sequence > lastSeq + 1) nDroppedFrames += d.frame_sequence - lastSeq - 1;
        lastSeq = d.frame_sequence;
        double t = d.timestamp;
        if (double.IsNaN(t0)) t0 = t;
        lastT = t;

        var v = d.verbose_data;
        var l = v.left; var r = v.right; var c = v.combined.eye_data;
        bool dirC = c.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_GAZE_DIRECTION_VALIDITY);
        bool openL = l.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_EYE_OPENNESS_VALIDITY);
        bool openR = r.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_EYE_OPENNESS_VALIDITY);
        bool valid = dirC && c.gaze_direction_normalized.sqrMagnitude > 0.5f && !(l.eye_openness < 0.5f && r.eye_openness < 0.5f) && !d.no_user;
        Vector3 cd = c.gaze_direction_normalized;

        det.Push(t, new GazeVec(cd.x, cd.y, cd.z), valid);
        pursuit.Push(t, new GazeVec(cd.x, cd.y, cd.z), valid, det.State == GazeState.Saccade);
        blinks.Push(t, l.eye_openness, r.eye_openness, openL && openR && !d.no_user);

        nSamples++;
        if (valid) nValid++;
        if (l.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_PUPIL_DIAMETER_VALIDITY) && l.pupil_diameter_mm > 0) { nPupilL++; sumPupilL += l.pupil_diameter_mm; }
        if (r.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_PUPIL_DIAMETER_VALIDITY) && r.pupil_diameter_mm > 0) { nPupilR++; sumPupilR += r.pupil_diameter_mm; }

        TrackTarget(t, ctx.target);

        var s = sb; s.Clear();
        s.Append(d.timestamp).Append(',').Append(F(t - t0)).Append(',').Append(d.frame_sequence).Append(',')
         .Append(F(ctx.unityTime)).Append(',').Append(ctx.unityFrame).Append(',').Append(d.no_user ? 1 : 0).Append(',');
        s.Append(l.eye_data_validata_bit_mask).Append(',').Append(r.eye_data_validata_bit_mask).Append(',').Append(c.eye_data_validata_bit_mask).Append(',').Append(valid ? 1 : 0).Append(',');
        s.Append(F(l.eye_openness)).Append(',').Append(F(r.eye_openness)).Append(',')
         .Append(F(l.pupil_diameter_mm)).Append(',').Append(F(r.pupil_diameter_mm)).Append(',');
        V2(s, l.pupil_position_in_sensor_area); V2(s, r.pupil_position_in_sensor_area);
        V3(s, Flip(l.gaze_origin_mm)); V3(s, Flip(r.gaze_origin_mm)); V3(s, Flip(c.gaze_origin_mm));
        V3(s, Flip(l.gaze_direction_normalized)); V3(s, Flip(r.gaze_direction_normalized)); V3(s, Flip(cd));
        s.Append(F(v.combined.convergence_distance_mm)).Append(',').Append(v.combined.convergence_distance_validity ? 1 : 0).Append(',');
        V3(s, ctx.headPos);
        s.Append(F(ctx.headRot.x)).Append(',').Append(F(ctx.headRot.y)).Append(',').Append(F(ctx.headRot.z)).Append(',').Append(F(ctx.headRot.w)).Append(',');
        s.Append(ctx.rayValid ? 1 : 0).Append(',').Append(ctx.rayHeld ? 1 : 0).Append(',');
        V3(s, ctx.rayO); V3(s, ctx.rayD);
        s.Append(Q(ctx.target)).Append(',');
        if (ctx.hasHit) { V3(s, ctx.hit); s.Append(F(ctx.hitDist)).Append(','); } else s.Append(",,,,");
        if (ctx.onFeed) s.Append(F(ctx.feedUV.x)).Append(',').Append(F(ctx.feedUV.y)).Append(','); else s.Append(",,");
        s.Append(Q(ctx.view)).Append(',');
        s.Append(det.State).Append(',').Append(F((float)det.VelocityDegS)).Append(',').Append(pursuit.InPursuit ? 1 : 0).Append(',').Append(blinks.Closed ? 1 : 0);
        samplesW.WriteLine(s.ToString());
        samplesWritten++;
    }

    void TrackTarget(double t, string target)
    {
        recentTargets.Add((t, target));
        int drop = 0;
        while (drop < recentTargets.Count && t - recentTargets[drop].t > 10000) drop++;
        if (drop > 0) recentTargets.RemoveRange(0, drop);

        if (target != dwellTarget)
        {
            CloseDwell();
            if (target != "-") { dwellTarget = target; dwellStart = t; }
        }
        if (dwellTarget != null) dwellLast = t;
    }

    void CloseDwell()
    {
        if (dwellTarget == null) return;
        double dur = dwellLast - dwellStart;
        var a = Acc(dwellTarget);
        a.visits++; a.dwellMs += dur;
        WriteEvent("dwell", dwellStart, dwellLast, target: dwellTarget);
        dwellTarget = null;
    }

    TargetAcc Acc(string name)
    {
        if (!targets.TryGetValue(name, out var a)) targets[name] = a = new TargetAcc();
        return a;
    }

    readonly Dictionary<string, int> votes = new Dictionary<string, int>();
    string TargetIn(double start, double end)
    {
        votes.Clear();
        foreach (var (t, tg) in recentTargets) if (t >= start && t <= end) votes[tg] = votes.TryGetValue(tg, out int n) ? n + 1 : 1;
        string best = "-"; int bn = 0;
        foreach (var kv in votes) if (kv.Value > bn) { best = kv.Key; bn = kv.Value; }
        return best;
    }

    string TargetAt(double t)
    {
        for (int i = recentTargets.Count - 1; i >= 0; i--) if (recentTargets[i].t <= t) return recentTargets[i].target;
        return "-";
    }

    const string EventHeader =
        "type,start_ms,end_ms,start_rel_ms,duration_ms,amplitude_deg,peak_velocity_deg_s,mean_velocity_deg_s,dispersion_deg," +
        "dir_x,dir_y,dir_z,target,target_end,detail";

    void OnSaccade(SaccadeEvent e)
    {
        WriteEvent("saccade", e.StartMs, e.EndMs, e.AmplitudeDeg, e.PeakVelocityDegS, e.MeanVelocityDegS, dir: Flip(e.EndDir),
              target: TargetAt(e.StartMs), targetEnd: TargetAt(e.EndMs));
    }

    void OnFixation(FixationEvent e)
    {
        string tg = TargetIn(e.StartMs, e.EndMs);
        sumFixMs += e.DurationMs;
        if (tg != "-") { var a = Acc(tg); a.fixations++; a.fixationMs += e.DurationMs; }
        WriteEvent("fixation", e.StartMs, e.EndMs, dispersion: e.DispersionDeg, dir: Flip(e.MeanDir), target: tg);
    }

    void OnPursuit(PursuitEvent e)
    {
        sumPursuitMs += e.DurationMs; sumPursuitVel += e.MeanVelocityDegS;
        WriteEvent("pursuit", e.StartMs, e.EndMs, e.AmplitudeDeg, mean: e.MeanVelocityDegS, dir: Flip(e.EndDir),
              target: TargetAt(e.StartMs), targetEnd: TargetAt(e.EndMs),
              detail: "doğrusallık " + F(e.PathDeg > 0 ? e.AmplitudeDeg / e.PathDeg : 0));
    }

    void OnBlink(BlinkEvent e)
    {
        if (e.Long) nEyesClosed++;
        WriteEvent(e.Long ? "eyes_closed" : "blink", e.StartMs, e.EndMs, target: TargetAt(e.StartMs), detail: "min_openness " + F(e.MinOpenness));
    }

    void CommandEvent(string type, string detail = "")
    {
        double t = double.IsNaN(lastT) ? 0 : lastT;
        WriteEvent(type, t, t, target: TargetAt(t), detail: detail);
    }

    void WriteEvent(string type, double start, double end, double amp = double.NaN, double peak = double.NaN, double mean = double.NaN,
               double dispersion = double.NaN, GazeVec? dir = null, string target = "-", string targetEnd = "", string detail = "")
    {
        if (eventsW == null) return;
        var s = new StringBuilder(256);
        s.Append(type).Append(',').Append(F(start)).Append(',').Append(F(end)).Append(',')
         .Append(double.IsNaN(t0) ? "" : F(start - t0)).Append(',').Append(F(end - start)).Append(',')
         .Append(N(amp)).Append(',').Append(N(peak)).Append(',').Append(N(mean)).Append(',').Append(N(dispersion)).Append(',');
        if (dir.HasValue) s.Append(F(dir.Value.X)).Append(',').Append(F(dir.Value.Y)).Append(',').Append(F(dir.Value.Z)).Append(',');
        else s.Append(",,,");
        s.Append(Q(target)).Append(',').Append(Q(targetEnd)).Append(',').Append(Q(detail));
        eventsW.WriteLine(s.ToString());
        eventsWritten++;
    }

    [Serializable] class TargetStat { public string target; public float dwell_ms; public int visits; public int fixations; public float fixation_ms; public float fixation_share; }

    [Serializable]
    class Summary
    {
        public int format_version = 1;
        public string started_local, ended_local, unity_version, device = "HTC Vive Pro Eye (SRanipal)", source;
        public float duration_s, tracker_duration_s, sample_rate_hz, valid_fraction;
        public int samples, dropped_tracker_frames, queue_dropped, markers;
        public int saccades, saccades_discarded; public float saccade_rate_per_min, saccade_mean_amplitude_deg, saccade_mean_duration_ms, saccade_mean_peak_velocity_deg_s, saccade_max_peak_velocity_deg_s;
        public int fixations; public float fixation_mean_ms, fixation_total_ms;
        public int blinks, eyes_closed; public float blink_rate_per_min, blink_mean_ms;
        public int pursuits; public float pursuit_total_ms, pursuit_mean_velocity_deg_s;
        public float pupil_mean_mm_L, pupil_mean_mm_R;
        public float ivt_velocity_threshold_deg_s, min_fixation_ms, min_saccade_amplitude_deg, pursuit_min_velocity_deg_s, pursuit_min_ms, blink_closed_threshold, blink_open_threshold, max_blink_ms;
        public string coordinates = "dir_*/origin_*: Unity kafa koordinatı (sol elli; x sağ, y yukarı, z ileri), SRanipal x'i ters çevrildi. origin mm. ray_*/hit_*/head_*: Unity dünya koordinatı (m). t_ms: izleyici saati (ms).";
        public TargetStat[] targets;
    }

    void WriteSummary()
    {
        var st = det.Stats;
        double trackerS = double.IsNaN(t0) ? 0 : (lastT - t0) / 1000.0;
        float durS = Time.unscaledTime - startedUnity;
        var list = new List<TargetStat>();
        foreach (var kv in targets)
            list.Add(new TargetStat
            {
                target = kv.Key, dwell_ms = (float)kv.Value.dwellMs, visits = kv.Value.visits, fixations = kv.Value.fixations,
                fixation_ms = (float)kv.Value.fixationMs, fixation_share = sumFixMs > 0 ? (float)(kv.Value.fixationMs / sumFixMs) : 0f
            });
        list.Sort((a, b) => b.dwell_ms.CompareTo(a.dwell_ms));
        var sc = AppConfig.Data.saccade;
        var sum = new Summary
        {
            started_local = startedLocal.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", Inv),
            ended_local = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", Inv),
            unity_version = Application.unityVersion,
            source = source,
            duration_s = durS,
            tracker_duration_s = (float)trackerS,
            sample_rate_hz = trackerS > 0 ? (float)(nSamples / trackerS) : 0f,
            valid_fraction = nSamples > 0 ? (float)nValid / nSamples : 0f,
            samples = nSamples,
            dropped_tracker_frames = nDroppedFrames,
            queue_dropped = queueDropped,
            markers = nMarkers,
            saccades = st.SaccadeCount,
            saccades_discarded = st.Discarded,
            saccade_rate_per_min = trackerS > 0 ? (float)(st.SaccadeCount / (trackerS / 60)) : 0f,
            saccade_mean_amplitude_deg = (float)st.MeanAmplitudeDeg,
            saccade_mean_duration_ms = (float)st.MeanDurationMs,
            saccade_mean_peak_velocity_deg_s = (float)st.MeanPeakVelocityDegS,
            saccade_max_peak_velocity_deg_s = (float)st.PeakVelocityDegS,
            fixations = st.FixationCount,
            fixation_mean_ms = (float)st.MeanFixationMs,
            fixation_total_ms = (float)sumFixMs,
            blinks = blinks.Count,
            eyes_closed = nEyesClosed,
            blink_rate_per_min = trackerS > 0 ? (float)(blinks.Count / (trackerS / 60)) : 0f,
            blink_mean_ms = blinks.Count > 0 ? (float)(blinks.SumDurationMs / blinks.Count) : 0f,
            pursuits = pursuit.Count,
            pursuit_total_ms = (float)sumPursuitMs,
            pursuit_mean_velocity_deg_s = pursuit.Count > 0 ? (float)(sumPursuitVel / pursuit.Count) : 0f,
            pupil_mean_mm_L = nPupilL > 0 ? (float)(sumPupilL / nPupilL) : 0f,
            pupil_mean_mm_R = nPupilR > 0 ? (float)(sumPupilR / nPupilR) : 0f,
            ivt_velocity_threshold_deg_s = sc.velocityThreshold,
            min_fixation_ms = sc.minFixationMs,
            min_saccade_amplitude_deg = sc.minAmplitudeDeg,
            pursuit_min_velocity_deg_s = (float)pursuit.MinVelocityDegS,
            pursuit_min_ms = (float)pursuit.MinDurationMs,
            blink_closed_threshold = (float)blinks.ClosedThreshold,
            blink_open_threshold = (float)blinks.OpenThreshold,
            max_blink_ms = (float)blinks.MaxBlinkMs,
            targets = list.ToArray(),
        };
        File.WriteAllText(Path.Combine(sessionDir, "session.json"), JsonUtility.ToJson(sum, true), new UTF8Encoding(false));
    }

    static Vector3 Flip(Vector3 v) => new Vector3(-v.x, v.y, v.z);
    static GazeVec Flip(GazeVec v) => new GazeVec(-v.X, v.Y, v.Z);
    static string F(double x) => x.ToString("0.######", Inv);
    static string F(float x) => x.ToString("0.######", Inv);
    static string N(double x) => double.IsNaN(x) ? "" : F(x);
    static void V2(StringBuilder s, Vector2 v) => s.Append(F(v.x)).Append(',').Append(F(v.y)).Append(',');
    static void V3(StringBuilder s, Vector3 v) => s.Append(F(v.x)).Append(',').Append(F(v.y)).Append(',').Append(F(v.z)).Append(',');
    static readonly char[] CsvSpecial = { ',', '"', '\n', '\r' };
    static string Q(string x)
    {
        if (string.IsNullOrEmpty(x)) return "";
        return x.IndexOfAny(CsvSpecial) >= 0 ? "\"" + x.Replace("\"", "\"\"") + "\"" : x;
    }
}
