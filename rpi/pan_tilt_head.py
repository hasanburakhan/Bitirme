#!/usr/bin/env python3

import argparse
import hashlib
import hmac
import json
import os
import socket
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from pan_tilt_servo import (PAN_GPIO, PAN_MAX, PAN_MIN, TILT_GPIO, TILT_MAX, TILT_MIN,
                            HwPwm, LgpioPwm, PanTilt)

class PixhawkPwm:

    def __init__(self, cihaz, kanallar):
        from pymavlink import mavutil
        self.mavutil = mavutil
        self.m = mavutil.mavlink_connection(cihaz, baud=115200)
        if self.m.wait_heartbeat(timeout=10) is None:
            raise OSError(f"Pixhawk heartbeat yok ({cihaz})")
        self.kanal = {PAN_GPIO: kanallar[0], TILT_GPIO: kanallar[1]}
        self.son = {}
        self.name = f"Pixhawk {cihaz} SERVO{kanallar[0]}/{kanallar[1]}"

    def bosalt(self):
        while self.m.recv_msg() is not None:
            pass

    def write_us(self, gpio, us):
        self.bosalt()
        ch = self.kanal[gpio]
        if self.son.get(ch) == us:
            return
        self.son[ch] = us
        self.m.mav.command_long_send(self.m.target_system, self.m.target_component,
                                     self.mavutil.mavlink.MAV_CMD_DO_SET_SERVO, 0, ch, us, 0, 0, 0, 0, 0)

    def release(self, gpio):
        pass

VARSAYILAN_ANAHTAR = "vrcmd-anahtar-degistir"
OLU_BANT_DERECE = 0.5
SESSIZ_UYARI_S = 2.0
SEQ_SIFIRLAMA_S = 3.0

def adim_hesapla(mevcut, hedef, alpha, max_hiz, dt):
    a = min(max(alpha, 0.01), 1.0)
    yeni = mevcut + (hedef - mevcut) * a
    if max_hiz > 0.0 and dt > 0.0:
        en_cok = max_hiz * dt
        fark = yeni - mevcut
        if fark > en_cok:
            yeni = mevcut + en_cok
        elif fark < -en_cok:
            yeni = mevcut - en_cok
    return yeni

def coz(veri, anahtar):
    try:
        metin = veri.decode("utf-8")
        bas, govde = metin.split("\n", 1)
        sihir, imza = bas.split(" ", 1)
    except (UnicodeDecodeError, ValueError):
        return None
    if sihir != "VRC1":
        return None
    beklenen = hmac.new(anahtar.encode(), govde.encode(), hashlib.sha256).hexdigest()
    if not hmac.compare_digest(imza.strip(), beklenen):
        return None
    try:
        return json.loads(govde)
    except ValueError:
        return None

def servis_kur(argv):
    yol = os.path.abspath(__file__)
    args = " ".join(a for a in argv if a != "--servis")
    birim = f"""[Unit]
Description=vr_command kafa hareketiyle pan-tilt
After=network-online.target tailscaled.service

[Service]
ExecStart=/usr/bin/python3 -u {yol} {args}
Restart=always
RestartSec=2

[Install]
WantedBy=multi-user.target
"""
    with open("/etc/systemd/system/pan-tilt-head.service", "w") as f:
        f.write(birim)
    subprocess.run(["systemctl", "daemon-reload"], check=True)
    subprocess.run(["systemctl", "enable", "--now", "pan-tilt-head"], check=True)
    print("Kuruldu: pan-tilt-head.service (journalctl -u pan-tilt-head -f)")

