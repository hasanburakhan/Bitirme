using System;
using System.IO;
using UnityEngine;

[Serializable]
public class CameraEntry
{
    public string id = "";
    public string name = "";
    [Tooltip("ffmpeg giriş adresi: tcp://etukendk:5000, udp://0.0.0.0:5000, rtsp://..., http://.../stream.mjpg")]
    public string url = "";
    [Tooltip("ffmpeg giriş biçimi: h264 (ham H.264), mjpeg; boş = ffmpeg kendisi bulsun (RTSP, HTTP)")]
    public string format = "h264";
    [Tooltip("Kameranın yatay görüş açısı (derece). RPi Camera Module v2: 62, Module 3: 66, Module 3 Wide: 102")]
    public float hfov = 62f;
    [Tooltip("ffmpeg'e -i'den önce eklenecek ek giriş seçenekleri (ör. RTSP için -rtsp_transport tcp)")]
    public string extraInputArgs = "";
    [Tooltip("Kamera pan-tilt üzerindeyse kafa açılarının gideceği adres (rpi/pan_tilt_head.py); boş = kafa takibi yok. docs/PAN_TILT.md")]
    public string panTiltHost = "";
    public int panTiltPort = 4300;
    [Tooltip("Servo kabloları ters takılıysa (pan kanalı tilt servosunu sürüyorsa) yaw ile pitch yer değiştirir")]
    public bool panTiltSwap = false;
    [Tooltip("Kafa sağa dönünce kamera sola dönüyorsa")]
    public bool panTiltInvertYaw = false;
    [Tooltip("Kafa yukarı bakınca kamera aşağı dönüyorsa")]
    public bool panTiltInvertPitch = false;
    [Tooltip("Pan-tilt EMA yumuşatma zaman sabiti (saniye; 0 = kapalı, -1 = varsayılan)")]
    public float panTiltSmooth = -1f;
    [Tooltip("Pan-tilt en yüksek açısal hız (derece/sn; 0 = sınırsız, -1 = varsayılan)")]
    public float panTiltMaxSpeed = -1f;
}

[Serializable]
public class VehicleConfig
{
    public bool enabled = true;
    [Tooltip("tcp:127.0.0.1:5760 (SITL), udp:0.0.0.0:14550 (dinle), udpout:100.x.x.x:14550, serial:COM4:115200 (USB Pixhawk)")]
    public string connection = "tcp:127.0.0.1:5760";
    public float takeoffAlt = 3f;
    public float speed = 1f;
    public float yawRate = 0.5f;
    public float moveTime = 1f;
    [Tooltip("Dış niyet kaynağı (ileride EEG) için UDP portu; 0 = kapalı")]
    public int intentUdpPort = 14600;
}

[Serializable]
public class ObjectEntry
{
    [Tooltip("QR kodunun içeriği")]
    public string qr = "";
    public string name = "";
    [Tooltip("udp: host:port'a 'command' metnini gönderir. camera: 'command' kimlikli kamerayı açar. iot: 'command' kimlikli IoT cihazının panelini açar.")]
    public string type = "udp";
    [Tooltip("Boş = yerel ağa yayın (255.255.255.255); ya da IP / mDNS adı (esp32-lamba.local)")]
    public string host = "";
    public int port = 4210;
    public string command = "toggle";
}

[Serializable]
public class IotConfig
{
    [Tooltip("IoT hub'ı (cihazların kendini tanıttığı UDP sunucusu) aç")]
    public bool enabled = true;
    [Tooltip("mDNS adı: cihazlar <hubName>.local'i çözer. 'etuken' Linux makinenin adı, kullanma.")]
    public string hubName = "bitirme-hub";
    public bool mdns = true;
    [Tooltip("Hub'ın UDP portu (cihazların secrets.h → HUB_PORT ile aynı)")]
    public int port = 4200;
    [Tooltip("Paylaşılan anahtar (HMAC-SHA256). ESP32 secrets.h → IOT_KEY ile aynı olmalı.")]
    public string sharedKey = "";
    [Tooltip("İmzasız mesajları reddet (false yalnız deneme için)")]
    public bool requireKey = true;
    [Tooltip("Yeni cihazı sormadan kabul et (yalnız deneme için)")]
    public bool autoAccept = false;
    [Tooltip("Kalp atışı aralığının bu katı kadar sessizlikte çevrimdışı")]
    public float offlineFactor = 3f;
    [Tooltip("Bu kadar saniye sessiz kalan cihaz listeden düşer (onayı unutulmaz)")]
    public float removeAfterSec = 300f;
    [Tooltip("Onay kararları; göreli yol StreamingAssets'e göre")]
    public string devicesFile = "iot_devices.json";
}

