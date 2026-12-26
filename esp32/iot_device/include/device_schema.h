#pragma once
#include <ArduinoJson.h>

static const char DEVICE_SCHEMA[] = R"JSON({
  "name": "Masa lambası",
  "type": "light",
  "qr": "masa_lambasi",
  "fw": "iot_device 1.0",
  "commands": [
    {"id": "power", "label": "Lamba", "type": "toggle", "pin": 2},
    {"id": "blink", "label": "Yanıp sön", "type": "button"},
    {"id": "mode",  "label": "Mod", "type": "enum", "options": ["sabit", "nefes"]}
  ],
  "state": {"power": false, "mode": "sabit"}
})JSON";

#define HB_INTERVAL_MS 2000

#define IDENT_LED_PIN 23

#define LOCAL_BUTTON_PIN 0

static void blinkPin(int pin, int n, int ms)
{
  bool was = digitalRead(pin);
  for (int i = 0; i < n; i++) { digitalWrite(pin, HIGH); delay(ms); digitalWrite(pin, LOW); delay(ms); }
  digitalWrite(pin, was);
}

static bool onCustomCommand(const char* id, JsonVariantConst value, JsonObject state, String& err)
{
  if (strcmp(id, "blink") == 0) { blinkPin(2, 3, 120); return true; }
  if (strcmp(id, "mode") == 0) return true;
  err = "bu komut için davranış yok";
  return false;
}

static void loopDevice(JsonObject state)
{
  if (state["power"] == true && state["mode"] == "nefes") {
    uint32_t t = millis() % 2000;
    uint32_t duty = t < 1000 ? t : 2000 - t;
    digitalWrite(2, (micros() / 100) % 10 < duty / 100 ? HIGH : LOW);
  }
}
