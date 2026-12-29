using UnityEngine;

[DefaultExecutionOrder(105)]
public class GazeSelector : MonoBehaviour
{
    [Header("Seçim")]
    [Tooltip("Çift kırpmanın sayılması için butona en az bu kadar bakılmış olmalı (saniye).")]
    [Range(0f, 1.5f)] public float dwellBeforeBlink = 0.3f;
    [Tooltip("Bakış butondan ayrıldıktan (ya da kırpmada kaybolduktan) sonra buton bu kadar süre seçilebilir kalır (saniye).")]
    [Range(0f, 1.5f)] public float rememberAfterLeave = 0.7f;
    [Tooltip("İki seçim arasında en az bu kadar süre (saniye).")]
    [Range(0f, 2f)] public float cooldown = 0.8f;
    [Tooltip("Bakış ışınının en uzun menzili (metre). HUD ~1.3 m'de; kamera paneli 3 m, kubbe 8 m.")]
    public float maxDistance = 2.5f;
    [Tooltip("Doğrudan ışın bir butona çarpmazsa bu açı (derece) içindeki en yakın HUD butonunu yakalar (0 = kapalı).")]
    [Range(0f, 3f)] public float coneAngleDeg = 1.0f;

    [Header("Gözlük yokken")]
    [Tooltip("Göz izleme yoksa fare ile bak, sol tık = çift kırpma (Editor'de gözlüksüz deneme).")]
    public bool useMouseFallback = true;
    [Tooltip("Göz izleme verisi bu kadar süre gelmezse fareye geç (saniye).")]
    public float mouseAfter = 2f;

    [Header("Durum (salt okunur)")]
    [SerializeField] string hovered = "-";
    [SerializeField] string lastSelected = "-";
    [SerializeField] bool usingMouse;

    public static bool OwnsGaze { get; private set; }
    public static GazeSelector Instance { get; private set; }

    GazeButton current;
    float hoverStart, lastSeen = -10f, lastSelect = -10f, lastEyeGaze = -10f;
    Camera mouseCam;
    readonly RaycastHit[] hits = new RaycastHit[16];

    void Awake() { Instance = this; }

    void Start()
    {
        var g = AppConfig.Data.gaze;
        if (g.dwellBeforeBlink >= 0) dwellBeforeBlink = g.dwellBeforeBlink;
        if (g.rememberAfterLeave >= 0) rememberAfterLeave = g.rememberAfterLeave;
        if (g.coneAngleDeg >= 0) coneAngleDeg = g.coneAngleDeg;
        var b = AppConfig.Data.blink;
        var bd = FindObjectOfType<BlinkDetector>();
        if (bd != null)
        {
            if (b.shortMin >= 0) bd.shortMin = b.shortMin;
            if (b.shortMax >= 0) bd.shortMax = b.shortMax;
            if (b.doubleWindow >= 0) bd.doubleWindow = b.doubleWindow;
            if (b.closedThreshold >= 0) bd.closedThreshold = b.closedThreshold;
            if (b.openThreshold >= 0) bd.openThreshold = b.openThreshold;
        }
        else Debug.LogWarning("[GazeSelector] Sahnede BlinkDetector yok: çift kırpma çalışmaz (fare yedeği hariç).");
        BlinkDetector.DoubleBlink += OnDoubleBlink;
    }

    void OnDestroy()
    {
        BlinkDetector.DoubleBlink -= OnDoubleBlink;
        if (Instance == this) { Instance = null; OwnsGaze = false; }
    }

    bool GetRay(out Ray ray)
    {
        float now = Time.unscaledTime;
        var feed = GazeOnCameraFeed.Instance;
        if (feed != null && feed.GazeRayValid)
        {
            lastEyeGaze = now;
            usingMouse = false;
            ray = new Ray(feed.GazeOrigin, feed.GazeDirection);
            return true;
        }
        ray = default;
        if (!useMouseFallback || now - lastEyeGaze < mouseAfter) return false;
        if (mouseCam == null || !mouseCam.isActiveAndEnabled) mouseCam = Camera.main != null ? Camera.main : FindObjectOfType<Camera>();
        if (mouseCam == null) return false;
        usingMouse = true;
        ray = mouseCam.ScreenPointToRay(Input.mousePosition);
        return true;
    }

