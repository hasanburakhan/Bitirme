#!/usr/bin/env python3

import math
import os
import sys
import threading
import time

PAN_GPIO, TILT_GPIO = 12, 13
MIN_US, MAX_US = 1000, 2000
PAN_MIN, PAN_MAX = 0, 180
TILT_MIN, TILT_MAX = 20, 160
STEP_S = 0.012
PERIOD_NS = 20_000_000

ORTA_US = {PAN_GPIO: 1350, TILT_GPIO: 1500}

def angle_to_us(a, gpio=None):
    orta = ORTA_US.get(gpio, 1500)
    return int(orta + (MAX_US - MIN_US) * (a - 90) / 180.0 + 0.5)

class HwPwm:

    def __init__(self):
        chip = next((f"/sys/class/pwm/{c}" for c in sorted(os.listdir("/sys/class/pwm"))
                     if int(open(f"/sys/class/pwm/{c}/npwm").read()) >= 2), None)
        if chip is None:
            raise OSError("no 2-channel pwmchip")
        self.ch = {}
        for gpio, n in ((PAN_GPIO, 0), (TILT_GPIO, 1)):
            path = f"{chip}/pwm{n}"
            if not os.path.isdir(path):
                self._w(f"{chip}/export", n)
                for _ in range(50):
                    if os.access(f"{path}/period", os.W_OK):
                        break
                    time.sleep(0.02)
            self._w(f"{path}/period", PERIOD_NS)
            self.ch[gpio] = path
        self.name = f"donanim PWM ({chip})"

    @staticmethod
    def _w(path, val):
        with open(path, "w") as f:
            f.write(str(val))

    def write_us(self, gpio, us):
        self._w(f"{self.ch[gpio]}/duty_cycle", us * 1000)
        self._w(f"{self.ch[gpio]}/enable", 1)

    def release(self, gpio):
        self._w(f"{self.ch[gpio]}/enable", 0)

class LgpioPwm:
    def __init__(self):
        import lgpio
        self.lg = lgpio
        self.h = lgpio.gpiochip_open(0)
        for g in (PAN_GPIO, TILT_GPIO):
            lgpio.gpio_claim_output(self.h, g)
        self.name = "lgpio yazilim PWM"

    def write_us(self, gpio, us):
        self.lg.tx_servo(self.h, gpio, us, 50)

    def release(self, gpio):
        self.lg.tx_servo(self.h, gpio, 0)

class PanTilt:
    def __init__(self, pwm):
        self.pwm = pwm
        self.pan = self.tilt = 90.0
        self.attached = False
        self.abort = threading.Event()
        self.write()

    def write(self):
        self.pwm.write_us(PAN_GPIO, angle_to_us(self.pan, PAN_GPIO))
        self.pwm.write_us(TILT_GPIO, angle_to_us(self.tilt, TILT_GPIO))
        self.attached = True

    def release(self):
        self.pwm.release(PAN_GPIO)
        self.pwm.release(TILT_GPIO)
        self.attached = False

    def move_to(self, p, t):
        p = min(max(p, PAN_MIN), PAN_MAX)
        t = min(max(t, TILT_MIN), TILT_MAX)
        p0, t0 = self.pan, self.tilt
        steps = int(max(abs(p - p0), abs(t - t0)))
        for i in range(1, steps + 1):
            if self.abort.is_set():
                return
            self.pan = p0 + (p - p0) * i / steps
            self.tilt = t0 + (t - t0) * i / steps
            self.write()
            time.sleep(STEP_S)
        self.pan, self.tilt = p, t
        self.write()

    def pause(self, s):
        self.abort.wait(s)

    def status(self):
        print(f"pan={self.pan:.0f} ({angle_to_us(self.pan, PAN_GPIO)} us)  "
              f"tilt={self.tilt:.0f} ({angle_to_us(self.tilt, TILT_GPIO)} us)  "
              f"servolar {'bagli' if self.attached else 'birakildi'}", flush=True)

def run_pattern(pt, cmd):
    if cmd == "a":
        while not pt.abort.is_set():
            pt.move_to(PAN_MIN, TILT_MIN)
            pt.pause(0.2)
            pt.move_to(PAN_MAX, TILT_MAX)
            pt.pause(0.2)
    elif cmd == "1":
        for p in (PAN_MIN, PAN_MAX, 90):
            pt.move_to(p, pt.tilt)
            pt.pause(0.3)
    elif cmd == "2":
        for t in (TILT_MIN, TILT_MAX, 90):
            pt.move_to(pt.pan, t)
            pt.pause(0.3)
    elif cmd == "3":
        for p, t in ((45, 50), (135, 50), (135, 130), (45, 130), (45, 50), (90, 90)):
            pt.move_to(p, t)
            pt.pause(0.2)
    elif cmd == "5":
        pt.move_to(130, 90)
        for deg in range(0, 721, 3):
            if pt.abort.is_set():
                break
            a = math.radians(deg)
            pt.move_to(90 + 40 * math.cos(a), 90 + 40 * math.sin(a))
        pt.move_to(90, 90)

def main():
    try:
        pwm = HwPwm()
    except OSError as e:
        print(f"Donanim PWM yok ({e}); lgpio'ya geciliyor. "
              "Titresiz calisma icin dokumandaki dtoverlay satirini ekle.")
        pwm = LgpioPwm()
    pt = PanTilt(pwm)
    print(f"RPi pan-tilt test hazir [{pwm.name}] pan=GPIO12 (pin 32), tilt=GPIO13 (pin 33)")
    print(__doc__.split("Açılışta")[1].split("\n", 1)[1], flush=True)

    worker = None
    auto = False

    def start(cmd):
        nonlocal worker
        pt.abort.clear()
        worker = threading.Thread(target=lambda: (run_pattern(pt, cmd), pt.status()), daemon=True)
        worker.start()

    def stop():
        pt.abort.set()
        if worker:
            worker.join()

    start("a")
    auto = True
    try:
        for line in sys.stdin:
            parts = line.split()
            if not parts:
                continue
            cmd, arg = parts[0], parts[1:]
            stop()
            if cmd == "q":
                break
            if cmd == "a":
                auto = not auto
                print(f"> surekli supurme {'acik' if auto else 'kapali'}")
                if auto:
                    start("a")
                continue
            auto = False
            if cmd in ("1", "2", "3", "5"):
                start(cmd)
            elif cmd == "c":
                pt.abort.clear()
                pt.move_to(90, 90)
                pt.status()
            elif cmd in ("p", "t") and arg:
                pt.abort.clear()
                v = float(arg[0])
                pt.move_to(v, pt.tilt) if cmd == "p" else pt.move_to(pt.pan, v)
                pt.status()
            elif cmd == "r":
                pt.release()
                print("> servolar birakildi")
            elif cmd == "s":
                pt.status()
            elif cmd in ("h", "?"):
                print(__doc__)
            else:
                print(f"? bilinmeyen komut: {line.strip()} (h = yardim)")
    except KeyboardInterrupt:
        stop()
    pt.release()

if __name__ == "__main__":
    main()
