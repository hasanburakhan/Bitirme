using System.Collections.Generic;
using UnityEngine;
using VrCommand.Iot;

[DefaultExecutionOrder(115)]
public class LedIdentifier : MonoBehaviour
{
    [Header("Aç/kapa")]
    public bool active = true;
    public KeyCode toggleKey = KeyCode.L;
    [Tooltip("HUD'daki LED butonu (yaw/pitch derece)")]
    public float buttonYaw = 26f;
    public float buttonPitch = -13f;

    [Header("Bölge çizimi")]
    public Color roiColor = new Color(1f, 0.55f, 0.1f, 1f);
    public float roiLineWidth = 0.01f;

    [Header("Durum (salt okunur)")]
    [SerializeField] string status = "-";
    [SerializeField] int deviceCount;
    [SerializeField] string lastInfo = "";

    public static LedIdentifier Instance { get; private set; }
    public bool SessionActive => session;

    LedIdentConfig cfg;
    GazeButton button;
    IotHubBehaviour hubB;
    LedIdentDecoder decoder;
    Dictionary<int, string> codes;
    bool session;
    float sessionStart, sessionEnd, cooldownUntil, awaySince = -1f, nextDeviceCheck;
    RectInt roi;
    int roiStep;
    Vector2 roiCenterN;
    RectInt roiBuiltFor;
    Vector2Int roiFrameSize;
    Color32[] roiPixels;
    byte[] gray;
    Vector2 fixAnchor;
    float fixSince = -1f;
    LineRenderer outline;
    Material lineMat;

    void Awake() { Instance = this; }

    void Start()
    {
        cfg = AppConfig.Data.ledIdent ?? new LedIdentConfig();
        active = cfg.enabled;
        hubB = IotHubBehaviour.Instance != null ? IotHubBehaviour.Instance : FindObjectOfType<IotHubBehaviour>();
        var hud = HeadHud.Ensure();
        button = hud.CreateButton("LedIdentButton", "", buttonYaw, buttonPitch, 13f, 4.5f);
        button.Selected += () => SetActive(!active);
        lineMat = new Material(Shader.Find("Sprites/Default"));
        RefreshButton();
        Debug.Log($"[LedIdent] {(active ? "açık" : "kapalı")}: bakış {cfg.fixationSec:F1} sn sabit → görüntünün {cfg.roiFraction:P0}'i kadar bölgede LED deseni aranır");
    }

    public void SetActive(bool on)
    {
        active = on;
        if (!on) EndSession(null, Color.white);
        fixSince = -1f;
        RefreshButton();
        Toast(on ? "LED tanıma açık (LED'e ~1 sn bak)" : "LED tanıma kapalı (QR yine çalışır)", Color.cyan);
    }

    void RefreshButton()
    {
        if (button == null) return;
        button.Label = session ? "LED: aranıyor…" : active ? "LED: AÇIK" : "LED: KAPALI";
        button.Active = active;
    }

    IotHub Hub => hubB != null ? hubB.Hub : null;

    void Update()
    {
        if (Input.GetKeyDown(toggleKey)) SetActive(!active);
        var feed = GazeOnCameraFeed.Instance;
        if (!active || feed == null || Hub == null || feed.FrameWidth == 0) { HideOutline(); return; }

        if (session) { UpdateSession(feed); return; }
        HideOutline();

        bool blocked = !feed.HasGaze || GazeSelector.OwnsGaze || QrGazeSender.GazingAtQr
                       || (IotMenu.Instance != null && IotMenu.Instance.IsOpen) || Time.unscaledTime < cooldownUntil;
        if (blocked) { fixSince = -1f; status = "bekliyor"; return; }
        if (Time.unscaledTime >= nextDeviceCheck)
        {
            nextDeviceCheck = Time.unscaledTime + 0.5f;
            deviceCount = Hub.IdentCapableCount();
        }
        if (deviceCount == 0) { fixSince = -1f; status = "LED tanımayı destekleyen onaylı, çevrimiçi cihaz yok"; return; }

        Vector2 g = ToNorm(feed.GazePixel, feed.DisplayedRegion);
        if (fixSince < 0f || Vector2.Distance(g, fixAnchor) > cfg.fixationRadius)
        {
            fixAnchor = g;
            fixSince = Time.unscaledTime;
            return;
        }
        status = $"sabit bakış {Time.unscaledTime - fixSince:F1} sn";
        if (Time.unscaledTime - fixSince >= cfg.fixationSec) StartSession(feed, fixAnchor);
    }

