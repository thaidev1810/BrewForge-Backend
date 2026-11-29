#!/usr/bin/env bash
# Chạy trên server:  ./deploy.sh        (chạy lại để cập nhật model hoặc code)
set -euo pipefail
cd "$(dirname "$0")"

command -v docker >/dev/null || { echo "Chưa có Docker: https://docs.docker.com/engine/install/"; exit 1; }
docker compose version >/dev/null || { echo "Thiếu plugin docker compose"; exit 1; }

if [ ! -f .env ]; then
  (umask 077; printf 'MODEL_API_KEY=%s\nDOMAIN=\nPUBLIC_IP=%s\nIP_PORT=80\nENABLE_DOCS=0\n' \
    "$(od -An -N32 -tx1 /dev/urandom | tr -d ' \n')" "${PUBLIC_IP:-}" > .env)
  echo "Đã tạo .env với API key mới."
fi
chmod 600 .env
setting() { sed -n "s/^$1=//p" .env | tail -n 1; }
domain=$(setting DOMAIN)
public_ip=$(setting PUBLIC_IP)
ip_port=$(setting IP_PORT); ip_port=${ip_port:-80}
profile=()
if [ -n "$domain" ]; then
  profile=(--profile https)
elif [ -n "$public_ip" ]; then
  profile=(--profile ip)
  if [ ! -f certs/cert.pem ] || ! openssl x509 -in certs/cert.pem -noout -checkip "$public_ip" | grep -q 'does match'; then
    mkdir -p certs
    (umask 077; openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 3650 \
      -keyout certs/key.pem -out certs/cert.pem -subj "/CN=$public_ip" -addext "subjectAltName=IP:$public_ip" 2>/dev/null)
    echo "Đã tạo chứng chỉ tự ký cho $public_ip."
  fi
fi

docker compose ${profile[@]+"${profile[@]}"} up -d --build --wait

echo "Gọi thử API..."
docker compose exec -T api python - <<'PY'
import json, os, urllib.request
body = {"items": [{"recipeCode": "PL01", "branchCode": "B01", "isWeekend": False}]}
request = urllib.request.Request("http://127.0.0.1:8000/v1/demand", json.dumps(body).encode(),
    {"Content-Type": "application/json", "X-API-Key": os.environ["MODEL_API_KEY"]})
reply = json.load(urllib.request.urlopen(request, timeout=10))
assert reply["results"][0]["ok"], reply
print("OK - model", reply["modelVersion"], "-> PL01:", reply["results"][0]["predictedCups"], "ly")
PY

if [ -n "$domain" ]; then
  echo "Địa chỉ: https://$domain   (thử: curl https://$domain/health)"
elif [ -n "$public_ip" ]; then
  # thử đúng đường HTTPS với đúng chứng chỉ, đi vòng qua 127.0.0.1
  curl -fs --retry 10 --retry-delay 1 --retry-all-errors --cacert certs/cert.pem \
    --connect-to "$public_ip:$ip_port:127.0.0.1:$ip_port" "https://$public_ip:$ip_port/health" \
    || { echo "HTTPS chưa trả lời, xem: docker compose --profile ip logs caddy-ip"; exit 1; }; echo
  echo "Địa chỉ: https://$public_ip:$ip_port"
  echo "Vân tay chứng chỉ (ModelApi:CertificateSha256 ở backend):"
  openssl x509 -in certs/cert.pem -noout -fingerprint -sha256 | cut -d= -f2 | tr -d ':'
else
  echo "Địa chỉ: http://127.0.0.1:8000 (chỉ trong server). Muốn gọi từ máy khác: điền DOMAIN trong .env rồi chạy lại."
fi
echo "API key: xem dòng MODEL_API_KEY trong file .env"