[Serializable]
public class LedIdentConfig
{
    [Tooltip("LED ile cihaz tanıma (docs/LED_TANIMA.md). Kapalıyken yalnız QR çalışır; VR'da HUD'daki LED butonu ya da L tuşu da açar/kapar.")]
    public bool enabled = true;
    [Tooltip("Bakış bu kadar saniye aynı yerde durunca LED aranır")]
    public float fixationSec = 1.0f;
    [Tooltip("Sabit bakış sayılması için bakış noktasının kalması gereken yarıçap (görüntünün kısa kenarına oran)")]
    public float fixationRadius = 0.055f;
    [Tooltip("Bakış çevresinde incelenen kare bölgenin kenarı (görüntünün kısa kenarına oran). Büyük = kafa hareketine dayanıklı ama komşu LED'lere açık.")]
    public float roiFraction = 0.17f;
    [Tooltip("Desen birim süresi (ms). Kamera yavaşsa (30 fps altı) büyüt.")]
    public int unitMs = 80;
    [Tooltip("Desen bu kadar saniyede bulunamazsa vazgeçilir")]
    public float timeoutSec = 10f;
    [Tooltip("Bakış bölgeden bu kadar saniye ayrı kalırsa vazgeçilir")]
    public float leaveSec = 1.5f;
    [Tooltip("Bir oturumdan sonra yenisi için bekleme (saniye)")]
    public float cooldownSec = 4f;
    [Tooltip("LED'in açık-kapalı parlaklık farkı en az (0-255)")]
    public int minContrast = 25;
    [Tooltip("Aynı kod kaç tam döngüde görülmeli (1 = hızlı, 2 = daha güvenli)")]
    public int confirmations = 1;
    [Tooltip("LED renk filtresi: any (tümü / Max RGB), red (kırmızı), green (yeşil), blue (mavi). Sabit renkli LED'de beyaz ortam ışığını bastırır.")]
    public string ledColor = "any";
    [Tooltip("Adaptif eşik kayan pencere süresi (ms). 0 = otomatik (~2+ döngü).")]
    public float thresholdWindowMs = 0f;
    [Tooltip("Histerezis (Schmitt trigger) üst/alt eşik oranları (0-1).")]
    public float highThreshold = 0.60f;
    public float lowThreshold = 0.40f;
    [Tooltip("Gözlük kamerasında kafa dönüşüne göre ROI bölgesini kaydırarak LED'i sabit tut")]
    public bool headCompensation = true;
    [Tooltip("Matched Filter (korelasyon) yedek/hızlı çözücüyü aç (kare kaybı ve gürültüye dayanıklı)")]
    public bool useCorrelation = true;
    [Tooltip("Korelasyon çözücüsü için en düşük Pearson skoru (0-1)")]
    public float minCorrelation = 0.78f;
    [Tooltip("En iyi iki kod arasındaki en küçük korelasyon farkı")]
    public float minCorrelationMargin = 0.15f;
    [Tooltip("Sabit bakışla (fixationSec) LED tanımayı otomatik başlat. False yapılırsa yalnız bilinçli tek kırpmayla başlar.")]
    public bool autoFixation = true;
    [Tooltip("Bilinçli tek kırpma (BlinkDetector.DeliberateBlink) ile beklemeden anında LED tanımayı başlat")]
    public bool triggerWithDeliberateBlink = true;
}

[Serializable]
public class SaccadeConfig
{
    [Tooltip("Sakkad ölçümü (yalnız ölçüm, hiçbir davranışa bağlı değil). docs/SAKKAD.md")]
    public bool enabled = true;
    [Tooltip("I-VT hız eşiği (°/s)")]
    public float velocityThreshold = 30f;
    [Tooltip("Fiksasyon sayılması için eşik altında kalma süresi (ms)")]
    public float minFixationMs = 100f;
    [Tooltip("Bundan küçük genlikli hareketler gürültü sayılır (derece)")]
    public float minAmplitudeDeg = 1f;
    [Tooltip("Her sakkadı Console'a yaz (Play'de K tuşu)")]
    public bool logEach = false;
    [Tooltip("Console özeti aralığı (saniye)")]
    public float summarySec = 10f;
}

