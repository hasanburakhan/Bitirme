#include <ESP32Servo.h>

const int PAN_PIN = 12;
const int TILT_PIN = 13;
const int MIN_US = 1000;
const int MAX_US = 2000;
const int PAN_MIN = 0, PAN_MAX = 180;
const int TILT_MIN = 20, TILT_MAX = 160;
const int STEP_MS = 12;

Servo pan, tilt;
float panPos = 90, tiltPos = 90;
bool attached = false;
bool aborted = false;
bool autoSweep = true;

int angleToUs(float a) { return (int)(MIN_US + (MAX_US - MIN_US) * a / 180.0f + 0.5f); }

void attachServos() {
  if (attached) return;
  pan.setPeriodHertz(50);
  tilt.setPeriodHertz(50);
  pan.attach(PAN_PIN, MIN_US, MAX_US);
  tilt.attach(TILT_PIN, MIN_US, MAX_US);
  pan.writeMicroseconds(angleToUs(panPos));
  tilt.writeMicroseconds(angleToUs(tiltPos));
  attached = true;
}

void releaseServos() {
  pan.detach();
  tilt.detach();
  attached = false;
}

void writeServos() {
  pan.writeMicroseconds(angleToUs(panPos));
  tilt.writeMicroseconds(angleToUs(tiltPos));
}

bool checkAbort() {
  if (Serial.available()) {
    while (Serial.available()) Serial.read();
    aborted = true;
    Serial.println("! durduruldu");
  }
  return aborted;
}

void moveTo(float p, float t) {
  if (aborted) return;
  p = constrain(p, PAN_MIN, PAN_MAX);
  t = constrain(t, TILT_MIN, TILT_MAX);
  attachServos();
  float dp = p - panPos, dt = t - tiltPos;
  int steps = (int)max(fabsf(dp), fabsf(dt));
  float p0 = panPos, t0 = tiltPos;
  for (int i = 1; i <= steps; i++) {
    panPos = p0 + dp * i / steps;
    tiltPos = t0 + dt * i / steps;
    writeServos();
    delay(STEP_MS);
    if (checkAbort()) return;
  }
  panPos = p;
  tiltPos = t;
  writeServos();
}

void pauseMs(int ms) {
  for (int i = 0; i < ms / 10 && !checkAbort(); i++) delay(10);
}

void printStatus() {
  Serial.printf("pan=%.0f (%d us)  tilt=%.0f (%d us)  servolar %s\n", panPos, angleToUs(panPos),
                tiltPos, angleToUs(tiltPos), attached ? "bagli" : "birakildi");
}

void printHelp() {
  Serial.println("Komutlar: a surekli supurme | 1 pan tarama | 2 tilt tarama | 3 kare | 4 hizli ziplama | 5 daire");
  Serial.println("          c merkez | p <aci> | t <aci> | u p <us> | u t <us> | r birak | s durum | h yardim");
  Serial.printf("Sinirlar: pan %d-%d, tilt %d-%d derece\n", PAN_MIN, PAN_MAX, TILT_MIN, TILT_MAX);
}

void runCommand(String line) {
  line.trim();
  if (line.length() == 0) return;
  aborted = false;
  char c = line[0];
  if (c != 'a') autoSweep = false;
  String arg = line.substring(1);
  arg.trim();

  if (c == 'c') {
    Serial.println("> merkez");
    moveTo(90, 90);
  } else if (c == '1') {
    Serial.println("> pan taramasi");
    moveTo(PAN_MIN, tiltPos);
    pauseMs(300);
    moveTo(PAN_MAX, tiltPos);
    pauseMs(300);
    moveTo(90, tiltPos);
  } else if (c == '2') {
    Serial.println("> tilt taramasi");
    moveTo(panPos, TILT_MIN);
    pauseMs(300);
    moveTo(panPos, TILT_MAX);
    pauseMs(300);
    moveTo(panPos, 90);
  } else if (c == '3') {
    Serial.println("> kare");
    const float pts[][2] = {{45, 50}, {135, 50}, {135, 130}, {45, 130}, {45, 50}, {90, 90}};
    for (auto &pt : pts) {
      moveTo(pt[0], pt[1]);
      pauseMs(200);
    }
  } else if (c == '4') {
    Serial.println("> hizli ziplama");
    attachServos();
    const float pts[][2] = {{30, 40}, {150, 140}, {30, 140}, {150, 40}, {90, 90}};
    for (int rep = 0; rep < 3 && !aborted; rep++) {
      for (auto &pt : pts) {
        panPos = pt[0];
        tiltPos = pt[1];
        writeServos();
        pauseMs(600);
        if (aborted) break;
      }
    }
  } else if (c == '5') {
    Serial.println("> daire");
    moveTo(90 + 40, 90);
    for (int deg = 0; deg <= 720 && !aborted; deg += 3) {
      float a = deg * PI / 180.0f;
      moveTo(90 + 40 * cosf(a), 90 + 40 * sinf(a));
    }
    moveTo(90, 90);
  } else if (c == 'p') {
    float a = arg.toFloat();
    Serial.printf("> pan %.0f\n", constrain(a, PAN_MIN, PAN_MAX));
    moveTo(a, tiltPos);
  } else if (c == 't') {
    float a = arg.toFloat();
    Serial.printf("> tilt %.0f\n", constrain(a, TILT_MIN, TILT_MAX));
    moveTo(panPos, a);
  } else if (c == 'u') {
    char axis = arg.length() ? arg[0] : ' ';
    int us = arg.substring(1).toInt();
    attachServos();
    if (axis == 'p') {
      us = constrain(us, MIN_US, MAX_US);
      pan.writeMicroseconds(us);
      panPos = constrain((us - MIN_US) * 180.0f / (MAX_US - MIN_US), PAN_MIN, PAN_MAX);
      Serial.printf("> pan ham %d us\n", us);
    } else if (axis == 't') {
      us = constrain(us, angleToUs(TILT_MIN), angleToUs(TILT_MAX));
      tilt.writeMicroseconds(us);
      tiltPos = (us - MIN_US) * 180.0f / (MAX_US - MIN_US);
      Serial.printf("> tilt ham %d us\n", us);
    } else {
      Serial.println("? kullanim: u p <us> veya u t <us>");
    }
  } else if (c == 'a') {
    autoSweep = !autoSweep;
    Serial.printf("> surekli supurme %s\n", autoSweep ? "acik" : "kapali");
  } else if (c == 'r') {
    releaseServos();
    Serial.println("> servolar birakildi");
  } else if (c == 's') {
    printStatus();
    return;
  } else if (c == 'h' || c == '?') {
    printHelp();
    return;
  } else {
    Serial.printf("? bilinmeyen komut: %s (h = yardim)\n", line.c_str());
    return;
  }
  printStatus();
}

void setup() {
  Serial.begin(115200);
  delay(300);
  ESP32PWM::allocateTimer(0);
  ESP32PWM::allocateTimer(1);
  attachServos();
  Serial.println("\nESP32 pan-tilt test hazir");
  printHelp();
  printStatus();
}

void loop() {
  static String buf;
  while (Serial.available()) {
    char ch = Serial.read();
    if (ch == '\n' || ch == '\r') {
      if (buf.length()) runCommand(buf);
      buf = "";
    } else {
      buf += ch;
    }
  }
  if (autoSweep) {
    aborted = false;
    moveTo(PAN_MIN, TILT_MIN);
    pauseMs(200);
    moveTo(PAN_MAX, TILT_MAX);
    pauseMs(200);
    if (aborted) autoSweep = false;
  }
}
