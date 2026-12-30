#!/usr/bin/env bash
# Create a local CA and one server certificate; never disable client certificate validation.
set -euo pipefail
if [[ $EUID != 0 || $# == 0 ]]; then
  echo "Aufruf: sudo bash setup-https.sh <DNS-Name oder IP> [weitere DNS-Namen/IPs]" >&2
  exit 1
fi
command -v openssl >/dev/null || { echo "openssl fehlt." >&2; exit 1; }
systemctl cat lanlauncher-pi.service | grep -F 'EnvironmentFile=-/etc/lanlauncher/https.env' >/dev/null ||
  { echo "Bitte zuerst das aktuelle update-pi.sh ausführen." >&2; exit 1; }
BASE=/etc/lanlauncher
TLS_DIR="$BASE/tls"
ENV_FILE="$BASE/https.env"
if [[ -e "$TLS_DIR" || -e "$ENV_FILE" || -L "$TLS_DIR" || -L "$ENV_FILE" ]]; then
  echo "TLS-Konfiguration existiert bereits; wird nicht überschrieben." >&2
  exit 1
fi
# Parse only literal IPs and DNS names, never arbitrary OpenSSL configuration.
SAN="$(python3 - "$@" <<'PY'
import ipaddress
import re
import sys
entries = ["IP:127.0.0.1", "DNS:localhost"]
for name in sys.argv[1:]:
    try:
        entries.append("IP:" + str(ipaddress.ip_address(name)))
        continue
    except ValueError:
        pass
    if not name or len(name) > 253 or not all(
        re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label)
        for label in name.split(".")
    ):
        sys.exit("Ungültiger DNS-Name oder IP-Adresse.")
    entries.append("DNS:" + name)
print(",".join(dict.fromkeys(entries)))
PY
)"
umask 077
WORK="$(mktemp -d "$BASE/.tls-XXXXXXXX")"
trap 'rm -rf -- "$WORK"' EXIT
openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 3650 \
  -keyout "$WORK/ca.key" -out "$WORK/ca.crt" -subj '/CN=LAN Launcher Local CA' \
  -addext 'basicConstraints=critical,CA:TRUE,pathlen:0' \
  -addext 'keyUsage=critical,keyCertSign,cRLSign'
openssl req -new -newkey rsa:2048 -nodes -sha256 -keyout "$WORK/server.key" \
  -out "$WORK/server.csr" -subj '/CN=LAN Launcher Server'
printf '%s\n' 'basicConstraints=critical,CA:FALSE' 'keyUsage=critical,digitalSignature,keyEncipherment' \
  'extendedKeyUsage=serverAuth' "subjectAltName=$SAN" > "$WORK/server.ext"
openssl x509 -req -sha256 -days 825 -in "$WORK/server.csr" -CA "$WORK/ca.crt" \
  -CAkey "$WORK/ca.key" -CAcreateserial -out "$WORK/server.crt" -extfile "$WORK/server.ext"
openssl verify -purpose sslserver -CAfile "$WORK/ca.crt" "$WORK/server.crt"
install -d -o root -g lanlauncher-nas -m 750 "$TLS_DIR"
install -o root -g root -m 600 "$WORK/ca.key" "$WORK/ca.srl" "$TLS_DIR/"
install -o root -g lanlauncher-nas -m 640 "$WORK/server.key" "$TLS_DIR/server.key"
install -o root -g lanlauncher-nas -m 644 "$WORK/server.crt" "$WORK/ca.crt" "$TLS_DIR/"
cat > "$WORK/https.env" <<EOF
LANLAUNCHER_TLS_CERT=$TLS_DIR/server.crt
LANLAUNCHER_TLS_KEY=$TLS_DIR/server.key
LANLAUNCHER_HTTPS_PORT=8443
EOF
install -o root -g root -m 600 "$WORK/https.env" "$ENV_FILE"
started=false
if systemctl restart lanlauncher-pi.service; then
  sleep 2
  if systemctl is-active --quiet lanlauncher-pi.service; then started=true; fi
fi
if [[ "$started" != true ]]; then
  mv "$ENV_FILE" "$ENV_FILE.disabled"
  systemctl restart lanlauncher-pi.service || true
  echo "HTTPS-Start fehlgeschlagen. Konfiguration deaktiviert; Zertifikate bleiben erhalten." >&2
  exit 1
fi
echo "HTTPS-Port: 8443 (zusätzlich zu HTTP 8080)."
echo "Öffentliches CA-Zertifikat: $TLS_DIR/ca.crt — nur diese Datei an Clients geben."
echo "CA-Fingerabdruck (SHA256):"
openssl x509 -in "$TLS_DIR/ca.crt" -noout -fingerprint -sha256
echo "SHA256 der öffentlichen CA-Datei (für Get-FileHash unter Windows):"
sha256sum "$TLS_DIR/ca.crt"
