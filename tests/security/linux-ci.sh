#!/usr/bin/env bash
# Run only on an isolated Linux test worker as a non-root user.
# Requires a disposable D-Bus session (dbus-run-session), secret-tool, gnome-keyring, openssl and PostgreSQL binaries.
set -euo pipefail
export PATH="${WAREHOUSE_PG_BIN:?}:$PATH"
tmp=$(mktemp -d)
export XDG_DATA_HOME="$tmp/userdata" XDG_RUNTIME_DIR="$tmp/runtime" XDG_CONFIG_HOME="$tmp/config"
mkdir -m 700 "$XDG_DATA_HOME" "$XDG_RUNTIME_DIR" "$XDG_CONFIG_HOME"
export GNOME_KEYRING_CONTROL="$tmp/keyring"
cleanup() {
  pg_ctl -D "$tmp/data" -m fast stop >/dev/null 2>&1 || true
  rm -rf -- "$tmp"
}
trap cleanup EXIT
export WAREHOUSE_SECRET_TEST_TARGET="warehouse-fixture-$$"
printf 'fixture-keyring' | gnome-keyring-daemon --unlock --components=secrets >/dev/null
gnome-keyring-daemon --start --components=secrets >/dev/null
printf 'fixture-only-database-password' | secret-tool store --label=fixture application warehouse-inventory target "$WAREHOUSE_SECRET_TEST_TARGET"

export WAREHOUSE_TLS_TEST_CA="$tmp/ca.crt" WAREHOUSE_TLS_TEST_PORT=55435
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=Warehouse-test-CA -keyout "$tmp/ca.key" -out "$tmp/ca.crt" 2>/dev/null
export PGPASSWORD=$(openssl rand -hex 32)
initdb -D "$tmp/data" -U warehouse_owner --auth=scram-sha-256 --pwfile=<(printf '%s\n' "$PGPASSWORD") >/dev/null
openssl req -newkey rsa:2048 -nodes -subj /CN=localhost -keyout "$tmp/data/server.key" -out "$tmp/server.csr" 2>/dev/null
chmod 600 "$tmp/data/server.key"
printf 'subjectAltName=DNS:localhost\nextendedKeyUsage=serverAuth\n' >"$tmp/ext"
openssl x509 -req -in "$tmp/server.csr" -CA "$tmp/ca.crt" -CAkey "$tmp/ca.key" -CAcreateserial -days 1 -extfile "$tmp/ext" -out "$tmp/data/server.crt"
printf "\nssl=on\nport=55435\nlisten_addresses='127.0.0.1'\nunix_socket_directories=''\n" >>"$tmp/data/postgresql.conf"
pg_ctl -D "$tmp/data" -l "$tmp/pg.log" start
admin=(psql -X -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 55435 -U warehouse_owner)
"${admin[@]}" -d postgres -c 'CREATE DATABASE warehouse_security'
"${admin[@]}" -d postgres -c "CREATE ROLE inventory_client LOGIN PASSWORD 'fixture-database-password'"
export WAREHOUSE_PG_DATABASE=warehouse_security WAREHOUSE_PG_HOST=localhost WAREHOUSE_PG_PORT=55435 WAREHOUSE_PG_USER=warehouse_owner WAREHOUSE_PG_CA="$tmp/ca.crt"
printf '%s' "$PGPASSWORD" | secret-tool store --label=fixture-owner application warehouse-inventory target 'warehouse-inventory/localhost:55435/warehouse_security/warehouse_owner'
dotnet run --project src/Warehouse.Desktop -c Release -- --migrate postgres
"${admin[@]}" -d warehouse_security -f docs/runtime-grants.sql
unset PGPASSWORD
dotnet test Warehouse.sln -c Release
