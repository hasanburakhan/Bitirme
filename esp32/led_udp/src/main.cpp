#include <Arduino.h>
#include <WiFi.h>
#include <WiFiMulti.h>
#include <WiFiUdp.h>
#include <ESPmDNS.h>
#include "secrets.h"

#ifndef LED_PIN
#define LED_PIN 2
#endif
#ifndef UDP_PORT
#define UDP_PORT 4210
#endif

static WiFiMulti wifi;
static WiFiUDP udp;
static bool ledOn = false;

static void setLed(bool on)
{
  ledOn = on;
  digitalWrite(LED_PIN, on ? HIGH : LOW);
}

static void blink(int n, int ms)
{
  for (int i = 0; i < n; i++) {
    digitalWrite(LED_PIN, HIGH); delay(ms);
    digitalWrite(LED_PIN, LOW);  delay(ms);
  }
}

static void connectWifi()
{
  Serial.println("[wifi] bağlanılıyor...");
  while (wifi.run(5000) != WL_CONNECTED) {
    digitalWrite(LED_PIN, (millis() / 500) % 2);
    int n = WiFi.scanNetworks();
    Serial.printf("[wifi] ağ bulunamadı; görünen %d ağ:", n);
    for (int i = 0; i < n; i++) Serial.printf(" '%s'", WiFi.SSID(i).c_str());
    Serial.println();
    WiFi.scanDelete();
  }
  Serial.printf("[wifi] %s ağına bağlandı, IP %s, UDP %d\n", WiFi.SSID().c_str(), WiFi.localIP().toString().c_str(), UDP_PORT);
  if (MDNS.begin("esp32-lamba")) MDNS.addService("vrcmd", "udp", UDP_PORT);
  udp.begin(UDP_PORT);
  blink(3, 120);
  setLed(ledOn);
}

void setup()
{
  Serial.begin(115200);
  pinMode(LED_PIN, OUTPUT);
  setLed(false);
  WiFi.mode(WIFI_STA);
  wifi.addAP(WIFI_SSID, WIFI_PASS);
#ifdef WIFI_SSID2
  wifi.addAP(WIFI_SSID2, WIFI_PASS2);
#endif
  connectWifi();
}

void loop()
{
  if (WiFi.status() != WL_CONNECTED) {
    Serial.println("[wifi] bağlantı koptu");
    connectWifi();
    return;
  }
  int n = udp.parsePacket();
  if (n > 0) {
    char buf[64];
    int len = udp.read(buf, sizeof(buf) - 1);
    buf[len > 0 ? len : 0] = 0;
    String cmd = String(buf);
    cmd.trim();
    cmd.toLowerCase();
    if (cmd == "on") setLed(true);
    else if (cmd == "off") setLed(false);
    else if (cmd == "toggle") setLed(!ledOn);
    else if (cmd != "state") {
      Serial.printf("[udp] bilinmeyen komut '%s' (%s)\n", buf, udp.remoteIP().toString().c_str());
      udp.beginPacket(udp.remoteIP(), udp.remotePort());
      udp.print("error:unknown command");
      udp.endPacket();
      return;
    }
    Serial.printf("[udp] %s → LED %s (%s)\n", cmd.c_str(), ledOn ? "AÇIK" : "KAPALI", udp.remoteIP().toString().c_str());
    udp.beginPacket(udp.remoteIP(), udp.remotePort());
    udp.print(ledOn ? "state:on" : "state:off");
    udp.endPacket();
  }
  delay(2);
}
