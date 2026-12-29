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

    public enum LedColorChannel { Any, Red, Green, Blue }

    LedIdentConfig cfg;
    LedColorChannel colorChannel;
    GazeButton button;
    IotHubBehaviour hubB;
    LedIdentDecoder decoder;
    Dictionary<int, string> codes;
    bool session;
    long lastFrameIndex = -1;
    float sessionStart, sessionEnd, cooldownUntil, awaySince = -1f, nextDeviceCheck;
    RectInt roi;
    int roiStep;
    Vector2 roiCenterN;
    bool headCompActive;
    Vector3 anchorWorldDir;
    Vector2 anchorPx0, roiStartOrigin, roiStartCenterN;
    RectInt roiBuiltFor;
    Vector2Int roiFrameSize;
    Color32[] roiPixels;
    byte[] gray;
    Vector2 fixAnchor;
    float fixSince = -1f;
    LineRenderer outline;
    LineRenderer progressLine;
    Material lineMat;

    void Awake() { Instance = this; }

    void OnEnable() { BlinkDetector.DeliberateBlink += OnDeliberateBlink; }

    void Start()
    {
        cfg = AppConfig.Data.ledIdent ?? new LedIdentConfig();
        colorChannel = ParseColorChannel(cfg.ledColor);
        active = cfg.enabled;
        hubB = IotHubBehaviour.Instance != null ? IotHubBehaviour.Instance : FindObjectOfType<IotHubBehaviour>();
        var hud = HeadHud.Ensure();
        button = hud.CreateButton("LedIdentButton", "", buttonYaw, buttonPitch, 13f, 4.5f);
        button.Selected += () => SetActive(!active);
        lineMat = new Material(Shader.Find("Sprites/Default"));
        RefreshButton();
        Debug.Log($"[LedIdent] {(active ? "açık" : "kapalı")}: {(cfg.autoFixation ? $"bakış {cfg.fixationSec:F1} sn sabit" : "sabit bakış kapalı")}" +
                  $"{(cfg.triggerWithDeliberateBlink ? " / bilinçli tek kırpma" : "")} → görüntünün {cfg.roiFraction:P0}'i kadar bölgede LED deseni aranır (renk: {colorChannel})");
    }

    public void SetActive(bool on)
    {
        active = on;
        if (!on) EndSession(null, Color.white);
        fixSince = -1f;
        RefreshButton();
        string how = cfg != null && cfg.triggerWithDeliberateBlink && !cfg.autoFixation
            ? "LED'e bakıp tek kırp"
            : cfg != null && cfg.triggerWithDeliberateBlink
                ? "LED'e ~1 sn bak ya da tek kırp"
                : "LED'e ~1 sn bak";
        Toast(on ? $"LED tanıma açık ({how})" : "LED tanıma kapalı (QR yine çalışır)", Color.cyan);
    }

    void RefreshButton()
    {
        if (button == null) return;
        button.Label = session ? "LED: aranıyor…" : active ? "LED: AÇIK" : "LED: KAPALI";
        button.Active = active;
    }

    IotHub Hub => hubB != null ? hubB.Hub : null;

    bool IsTriggerBlocked(GazeOnCameraFeed feed)
    {
        return !feed.HasGaze || GazeSelector.OwnsGaze || QrGazeSender.GazingAtQr
               || (IotMenu.Instance != null && IotMenu.Instance.IsOpen) || Time.unscaledTime < cooldownUntil;
    }

    void OnDeliberateBlink()
    {
        var feed = GazeOnCameraFeed.Instance;
        if (!active || session || cfg == null || !cfg.triggerWithDeliberateBlink) return;
        if (feed == null || Hub == null || feed.FrameWidth == 0 || IsTriggerBlocked(feed)) return;
        if (Hub.IdentCapableCount() == 0) return;
        StartSession(feed, ToNorm(feed.GazePixel, feed.DisplayedRegion));
    }

    void Update()
    {
        if (Input.GetKeyDown(toggleKey)) SetActive(!active);
        var feed = GazeOnCameraFeed.Instance;
        if (!active || feed == null || Hub == null || feed.FrameWidth == 0) { HideOutline(); return; }

        if (session) { UpdateSession(feed); return; }
        HideOutline();

        if (IsTriggerBlocked(feed)) { fixSince = -1f; status = "bekliyor"; return; }
        if (Time.unscaledTime >= nextDeviceCheck)
        {
            nextDeviceCheck = Time.unscaledTime + 0.5f;
            deviceCount = Hub.IdentCapableCount();
        }
        if (deviceCount == 0) { fixSince = -1f; status = "LED tanımayı destekleyen onaylı, çevrimiçi cihaz yok"; return; }
        if (!cfg.autoFixation) { fixSince = -1f; status = "bekliyor (tek kırpma)"; return; }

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
        roiStartCenterN = center;
        BuildRoi(feed);
        headCompActive = cfg.headCompensation && !feed.ShowingRemote && feed.GazeRayValid && feed.TryWorldDirectionToImagePixel(feed.GazeDirection, out anchorPx0);
        if (headCompActive) anchorWorldDir = feed.GazeDirection.normalized;
        lastFrameIndex = feed.FrameIndex;
        lastInfo = "kare bekleniyor";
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
        roiStartOrigin = new Vector2(x0, y0);
        roiBuiltFor = shown;
        roiFrameSize = new Vector2Int(feed.FrameWidth, feed.FrameHeight);
        if (roiPixels == null || roiPixels.Length != s * s) roiPixels = new Color32[s * s];
        int ds = s / roiStep;
        if (gray == null || gray.Length != ds * ds) gray = new byte[ds * ds];
        decoder = new LedIdentDecoder(ds, ds, cfg.unitMs)
        {
            MinContrast = cfg.minContrast,
            Confirmations = cfg.confirmations,
            HistoryMs = Mathf.Max(4000f, cfg.timeoutSec * 1000f),
            ThresholdWindowMs = cfg.thresholdWindowMs,
            HighThresholdFraction = cfg.highThreshold > 0f ? cfg.highThreshold : 0.60f,
            LowThresholdFraction = cfg.lowThreshold > 0f ? cfg.lowThreshold : 0.40f,
            UseCorrelation = cfg.useCorrelation,
            MinCorrelation = cfg.minCorrelation > 0f ? cfg.minCorrelation : 0.78f,
            MinCorrelationMargin = cfg.minCorrelationMargin > 0f ? cfg.minCorrelationMargin : 0.15f,
            ActiveCodes = new List<int>(codes.Keys).ToArray(),
        };
    }

    void UpdateSession(GazeOnCameraFeed feed)
    {
        if (feed.FrameWidth != roiFrameSize.x || feed.FrameHeight != roiFrameSize.y || !feed.DisplayedRegion.Equals(roiBuiltFor))
        {
            BuildRoi(feed);
            lastFrameIndex = -1;
            if (headCompActive) headCompActive = !feed.ShowingRemote && feed.TryWorldDirectionToImagePixel(anchorWorldDir, out anchorPx0);
            Debug.Log($"[LedIdent] görüntü değişti ({roiFrameSize.x}x{roiFrameSize.y}): bölge yeniden kuruldu {roi}");
        }

        if (headCompActive && !feed.ShowingRemote && feed.TryWorldDirectionToImagePixel(anchorWorldDir, out Vector2 anchorPx))
        {
            Vector2 shift = anchorPx - anchorPx0;
            RectInt shown = feed.DisplayedRegion;
            int rs = roi.width;
            int nx = Mathf.Clamp(Mathf.RoundToInt(roiStartOrigin.x + shift.x), shown.x, shown.x + shown.width - rs);
            int ny = Mathf.Clamp(Mathf.RoundToInt(roiStartOrigin.y + shift.y), shown.y, shown.y + shown.height - rs);
            roi = new RectInt(nx, ny, rs, rs);
            roiCenterN = ToNorm(FromNorm(roiStartCenterN, shown) + shift, shown);
        }

        DrawOutline(feed);

        if (feed.FrameIndex != lastFrameIndex)
        {
            lastFrameIndex = feed.FrameIndex;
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
                            int l = ExtractChannel(roiPixels[b + dx], colorChannel);
                            if (l > m) m = l;
                        }
                    gray[y * ds + x] = (byte)m;
                }
            }
            decoder.Push(Time.unscaledTimeAsDouble * 1000.0, gray);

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
            status = $"aranıyor {Time.unscaledTime - sessionStart:F1} sn · {lastInfo}";
        }

        bool inside = feed.HasGaze && Vector2.Distance(ToNorm(feed.GazePixel, feed.DisplayedRegion), roiCenterN) <= cfg.roiFraction * 0.75f;
        if (inside) awaySince = -1f;
        else if (awaySince < 0f) awaySince = Time.unscaledTime;
        else if (Time.unscaledTime - awaySince > cfg.leaveSec) { EndSession("LED tanıma iptal (bakış ayrıldı)", Color.white); return; }

        if (Time.unscaledTime >= sessionEnd)
        {
            Debug.Log("[LedIdent] zaman aşımı: " + lastInfo + " · " + decoder.Describe());
            EndSession("LED bulunamadı (" + lastInfo + ")", new Color(1f, 0.5f, 0.2f));
        }
    }

    public static LedColorChannel ParseColorChannel(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return LedColorChannel.Any;
        switch (s.Trim().ToLowerInvariant())
        {
            case "red": case "kirmizi": case "kırmızı": return LedColorChannel.Red;
            case "green": case "yesil": case "yeşil": return LedColorChannel.Green;
            case "blue": case "mavi": return LedColorChannel.Blue;
            default: return LedColorChannel.Any;
        }
    }

    public static int ExtractChannel(Color32 c, LedColorChannel ch)
    {
        switch (ch)
        {
            case LedColorChannel.Red: return Mathf.Max(0, c.r - Mathf.Max(c.g, c.b));
            case LedColorChannel.Green: return Mathf.Max(0, c.g - Mathf.Max(c.r, c.b));
            case LedColorChannel.Blue: return Mathf.Max(0, c.b - Mathf.Max(c.r, c.g));
            default: return Mathf.Max(c.r, Mathf.Max(c.g, c.b));
        }
    }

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
        float conf = decoder != null ? Mathf.Clamp01((float)decoder.Confidence) : 0f;
        Color col = conf < 0.5f
            ? Color.Lerp(roiColor, Color.yellow, conf * 2f)
            : Color.Lerp(Color.yellow, Color.green, (conf - 0.5f) * 2f);
        outline.startColor = outline.endColor = col;
        outline.widthMultiplier = roiLineWidth;
        outline.SetPositions(pts);

        if (progressLine == null)
        {
            var pgo = new GameObject("LedIdentProgress");
            progressLine = pgo.AddComponent<LineRenderer>();
            progressLine.useWorldSpace = false;
            progressLine.loop = false;
            progressLine.positionCount = 2;
            progressLine.material = lineMat;
        }
        if (progressLine.transform.parent != panel) progressLine.transform.SetParent(panel, false);
        bool showBar = conf > 0.02f;
        progressLine.gameObject.SetActive(showBar);
        if (showBar)
        {
            progressLine.startColor = progressLine.endColor = col;
            progressLine.widthMultiplier = roiLineWidth * 1.8f;
            progressLine.SetPosition(0, pts[3]);
            progressLine.SetPosition(1, Vector3.Lerp(pts[3], pts[2], conf));
        }
    }

    void HideOutline()
    {
        if (outline != null && outline.gameObject.activeSelf) outline.gameObject.SetActive(false);
        if (progressLine != null && progressLine.gameObject.activeSelf) progressLine.gameObject.SetActive(false);
    }

    void OnDisable()
    {
        BlinkDetector.DeliberateBlink -= OnDeliberateBlink;
        EndSession(null, Color.white);
    }

    void OnDestroy()
    {
        if (outline != null) Destroy(outline.gameObject);
        if (progressLine != null) Destroy(progressLine.gameObject);
        if (Instance == this) Instance = null;
    }
}
