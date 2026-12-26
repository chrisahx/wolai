#!/usr/bin/env bash
# Install and pair the Linux x86_64 wolai agent. Re-running replaces installed
# files and reuses an existing service user and agent token.
# curl -fsSL https://raw.githubusercontent.com/chrisahx/wolai/main/deploy/install-agent.sh | sudo bash -s -- --server https://wolai.example --token TOKEN
# WOLAI_PAIRING_TOKEN=TOKEN sudo --preserve-env=WOLAI_PAIRING_TOKEN bash install-agent.sh --server https://wolai.example
# Command-line tokens can appear in shell history and process lists; prefer the
# environment form and clear history if necessary. Tokens are short-lived.
# Release assets: wolai-agent-linux-x64 and wolai-agent-linux-x64.sha256,
# the latter containing '<hex>  wolai-agent-linux-x64'.
# Keep the embedded unit and sudoers rule in sync with deploy/wolai-agent.service
# and deploy/wolai-agent-sudoers respectively.
set -euo pipefail

usage() {
    echo 'Usage: install-agent.sh --server <https-url> [--token <token>] [--version <tag>] [--repo <owner/name>]'
}
fail() { echo "Error: $1" >&2; exit 1; }

server= token=${WOLAI_PAIRING_TOKEN:-} version= repo=chrisahx/wolai
while (($#)); do
    case "$1" in
        -h|--help) usage; exit 0 ;;
        --server|--token|--version|--repo)
            option=$1
            (($# >= 2)) && [[ -n $2 && $2 != --* ]] || { echo "Error: $option requires a value" >&2; usage >&2; exit 2; }
            case "$option" in
                --server) server=$2 ;;
                --token) token=$2 ;;
                --version) version=$2 ;;
                --repo) repo=$2 ;;
            esac
            shift 2 ;;
        *) echo 'Error: unknown argument' >&2; usage >&2; exit 2 ;;
    esac
done
[[ -n $server ]] || { echo 'Error: --server is required' >&2; usage >&2; exit 2; }
[[ -n $token ]] || { echo 'Error: --token or WOLAI_PAIRING_TOKEN is required' >&2; usage >&2; exit 2; }
[[ $repo =~ ^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$ ]] || fail 'invalid repository; expected owner/name'
[[ $version != *[!a-zA-Z0-9._-]* ]] || fail 'invalid version tag'
[[ $token != *$'\n'* && $token != *$'\r'* ]] || fail 'token must not contain line breaks'
command -v python3 >/dev/null || fail 'missing required tool: python3'
python3 -c 'import sys, urllib.parse
u = sys.argv[1]
p = urllib.parse.urlsplit(u)
sys.exit(not (p.scheme == "https" and p.hostname and not any(ord(c) <= 32 or ord(c) == 127 for c in u)))' "$server" || fail '--server must be an absolute HTTPS URL'

