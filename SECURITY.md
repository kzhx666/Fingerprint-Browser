# Security policy

## Reporting a vulnerability

Open a [private security advisory](https://github.com/kzhx666/Fingerprint-Browser/security/advisories/new)
rather than a public issue. If you cannot use advisories, contact the
maintainer through GitHub (the address on the profile) with `SECURITY` in
the subject.

Please include: what an attacker could do with the flaw, the version or
commit, your Windows version, and steps to reproduce. A proof of concept
against your own machine helps; one against someone else's accounts does
not.

We aim to answer within a week. There is no bug bounty.

## What this app is

A Windows Chromium multi-instance manager. Each instance gets an isolated
`--user-data-dir` and a deterministic fingerprint derived from a seed; a
patched Chromium kernel applies the fingerprint at the C++ layer. The
manager is a WPF app (`app/`), the kernel patches are in `kernel/`, and the
supporting tools are Python scripts in `scripts/`.

Fingerprints change what a *website* sees. They do not make the local
machine, the local network, or the browser's own data store secure. Read the
sections below before trusting it with credentials.

## What is stored, and where

Everything is under the manager's root folder (the folder holding
`KZManager.exe`), unless noted.

| What | Where | Protection |
| --- | --- | --- |
| Instances, fingerprints, proxies, accounts, tags | `manager.json`, `profiles/*/profile.json` | plain JSON on disk (secrets within are encrypted — see below) |
| Proxy node credentials (`host:port:user:pass`) | `_proxies/proxy_pool.json` | encrypted with DPAPI (Windows user-bound), plaintext only on non-Windows |
| Browser profile data (cookies, history, saved passwords, extensions) | `profiles/*/Data/` (Chromium `user-data-dir`) | whatever Chromium itself uses; no additional encryption by this app |
| Instance proxy URI and account passwords / 2FA secrets | `profile.json` (`proxy`, `accounts.PasswordMemo`, `accounts.TwoFactorSecret`) | encrypted with DPAPI; decrypted transparently on read |
| Sync server password hash + per-user salt | `sync-server.db` (SQLite) | PBKDF2-SHA256, 200,000 rounds, random 16-byte salt |
| Sync bearer tokens | `sync-server.db` | random 32-byte URL-safe token; stored as-is |
| Automation API token | `_api-token` | random 24-byte hex; Windows ACL restricted to the current user |
| Google OAuth client credentials | `google-oauth.json` | plain JSON; injected into the Chrome process environment at launch |
| Snapshots / backups | `_snapshots/`, `_backup/` | plain files (hard-link deduplicated for snapshots) |

### The master-password vault

`app/SecurityVault.cs` implements AES-GCM-256 with a key derived from your
master password via PBKDF2-SHA256 (100,000 rounds). Two limitations are
important:

- The salt is a **fixed string** (`KZManager.Vault.Salt.2026`), not random
  per install. A weak master password is therefore easier to attack with
  precomputed tables than with a proper random salt. Use a long, unique
  password.
- If the vault is locked, `Encrypt()` returns the input **unchanged**
  (plaintext), and `Decrypt()` returns a placeholder. Fields protected by
  the vault are only protected while it is actually unlocked and used.

The vault is a convenience, not a boundary against someone who already has
your Windows account or read access to the config folder.

## Network endpoints

There is no telemetry, no crash reporting, and no analytics. The app does
not phone home. The complete list of outbound destinations the code can
reach:

| Endpoint | When | Why |
| --- | --- | --- |
| Your configured proxies / node links (`vless://`, `hysteria2://`, `tuic://`, `shadowsocks://`, SOCKS5) | when an instance is launched with a proxy | route that instance's browser traffic |
| The websites you visit in each instance | when you browse | that is the product |
| `github.com` (SagerNet/sing-box releases) | only when `node-proxy.py` needs to download the pinned sing-box core | node-to-local-SOCKS5 bridge; the core is pinned to a version and fetched over HTTPS |
| Your own sync server (`127.0.0.1:8787` by default; `--host 0.0.0.0` if you choose) | only if you use the data-sync tools | bookmarks / history / passwords / extensions sync |
| `localhost:8790` (LocalApi) | when started with `--api` | local automation for scripts / Playwright |

### Local automation API

`LocalApi` listens on **127.0.0.1 only** (default port 8790). Every request
must carry `?token=` or an `X-KZ-Token` header; otherwise it returns 401.
The token is generated randomly at first start and stored in `_api-token`
with a Windows ACL that grants access only to the current user. Do not
expose this port through a reverse proxy or firewall rule.

### Sync server

`scripts/sync-server.py` is an **optional, self-hosted** service. It is
plain HTTP (no TLS): bind it to `127.0.0.1` unless you terminate TLS in
front of it. Authentication is a bearer token obtained via
`POST /api/login`; passwords are stored as PBKDF2 hashes with random salt
and compared with `hmac.compare_digest`.

**Important:** the `passwords` sync payload (`logins`) is stored and
served as **plain JSON** — the server does not encrypt synced browser
passwords at rest, and the transport is not encrypted unless you add TLS
yourself. Anyone who can read `sync-server.db`, sniff the connection, or
steal a bearer token can read saved browser passwords. If that is not
acceptable, do not sync the `passwords` kind, or run the server only on a
 trusted local machine with TLS in front.

## Known limitations (please factor these into your threat model)

- Fingerprinting hides you from *websites* to a degree; it does not hide
  your traffic from your ISP, proxy provider, or local network.
- Proxy credentials and many instance fields are plain files on disk.
  Anyone with read access to the manager folder can read them.
- Synced browser passwords are not end-to-end encrypted (see above).
- The vault uses a fixed salt and silently falls back to plaintext when
  locked.
- This is an anti-detect / multi-account tool. Using it against sites whose
  terms forbid it, or to evade bans, is your responsibility. See the
  disclaimer in README.

## Scope

In scope: flaws that let a remote party read a host's stored password or
token, bypass the LocalApi token, read synced browser passwords without a
token or DB access, tamper with a patched kernel's build verification, or
make an instance connect to a proxy/endpoint other than the one configured.

Out of scope: the security of the websites you browse, the proxy/node
providers you use, malware already running under your Windows account,
and detection of fingerprint spoofing by third-party sites (that is an
arms race, not a vulnerability in this software).

---

中文版见 [SECURITY.zh-CN.md](SECURITY.zh-CN.md)。
