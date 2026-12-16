#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
fixture=$(mktemp -d)
broker="climate-mqtt-tls-$(basename "$fixture" | tr '[:upper:]' '[:lower:]')"
image=eclipse-mosquitto:2.0.20
device=34dc064a-ebde-442f-8daf-45d0bfa78f09
topic="climate-hub/v1/test/$device/telemetry/environment"

cleanup() {
  docker rm -f "$broker" >/dev/null 2>&1 || true
  rm -rf "$fixture"
}
trap cleanup EXIT

# The disposable certificate is trusted only by the test client.
MSYS2_ARG_CONV_EXCL=/CN=localhost openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=localhost \
  -addext subjectAltName=DNS:localhost -keyout "$fixture/server.key" \
  -out "$fixture/server.crt" 2>/dev/null

mount_root=$root
mount_fixture=$fixture
passwd_user=(--user "$(id -u):$(id -g)")
if command -v cygpath >/dev/null; then
  mount_root=$(cygpath -am "$root")
  mount_fixture=$(cygpath -am "$fixture")
  export MSYS_NO_PATHCONV=1
  passwd_user=()
fi

docker run --rm "${passwd_user[@]}" --entrypoint mosquitto_passwd -v "$mount_fixture:/fixture" "$image" \
  -c -b /fixture/passwd "$device" fixture-password
docker run -d --name "$broker" --entrypoint /bin/sh \
  -v "$mount_root/mosquitto.tls.conf:/mosquitto/config/mosquitto.conf:ro" \
  -v "$mount_root/mosquitto.prod.conf:/mosquitto/base/production.conf:ro" \
  -v "$mount_root/mosquitto.acl:/mosquitto/config/mosquitto.acl:ro" \
  -v "$mount_fixture:/fixture:ro" "$image" -ec '
    mkdir -p /mosquitto/tls
    cp /fixture/passwd /mosquitto/config/mosquitto.passwd
    cp /fixture/server.crt /fixture/server.key /mosquitto/tls/
    chown mosquitto:mosquitto /mosquitto/config/mosquitto.passwd /mosquitto/tls/server.key
    chmod 600 /mosquitto/config/mosquitto.passwd /mosquitto/tls/server.key
    chmod 644 /mosquitto/tls/server.crt
    exec mosquitto -c /mosquitto/config/mosquitto.conf
  ' >/dev/null

publish=(docker exec "$broker" mosquitto_pub -h localhost -V mqttv5 -q 1 -t "$topic" -m smoke)
tls=(-p 8883 --cafile /mosquitto/tls/server.crt)
auth=(-u "$device" -P fixture-password)
for _ in {1..15}; do
  if "${publish[@]}" "${tls[@]}" "${auth[@]}"; then break; fi
  sleep 1
done
"${publish[@]}" "${tls[@]}" "${auth[@]}" || { docker logs "$broker"; exit 1; }
"${publish[@]}" -p 1883 "${auth[@]}"
if anonymous_output=$("${publish[@]}" "${tls[@]}" 2>&1); then
  echo 'TLS listener accepted an unauthenticated connection' >&2
  exit 1
fi
if [[ "$anonymous_output" != *'Not authorized'* ]]; then
  printf 'Expected an authentication rejection, got: %s\n' "$anonymous_output" >&2
  exit 1
fi
echo 'MQTT TLS smoke test passed: authenticated TLS and internal connections work; anonymous TLS is rejected.'