    void StartSession(GazeOnCameraFeed feed, Vector2 center)
    {
        fixSince = -1f;
        var hub = Hub;
        codes = hub.StartIdent(cfg.unitMs, Mathf.RoundToInt(cfg.timeoutSec * 1000f) + 1000, out string err);
        if (codes.Count == 0)
        {
            Toast(err ?? "LED tanıma başlatılamadı", new Color(1f, 0.5f, 0.2f));
            cooldownUntil = Time.unscaledTime + cfg.cooldownSec;
            return;
        }
        deviceCount = codes.Count;

        roiCenterN = center;
        BuildRoi(feed);
        session = true;
        sessionStart = Time.unscaledTime;
        sessionEnd = sessionStart + cfg.timeoutSec;
        awaySince = -1f;
        RefreshButton();
        Toast($"LED aranıyor… ({codes.Count} cihaz yanıp sönüyor, bakmaya devam et)", new Color(1f, 0.75f, 0.2f));
        Debug.Log($"[LedIdent] oturum: bölge {roi} (kare {roiFrameSize.x}x{roiFrameSize.y}, gösterilen {roiBuiltFor}, {roiStep}x küçültme), " +
                  $"{codes.Count} cihaz: {string.Join(", ", Describe(codes))}");
    }

    static float ShortSide(RectInt r) => Mathf.Max(1, Mathf.Min(r.width, r.height));
    static Vector2 ToNorm(Vector2 px, RectInt shown) => (px - new Vector2(shown.x, shown.y)) / ShortSide(shown);
    static Vector2 FromNorm(Vector2 n, RectInt shown) => new Vector2(shown.x, shown.y) + n * ShortSide(shown);

    void BuildRoi(GazeOnCameraFeed feed)
    {
        RectInt shown = feed.DisplayedRegion;
        int maxS = Mathf.Min(shown.width, shown.height);
        int s = Mathf.Clamp(Mathf.RoundToInt(cfg.roiFraction * ShortSide(shown)), Mathf.Min(16, maxS), maxS);
        roiStep = Mathf.Max(2, Mathf.CeilToInt(s / 64f));
        s -= s % roiStep;
        Vector2 c = FromNorm(roiCenterN, shown);
        int x0 = Mathf.Clamp(Mathf.RoundToInt(c.x) - s / 2, shown.x, shown.x + shown.width - s);
        int y0 = Mathf.Clamp(Mathf.RoundToInt(c.y) - s / 2, shown.y, shown.y + shown.height - s);
        roi = new RectInt(x0, y0, s, s);
        roiBuiltFor = shown;
        roiFrameSize = new Vector2Int(feed.FrameWidth, feed.FrameHeight);
        if (roiPixels == null || roiPixels.Length != s * s) roiPixels = new Color32[s * s];
        int ds = s / roiStep;
        if (gray == null || gray.Length != ds * ds) gray = new byte[ds * ds];
        decoder = new LedIdentDecoder(ds, ds, cfg.unitMs)
        {
            MinContrast = cfg.minContrast, Confirmations = cfg.confirmations,
            HistoryMs = Mathf.Max(4000f, cfg.timeoutSec * 1000f),
        };
    }

