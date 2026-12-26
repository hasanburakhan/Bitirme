#include <Arduino.h>
#include <esp_mac.h>
#include <WiFi.h>
#include <WiFiMulti.h>
#include <WiFiUdp.h>
#include <ESPmDNS.h>
#include <ArduinoJson.h>
#include "mbedtls/md.h"
#include "secrets.h"
#include "device_schema.h"

#ifndef HUB_PORT
#define HUB_PORT 4200
#endif
#ifndef HUB_MDNS_NAME
#define HUB_MDNS_NAME "bitirme-hub"
#endif
#ifndef DEVICE_PORT
#define DEVICE_PORT 4210
#endif
#ifndef STATUS_LED_PIN
#define STATUS_LED_PIN 2
#endif

static WiFiMulti wifi;
static WiFiUDP udp;
static String deviceId;
static JsonDocument schema;
static JsonDocument stateDoc;

enum class Reg { None, Pending, Accepted, Rejected, Error };
static Reg reg = Reg::None;
static IPAddress hubIp;
static uint16_t hubPort = HUB_PORT;
static bool hubKnown = false;
static uint32_t nextSend = 0;
static int missedHb = 0;
static uint64_t lastRef = 0;
static String lastAck;

#ifdef IDENT_LED_PIN
#define IDENT_MAX_SEQ 24
static uint16_t identSeq[IDENT_MAX_SEQ];
static int identLen = 0;
static uint32_t identStart = 0, identCycle = 0, identUntil = 0;
static bool identActive = false;
static double identSid = -1;
#endif

static String hmacHex(const String& body)
{
  const char* key = IOT_KEY;
  if (strlen(key) == 0) return "-";
  uint8_t mac[32];
  mbedtls_md_context_t ctx;
  mbedtls_md_init(&ctx);
  mbedtls_md_setup(&ctx, mbedtls_md_info_from_type(MBEDTLS_MD_SHA256), 1);
  mbedtls_md_hmac_starts(&ctx, (const unsigned char*)key, strlen(key));
  mbedtls_md_hmac_update(&ctx, (const unsigned char*)body.c_str(), body.length());
  mbedtls_md_hmac_finish(&ctx, mac);
  mbedtls_md_free(&ctx);
  char hex[65];
  for (int i = 0; i < 32; i++) sprintf(hex + 2 * i, "%02x", mac[i]);
  return String(hex);
}

static String frame(JsonDocument& msg)
{
  String body;
  serializeJson(msg, body);
  return "VRC1 " + hmacHex(body) + "\n" + body;
}

static void sendRaw(const String& f, IPAddress ip, uint16_t port)
{
  udp.beginPacket(ip, port);
  udp.write((const uint8_t*)f.c_str(), f.length());
  udp.endPacket();
}

static void sendToHub(JsonDocument& msg)
{
  msg["id"] = deviceId;
  sendRaw(frame(msg), hubIp, hubPort);
}

static bool unframe(const char* data, size_t len, JsonDocument& out)
{
  const char* nl = (const char*)memchr(data, '\n', len);
  if (!nl || len < 6 || strncmp(data, "VRC1 ", 5) != 0) return false;
  String sig = String(data + 5).substring(0, nl - data - 5);
  sig.trim();
  String body = String(nl + 1).substring(0, len - (nl + 1 - data));
  if (strlen(IOT_KEY) > 0 && !sig.equalsIgnoreCase(hmacHex(body))) {
    Serial.println("[iot] imza tutmuyor (IOT_KEY hub'dakiyle aynı mı?), yok sayıldı");
    return false;
  }
  return deserializeJson(out, body) == DeserializationError::Ok;
}

static void applyPins()
{
  for (JsonObject c : schema["commands"].as<JsonArray>()) {
    if (!c["pin"].is<int>()) continue;
    int pin = c["pin"];
    bool inv = c["invert"] | false;
    const char* type = c["type"] | "button";
    const char* id = c["id"];
    if (strcmp(type, "toggle") == 0) {
      bool on = stateDoc[id] | false;
      digitalWrite(pin, (on ^ inv) ? HIGH : LOW);
    } else if (strcmp(type, "slider") == 0) {
      double mn = c["min"] | 0.0, mx = c["max"] | 100.0, v = stateDoc[id] | mn;
      int duty = (int)round((v - mn) / (mx - mn) * 255.0);
      analogWrite(pin, inv ? 255 - duty : duty);
    }
  }
}

static void setupPins()
{
  for (JsonObject c : schema["commands"].as<JsonArray>()) {
    if (!c["pin"].is<int>()) continue;
    int pin = c["pin"];
    pinMode(pin, OUTPUT);
    const char* type = c["type"] | "button";
    bool inv = c["invert"] | false;
    if (strcmp(type, "button") == 0) digitalWrite(pin, inv ? HIGH : LOW);
  }
  applyPins();
}

