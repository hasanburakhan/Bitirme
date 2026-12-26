using UnityEngine;
using ViveSR.anipal.Eye;
using VrCommand.Gaze;

[DefaultExecutionOrder(95)]
public class SaccadeMonitor : MonoBehaviour
{
    [Header("Ayarlar (vr_command.json → saccade ezer)")]
    public float velocityThreshold = 30f;
    public float minFixationMs = 100f;
    public float minAmplitudeDeg = 1f;
    public bool logEach = false;
    public float summarySec = 10f;
    public KeyCode logKey = KeyCode.K;

    [Header("Durum (salt okunur)")]
    [SerializeField] string state = "-";
    [SerializeField] float velocityDegS;
    [SerializeField] int saccades;
    [SerializeField] int fixations;
    [SerializeField] float ratePerMin;
    [SerializeField] float meanAmplitudeDeg;
    [SerializeField] float meanDurationMs;
    [SerializeField] float meanPeakVelocity;
    [SerializeField] float maxPeakVelocity;
    [SerializeField] string lastSaccade = "-";
    [SerializeField] float sampleRateHz;
    [SerializeField] string source = "-";

    public static SaccadeMonitor Instance { get; private set; }
    public SaccadeDetector Detector { get; } = new SaccadeDetector();

    EyeData_v2 data;
    int lastFrameSeq = int.MinValue;
    int samples;
    float rateWindowStart, nextSummary;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindObjectOfType<SaccadeMonitor>() != null || FindObjectOfType<FaceTracking>() == null) return;
        var c = AppConfig.Data.saccade;
        if (!c.enabled) return;
        var m = new GameObject("SaccadeMonitor").AddComponent<SaccadeMonitor>();
        m.velocityThreshold = c.velocityThreshold;
        m.minFixationMs = c.minFixationMs;
        m.minAmplitudeDeg = c.minAmplitudeDeg;
        m.logEach = c.logEach;
        m.summarySec = c.summarySec;
    }

    void Awake() { Instance = this; }

    void Start()
    {
        Detector.SaccadeEnded += s =>
        {
            lastSaccade = s.ToString();
            if (logEach) Debug.Log("[Sakkad] " + s);
        };
        rateWindowStart = Time.unscaledTime;
        nextSummary = Time.unscaledTime + summarySec;
        Debug.Log($"[Sakkad] ölçüm açık: I-VT {velocityThreshold:F0} °/s, fiksasyon ≥ {minFixationMs:F0} ms (K = her sakkadı yaz)");
    }

    void Update()
    {
        Detector.VelocityThresholdDegS = velocityThreshold;
        Detector.MinFixationMs = minFixationMs;
        Detector.MinAmplitudeDeg = minAmplitudeDeg;
        if (Input.GetKeyDown(logKey)) { logEach = !logEach; Debug.Log("[Sakkad] her sakkadı yaz: " + (logEach ? "açık" : "kapalı")); }

        if (SRanipal_Eye_Framework.Status != SRanipal_Eye_Framework.FrameworkStatus.WORKING) { source = "SRanipal çalışmıyor"; return; }

        if (FaceTracking.eye_callback_registered) { data = FaceTracking.eyeData; source = "callback"; }
        else
        {
            if (SRanipal_Eye_API.GetEyeData_v2(ref data) != ViveSR.Error.WORK) { source = "GetEyeData_v2 hata"; return; }
            source = "GetEyeData_v2";
        }
        if (data.frame_sequence == lastFrameSeq) return;
        lastFrameSeq = data.frame_sequence;

        var eye = data.verbose_data.combined.eye_data;
        bool valid = eye.GetValidity(SingleEyeDataValidity.SINGLE_EYE_DATA_GAZE_DIRECTION_VALIDITY);
        var l = data.verbose_data.left; var r = data.verbose_data.right;
        if (l.eye_openness < 0.5f && r.eye_openness < 0.5f) valid = false;
        Vector3 d = eye.gaze_direction_normalized;
        Detector.Push(data.timestamp, new GazeVec(d.x, d.y, d.z), valid && d.sqrMagnitude > 0.5f);
        samples++;

        var s = Detector.Stats;
        state = Detector.State.ToString();
        velocityDegS = (float)Detector.VelocityDegS;
        saccades = s.SaccadeCount;
        fixations = s.FixationCount;
        ratePerMin = (float)s.RatePerMin;
        meanAmplitudeDeg = (float)s.MeanAmplitudeDeg;
        meanDurationMs = (float)s.MeanDurationMs;
        meanPeakVelocity = (float)s.MeanPeakVelocityDegS;
        maxPeakVelocity = (float)s.PeakVelocityDegS;

        if (Time.unscaledTime >= nextSummary)
        {
            sampleRateHz = samples / Mathf.Max(0.01f, Time.unscaledTime - rateWindowStart);
            samples = 0;
            rateWindowStart = Time.unscaledTime;
            nextSummary = Time.unscaledTime + Mathf.Max(1f, summarySec);
            Debug.Log($"[Sakkad] {s} · örnek {sampleRateHz:F0} Hz ({source})");
        }
    }

    void OnDestroy() { if (Instance == this) Instance = null; }
}
