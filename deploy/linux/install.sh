#!/usr/bin/env bash
# Installs (or updates) Trion Control Panel on Linux as two systemd services, as plans/linux-install.md lays out:
#   trion-agent.service   root (group trion): packages, repositories, services, game servers
#   trion-web.service     user trion: the panel, http://<this machine>:<port>
#
#   From the install package (TrionSetup-X-linux.tar.gz, unpacked): sudo bash install.sh [options]
#   sudo ./install.sh --web TrionWeb-X-linux.tar.gz --agent <folder or .tar.gz with Trion.Agent> [options]
#
#   --web PATH        Trion.Web: the release archive (TrionWeb-X-linux.tar.gz) or a folder with Trion.Web in it
#                     (default: the TrionWeb-*-linux.tar.gz next to this script)
#   --agent PATH      Trion.Agent: a folder or .tar.gz with Trion.Agent in it (default: agent/ next to this script)
#   --port N          the panel's port (default 57001; an update keeps the one set before)
#   --lan CIDR        open the port in ufw (when it is on) for this network only, e.g. 192.168.1.0/24
#   --env KEY=VALUE   an extra line for /etc/trion/environment (repeatable), e.g. Phoenix__Backend=beta
#                     (without --port and --env an existing /etc/trion/environment is kept as it is)
#   --no-start        install and enable, but do not start (images, or to look before the first start)
#   --uninstall       remove the services and programs; /var/lib/trion (settings, repacks) stays
#
# Run again with new files to update: the services stop, the programs are replaced, the data stays.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
WEB=""; AGENT=""; PORT=57001; PORT_SET=0; LAN=""; START=1; UNINSTALL=0; EXTRA_ENV=()

die()  { echo "install.sh: $*" >&2; exit 1; }
step() { echo "==> $*"; }

while [ $# -gt 0 ]; do
    case "$1" in
        --web)       WEB="$2"; shift 2 ;;
        --agent)     AGENT="$2"; shift 2 ;;
        --port)      PORT="$2"; PORT_SET=1; shift 2 ;;
        --lan)       LAN="$2"; shift 2 ;;
        --env)       EXTRA_ENV+=("$2"); shift 2 ;;
        --no-start)  START=0; shift ;;
        --uninstall) UNINSTALL=1; shift ;;
        -h|--help)   sed -n '2,20p' "$0"; exit 0 ;;
        *)           die "unknown option $1 (--help)" ;;
    esac
done

[ "$(id -u)" -eq 0 ] || die "run it as root (sudo)."
[ -d /run/systemd/system ] || die "systemd is not running here; Trion's services need it."

# -- Uninstall (plans/linux-install.md section 10) ------------------------------------------------------------
if [ "$UNINSTALL" -eq 1 ]; then
    step "Removing Trion's services and programs (the data in /var/lib/trion stays)"
    systemctl disable --now trion-web trion-agent 2>/dev/null || true
    rm -f /etc/systemd/system/trion-web.service /etc/systemd/system/trion-agent.service \
          /etc/systemd/system/trion-web-updater@.service /etc/polkit-1/rules.d/50-trion-web-updater.rules
    systemctl daemon-reload
    rm -rf /opt/trion /etc/trion /var/log/trion
    echo "Done. Remove the data too with: rm -rf /var/lib/trion; userdel trion"
    exit 0
fi

# The install package carries both next to this script
if [ -z "$WEB" ]; then
    for f in "$HERE"/TrionWeb-*-linux.tar.gz; do [ -f "$f" ] && WEB="$f"; done
fi
[ -z "$AGENT" ] && [ -f "$HERE/agent/Trion.Agent" ] && AGENT="$HERE/agent"
[ -n "$WEB" ] && [ -n "$AGENT" ] || die "--web and --agent are needed (--help)."
[[ "$PORT" =~ ^[0-9]{2,5}$ ]] || die "--port must be a number."
for f in trion-agent.service trion-web.service trion-web-updater@.service trion-web-updater.rules; do
    [ -f "$HERE/$f" ] || die "$f is missing next to install.sh."
done

# Unpacks an archive, or copies a folder, into an empty target
put() { # source target program
    local src="$1" dst="$2" prog="$3"
    rm -rf "$dst"; mkdir -p "$dst"
    if [ -d "$src" ]; then cp -a "$src/." "$dst/"
    elif [[ "$src" == *.tar.gz || "$src" == *.tgz ]]; then tar -xzf "$src" -C "$dst" --no-same-owner
    else die "$src is neither a folder nor a .tar.gz"
    fi
    [ -f "$dst/$prog" ] || die "$prog is not in $src"
}

pkg_install() {
    if command -v apt-get >/dev/null; then DEBIAN_FRONTEND=noninteractive apt-get install -y -q "$@" >/dev/null
    elif command -v dnf >/dev/null; then dnf install -y -q "$@" >/dev/null
    elif command -v pacman >/dev/null; then pacman -S --noconfirm --needed "$@" >/dev/null
    fi
}

# -- What else runs here (section 7): Trion uses such servers, it does not install over them -------------------
for unit in mariadb mysql mysqld nginx; do
    systemctl is-active --quiet "$unit" 2>/dev/null && echo "    found: $unit is running (Trion uses it, it does not replace it)"
done

# -- User and group (section 1) ----------------------------------------------------------------------------------
step "User and group trion"
getent group trion >/dev/null || groupadd --system trion
id trion >/dev/null 2>&1 || useradd --system --gid trion --home-dir /var/lib/trion --shell /usr/sbin/nologin trion