static bool applyCommand(const char* id, JsonVariantConst value, String& err)
{
  JsonObject spec;
  for (JsonObject c : schema["commands"].as<JsonArray>())
    if (strcmp(c["id"] | "", id) == 0) { spec = c; break; }
  if (spec.isNull()) { err = "bilinmeyen komut"; return false; }
  const char* type = spec["type"] | "button";

  if (strcmp(type, "toggle") == 0) {
    if (!value.is<bool>()) { err = "true/false bekleniyordu"; return false; }
    stateDoc[id] = value.as<bool>();
  } else if (strcmp(type, "slider") == 0) {
    if (!value.is<double>() && !value.is<long>()) { err = "sayı bekleniyordu"; return false; }
    double v = value.as<double>(), mn = spec["min"] | 0.0, mx = spec["max"] | 100.0;
    if (v < mn || v > mx) { err = "aralık dışı"; return false; }
    stateDoc[id] = v;
  } else if (strcmp(type, "enum") == 0) {
    const char* v = value | "";
    bool found = false;
    for (const char* o : spec["options"].as<JsonArray>()) if (strcmp(o, v) == 0) found = true;
    if (!found) { err = "geçersiz seçenek"; return false; }
    stateDoc[id] = String(v);
  } else if (strcmp(type, "button") == 0 && spec["pin"].is<int>()) {
    int pin = spec["pin"];
    bool inv = spec["invert"] | false;
    digitalWrite(pin, inv ? LOW : HIGH); delay(200); digitalWrite(pin, inv ? HIGH : LOW);
    applyPins();
    return true;
  }
  if (!spec["pin"].is<int>()) {
    if (!onCustomCommand(id, value, stateDoc.as<JsonObject>(), err)) return false;
  }
  applyPins();
  return true;
}

#ifdef IDENT_LED_PIN
static void stopIdent()
{
  if (!identActive) return;
  identActive = false;
  digitalWrite(IDENT_LED_PIN, LOW);
  applyPins();
  Serial.println("[ident] bitti");
}

static void handleIdent(JsonDocument& m)
{
  double sid = m["sid"] | -1.0;
  if (m["stop"] | false) { stopIdent(); identSid = sid; return; }
  if (identActive && sid == identSid) return;
  JsonArrayConst seq = m["seq"].as<JsonArrayConst>();
  int n = 0;
  uint32_t cycle = 0;
  for (JsonVariantConst v : seq) {
    if (n >= IDENT_MAX_SEQ) break;
    long d = v | 0L;
    if (d < 10 || d > 5000) { Serial.println("[ident] geçersiz süre, yok sayıldı"); return; }
    identSeq[n++] = (uint16_t)d;
    cycle += (uint32_t)d;
  }
  if (n < 2 || n % 2 != 0) { Serial.println("[ident] seq çift sayıda (açık/kapalı) olmalı, yok sayıldı"); return; }
  uint32_t ms = m["ms"] | 8000UL;
  if (ms > 30000) ms = 30000;
  identLen = n;
  identCycle = cycle;
  identSid = sid;
  identStart = millis();
  identUntil = identStart + ms;
  identActive = true;
  pinMode(IDENT_LED_PIN, OUTPUT);
  Serial.printf("[ident] desen %d parça, döngü %u ms, %u ms boyunca\n", n, (unsigned)cycle, (unsigned)ms);
  JsonDocument a;
  a["t"] = "ident_ack";
  a["sid"] = sid;
  sendToHub(a);
}

static void loopIdent()
{
  if (!identActive) return;
  uint32_t now = millis();
  if ((int32_t)(now - identUntil) >= 0) { stopIdent(); return; }
  uint32_t t = (now - identStart) % identCycle;
  int i = 0;
  while (i < identLen - 1 && t >= identSeq[i]) { t -= identSeq[i]; i++; }
  digitalWrite(IDENT_LED_PIN, (i % 2 == 0) ? HIGH : LOW);
}
#endif

