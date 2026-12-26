# Wolai agent deployment guide

The wolai agent is a small single-file service that runs on each machine wolai can power
off. It polls the wolai server over outbound HTTPS for power-off commands and executes them
through a narrowly scoped sudo rule. No inbound port is opened on the machine. This guide
covers installation, pairing, configuration, security and operations; the dashboard side
(power-off button, agent indicator, idle timeout) is described in the
[Power off machines](../README.md#power-off-machines) section of the README.

## How it works

- **Poll-based channel.** The agent polls `GET /agents/{agentId}/commands` over outbound
  HTTPS every `Agent:PollIntervalSeconds` (default 10 seconds). The server needs no route to
  the machine.
- **One command type.** `poweroff`, executed as `sudo -n systemctl poweroff` (argument array,
  no shell). Unknown command types are refused and acked as failures, never executed.
- **Pairing.** A one-time pairing token issued in the dashboard trades for a per-machine
  agent token, which the agent persists to a 0600 file and uses as a bearer credential.
- **Best-effort acks.** Command results are acked once, best-effort. Unacked commands expire
  on the server via TTL; nothing is retried indefinitely.

## Install

Requirements: a linux-x64 host with `systemd`, and a wolai server reachable over HTTPS. The
published binary is self-contained — no .NET runtime is needed on the machine.

### Dashboard one-liner

On `/machines`, generate a pairing token and copy the displayed Linux install command to the
agent host. It runs [`deploy/install-agent.sh`](../deploy/install-agent.sh) with `sudo`, installs
and starts the agent, and pairs it with the current server. This requires the script to be on
`main` (after this feature merges) and a published release (the first `v*` tag after merge).

The command exposes the short-lived token in shell history and briefly in the process list.
Clear the relevant shell history, or use the environment-token alternative below: enter the
one-time token at the prompt, then run the installer without `--token`.

```sh
read -r -s -p 'Pairing token: ' WOLAI_PAIRING_TOKEN; echo
export WOLAI_PAIRING_TOKEN
curl -fsSL https://raw.githubusercontent.com/chrisahx/wolai/main/deploy/install-agent.sh | sudo WOLAI_PAIRING_TOKEN="$WOLAI_PAIRING_TOKEN" bash -s -- --server https://YOUR-WOLAI-HOST
unset WOLAI_PAIRING_TOKEN
```

The installer removes the pairing token from its environment file after successful pairing;
if pairing times out, follow its warning and remove the token after pairing succeeds.

### Manual install (reference and fallback)

1. Publish the single-file binary from the wolai repository:

   ```sh
   dotnet publish src/Wolai.Agent -p:PublishProfile=linux-x64
   ```

   The profile (`src/Wolai.Agent/Properties/PublishProfiles/linux-x64.pubxml`) produces a
   self-contained single-file linux-x64 binary.

2. Deploy the binary and `src/Wolai.Agent/appsettings.json` to a dedicated **non-root**
   service user, following the documented steps in the
   [`deploy/wolai-agent.service`](../deploy/wolai-agent.service) sample (create the
   `wolai-agent` user, install to `/opt/wolai-agent`, put the server URL and pairing token in
   a 0600 environment file `/etc/wolai-agent/agent.env`).

3. Install the sudoers sample
   [`deploy/wolai-agent-sudoers`](../deploy/wolai-agent-sudoers), which grants exactly one
   rule: `NOPASSWD: /usr/bin/systemctl poweroff`. Do not broaden it — the agent never runs
   anything else.

   **Caveat:** the sudoers rule depends on the target host's sudo `secure_path`. Verify that
   `systemctl` on the host resolves to `/usr/bin/systemctl` (`command -v systemctl`), or
   adjust the sudoers entry to match. After installing, verify the grant as the service user
   with `sudo -u wolai-agent sudo -n -l` and confirm only the power-off rule is listed.

4. Enable the service with `sudo systemctl enable --now wolai-agent`. The sample unit runs as
   the `wolai-agent` user, persists its token under `/var/lib/wolai-agent` (systemd
   `StateDirectory`), restarts on failure (`Restart=on-failure`), and shuts down gracefully on
   SIGTERM.

If the SIGTERM lands while a power-off command is executing, the agent may exit non-zero
before the machine goes down; `Restart=on-failure` restarts it normally on a machine that
survives.

## Pairing

1. On the wolai dashboard, open `/machines`, expand the machine's **Agent** section and select
   **Generate pairing token**. The token is shown once — copy it immediately. It expires after
   `Agent:PairingTokenTtlMinutes` (default 15) and regenerating supersedes the previous one.
2. On the agent host, put the token in the environment file (never in world-readable config):

   ```sh
   printf 'Agent__ServerUrl=https://YOUR-WOLAI-HOST\nAgent__PairingToken=<paste-once-token>\n' \
     | sudo tee /etc/wolai-agent/agent.env > /dev/null
   sudo chmod 600 /etc/wolai-agent/agent.env
   ```

3. Start the agent. On first run it pairs: the agent trades the pairing token for a freshly
   issued 32-byte agent token (`POST /agents/pair`) and persists it to `Agent:TokenFilePath`
   with 0600 permissions (default `~/.config/wolai-agent/agent-token.json`; the sample unit
   sets `/var/lib/wolai-agent/agent-token.json`). The pairing token is consumed by a
   successful pair. Remove `Agent__PairingToken` from the environment file afterwards.
4. The dashboard machine card then shows an **agent token configured** badge, and the agent
   status dot on the dashboard turns green on its first poll.

A failed pair (invalid, expired or already-used token, or an unreachable server) logs one
clear error and exits non-zero — it does not retry blindly.

### Revocation and re-pairing

- **Revoke agent** on `/machines` clears the machine's agent and pairing tokens. The agent's
  next poll is rejected with 401 and the agent exits non-zero — a revoked agent never
  crash-loops and can never fetch commands again.
- To re-pair: generate a new pairing token, **delete the stale token file on the agent host**
  (the agent only pairs when it has no persisted token), then restart the agent.

## Configuration

### Agent (on the machine)

Bound from the `Agent` section of `appsettings.json` plus environment overrides
(`Agent__ServerUrl`, `Agent__PairingToken`, ...).

| Key | Default | Description |
| --- | --- | --- |
| `Agent:ServerUrl` | (none) | **Required.** Absolute HTTPS base URL of the wolai server. The agent refuses to start if it is missing or not an absolute HTTPS URL. |
| `Agent:PairingToken` | (none) | One-time pairing token, used only for first-run pairing. Remove after a successful pair. Never logged. |
| `Agent:PollIntervalSeconds` | `10` | Seconds between command polls. Must be positive. The server derives the agent's online window from its own copy of this value — keep it consistent with the server's `Agent:PollIntervalSeconds`. |
| `Agent:AllowUntrustedCertificate` | `false` | Strict server-certificate validation by default. Setting it to `true` skips server identity verification and **reduces server authentication**: anyone on the network path can impersonate the wolai server and feed the agent commands. Use only on a trusted local network, like the server's own `Unifi:AllowUntrustedCertificate`. |
| `Agent:TokenFilePath` | platform default (`~/.config/wolai-agent/agent-token.json` on Unix) | Where the agent token file is persisted. Written 0600 on Unix; the agent warns (but keeps running) if the file is readable by other users. |
| `Agent:MachineName` | (none) | Optional label included in log messages. |

### Server (wolai)

Optional sections in the wolai server's `appsettings.json`; defaults apply when a section is
absent. Note these bind from the same `Agent` section name but configure the **server** — a
separate application from the agent above.

| Key | Default | Description |
| --- | --- | --- |
| `Agent:PollIntervalSeconds` | `10` | Cadence used to derive the dashboard's online window. Must match the agent's actual poll interval, or the indicator is wrong. |
| `Agent:MissThreshold` | `3` | Missed polls before the agent counts as offline. Online window = this value × `PollIntervalSeconds` (default 30 seconds). |
| `Agent:CommandTtlSeconds` | `300` | Lifetime of an enqueued power-off command. |
| `Agent:PairingTokenTtlMinutes` | `15` | Pairing-token expiry. |

| Key | Default | Description |
| --- | --- | --- |
| `IdlePowerOff:IntervalSeconds` | `10` | Evaluation cadence of the idle power-off worker (1–86400 seconds). |

## Security

- **Per-machine scoping.** Each agent token belongs to exactly one machine. The poll and ack
  endpoints reject a token presented for a different agent id, and the route's agent id must
  match the authenticated one.
- **Leaked-token blast radius is receive-only.** A leaked agent token can poll and ack that
  one machine's power-off commands — an attacker could impersonate the agent and consume a
  queued power-off — but cannot create new power-off commands (enqueue is dashboard- and
  worker-only), read other machines' data, or reach the dashboard. Revoke the agent to stop
  it immediately.
- **Tokens are never logged.** Neither side logs pairing tokens, agent tokens or bearer
  headers; logs carry command ids, error types and status classes only. Command result notes
  are stored truncated to 500 characters.
- **Token storage.** The server stores tokens encrypted (ASP.NET Core Data Protection, as for
  the other saved credentials) and compares them in constant time. The agent stores its token
  in a 0600 file; the file briefly exists under the process umask before the mode is tightened,
  so keep the token path inside a restrictive directory (the sample unit's `StateDirectory`).
- **TLS.** `Agent:ServerUrl` must be HTTPS and certificates are validated by default.
  `AllowUntrustedCertificate` is an explicit opt-in that weakens server authentication —
  prefer a trusted certificate for the wolai server.

## Operations

- **Command TTL.** An enqueued power-off command expires `Agent:CommandTtlSeconds` (default
  300) after enqueue. Expired commands are never delivered or acked; the lazy sweep runs when
  the machine's next poll or ack touches its queue.
- **Offline agents.** Power-off enqueues do not require the agent to be online: a command for
  an offline machine simply expires when the TTL passes, and is never executed late after the
  machine comes back.
- **Heartbeat vs health.** The dashboard's agent dot reflects poll liveness only
  (online/offline/unknown). It is deliberately separate from the LLM health checks: a machine
  can be agent-online but unhealthy, and a powered-off machine shows its health-check results
  separately.
- **Idempotency.** At most one pending/delivered power-off command exists per machine.
  Repeated dashboard clicks and idle-worker enqueues return the existing command.
- **Idle power-off edge.** A machine with no health checks configured — or one not yet present
  in the health snapshot right after a restart — is treated as healthy for the idle gate. If
  you rely on idle power-off as a safety mechanism, configure health checks.