def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=4300)
    ap.add_argument("--anahtar", default=os.environ.get("PAN_TILT_KEY", VARSAYILAN_ANAHTAR))
    ap.add_argument("--pan-ters", action="store_true", help="pan yönünü ters çevir")
    ap.add_argument("--tilt-ters", action="store_true", help="tilt yönünü ters çevir")
    ap.add_argument("--servis", action="store_true", help="systemd servisi olarak kur")
    ap.add_argument("--pixhawk", metavar="CIHAZ", nargs="?", const="auto",
                    help="servoları USB'deki Pixhawk üzerinden sür (varsayılan: /dev/serial/by-id/*Pixhawk*-if00)")
    ap.add_argument("--px-kanallar", default="14,15",
                    help="pan,tilt mantıksal kanallarının SERVO numaraları (varsayılan 14,15 = FMU pin 6,7)")
    ap.add_argument("--yumusatma", type=float, default=0.35,
                    help="EMA yumuşatma katsayısı (0 < a <= 1; 1.0 = yumuşatma kapalı, varsayılan 0.35)")
    ap.add_argument("--max-hiz", type=float, default=150.0,
                    help="en yüksek servo açısal hızı (derece/sn; 0 = sınırsız, varsayılan 150)")
    a = ap.parse_args()
    if a.servis:
        servis_kur(sys.argv[1:])
        return

    if a.pixhawk:
        cihaz = a.pixhawk
        if cihaz == "auto":
            import glob
            bul = sorted(glob.glob("/dev/serial/by-id/*ArduPilot*-if00"))
            cihaz = bul[0] if bul else "/dev/ttyACM0"
        pwm = PixhawkPwm(cihaz, [int(k) for k in a.px_kanallar.split(",")])
    else:
        try:
            pwm = HwPwm()
        except OSError as e:
            print(f"Donanim PWM yok ({e}); lgpio'ya geciliyor.")
            pwm = LgpioPwm()
    pt = PanTilt(pwm)
    sp = -1 if a.pan_ters else 1
    st = -1 if a.tilt_ters else 1

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("0.0.0.0", a.port))
    sock.settimeout(0.5)
    print(f"pan-tilt kafa takibi: UDP {a.port} dinleniyor [{pwm.name}]", flush=True)

    son_seq = -1
    son_paket = 0.0
    son_yazma_t = time.monotonic()
    filtre_pan, filtre_tilt = 90.0, 90.0
    gonderen = None
    sessiz_yazildi = True
    sayac, sayac_t, reddedilen = 0, time.monotonic(), 0
    try:
        while True:
            try:
                veri, adres = sock.recvfrom(2048)
            except socket.timeout:
                veri = None
            simdi = time.monotonic()
            if simdi - sayac_t >= 10 and (sayac or reddedilen):
                print(f"  son 10 sn: {sayac} paket ({sayac / (simdi - sayac_t):.0f}/s), "
                      f"{reddedilen} reddedildi, pan={pt.pan:.0f} tilt={pt.tilt:.0f}", flush=True)
                sayac, sayac_t, reddedilen = 0, simdi, 0
            if veri is None:
                if isinstance(pwm, PixhawkPwm):
                    pwm.bosalt()
                if not sessiz_yazildi and simdi - son_paket > SESSIZ_UYARI_S:
                    print("  paket gelmiyor, konum korunuyor", flush=True)
                    sessiz_yazildi = True
                continue
            m = coz(veri, a.anahtar)
            if m is None:
                reddedilen += 1
                continue
            seq = int(m.get("seq", 0))
            if seq <= son_seq and simdi - son_paket < SEQ_SIFIRLAMA_S:
                continue
            son_seq, son_paket = seq, simdi
            if sessiz_yazildi or adres[0] != gonderen:
                print(f"  {adres[0]} bağlandı", flush=True)
                gonderen, sessiz_yazildi = adres[0], False
            sayac += 1
            if m.get("t") == "pt_center":
                filtre_pan, filtre_tilt = 90.0, 90.0
                pt.pan, pt.tilt = 90.0, 90.0
                son_yazma_t = simdi
                pt.write()
                print("  ortala", flush=True)
                continue
            if m.get("t") != "pt":
                continue
            hedef_pan = min(max(90 + sp * float(m["yaw"]), PAN_MIN), PAN_MAX)
            hedef_tilt = min(max(90 + st * float(m["pitch"]), TILT_MIN), TILT_MAX)
            dt = min(max(simdi - son_yazma_t, 0.005), 0.25)
            son_yazma_t = simdi
            filtre_pan = adim_hesapla(filtre_pan, hedef_pan, a.yumusatma, a.max_hiz, dt)
            filtre_tilt = adim_hesapla(filtre_tilt, hedef_tilt, a.yumusatma, a.max_hiz, dt)
            if abs(filtre_pan - pt.pan) >= OLU_BANT_DERECE or abs(filtre_tilt - pt.tilt) >= OLU_BANT_DERECE:
                pt.pan, pt.tilt = filtre_pan, filtre_tilt
                pt.write()
    except KeyboardInterrupt:
        pass
    pt.release()

if __name__ == "__main__":
    main()