static bool discoverHub()
{
#ifdef HUB_HOST
  if (hubIp.fromString(HUB_HOST) || WiFi.hostByName(HUB_HOST, hubIp)) {
    hubPort = HUB_PORT; Serial.printf("[iot] hub (sabit): %s:%u\n", hubIp.toString().c_str(), hubPort);
    return true;
  }
  Serial.println("[iot] HUB_HOST çözülemedi: " HUB_HOST);
#endif
  IPAddress ip = MDNS.queryHost(HUB_MDNS_NAME, 2000);
  if (ip != IPAddress(0, 0, 0, 0)) {
    hubIp = ip; hubPort = HUB_PORT;
    Serial.printf("[iot] hub (mDNS %s.local): %s:%u\n", HUB_MDNS_NAME, hubIp.toString().c_str(), hubPort);
    return true;
  }
  Serial.printf("[iot] %s.local çözülemedi, yayınla aranıyor\n", HUB_MDNS_NAME);
  JsonDocument d;
  d["t"] = "discover";
  d["id"] = deviceId;
  sendRaw(frame(d), IPAddress(255, 255, 255, 255), HUB_PORT);
  uint32_t until = millis() + 1500;
  char buf[512];
  while ((int32_t)(until - millis()) > 0) {
    int n = udp.parsePacket();
    if (n > 0) {
      int len = udp.read(buf, sizeof(buf) - 1);
      JsonDocument r;
      if (len > 0 && unframe(buf, len, r) && r["t"] == "hub") {
        hubIp = udp.remoteIP();
        hubPort = r["port"] | HUB_PORT;
        Serial.printf("[iot] hub (yayın): %s:%u\n", hubIp.toString().c_str(), hubPort);
        return true;
      }
    }
    delay(10);
  }
  Serial.println("[iot] hub bulunamadı (Unity açık mı, aynı ağda mısınız?), tekrar denenecek");
  return false;
}

static void sendRegister()
{
  JsonDocument d;
  d["t"] = "register";
  d["name"] = schema["name"];
  d["type"] = schema["type"];
  d["qr"] = schema["qr"];
  d["fw"] = schema["fw"];
  d["hb"] = HB_INTERVAL_MS;
  d["commands"] = schema["commands"];
  d["state"] = stateDoc;
#ifdef IDENT_LED_PIN
  d["caps"].add("ident");
#endif
  sendToHub(d);
}

static void sendState(const char* t)
{
  JsonDocument d;
  d["t"] = t;
  d["state"] = stateDoc;
  sendToHub(d);
}

static void handleCommand(JsonDocument& m)
{
  uint64_t ref = m["ref"].as<uint64_t>();
  if (ref == lastRef && lastAck.length() > 0) {
    sendRaw(lastAck, udp.remoteIP(), udp.remotePort());
    return;
  }
  if (ref < lastRef) { Serial.println("[iot] eski komut yok sayıldı"); return; }
  const char* cmd = m["cmd"] | "";
  String err;
  bool ok = applyCommand(cmd, m["value"], err);
  Serial.printf("[iot] komut %s → %s %s\n", cmd, ok ? "tamam" : "HATA", err.c_str());
  JsonDocument a;
  a["t"] = "ack";
  a["id"] = deviceId;
  a["ref"] = ref;
  a["ok"] = ok;
  if (!ok) a["msg"] = err;
  a["state"] = stateDoc;
  lastRef = ref;
  lastAck = frame(a);
  sendRaw(lastAck, udp.remoteIP(), udp.remotePort());
}

static void handleIncoming()
{
  int n = udp.parsePacket();
  if (n <= 0) return;
  static char buf[1500];
  int len = udp.read(buf, sizeof(buf) - 1);
  if (len <= 0) return;
  buf[len] = 0;
  JsonDocument m;
  if (!unframe(buf, len, m)) return;
  const char* t = m["t"] | "";
  if (strcmp(t, "reg_ack") == 0) {
    const char* s = m["status"] | "";
    Reg r = strcmp(s, "accepted") == 0 ? Reg::Accepted : strcmp(s, "pending") == 0 ? Reg::Pending
          : strcmp(s, "rejected") == 0 ? Reg::Rejected : Reg::Error;
    if (r != reg) Serial.printf("[iot] kayıt: %s%s\n", s, r == Reg::Pending ? " (VR'da IoT → onayla)" : "");
    if (r == Reg::Accepted && reg != Reg::Accepted) { missedHb = 0; nextSend = millis() + HB_INTERVAL_MS; }
    reg = r;
  } else if (strcmp(t, "hb_ack") == 0) {
    missedHb = 0;
  } else if (strcmp(t, "unknown") == 0) {
    Serial.println("[iot] hub beni tanımıyor (yeniden başlamış), yeniden kayıt");
    reg = Reg::None; nextSend = 0;
  } else if (strcmp(t, "cmd") == 0) {
    if (reg == Reg::Accepted) handleCommand(m);
  }
#ifdef IDENT_LED_PIN
  else if (strcmp(t, "ident") == 0) {
    if (reg == Reg::Accepted) handleIdent(m);
  }
#endif
}

static void blinkStatus(int n, int ms)
{
  for (int i = 0; i < n; i++) { digitalWrite(STATUS_LED_PIN, HIGH); delay(ms); digitalWrite(STATUS_LED_PIN, LOW); delay(ms); }
}

