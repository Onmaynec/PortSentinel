# PortSentinel

**A full-screen Windows TUI for ETW metadata, safe session control, SQLite archives, and explainable network diagnostics.**

PortSentinel 0.5.9 stabilizes the ETW Session Guard that inventories active logger session names, separates PortSentinel-owned sessions from foreign sessions, records guarded-capture diagnostics, and provides explicitly confirmed cleanup for registered orphan sessions only.

## 0.7.0 — Control Center Reengineering

- unified monochrome console shell, eight sections and 47 directly accessible actions;
- overview with independent network, ETW, firewall, session and capture reads;
- global Ctrl+K search and keyboard navigation; paged network table with filter, sort and details;
- adaptive workspace rendering, compatibility mode `--legacy-menu`;
- portable CLI `--control-center-preview` and `--control-center-info-json`.

## 0.6.1 — Firewall Reliability

- read-only health diagnostics and JSON export; `--firewall-health-json`;
- pending operation reconciliation updates journal metadata only, never replays Add/Remove;
- strict journal validation and deferred mutation under unknown or restrictive policy;
- single-use, five-minute plans and journal revision binding for rollback;
- concurrency regression tests and expanded Windows COM smoke coverage.

## 0.6.0 — Managed Firewall

- read-only Windows Defender Firewall inventory, profiles, default policies and connection correlation;
- explicit, application-scoped managed Allow/Block rules with preview, confirmation and journal;
- rollback only when registered rule identity and observed settings still match;
- temporary rules are checked while PortSentinel runs and at startup/normal exit; they may remain after a crash until cleanup;
- `--firewall-inspect-json` read-only output.

See [Firewall Center](FIREWALL.md). Correlation is not a definitive WFP decision.

## 0.5.9 highlights

- bounded event buffer and explicit loss counters;
- mandatory checksum, package validation, backups and rollback on failed update;
- regression tests in Windows CI;
- active and unregistered ETW sessions are ineligible for cleanup.

- active ETW session-name inventory;
- ownership boundary between registered and unverified sessions;
- a 15-second guarded capture with automatic SQLite persistence;
- attempt, backend, fallback, session-count, and native-code diagnostics;
- best-effort classification for access denied, name collision, resource limit, and unavailable-session failures;
- one bounded retry only for a likely name collision;
- JSON schema v1 and Markdown inventory/diagnostic reports;
- dry-run cleanup that requires `Y` confirmation;
- foreign ETW sessions are never stopped, restarted, or modified;
- the complete 0.5.7 Installer Watch remains available.

## Safety boundary

Cleanup requires a matching local registry entry and a verified exited owner; a name prefix alone is insufficient. Active and older unregistered sessions are skipped.

Kernel ETW control generally requires elevation. If the kernel session cannot be controlled, PortSentinel uses its Windows IP Helper API snapshot fallback. Failure classification is diagnostic and does not replace Windows Event Log or vendor-specific troubleshooting.

## Existing capabilities

- Installer Watch before/after reports;
- server-side Timeline Explorer pagination and filters;
- TCP4/TCP6 and UDP4/UDP6 kernel ETW coverage;
- Connection Health diagnostics;
- archive search, selective comparison, and retention preview;
- sessions, baselines, explainable rules, process tree, and reverse DNS;
- GitHub Releases updater with SHA-256 verification.

## Privacy boundary

PortSentinel does not capture or store packet payloads, HTTP bodies, cookies, credentials, tokens, or decrypted TLS content.

## Start

Download `PortSentinel-0.7.0-win-x64.zip`, verify its `.sha256` file, extract it to a writable directory, and run `portsentinel.exe` as administrator for kernel ETW capture.

The Russian [`README.md`](../README.md) is the primary project documentation.