[Serializable]
public class GazeRecordingConfig
{
    [Tooltip("Göz takibi oturum kaydı (docs/GOZ_KAYDI.md). Kapalıyken tuş da çalışmaz.")]
    public bool enabled = true;
    [Tooltip("Kaydı başlatan/durduran tuş (Unity KeyCode adı)")]
    public string toggleKey = "F9";
    [Tooltip("Kayıt klasörü; boş = Editor'de depo kökünde recordings/gaze, build'de persistentDataPath/gaze_sessions")]
    public string folder = "";
    [Tooltip("Kayıt sürerken HUD'da kırmızı KAYIT yazısı")]
    public bool hudIndicator = true;
    [Tooltip("Bakılan obje için ışın menzili (metre); kubbe 8 m")]
    public float raycastDistance = 20f;
    [Tooltip("Yavaş takip: en düşük net hız (°/s)")]
    public float pursuitMinVelocity = 4f;
    [Tooltip("Yavaş takip: en kısa süre (ms)")]
    public float pursuitMinMs = 150f;
    [Tooltip("Bundan uzun göz kapanması kırpma değil 'eyes_closed' (ms)")]
    public float maxBlinkMs = 500f;
}

[Serializable]
public class BlinkOverrides
{
    public float shortMin = -1, shortMax = -1, doubleWindow = -1, closedThreshold = -1, openThreshold = -1;
}

[Serializable]
public class GazeOverrides
{
    public float dwellBeforeBlink = -1, rememberAfterLeave = -1, coneAngleDeg = -1;
}

[Serializable]
public class AppConfigData
{
    public string ffmpegPath = "ffmpeg";
    public bool debugOverlays = false;
    public CameraEntry[] cameras = new CameraEntry[0];
    public VehicleConfig vehicle = new VehicleConfig();
    public ObjectEntry[] objects = new ObjectEntry[0];
    public IotConfig iot = new IotConfig();
    public LedIdentConfig ledIdent = new LedIdentConfig();
    public SaccadeConfig saccade = new SaccadeConfig();
    public GazeRecordingConfig gazeRecording = new GazeRecordingConfig();
    public BlinkOverrides blink = new BlinkOverrides();
    public GazeOverrides gaze = new GazeOverrides();
}

public static class AppConfig
{
    public const string FileName = "vr_command.json";
    static AppConfigData data;
    public static string LoadError { get; private set; }

    public static string FilePath => Path.Combine(Application.streamingAssetsPath, FileName);

    public static AppConfigData Data
    {
        get { if (data == null) Reload(); return data; }
    }

    public static void Reload()
    {
        LoadError = null;
        try
        {
            if (!File.Exists(FilePath)) { LoadError = FilePath + " yok, varsayılanlar kullanılıyor"; data = new AppConfigData(); }
            else data = JsonUtility.FromJson<AppConfigData>(File.ReadAllText(FilePath)) ?? new AppConfigData();
        }
        catch (Exception e)
        {
            LoadError = FileName + " okunamadı (" + e.Message + "), varsayılanlar kullanılıyor";
            data = new AppConfigData();
        }
        if (data.cameras == null) data.cameras = new CameraEntry[0];
        if (data.objects == null) data.objects = new ObjectEntry[0];
        if (data.vehicle == null) data.vehicle = new VehicleConfig();
        if (data.iot == null) data.iot = new IotConfig();
        if (data.ledIdent == null) data.ledIdent = new LedIdentConfig();
        if (data.saccade == null) data.saccade = new SaccadeConfig();
        if (data.gazeRecording == null) data.gazeRecording = new GazeRecordingConfig();
        if (data.blink == null) data.blink = new BlinkOverrides();
        if (data.gaze == null) data.gaze = new GazeOverrides();
        if (LoadError != null) Debug.LogWarning("[AppConfig] " + LoadError);
        else Debug.Log($"[AppConfig] {FileName}: {data.cameras.Length} kamera, {data.objects.Length} nesne, araç: {(data.vehicle.enabled ? data.vehicle.connection : "kapalı")}");
    }

    public static CameraEntry FindCamera(string id)
    {
        foreach (var c in Data.cameras) if (string.Equals(c.id, id, StringComparison.OrdinalIgnoreCase)) return c;
        return null;
    }
}
