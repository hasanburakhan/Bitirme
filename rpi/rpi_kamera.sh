#!/usr/bin/env bash
set -eo pipefail

TARGET=""; PORT=5000; W=1280; H=720; FPS=30; INTRA=15; ROT=180; BITRATE=4000000
MODE=tcp; ACTION=stream
while [ $# -gt 0 ]; do
  case "$1" in
    --kur)       ACTION=install ;;
    --servis)    ACTION=service ;;
    --kontrol)   ACTION=check; [[ "${2:-}" != -* && -n "${2:-}" ]] && { TARGET=$2; shift; } ;;
    --udp)       MODE=udp; TARGET=${2:?--udp için hedef gerekli}; shift ;;
    --port)      PORT=$2; shift ;;
    --genislik)  W=$2; shift ;;
    --yukseklik) H=$2; shift ;;
    --fps)       FPS=$2; shift ;;
    --intra)     INTRA=$2; shift ;;
    --donus)     ROT=$2; shift ;;
    --bitrate)   BITRATE=$2; shift ;;
    -h|--help)   sed -n '2,11p' "$0"; exit 0 ;;
    *)           echo "Bilinmeyen seçenek: $1 (yardım: $0 -h)"; exit 1 ;;
  esac
  shift
done

if [ "$ACTION" = install ]; then
  if ! command -v tailscale >/dev/null; then
    echo "== Tailscale kuruluyor"
    curl -fsSL https://tailscale.com/install.sh | sh
  fi
  sudo systemctl enable --now tailscaled
  if ! command -v rpicam-vid >/dev/null && ! command -v libcamera-vid >/dev/null; then
    echo "== rpicam-apps kuruluyor"
    sudo apt-get update -qq && sudo apt-get install -y rpicam-apps || sudo apt-get install -y libcamera-apps
  fi
  if ! tailscale status >/dev/null 2>&1; then
    echo "== Tailnet'e katıl: çıkan bağlantıyı tarayıcıda aç (Windows ile AYNI hesap)"
    sudo tailscale up --hostname="${TS_HOSTNAME:-etukendk}"
  fi
  tailscale status
  echo "== Tamam. Bu RPi: $(hostname) / $(tailscale ip -4)"
  echo "   Yayın: $0   (Unity'de url: tcp://$(hostname):$PORT)"
  exit 0
fi

command -v tailscale >/dev/null || { echo "!! Tailscale yok: önce $0 --kur"; exit 1; }
tailscale status >/dev/null 2>&1 || { echo "!! Tailscale bağlı değil: sudo tailscale up"; exit 1; }
MYIP=$(tailscale ip -4 | head -n1)
echo "== Bu RPi: $(hostname), Tailscale IP $MYIP"
if [ -n "$TARGET" ]; then
  if [[ ! "$TARGET" =~ ^[0-9.]+$ ]]; then
    IP=$(tailscale ip -4 "$TARGET" 2>/dev/null | head -n1)
    [ -n "$IP" ] || { echo "!! '$TARGET' tailnet'te bulunamadı (tailscale status)"; exit 1; }
  else
    IP=$TARGET
  fi
  IFS=. read -r a b _ _ <<<"$IP"
  if [ "$a" != 100 ] || [ "$b" -lt 64 ] || [ "$b" -gt 127 ]; then
    echo "!! $IP bir Tailscale adresi değil (100.64-127.x.x). Görüntü Tailscale'den GEÇMEZ."
  fi
  if PING=$(tailscale ping -c 3 --timeout 3s "$IP" 2>&1); then
    echo "$PING" | tail -n1
    echo "$PING" | grep -q 'via DERP' && echo "!! Bağlantı DERP rölesinden geçiyor (doğrudan değil): gecikme yüksek olabilir. UDP 41641'i açmayı dene."
  else
    echo "!! tailscale ping cevapsız: hedef çevrim dışı olabilir"; echo "$PING" | tail -n2
  fi
fi
if [ "$MODE" = udp ]; then
  DEV=$(ip route get "$IP" 2>/dev/null | grep -o 'dev [^ ]*' | cut -d' ' -f2)
  MTU=$(cat "/sys/class/net/${DEV:-tailscale0}/mtu" 2>/dev/null || echo "?")
  echo "== UDP hedef $IP:$PORT, arayüz ${DEV:-?} (MTU $MTU)"
  echo "   Not: ham UDP modunda kare 64 kB'lık datagramlarla gider; MTU $MTU'te her biri ~50 parçaya bölünür ve"
  echo "   tek parça kaybı tüm datagramı düşürür. Görüntüde bozulma görürsen TCP moduna (varsayılan) geç."
fi
[ "$ACTION" = check ] && exit 0

if [ "$ACTION" = service ]; then
  SELF=$(readlink -f "$0")
  ARGS="--port $PORT --genislik $W --yukseklik $H --fps $FPS --intra $INTRA --donus $ROT --bitrate $BITRATE"
  [ "$MODE" = udp ] && ARGS="--udp $IP $ARGS"
  sudo tee /etc/systemd/system/rpi-kamera.service >/dev/null <<UNIT
[Unit]
Description=RPi kamera H.264 ($MODE :$PORT, Tailscale, vr_command)
After=network-online.target tailscaled.service
Wants=network-online.target tailscaled.service

[Service]
User=$USER
ExecStart=$SELF $ARGS
Restart=always
RestartSec=2

[Install]
WantedBy=multi-user.target
UNIT
  sudo systemctl daemon-reload
  sudo systemctl enable --now rpi-kamera.service
  sudo systemctl restart rpi-kamera.service
  echo "== Servis kuruldu: systemctl status rpi-kamera | journalctl -u rpi-kamera -f"
  exit 0
fi

CAM=$(command -v rpicam-vid || command -v libcamera-vid || true)
[ -n "$CAM" ] || { echo "!! rpicam-vid / libcamera-vid yok (sudo apt install rpicam-apps)"; exit 1; }
CAM_ARGS=(-t 0 --width "$W" --height "$H" --framerate "$FPS" --codec h264 --inline --intra "$INTRA"
          --bitrate "$BITRATE" --nopreview --rotation "$ROT" --flush)

if [ "$MODE" = udp ]; then
  echo "== UDP yayını: $(basename "$CAM") ${W}x${H}@${FPS} → $IP:$PORT  (Unity url: udp://0.0.0.0:$PORT)"
  exec "$CAM" "${CAM_ARGS[@]}" -o "udp://$IP:$PORT"
fi

echo "== TCP sunucusu: tcp://$(hostname):$PORT  ($MYIP)  ${W}x${H}@${FPS}, Ctrl+C ile dur"
trap 'echo; echo "== durduruldu"; exit 0' INT TERM
while true; do
  echo "   [$(date +%T)] bağlantı bekleniyor..."
  "$CAM" "${CAM_ARGS[@]}" --listen -o "tcp://0.0.0.0:$PORT" 2>&1 | grep -vE '^#[0-9]+ ' || true
  echo "   [$(date +%T)] istemci ayrıldı"
  sleep 0.5
done
