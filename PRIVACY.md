# Privacy Policy (개인정보 처리방침)

**Effective Date**: December 1, 2026  
**Product**: Kekodek (`sdin99.Kekodek`)  
**Publisher**: sdin99 (`Sungjin Lee`)

## 1. Zero Telemetry & Zero External Data Collection
**Kekodek does not collect, transmit, store, or share any personal data, analytics, crash telemetry, or usage logs to the developer or any third party.**

## 2. Local Storage Only
All user configuration and credentials remain strictly on your local Windows device under `%APPDATA%\Kekodek` with NTFS ACL isolation:
- Connection profiles and folder hierarchy (`workspace.json`)
- Pinned SSH host fingerprints (`known_hosts.json`)
- Credentials and keys encrypted locally via **AES-256-GCM + Windows DPAPI** (`vault\`)

## 3. Network Connections
Kekodek initiates network connections **solely** to the remote endpoints (RDP, SSH, SFTP, FTPS, VNC, Proxmox VE) that you explicitly configure and connect to. When the optional Tailscale Remote Console is enabled by the user, it binds exclusively to local loopback (`127.0.0.1`) and Tailscale CGNAT interfaces (`100.64.0.0/10`, `fd7a:115c:a1e0::/48`).

---

## 한국어 요약
**Kekodek은 어떠한 개인정보, 사용 통계(텔레메트리), 오류 로그도 외부 서버나 개발자에게 수집·전송하지 않습니다.**  
모든 연결 정보와 암호화된 자격증명(AES-256-GCM + Windows DPAPI)은 오직 사용자의 로컬 기기(`%APPDATA%\Kekodek`)에만 저장되며, 네트워크 통신은 사용자가 직접 지정한 원격 호스트(RDP, SSH, SFTP, FTPS, VNC, Proxmox VE 등)로만 이루어집니다.

## Contact
For privacy or security inquiries, please open an issue or contact via [https://github.com/sdin99/kekodek](https://github.com/sdin99/kekodek).
