# Third-Party Open-Source Software Notices & License Ledger

## 1. License Governance Policy

To ensure `Kekodek` remains safe for open-source distribution (`Apache-2.0`), rebranding, and commercial or enterprise adoption:

1. **Allowed SPDX Licenses (Permissive Only)**:
   - `MIT`, `Apache-2.0`, `BSD-2-Clause`, `BSD-3-Clause`, `ISC`, `0BSD`, `Unlicense`
2. **Strictly Prohibited Licenses**:
   - Copyleft / Viral: `GPL-*`, `AGPL-*`, `LGPL-*`, `SSPL-*`, `EUPL-*`
   - Dual/Source-Available/Commercial-Restricted (e.g., `BUSL-*`, Xceed/Fair-Code/Custom commercial terms)
3. **Automated Enforcement**:
   - `RestorePackagesWithLockFile=true` pins exact package versions and SHA-512 hashes.
   - `tests/VDesk.Tests/LicenseComplianceTests.cs` automatically inspects every restored NuGet package's `.nuspec` metadata during `dotnet test` and **fails the build** if any direct or transitive dependency uses a non-whitelisted license or changes license on a future version upgrade.
4. **Adapter Isolation**:
   - Every protocol/infrastructure library is isolated behind an interface in `VDesk.Application` (`IVirtualFileSystem`, `ISessionViewFactory`, `IRuntimeEngine`, `IVaultService`). Even if a maintainer changes a library's license in a future major release, the current pinned version remains perpetually licensed under its original permissive terms, or the isolated adapter project can be swapped without touching Core/UI.

---

## 2. Direct Dependencies Ledger

| Package | Pinned Version | SPDX License | Isolated Module | Replacement / Fallback Boundary |
|---|---|---|---|---|
| `Avalonia` / `Avalonia.Desktop` / `Avalonia.Android` / `Avalonia.Themes.Fluent` / `Avalonia.Fonts.Inter` | `12.2.0` | `MIT` | `VDesk.UI.Shared`, `VDesk.App.Desktop`, `VDesk.App.Android` | Core Open-Source Avalonia packages only (`Avalonia Accelerate` commercial add-ons excluded) |
| `CommunityToolkit.Mvvm` | `8.4.2` | `MIT` | `VDesk.UI.Shared` | .NET Foundation official MVVM toolkit |
| `Microsoft.Extensions.DependencyInjection` | `11.0.0` | `MIT` | `VDesk.App.Desktop` | .NET runtime official DI container |
| `System.Security.Cryptography.ProtectedData` | `11.0.0` | `MIT` | `VDesk.Infrastructure.Windows` | Isolated behind `IVaultService` |
| `System.Management` | `11.0.0` | `MIT` | `VDesk.Engines.HyperV` | Isolated behind `IRuntimeEngine` |
| `SSH.NET` (`BouncyCastle.Cryptography` transitive) | `2026.0.1` (`2.7.0`) | `MIT` (`MIT`) | `VDesk.Transports.Ssh` | Isolated behind `ISessionViewFactory` & `IVirtualFileSystem` (swappable with Rust `russh` FFI) |
| `FluentFTP` | `55.1.0` | `MIT` | `VDesk.Transports.Ftp` | Isolated behind `IVirtualFileSystem` (swappable with Rust `suppaftp` FFI or native socket client) |
| `xunit` / `Microsoft.NET.Test.Sdk` / `coverlet.collector` | Test-only | `Apache-2.0` / `MIT` | `VDesk.Tests` (Not shipped) | Unit testing only |

---

## 3. OS-Provided Runtime Components (Not Redistributed)

- **Windows `mstscax.dll` (`MsRdpClient`)**: Invoked via standard COM/ActiveX registration present on Windows 10/11 hosts in `VDesk.Transports.Rdp.Windows`; no Microsoft binary is redistributed.
- **UI Vector Glyphs & Linux Tux Emblem**: All UI vector icons (including the 4-pane window glyph) are original clean-room `PathGeometry` assets authored for this repository (no third-party trademarked logos redistributed). The Linux penguin emblem is inspired by the Linux Tux mascot by Larry Ewing (`lewing@isc.tamu.edu`).
- **Noto Sans CJK KR (`src/VDesk.App.Android/Assets/Fonts/NotoSansCJKkr-Regular.otf`)**: Bundled in Android builds only for universal Korean, Japanese, Simplified Chinese, and Latin UI rendering; licensed under the **SIL Open Font License 1.1 (`OFL-1.1`)** (`src/VDesk.App.Android/Assets/Fonts/OFL.txt`).
