# Security Policy & Architecture

## Supported Versions

| Version | Supported |
|---|---|
| `0.1.x` | Yes |

## Security Architecture Highlights

Kekodek is designed from the ground up as a high-trust administrative client that handles hypervisors, SSH keys, RDP credentials, and remote consoles without elevating its attack surface:

1. **Strict Standard-User Execution (`asInvoker`)**
   - `Kekodek.exe` (`app.manifest`) always runs under a standard user token (`requestedExecutionLevel level="asInvoker"`).
   - Privileged host changes (such as granting `Grant-VMConnectAccess` for Hyper-V port `2179`) never run silently; Kekodek generates a minimal, single-quoted escaped PowerShell script displayed in a full preview dialog before optional one-shot UAC execution.

2. **Defense-in-Depth Secret Vault (`WindowsVaultService`)**
   - Each secret is encrypted individually with **AES-256-GCM** (`96-bit` CSPRNG nonce, `128-bit` authentication tag) using the `credentialId` as AEAD Associated Data (AAD), preventing `.vsec` file-swapping between entries.
   - The 256-bit Data Encryption Key (DEK) is protected with **Windows DPAPI (`DataProtectionScope.CurrentUser`)** and domain-separated entropy.
   - When **Master Password** protection is enabled, the DEK is encrypted with a Key Encryption Key derived via **PBKDF2-HMAC-SHA512 (`600,000` iterations, `128-bit` random salt)** before outer DPAPI wrapping, and wiped from memory via `CryptographicOperations.ZeroMemory` upon manual lock, idle timeout, or exit.
   - Symbolic links and NTFS reparse points are rejected prior to reading vault blobs.

3. **NTFS ACL Isolation (`NtfsAclHardener`)**
   - `%APPDATA%\Kekodek`, `vault\`, `workspace.json`, and `known_hosts.json` strip inherited NTFS permissions (`isProtected: true, preserveInheritance: false`) and grant access exclusively to `NT AUTHORITY\SYSTEM`, `BUILTIN\Administrators`, and the current Windows user SID.

4. **Transport Identity Verification & Downgrade Defense**
   - **SSH / SFTP**: Enforces host-key fingerprint verification against `known_hosts.json` (`VerifyServerIdentity = true` by default); PEM/OpenSSH private keys stored in the Vault are parsed directly in memory without temporary files.
   - **FTPS**: Enforces `FtpEncryptionMode.Explicit` TLS (`AUTH TLS`) whenever `VerifyServerIdentity` is enabled, blocking plaintext downgrade (`STARTTLS` stripping).
   - **Proxmox VE**: Pins the exact **SHA-256 X.509 certificate fingerprint** captured during cluster onboarding using `CryptographicOperations.FixedTimeEquals`.
   - **RDP / Hyper-V**: Defaults to the **Restricted / Standard** security presets (blocking local drive, printer, smart-card, COM port, and microphone redirection unless explicitly enabled per node).

5. **Tailscale-Only Mobile/Web Gateway (`TailscaleRemoteWebGateway`)**
   - Disabled by default; when enabled, binds TCP listeners exclusively to Tailscale CGNAT interfaces (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`) and loopback (`127.0.0.1`) — never `0.0.0.0`.
   - Enforces `Host` header validation (DNS rebinding defense), `Origin` verification on `POST` & WebSocket upgrades (CSWSH defense), custom CSRF headers (`X-Kekodek-Request: 1`), `Content-Security-Policy` (`frame-ancestors 'none'`), CSPRNG 6-digit PIN authentication with exponential lockout (`60s` → `5m` → `15m` → `1h`), `HttpOnly; SameSite=Strict` HMAC-SHA256 session cookies, and bounded payload/connection limits.

6. **Supply-Chain & License Hygiene**
   - `RestorePackagesWithLockFile=true` pins exact NuGet dependency versions and SHA-512 content hashes.
   - `NuGetAudit=true` (`NuGetAuditLevel=low`, `NuGetAuditMode=all`) audits both direct and transitive dependencies on every build.
   - Automated xUnit compliance tests (`LicenseComplianceTests`) verify permissive-only SPDX licenses across all restored packages.

## Reporting a Vulnerability

Please **do not** open a public GitHub issue for suspected security vulnerabilities.

Instead, report vulnerabilities privately via **GitHub Private Vulnerability Reporting** (`Security` tab → `Report a vulnerability`) on the repository, including:
- Affected version / commit SHA
- Reproduction steps or proof-of-concept
- Potential impact assessment

We aim to acknowledge reports within **72 hours** and coordinate remediation prior to public disclosure.