    void UpdateSession(GazeOnCameraFeed feed)
    {
        if (feed.FrameWidth != roiFrameSize.x || feed.FrameHeight != roiFrameSize.y || !feed.DisplayedRegion.Equals(roiBuiltFor))
        {
            BuildRoi(feed);
            Debug.Log($"[LedIdent] görüntü değişti ({roiFrameSize.x}x{roiFrameSize.y}): bölge yeniden kuruldu {roi}");
        }

        feed.CopyRegionTopDown(roi, roiPixels);
        int s = roi.width, k = roiStep, ds = s / k;
        for (int y = 0; y < ds; y++)
        {
            for (int x = 0; x < ds; x++)
            {
                int m = 0, b = k * y * s + k * x;
                for (int dy = 0; dy < k; dy++, b += s)
                    for (int dx = 0; dx < k; dx++)
                    {
                        int l = Lum(roiPixels[b + dx]);
                        if (l > m) m = l;
                    }
                gray[y * ds + x] = (byte)m;
            }
        }
        decoder.Push(Time.unscaledTimeAsDouble * 1000.0, gray);
        DrawOutline(feed);

        if (decoder.TryDecode(out int code, out string info))
        {
            lastInfo = info;
            if (codes.TryGetValue(code, out string id))
            {
                var d = Hub.GetDevice(id);
                string name = d != null ? d.DisplayName : id;
                Debug.Log($"[LedIdent] bulundu: {name} ({info}, {Time.unscaledTime - sessionStart:F1} sn)");
                EndSession("LED: " + name, Color.green);
                feed.Flash();
                IotMenu.Instance?.OpenDevice(id);
                return;
            }
            Debug.Log($"[LedIdent] kod {code} çözüldü ama bu oturumda o kodda cihaz yok ({info})");
        }
        else lastInfo = info;
        status = $"aranıyor {Time.unscaledTime - sessionStart:F1} sn · {info}";

        bool inside = feed.HasGaze && Vector2.Distance(ToNorm(feed.GazePixel, feed.DisplayedRegion), roiCenterN) <= cfg.roiFraction * 0.75f;
        if (inside) awaySince = -1f;
        else if (awaySince < 0f) awaySince = Time.unscaledTime;
        else if (Time.unscaledTime - awaySince > cfg.leaveSec) { EndSession("LED tanıma iptal (bakış ayrıldı)", Color.white); return; }

        if (Time.unscaledTime >= sessionEnd)
        {
            Debug.Log("[LedIdent] zaman aşımı: " + info + " · " + decoder.Describe());
            EndSession("LED bulunamadı (" + info + ")", new Color(1f, 0.5f, 0.2f));
        }
    }

    static int Lum(Color32 c) => Mathf.Max(c.r, Mathf.Max(c.g, c.b));

    void EndSession(string msg, Color c)
    {
        if (!session) return;
        session = false;
        Hub?.StopIdent();
        cooldownUntil = Time.unscaledTime + cfg.cooldownSec;
        HideOutline();
        RefreshButton();
        if (msg != null) Toast(msg, c);
    }

    void Toast(string msg, Color c)
    {
        if (IotMenu.Instance != null) IotMenu.Instance.Toast(msg, c);
        else Debug.Log("[LedIdent] " + msg);
    }

    static IEnumerable<string> Describe(Dictionary<int, string> codes)
    {
        foreach (var kv in codes) yield return kv.Key + "=" + kv.Value;
    }

    void DrawOutline(GazeOnCameraFeed feed)
    {
        var panel = feed.Panel;
        if (panel == null) return;
        Vector2[] c =
        {
            new Vector2(roi.xMin, roi.yMin), new Vector2(roi.xMax, roi.yMin),
            new Vector2(roi.xMax, roi.yMax), new Vector2(roi.xMin, roi.yMax),
        };
        var pts = new Vector3[4];
        for (int i = 0; i < 4; i++) if (!feed.TryImagePixelToPanelLocal(c[i], out pts[i])) { HideOutline(); return; }
        if (outline == null)
        {
            var go = new GameObject("LedIdentRoi");
            outline = go.AddComponent<LineRenderer>();
            outline.useWorldSpace = false;
            outline.loop = true;
            outline.positionCount = 4;
            outline.material = lineMat;
        }
        if (outline.transform.parent != panel) outline.transform.SetParent(panel, false);
        outline.gameObject.SetActive(true);
        Color col = decoder != null && decoder.Contrast >= cfg.minContrast ? Color.green : roiColor;
        outline.startColor = outline.endColor = col;
        outline.widthMultiplier = roiLineWidth;
        outline.SetPositions(pts);
    }

    void HideOutline() { if (outline != null && outline.gameObject.activeSelf) outline.gameObject.SetActive(false); }

    void OnDisable() { EndSession(null, Color.white); }

    void OnDestroy()
    {
        if (outline != null) Destroy(outline.gameObject);
        if (Instance == this) Instance = null;
    }
}