static void connectWifi()
{
  Serial.println("[wifi] bağlanılıyor...");
  while (wifi.run(5000) != WL_CONNECTED) {
    digitalWrite(STATUS_LED_PIN, (millis() / 500) % 2);
    int n = WiFi.scanNetworks();
    Serial.printf("[wifi] ağ bulunamadı; görünen %d ağ:", n);
    for (int i = 0; i < n; i++) Serial.printf(" '%s'", WiFi.SSID(i).c_str());
    Serial.println();
    WiFi.scanDelete();
  }
  Serial.printf("[wifi] %s ağına bağlandı, IP %s\n", WiFi.SSID().c_str(), WiFi.localIP().toString().c_str());
  MDNS.end();
  if (MDNS.begin(deviceId.c_str())) Serial.printf("[iot] mDNS adım: %s.local\n", deviceId.c_str());
  udp.stop();
  udp.begin(DEVICE_PORT);
  blinkStatus(3, 120);
  applyPins();
  hubKnown = false;
  reg = Reg::None;
}

void setup()
{
  Serial.begin(115200);
  pinMode(STATUS_LED_PIN, OUTPUT);
  if (deserializeJson(schema, DEVICE_SCHEMA) != DeserializationError::Ok) {
    Serial.println("[iot] DEVICE_SCHEMA bozuk JSON! device_schema.h'yi düzelt.");
    while (true) blinkStatus(1, 60);
  }
  stateDoc.to<JsonObject>();
  for (JsonPairConst kv : schema["state"].as<JsonObjectConst>()) stateDoc[kv.key()] = kv.value();
#ifdef IDENT_LED_PIN
  pinMode(IDENT_LED_PIN, OUTPUT);
  digitalWrite(IDENT_LED_PIN, LOW);
#endif
  setupPins();
#ifdef LOCAL_BUTTON_PIN
  pinMode(LOCAL_BUTTON_PIN, INPUT_PULLUP);
#endif
  WiFi.mode(WIFI_STA);
  uint8_t mac[6];
  esp_read_mac(mac, ESP_MAC_WIFI_STA);
  char id[20];
  snprintf(id, sizeof(id), "esp32-%02x%02x%02x", mac[3], mac[4], mac[5]);
  deviceId = id;
  Serial.printf("[iot] kimlik %s, cihaz '%s'\n", id, (const char*)(schema["name"] | "?"));
  wifi.addAP(WIFI_SSID, WIFI_PASS);
#ifdef WIFI_SSID2
  wifi.addAP(WIFI_SSID2, WIFI_PASS2);
#endif
  connectWifi();
}

#ifdef LOCAL_BUTTON_PIN
static void pollLocalButton()
{
  static bool last = true;
  static uint32_t lastChange = 0;
  bool now = digitalRead(LOCAL_BUTTON_PIN);
  if (now != last && millis() - lastChange > 50) {
    lastChange = millis();
    last = now;
    if (!now) {
      for (JsonObject c : schema["commands"].as<JsonArray>()) {
        if (strcmp(c["type"] | "", "toggle") != 0) continue;
        const char* id = c["id"];
        stateDoc[id] = !(stateDoc[id] | false);
        applyPins();
        Serial.printf("[iot] düğme: %s → %s\n", id, stateDoc[id].as<bool>() ? "açık" : "kapalı");
        if (reg == Reg::Accepted) sendState("state");
        break;
      }
    }
  }
}
#endif

void loop()
{
  if (WiFi.status() != WL_CONNECTED) { Serial.println("[wifi] bağlantı koptu"); connectWifi(); return; }
  if (!hubKnown) {
    hubKnown = discoverHub();
    if (!hubKnown) { delay(2000); return; }
    reg = Reg::None; nextSend = 0; missedHb = 0;
  }
  uint32_t now = millis();
  if ((int32_t)(now - nextSend) >= 0) {
    switch (reg) {
      case Reg::None: case Reg::Error:
        sendRegister(); nextSend = now + 1000; break;
      case Reg::Pending:
        sendRegister(); nextSend = now + 3000; blinkStatus(1, 40); applyPins(); break;
      case Reg::Rejected:
        sendRegister(); nextSend = now + 30000; break;
      case Reg::Accepted:
        if (++missedHb > 3) {
          Serial.println("[iot] 3 kalp atışına cevap yok, hub yeniden aranıyor");
          hubKnown = false; missedHb = 0; return;
        }
        { JsonDocument d; d["t"] = "hb"; sendToHub(d); }
        nextSend = now + HB_INTERVAL_MS;
        break;
    }
  }
  handleIncoming();
#ifdef LOCAL_BUTTON_PIN
  pollLocalButton();
#endif
#ifdef IDENT_LED_PIN
  if (identActive) loopIdent();
  else
#endif
  loopDevice(stateDoc.as<JsonObject>());
  delay(2);
}