# Internal test hook: download only, never install, and allow a local API stub.
download_only=${WOLAI_INSTALL_DOWNLOAD_ONLY:-0}
if [[ $download_only != 1 ]]; then
    (( EUID == 0 )) || fail 'root is required (run with sudo)'
    [[ $(uname -s) == Linux && $(uname -m) == x86_64 ]] || fail 'Linux x86_64 is required'
    missing=()
    for tool in systemctl curl sha256sum getent useradd install visudo python3; do
        command -v "$tool" >/dev/null || missing+=("$tool")
    done
    ((${#missing[@]} == 0)) || fail "missing required tools: ${missing[*]}"
else
    for tool in curl sha256sum python3; do command -v "$tool" >/dev/null || fail "missing required tool: $tool"; done
fi

api=https://api.github.com
if [[ $download_only == 1 ]]; then api=${WOLAI_INSTALL_TEST_API:-$api}; fi
release="$api/repos/$repo/releases/latest"
[[ -z $version ]] || release="$api/repos/$repo/releases/tags/$version"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --retry 3 --connect-timeout 10 --max-time 120 "$release" -o "$tmp/release.json"
python3 -c 'import json, sys
names = ("wolai-agent-linux-x64", "wolai-agent-linux-x64.sha256")
with open(sys.argv[1], encoding="utf-8") as f:
    assets = json.load(f)["assets"]
for name in names:
    matches = [a["browser_download_url"] for a in assets if a.get("name") == name]
    if len(matches) != 1 or not isinstance(matches[0], str) or "\n" in matches[0]:
        sys.exit("Error: release must contain exactly one of each required asset")
    print(matches[0])' "$tmp/release.json" > "$tmp/urls" || fail 'could not resolve release assets'
mapfile -t urls < "$tmp/urls"
curl -fsSL --retry 3 --connect-timeout 10 --max-time 120 "${urls[0]}" -o "$tmp/wolai-agent-linux-x64"
curl -fsSL --retry 3 --connect-timeout 10 --max-time 120 "${urls[1]}" -o "$tmp/wolai-agent-linux-x64.sha256"
# Reject extra entries or paths before invoking sha256sum on an untrusted file.
python3 -c 'import re, sys
with open(sys.argv[1], encoding="ascii") as f: data = f.read()
sys.exit(not bool(re.fullmatch(r"[0-9a-fA-F]{64}  wolai-agent-linux-x64\n?", data)))' "$tmp/wolai-agent-linux-x64.sha256" || fail 'invalid checksum file'
(cd "$tmp" && sha256sum -c wolai-agent-linux-x64.sha256) || fail 'checksum verification failed'
echo 'Checksum verified.'
[[ $download_only != 1 ]] || exit 0

getent passwd wolai-agent >/dev/null || useradd --system --shell /usr/sbin/nologin wolai-agent
install -d -m 0755 /opt/wolai-agent /etc/wolai-agent
install -m 0755 "$tmp/wolai-agent-linux-x64" /opt/wolai-agent/wolai-agent
# systemd EnvironmentFile accepts double-quoted values with backslash escaping.
escape_env() { local value=$1; value=${value//\\/\\\\}; value=${value//\"/\\\"}; printf '%s' "$value"; }
write_env() {
    { printf 'Agent__ServerUrl="%s"\n' "$(escape_env "$server")"
      if [[ $1 == paired-token ]]; then printf 'Agent__PairingToken="%s"\n' "$(escape_env "$token")"; fi
    } > "$tmp/agent.env"
    install -m 0600 "$tmp/agent.env" /etc/wolai-agent/agent.env
}
write_env paired-token
cat > "$tmp/sudoers" <<'EOF'
wolai-agent ALL=(root) NOPASSWD: /usr/bin/systemctl poweroff
EOF
install -m 0440 "$tmp/sudoers" /etc/sudoers.d/wolai-agent
if ! visudo -cf /etc/sudoers.d/wolai-agent; then
    rm -f /etc/sudoers.d/wolai-agent
    fail 'sudoers validation failed; file removed'
fi
cat > "$tmp/wolai-agent.service" <<'EOF'
[Unit]
Description=Wolai machine agent (poll-based power-off channel)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
User=wolai-agent
WorkingDirectory=/opt/wolai-agent
EnvironmentFile=-/etc/wolai-agent/agent.env
Environment=Agent__TokenFilePath=/var/lib/wolai-agent/agent-token.json
StateDirectory=wolai-agent
ExecStart=/opt/wolai-agent/wolai-agent
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
EOF
install -m 0644 "$tmp/wolai-agent.service" /etc/systemd/system/wolai-agent.service
systemctl daemon-reload
systemctl enable --now wolai-agent
for ((i=0; i<30; i++)); do
    if [[ -f /var/lib/wolai-agent/agent-token.json ]]; then
        write_env no-token
        echo 'Installed and pairing confirmed; pairing token removed from environment file.'
        exit 0
    fi
    sleep 2
done
if [[ -f /var/lib/wolai-agent/agent-token.json ]]; then
    write_env no-token
    echo 'Installed and pairing confirmed; pairing token removed from environment file.'
    exit 0
fi
echo 'Installed, pairing not confirmed; the service may still be retrying.'
echo 'Warning: the pairing token remains in /etc/wolai-agent/agent.env. Check systemctl status wolai-agent and follow docs/agent.md; remove the token after pairing.' >&2