# -- Programs (section 2): root-owned, nobody else may write ------------------------------------------------------
UPDATE=0
if systemctl list-unit-files trion-web.service >/dev/null 2>&1 && [ -d /opt/trion/web ]; then
    UPDATE=1; step "Stopping Trion for the update"
    systemctl stop trion-web trion-agent 2>/dev/null || true
fi
step "Programs in /opt/trion"
put "$WEB" /opt/trion/web Trion.Web
put "$AGENT" /opt/trion/agent Trion.Agent
chown -R root:root /opt/trion
chmod -R go-w /opt/trion
chmod 755 /opt/trion /opt/trion/web /opt/trion/agent
# Archives made on Windows lose the executable bit (section 6)
chmod 755 /opt/trion/web/Trion.Web /opt/trion/agent/Trion.Agent
[ -f /opt/trion/web/updater/Trion.Web.Updater ] && chmod 755 /opt/trion/web/updater/Trion.Web.Updater

# -- Settings for the web service (section 5) --------------------------------------------------------------------
# An update (Trion's self-update runs this script too) keeps what was set before, unless told otherwise
install -d -m 0750 -o root -g root /etc/trion
if [ -f /etc/trion/environment ] && [ "$PORT_SET" -eq 0 ] && [ "${#EXTRA_ENV[@]}" -eq 0 ]; then
    kept="$(sed -n 's/^ASPNETCORE_URLS=.*:\([0-9]\{2,5\}\)\/\{0,1\}$/\1/p' /etc/trion/environment | head -n 1)"
    [ -n "$kept" ] && PORT="$kept"
    step "/etc/trion/environment kept (port $PORT)"
else
    step "/etc/trion/environment (port $PORT)"
    {
        echo "# Written by install.sh; read by trion-web.service"
        echo "ASPNETCORE_URLS=http://0.0.0.0:$PORT"
        for line in "${EXTRA_ENV[@]}"; do echo "$line"; done
    } > /etc/trion/environment
fi
chmod 0640 /etc/trion/environment

# -- Data and the agent key (sections 2 and 3): the key exists before the agent starts ----------------------------
install -d -m 0755 -o trion -g trion /var/lib/trion
KEYFILE=/var/lib/trion/agent-secrets.json
# The folder belongs to user trion and this script is root: a link put there must never be written
# through or re-owned (it could point at /etc/shadow).
if [ -L "$KEYFILE" ] || { [ -e "$KEYFILE" ] && [ ! -f "$KEYFILE" ]; }; then
    die "$KEYFILE is not a plain file. Remove it and run the installer again."
fi
if [ ! -s "$KEYFILE" ]; then
    step "Agent key"
    KEY="$(head -c 32 /dev/urandom | base64 -w0)"
    # Created with its final owner and mode, never readable by others in between.
    # 0640 through the group: the agent (root, without CAP_DAC_OVERRIDE) reads it as group trion
    rm -f "$KEYFILE"
    printf '{"Agent":{"HmacSharedKey":"%s"}}\n' "$KEY" | install -m 0640 -o trion -g trion /dev/stdin "$KEYFILE"
fi
if [ -f "$KEYFILE" ] && [ ! -L "$KEYFILE" ]; then
    chown -h trion:trion "$KEYFILE"; chmod 0640 "$KEYFILE"
fi

# -- Units (section 4) --------------------------------------------------------------------------------------------
step "systemd units"
install -m 0644 "$HERE/trion-agent.service"         /etc/systemd/system/trion-agent.service
install -m 0644 "$HERE/trion-web.service"           /etc/systemd/system/trion-web.service
install -m 0644 "$HERE/trion-web-updater@.service"  /etc/systemd/system/trion-web-updater@.service
# The self-updater is started through polkit (trion-web.service cannot sudo)
if [ ! -d /etc/polkit-1/rules.d ]; then
    step "polkit (for the self-updater)"
    pkg_install polkitd || pkg_install polkit || echo "    polkit could not be installed: self-updates will not start"
fi
[ -d /etc/polkit-1/rules.d ] && install -m 0644 "$HERE/trion-web-updater.rules" /etc/polkit-1/rules.d/50-trion-web-updater.rules
systemctl daemon-reload
systemctl enable trion-agent trion-web >/dev/null 2>&1

# -- Firewall (section 5) -------------------------------------------------------------------------------------------
if [ -n "$LAN" ] && command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q "Status: active"; then
    step "ufw: port $PORT from $LAN"
    ufw allow from "$LAN" to any port "$PORT" proto tcp comment "Trion Control Panel" >/dev/null
fi

if [ "$START" -eq 0 ]; then
    echo "Installed, not started: systemctl start trion-agent trion-web"
    exit 0
fi

# -- Start and check (section 9) ------------------------------------------------------------------------------------
step "Starting trion-agent"
systemctl restart trion-agent
for _ in $(seq 1 30); do [ -S /run/trion/agent.sock ] && break; sleep 1; done
[ -S /run/trion/agent.sock ] || { journalctl -u trion-agent -n 20 --no-pager; die "the agent did not open its socket."; }
step "Starting trion-web"
systemctl restart trion-web
# 200 once set up; before setup /login sends the browser to /setup (302)
for _ in $(seq 1 60); do
    code="$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$PORT/login" 2>/dev/null || true)"
    [[ "$code" =~ ^(200|302)$ ]] && break; sleep 2
done
[[ "${code:-}" =~ ^(200|302)$ ]] || { journalctl -u trion-web -n 30 --no-pager; die "Trion.Web does not answer on port $PORT."; }

ip="$(hostname -I 2>/dev/null | awk '{print $1}')"
if [ "$UPDATE" -eq 1 ]; then echo "Updated. Trion Control Panel: http://${ip:-localhost}:$PORT"
else echo "Installed. Open http://${ip:-localhost}:$PORT to set Trion Control Panel up."
fi
