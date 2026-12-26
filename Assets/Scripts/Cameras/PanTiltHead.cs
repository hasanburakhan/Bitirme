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

    [Header("Durum (salt okunur)")]
    [SerializeField] string target = "-";
    [SerializeField] float yawDeg;
    [SerializeField] float pitchDeg;
    [SerializeField] int sent;

    public static PanTiltHead Instance { get; private set; }

    UdpClient udp;
    CameraEntry entry;
    volatile IPEndPoint endPoint;
    float yawRef;
    bool needRecenter;
    bool headWarned;
    float nextSend;
    long seq;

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
            if (entry != null) { Resolve(entry.panTiltHost, entry.panTiltPort); needRecenter = true; }
            target = entry != null ? entry.panTiltHost + ":" + entry.panTiltPort : "-";
        }
        if (entry == null) return;

        if (!TryHeadRotation(out Quaternion rot))
        {
            if (!headWarned) { Debug.LogWarning("[PanTilt] gözlük yönü okunamıyor (XR Head yok, Camera.main yok)"); headWarned = true; }
            return;
        }
        Vector3 e = rot.eulerAngles;
        if (needRecenter || Input.GetKeyDown(recenterKey))
        {
            yawRef = e.y;
            needRecenter = false;
            CameraMenu.Instance?.Toast("Pan-tilt: kafa takibi (R = ortala)", Color.cyan);
        }
        yawDeg = Mathf.DeltaAngle(yawRef, e.y);
        pitchDeg = -Mathf.DeltaAngle(0f, e.x);

        if (Time.unscaledTime < nextSend) return;
        nextSend = Time.unscaledTime + 1f / Mathf.Max(1f, sendHz);
        float hy = entry.panTiltInvertYaw ? -yawDeg : yawDeg;
        float hp = entry.panTiltInvertPitch ? -pitchDeg : pitchDeg;
        float y = hy, p = hp;
        if (entry.panTiltSwap)
        {
            y = Mathf.Clamp(hp, -70f, 70f);
            p = Mathf.Clamp(hy, -70f, 70f);
        }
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
        udp?.Close();
        if (Instance == this) Instance = null;
    }
}
