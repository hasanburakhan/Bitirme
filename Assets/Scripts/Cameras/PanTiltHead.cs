using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using VrCommand.Iot;

[DefaultExecutionOrder(100)]
public class PanTiltHead : MonoBehaviour
{
    public float sendHz = 30f;
    public KeyCode recenterKey = KeyCode.R;

    [Header("Yumuşatma ve Hız Sınırı (vr_command.json ezer)")]
    [Tooltip("EMA yumuşatma zaman sabiti (saniye; 0 = kapalı)")]
    public float smoothTime = 0.08f;
    [Tooltip("En yüksek açısal hız (derece/sn; 0 = sınırsız)")]
    public float maxDegPerSec = 120f;
    [Tooltip("Bu dereceden küçük değişimde gereksiz UDP gönderme (keepaliveSec ile canlı tutulur)")]
    public float deadbandDeg = 0.25f;
    public float keepaliveSec = 1.0f;

    [Header("VR HUD Kontrolleri")]
    public bool showHudControls = true;
    public float hudYaw = -28f;
    public float hudPitch = -3f;

    [Header("Durum (salt okunur)")]
    [SerializeField] string target = "-";
    [SerializeField] bool paused;
    [SerializeField] float yawDeg;
    [SerializeField] float pitchDeg;
    [SerializeField] float sentYawDeg;
    [SerializeField] float sentPitchDeg;
    [SerializeField] int sent;

    public static PanTiltHead Instance { get; private set; }

    UdpClient udp;
    CameraEntry entry;
    volatile IPEndPoint endPoint;
    float yawRef;
    float lastValidYawRaw;
    float smoothYaw, smoothPitch;
    float outYaw, outPitch;
    float lastSentY = float.NaN, lastSentP = float.NaN, lastSentTime = -10f;
    bool needRecenter;
    bool headWarned;
    float nextSend;
    long seq;