    GazeButton FindTargetButton(Ray ray)
    {
        int n = Physics.RaycastNonAlloc(ray, hits, maxDistance);
        GazeButton best = null;
        float bestDist = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var col = hits[i].collider;
            if (col == null) continue;
            var b = col.GetComponentInParent<GazeButton>();
            if (b != null && b.Interactable && b.gameObject.activeInHierarchy && hits[i].distance < bestDist)
            {
                best = b;
                bestDist = hits[i].distance;
            }
        }
        if (best != null || coneAngleDeg <= 0f) return best;

        float refDist = HeadHud.Instance != null ? HeadHud.Instance.distance : 1.3f;
        float maxAng = coneAngleDeg;
        float stickyAng = coneAngleDeg * 1.25f;
        float radius = refDist * Mathf.Tan(stickyAng * Mathf.Deg2Rad);
        int sn = Physics.SphereCastNonAlloc(ray, radius, hits, maxDistance);
        float bestScore = float.MaxValue;
        for (int i = 0; i < sn; i++)
        {
            var col = hits[i].collider;
            if (col == null) continue;
            var b = col.GetComponentInParent<GazeButton>();
            if (b == null || !b.Interactable || !b.gameObject.activeInHierarchy) continue;
            Vector3 p = col.ClosestPoint(ray.GetPoint(hits[i].distance));
            Vector3 toTarget = p - ray.origin;
            if (toTarget.sqrMagnitude < 1e-6f) toTarget = col.bounds.center - ray.origin;
            if (toTarget.sqrMagnitude < 1e-6f) continue;
            float ang = Vector3.Angle(ray.direction, toTarget.normalized);
            float limit = (b == current) ? stickyAng : maxAng;
            if (ang > limit) continue;
            float score = (b == current) ? ang * 0.85f : ang;
            if (score < bestScore)
            {
                bestScore = score;
                best = b;
            }
        }
        return best;
    }

    void Update()
    {
        float now = Time.unscaledTime;
        GazeButton hit = GetRay(out Ray ray) ? FindTargetButton(ray) : null;

        if (hit != null)
        {
            if (hit != current)
            {
                if (current != null) current.SetHover(-1f);
                current = hit;
                hoverStart = now;
            }
            lastSeen = now;
        }
        else if (current != null && (now - lastSeen > rememberAfterLeave || !current.gameObject.activeInHierarchy))
        {
            current.SetHover(-1f);
            current = null;
        }

        if (current != null)
        {
            float dwell = lastSeen - hoverStart;
            current.SetHover(dwellBeforeBlink <= 0f ? 1f : Mathf.Clamp01(dwell / dwellBeforeBlink));
        }
        OwnsGaze = current != null;
        hovered = current != null ? current.Label : "-";

        if (usingMouse && Input.GetMouseButtonDown(0)) OnDoubleBlink();
    }

    void OnDoubleBlink()
    {
        float now = Time.unscaledTime;
        if (current == null) return;
        if (now - lastSelect < cooldown) { Debug.Log("[GazeSelector] Çift kırpma yok sayıldı (cooldown)"); return; }
        float dwell = lastSeen - hoverStart;
        if (dwell < dwellBeforeBlink)
        {
            Debug.Log($"[GazeSelector] '{current.Label}' için bakış süresi kısa ({dwell:F2} < {dwellBeforeBlink:F2} s), seçilmedi");
            return;
        }
        lastSelect = now;
        lastSelected = current.Label;
        Debug.Log("[GazeSelector] Seçildi: " + current.Label);
        var b = current;
        b.SetHover(-1f);
        current = null;
        b.Invoke();
    }
}
