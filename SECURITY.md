# Security policy

**Contents**

[System and scope](#nav-system-and-scope) · [Threat model and trust boundaries](#nav-threat-model-and-trust-boundaries) · [Security invariants](#nav-security-invariants) · [Repository secret policy](#nav-repository-secret-policy) · [Reportable findings and severity context](#nav-reportable-findings-and-severity-context) · [Known limitations](#nav-known-limitations) · [Reporting a vulnerability](#nav-reporting-a-vulnerability)

<a id="nav-system-and-scope"></a>

## System and scope

Di-Tunnel is a Windows, Android and Linux VPN client that controls Xray-core/libXray, an isolated AmneziaWG backend, a TUN interface, DNS and operating-system routes. Linux targets Ubuntu 24.04 amd64 through a packaged unprivileged GUI and privileged D-Bus service. This policy covers the application, platform integrations, configuration import, update and packaging code, build scripts, and release artifacts in this repository.

Security fixes are provided for the latest published release. Older pre-release builds should be upgraded before reporting a problem that is already corrected in the current release.

<a id="nav-threat-model-and-trust-boundaries"></a>

## Threat model and trust boundaries

Imported profiles, subscription responses, QR codes, Xray output, DNS responses, network metadata and update metadata are untrusted input. Xray-core and other downloaded native components are external dependencies and must be authenticated before execution. The unprivileged UI, elevated authenticated Windows network module, Xray/AWG processes, isolated Android VPN/AWG helpers, the root Linux D-Bus service authorized through polkit, and operating-system networking APIs are separate trust boundaries.

The primary assets are VPN credentials, subscription tokens, signing keys, local network configuration, diagnostic data and the integrity of executable updates. A remote endpoint or imported profile must not gain arbitrary command execution or access to files outside the application's owned data directories.

<a id="nav-security-invariants"></a>

## Security invariants

- Real credentials, subscription URLs, QR codes, private keys, signing material and generated live configurations must never be committed, logged or included in build artifacts.
- Examples and tests must use fictitious, non-routable or explicitly disposable values.
- User-controlled values must be passed as structured process arguments and must not be interpolated into shell commands.
- Downloaded executables and updates must be obtained from an approved source and verified against pinned integrity metadata before execution.
- Privileged components must expose only the minimum VPN operations and authenticate their local caller. The unprivileged UI must not be able to request arbitrary commands, executable paths or system changes.
- Network, DNS and route changes must be attributable to Di-Tunnel and recoverable after cancellation, process failure or application restart. An intentionally enabled Windows kill switch remains fail-closed after a crash or reboot; explicit disconnect or network recovery removes owned protection, not another VPN's rules.
- Temporary Xray probe SOCKS inputs require a fresh random RFC1929 credential pair per input and invocation, listen only on loopback and disable UDP. Probe clients must not downgrade to noauth. Desktop probe JSON is passed over stdin; Android probe JSON stays in memory. No network HandlerService API is enabled by the generated configurations.
- Logs and diagnostic exports must remove credentials and subscription tokens before display or persistence.
- App-context advertising rules are local opt-in settings. Never publish real app selections, device-specific UIDs, or connection tuples; resolve selected packages for each Android VPN session and require both a verified distinct UID and a matching domain. Shared or unknown identities do not activate additional blocking. The feature is not an anonymity or leak-prevention guarantee.

<a id="nav-repository-secret-policy"></a>

## Repository secret policy

The following may be committed:

- source code, tests, documentation and build scripts;
- pinned public dependency versions, download URLs and cryptographic checksums;
- configuration schemas and examples containing only fictitious values;
- sanitized logs and diagnostic fixtures that have been reviewed for identifiers and credentials.

The following must not be committed:

- live subscription URLs or tokens, QR codes and downloaded subscription responses;
- VLESS UUIDs, Shadowsocks passwords, Hysteria authentication strings and obfuscation passwords;
- private keys, certificate private keys, API tokens, cookies, signing keys or keystores;
- real generated Xray configurations, local profile databases or credential-store exports;
- unsanitized logs, crash dumps, packet captures or diagnostic reports;
- production server inventory, management URLs or deployment credentials.

Public server addresses, SNI values, certificate chains and protocol settings may not be credentials by themselves, but project examples should still replace deployment-specific values with fictitious ones. Hashing a secret does not make it safe to commit.

Local development secrets belong in ignored `*.local.*`, `*.secret.*`, `.env` or `.tools/local` files. Product credentials use Windows DPAPI, Android Keystore or Linux Secret Service rather than plaintext project files. Local Android signing keys and passwords remain outside Git; encrypted backups must be kept separately from the development disk.

<a id="nav-reportable-findings-and-severity-context"></a>

## Reportable findings and severity context

Report vulnerabilities that can expose VPN traffic or credentials, bypass the selected routing or DNS policy, execute attacker-controlled code, cross the UI/service privilege boundary, accept an unauthenticated update, leave the system in an unsafe network state, or disclose sensitive diagnostics. Severity depends on realistic reachability, required user interaction, privilege gained, persistence and the amount of traffic or secret material exposed.

Dependency reports are actionable when they affect a reachable Di-Tunnel code path or distributed artifact. A version match without demonstrated applicability is not sufficient by itself.

<a id="nav-known-limitations"></a>

## Known limitations

- The Windows UI runs without elevation; an authenticated network module requests UAC for network operations. This is not an installed persistent Windows service.
- The Windows installer is not code-signed. Update discovery is platform-specific; download and SHA-256 verification precede user-confirmed installation. Android downloads the APK and published SHA-256, verifies integrity and opens the system installer; installation requires user confirmation and permission for this source.
- Split tunnelling by application is implemented on Android, Windows and Linux. Windows uses exact executable paths and Xray process rules; app updates may require refreshing versioned Store/MSIX and CLI paths.
- VMess AEAD is implemented by the shared Xray converter; arbitrary Xray JSON is stored but not connected.
- AmneziaWG supports one client Peer and no command hooks. Windows requires an IPv4 outer endpoint; Android supports both endpoint families. Version-specific and system recovery/leak validation remains bounded by [the support review](docs/amneziawg-support-review.md).
- Android 0.5.10 enables Always-on service metadata and Sticky recovery from a Keystore-encrypted saved request. Reboot startup requires system Always-on; only system lockdown blocks traffic while the tunnel is unavailable. Network-loss recovery and opening the app by long-pressing its tile were confirmed on Android 0.5.12. Reboot, system lockdown and extended process-failure validation remain pending. The Windows WFP implementation requires system validation for the current C# host and AWG backend; historical VM results do not prove these paths. No platform can compensate for a compromised operating system or VPN server.

Release 0.6.9 closes unauthenticated use of the temporary Xray probe SOCKS inputs. This does not claim isolation from a process that can inspect Di-Tunnel memory/debug it, or a complete audit of every native dependency.

Profiles are encrypted at rest with Windows DPAPI for the current user. Linux uses Secret Service; private root service state and owned network cleanup are described in docs/linux-protection-stage.md. Android stores data in private app storage protected by Android Keystore and excluded from backup. Network diagnostics use an allowlist and do not persist raw Xray stderr, credentials or subscription URLs. Automated tests cover TUN configuration, DNS routing and owned-state cleanup. Platform observations and outstanding validation are recorded separately in the Windows and Android validation documents.

<a id="nav-reporting-a-vulnerability"></a>

## Reporting a vulnerability

Do not disclose a vulnerability or real credentials in a public issue. Use GitHub's private vulnerability reporting for this repository and include affected versions, reproduction steps, impact and suggested remediation when available. Use newly generated disposable credentials only when reproduction requires them, then revoke them after the report.