    Transform hudGroup;
    GazeButton recenterBtn, pauseBtn;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindObjectOfType<PanTiltHead>() != null) return;
        foreach (var c in AppConfig.Data.cameras)
            if (!string.IsNullOrEmpty(c.panTiltHost)) { new GameObject("PanTiltHead").AddComponent<PanTiltHead>(); return; }
    }

    void Awake()
    {
        Instance = this;
        udp = new UdpClient();
        seq = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
    }

    void EnsureHudControls()
    {
        if (hudGroup != null || !showHudControls) return;
        var hud = HeadHud.Ensure();
        hudGroup = new GameObject("PanTiltHud").transform;
        hudGroup.SetParent(hud.Root, false);
        recenterBtn = hud.CreateButton("PtRecenterButton", "PT Ortala", hudYaw, hudPitch, 12f, 4.2f);
        recenterBtn.transform.SetParent(hudGroup, true);
        recenterBtn.Selected += Recenter;
        pauseBtn = hud.CreateButton("PtPauseButton", "PT: Açık", hudYaw, hudPitch - 5.4f, 12f, 4.2f);
        pauseBtn.transform.SetParent(hudGroup, true);
        pauseBtn.Selected += TogglePause;
        pauseBtn.Active = !paused;
        hudGroup.gameObject.SetActive(false);
    }

    void UpdateHudVisibility(bool visible)
    {
        if (visible && showHudControls) EnsureHudControls();
        if (hudGroup != null)
        {
            bool show = visible && showHudControls;
            if (hudGroup.gameObject.activeSelf != show) hudGroup.gameObject.SetActive(show);
        }
    }

    public void Recenter()
    {
        if (entry == null) return;
        if (!TryHeadRotation(out Quaternion rot)) { needRecenter = true; return; }
        ExtractYawPitch(rot, out float rawYaw, out float pitch);
        yawRef = rawYaw;
        yawDeg = 0f;
        pitchDeg = pitch;
        float targetPitch = Mathf.Clamp(pitchDeg, -70f, 70f);
        smoothYaw = outYaw = 0f;
        smoothPitch = outPitch = targetPitch;
        lastSentTime = -10f;
        needRecenter = false;
        if (!paused) SendAngles(outYaw, outPitch, true);
        CameraMenu.Instance?.Toast("Pan-tilt ortalandı (R = ortala)", Color.cyan);
    }

    public void TogglePause()
    {
        paused = !paused;
        if (pauseBtn != null)
        {
            pauseBtn.Label = paused ? "PT: Durdu" : "PT: Açık";
            pauseBtn.Active = !paused;
        }
        CameraMenu.Instance?.Toast(paused ? "Pan-tilt kafa takibi durduruldu" : "Pan-tilt kafa takibi açık", paused ? Color.yellow : Color.cyan);
    }

    void ExtractYawPitch(Quaternion rot, out float rawYaw, out float pitch)
    {
        Vector3 f = rot * Vector3.forward;
        pitch = Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
        float horizSq = f.x * f.x + f.z * f.z;
        if (horizSq > 0.0025f)
        {
            rawYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            lastValidYawRaw = rawYaw;
        }
        else rawYaw = lastValidYawRaw;
    }

    void Update()
    {
        var feed = GazeOnCameraFeed.Instance;
        var active = feed != null && feed.ShowingRemote ? CameraMenu.Instance?.ActiveEntry : null;
        if (active != null && string.IsNullOrEmpty(active.panTiltHost)) active = null;

        if (active != entry)
        {
            if (entry != null) SendCenter();
            entry = active;
            endPoint = null;
            lastSentY = lastSentP = float.NaN;
            lastSentTime = -10f;
            if (entry != null)
            {
                Resolve(entry.panTiltHost, entry.panTiltPort);
                needRecenter = true;
            }
            target = entry != null ? entry.panTiltHost + ":" + entry.panTiltPort : "-";
        }
        UpdateHudVisibility(entry != null);
        if (entry == null) return;

        if (!TryHeadRotation(out Quaternion rot))
        {
            if (!headWarned) { Debug.LogWarning("[PanTilt] gözlük yönü okunamıyor (XR Head yok, Camera.main yok)"); headWarned = true; }
            return;
        }
        ExtractYawPitch(rot, out float rawYaw, out float pitch);
        if (needRecenter || Input.GetKeyDown(recenterKey))
        {
            yawRef = rawYaw;
            yawDeg = 0f;
            pitchDeg = pitch;
            smoothYaw = outYaw = 0f;
            smoothPitch = outPitch = Mathf.Clamp(pitchDeg, -70f, 70f);
            lastSentTime = -10f;
            needRecenter = false;
            if (!paused) SendAngles(outYaw, outPitch, true);
            CameraMenu.Instance?.Toast("Pan-tilt: kafa takibi (R = ortala)", Color.cyan);
            return;
        }

        if (paused) return;

        yawDeg = Mathf.DeltaAngle(yawRef, rawYaw);
        pitchDeg = pitch;
        float targetYaw = Mathf.Clamp(yawDeg, -90f, 90f);
        float targetPitch = Mathf.Clamp(pitchDeg, -70f, 70f);

        float dt = Mathf.Min(Mathf.Max(Time.unscaledDeltaTime, 0.001f), 0.25f);
        float st = entry.panTiltSmooth >= 0f ? entry.panTiltSmooth : smoothTime;
        float ms = entry.panTiltMaxSpeed >= 0f ? entry.panTiltMaxSpeed : maxDegPerSec;
        float alpha = st <= 0f ? 1f : 1f - Mathf.Exp(-dt / st);
        smoothYaw += (targetYaw - smoothYaw) * alpha;
        smoothPitch += (targetPitch - smoothPitch) * alpha;
        if (ms > 0f)
        {
            outYaw = Mathf.MoveTowards(outYaw, smoothYaw, ms * dt);
            outPitch = Mathf.MoveTowards(outPitch, smoothPitch, ms * dt);
        }
        else
        {
            outYaw = smoothYaw;
            outPitch = smoothPitch;
        }

        if (Time.unscaledTime < nextSend) return;
        nextSend = Time.unscaledTime + 1f / Mathf.Max(1f, sendHz);
        SendAngles(outYaw, outPitch, false);
    }

    void SendAngles(float yawIn, float pitchIn, bool force)
    {
        float hy = entry.panTiltInvertYaw ? -yawIn : yawIn;
        float hp = entry.panTiltInvertPitch ? -pitchIn : pitchIn;
        float y = hy, p = hp;
        if (entry.panTiltSwap)
        {
            y = Mathf.Clamp(hp, -70f, 70f);
            p = Mathf.Clamp(hy, -70f, 70f);
        }
        float now = Time.unscaledTime;
        bool changed = float.IsNaN(lastSentY) || Mathf.Abs(y - lastSentY) >= deadbandDeg || Mathf.Abs(p - lastSentP) >= deadbandDeg;
        if (!force && !changed && now - lastSentTime < keepaliveSec) return;
        if (endPoint == null) return;
        lastSentY = y;
        lastSentP = p;
        lastSentTime = now;
        sentYawDeg = y;
        sentPitchDeg = p;
        Send("{\"t\":\"pt\",\"seq\":" + (++seq) + ",\"yaw\":" + F(y) + ",\"pitch\":" + F(p) + "}");
    }

    bool TryHeadRotation(out Quaternion rot)
    {
        var dev = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.Head);
        if (dev.isValid && dev.TryGetFeatureValue(UnityEngine.XR.CommonUsages.deviceRotation, out rot)) return true;
        var cam = Camera.main;
        if (cam == null)
            foreach (var c in Camera.allCameras)
                if (c.stereoEnabled) { cam = c; break; }
        rot = cam != null ? cam.transform.rotation : Quaternion.identity;
        return cam != null;
    }

    void SendCenter() => Send("{\"t\":\"pt_center\",\"seq\":" + (++seq) + "}");

    static string F(float v) => v.ToString("F2", CultureInfo.InvariantCulture);

    void Send(string json)
    {
        var ep = endPoint;
        if (ep == null) return;
        string key = AppConfig.Data.iot.sharedKey;
        byte[] b = Encoding.UTF8.GetBytes(IotProtocol.Magic + " " + IotProtocol.Sign(key, json) + "\n" + json);
        try { udp.Send(b, b.Length, ep); sent++; }
        catch (Exception ex) { Debug.LogWarning("[PanTilt] gönderilemedi: " + ex.Message); }
    }

    void Resolve(string host, int port)
    {
        new Thread(() =>
        {
            try
            {
                IPAddress ip = null;
                if (!IPAddress.TryParse(host, out ip))
                    foreach (var a in Dns.GetHostAddresses(host))
                        if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
                if (ip == null) throw new Exception("IPv4 adresi yok");
                endPoint = new IPEndPoint(ip, port);
                Debug.Log($"[PanTilt] {host} → {ip}:{port}");
            }
            catch (Exception ex) { Debug.LogWarning($"[PanTilt] {host} çözülemedi: {ex.Message}"); }
        }) { IsBackground = true }.Start();
    }

    void OnDisable() { if (entry != null) SendCenter(); }

    void OnDestroy()
    {
        if (hudGroup != null) Destroy(hudGroup.gameObject);
        udp?.Close();
        if (Instance == this) Instance = null;
    }
}
