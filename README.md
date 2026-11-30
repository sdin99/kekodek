<div align="center">
  <img src="assets/kekodek-logo.svg" width="96" height="96" alt="Kekodek Logo" />
  <h1>Kekodek</h1>
  <p><strong>Kernel &amp; Konsole Deck</strong> — Security-Hardened Unified Remote Session &amp; Virtualization Workbench</p>
  <p>
    <a href="README.ko.md">한국어 문서</a> ·
    <a href="SECURITY.md">Security Architecture</a> ·
    <a href="THIRD-PARTY-NOTICES.md">Third-Party Notices</a> ·
    <a href="LICENSE">Apache-2.0 License</a>
  </p>
</div>

---

## Overview

**Kekodek** (`dev.kekodek.client`) is a zero-telemetry, least-privilege (`asInvoker`) remote desktop, terminal, file-transfer, and local/remote hypervisor workbench built on **.NET 10** and **Avalonia 12**.

Instead of juggling separate tools for Hyper-V Manager, `mstsc`, SSH clients, SFTP browsers, WSL2 terminals, Docker/Podman containers, and Proxmox VE clusters, Kekodek unifies them into a single multi-tab & split-view workspace with an encrypted local secret vault and an optional Tailscale-only mobile web console.

## Key Capabilities

- **Unified Protocol Transports**
  - **RDP & Hyper-V Enhanced VMBus (`2179`)**: Native hardware-accelerated `MsRdpClient` hosting with dynamic SmartSizing, pre-login resolution sync, multi-session tabbing, drag-to-split multi-view (`2-pane` / `2×2`), and click-to-expand Citrix VDI-style fullscreen toolbar with live device/clipboard policy switching.
  - **Interactive VT100/ANSI Terminal (`SSH` & Local `ConPTY`)**: 256-color/TrueColor canvas terminal with bracketed paste, mouse reporting, CJK wide-glyph rendering, SSH config import (`~/.ssh/config`), and in-memory PEM/OpenSSH key unlock (zero plaintext key files touched on disk).
  - **SFTP & Explicit FTPS Dual-Pane Browser**: Streaming file transfers with path-traversal protection and strict certificate verification.
  - **VNC (`RFB`)**: Pure managed VNC client isolated inside the standard-user process.
- **Unified Runtime & Hypervisor Engines**
  - **Hyper-V** (WMI v2 lifecycle, checkpoints, KVP guest IP discovery, auditable one-shot UAC elevation previews for port `2179` access)
  - **WSL2** (distribution lifecycle, ConPTY shell, cached memory reclamation)
  - **Docker & Podman** (rootless/daemon container lifecycle, logs, shell attach, stopped-container prune)
  - **Proxmox VE** (API Token authentication + SHA-256 TLS certificate fingerprint pinning for QEMU & LXC nodes)
- **Defense-in-Depth Secret Vault**
  - Per-credential **AES-256-GCM** encryption (`credentialId` bound as AEAD Associated Data to defeat file-swap attacks)
  - 256-bit DEK wrapped via **Windows DPAPI (`CurrentUser`)**, plus optional **Master Password** (`PBKDF2-HMAC-SHA512`, `600,000` iterations + idle auto-lock + immediate `CryptographicOperations.ZeroMemory` wipe)
  - Automatic NTFS ACL hardening (inheritance stripped; access restricted to `SYSTEM`, `Administrators`, and current user SID)
- **Tailscale-Only Mobile & Web Remote Console**
  - Strictly bound to Tailscale CGNAT (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`) and `127.0.0.1` — never `0.0.0.0`
  - 6-digit CSPRNG PIN + exponential brute-force lockout + `HttpOnly; SameSite=Strict` HMAC session cookie + DNS-rebinding & Origin/CSRF guards
  - Real-time mobile VT100 canvas terminal and live Windows VM/RDP touch/trackpad/pinch-zoom + sticky above-keyboard modifier bar

## Architecture

```text
Kekodek (VDesk.sln)
├── src/VDesk.Domain                  # Zero-dependency entities, security validators, AppBranding
├── src/VDesk.Application             # Contracts, workspace repository, 4-locale i18n (ko/en/ja/zh)
├── src/VDesk.Infrastructure.Windows  # AES-256-GCM + DPAPI Vault, NTFS ACL hardener, host metrics
├── src/VDesk.Engines.HyperV          # Hyper-V WMI v2 engine
├── src/VDesk.Engines.Wsl             # WSL2 & local ConPTY bridge
├── src/VDesk.Engines.Containers      # Docker & Podman CLI engine
├── src/VDesk.Engines.Proxmox         # Proxmox VE REST + TLS SHA-256 fingerprint pinning
├── src/VDesk.Transports.Rdp.Windows  # Win32 MsRdpClient COM host & VMBus 2179 transport
├── src/VDesk.Transports.Ssh          # SSH.NET interactive terminal & SFTP VFS
├── src/VDesk.Transports.Ftp          # Explicit FTPS / FTP VFS
├── src/VDesk.Transports.Vnc          # Managed RFB/VNC client
├── src/VDesk.UI.Shared               # Shared Avalonia Views, ViewModels, SplitViewport, Tailscale Gateway
├── src/VDesk.App.Desktop             # Windows Desktop entry point (Kekodek.exe, asInvoker)
└── tests/VDesk.Tests                 # Security, Vault, License Compliance, Locale Parity & ViewModel tests
```

## Build & Verify

### Download & Portable Release

- **GitHub Releases (Portable `.zip`)**: Download `Kekodek-v*-win-x64.zip` (or `win-arm64.zip`) from **Releases**, verify its SHA-256 checksum against `SHA256SUMS.txt`, extract, and launch `Kekodek.exe` (self-contained `.NET 10`, zero admin rights required).
  - *SmartScreen Note*: Portable builds are currently unsigned while Microsoft Store onboarding is in progress. On first launch, click **More info → Run anyway** if Windows SmartScreen prompts.

### Prerequisites
- Windows 10 / Windows 11 (x64 or ARM64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (`10.0.100` or newer)

### Commands

```powershell
# Restore locked NuGet dependencies
dotnet restore VDesk.sln --locked-mode

# Build all 14 projects
dotnet build VDesk.sln -c Release

# Run security, license compliance, locale parity, and unit tests
dotnet test tests/VDesk.Tests/VDesk.Tests.csproj -c Release

# Audit NuGet dependency graph for known CVEs
dotnet list VDesk.sln package --vulnerable --include-transitive
```

## Brand Assets

Three vector brand concepts crafted with **Doan (도안)** are included in [`assets/`](assets/):
- [`assets/kekodek-logo.svg`](assets/kekodek-logo.svg) — *Concept A: Layered K-Deck Monogram* (default desktop & web icon)
- [`assets/kekodek-logo-keko.svg`](assets/kekodek-logo-keko.svg) — *Concept B: Keko `×_>` Console Symbol*
- [`assets/kekodek-logo-switch.svg`](assets/kekodek-logo-switch.svg) — *Concept C: Ke·Ko·Dek Tri-Node Switch*

## License

Licensed under the **[Apache License, Version 2.0](LICENSE)**. See [`NOTICE`](NOTICE) and [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) for attribution and dependency license governance.
