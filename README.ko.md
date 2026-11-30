<div align="center">
  <img src="assets/kekodek-logo.svg" width="96" height="96" alt="Kekodek Logo" />
  <h1>Kekodek (케코덱)</h1>
  <p><strong>Kernel &amp; Konsole Deck</strong> — 최소 권한·보안 강화형 통합 원격 세션 &amp; 가상화 워크벤치</p>
  <p>
    <a href="README.md">English README</a> ·
    <a href="SECURITY.md">보안 아키텍처 (SECURITY)</a> ·
    <a href="THIRD-PARTY-NOTICES.md">오픈소스 고지</a> ·
    <a href="LICENSE">Apache-2.0 라이선스</a>
  </p>
</div>

---

## 소개

**Kekodek** (`dev.kekodek.client`)은 **.NET 10**과 **Avalonia 12** 기반으로 설계된 **제로 텔레메트리(Zero-Telemetry) · 표준 사용자 최소 권한(`asInvoker`)** 통합 원격 접속 및 로컬/원격 가상화 관리 데스크톱 워크벤치입니다.

Hyper-V 관리자, 원격 데스크톱(`mstsc`), SSH 터미널, SFTP/FTPS 파일 전송, WSL2, Docker/Podman 컨테이너, Proxmox VE 클러스터를 하나의 멀티탭·드래그 분할 뷰(Split View) 환경에서 일관된 보안 정책과 암호화 자격증명 금고(Vault)로 통합 제어할 수 있습니다.

> **네이밍 비하인드**: *Kernel & Konsole Deck*의 약칭이자, 갑작스럽게 뻗어버린("깨꼬닥") 서버·VM도 어디서든 즉시 콘솔을 열어 살려낸다는 위트를 담고 있습니다.

## 핵심 기능

- **통합 원격 프로토콜**
  - **RDP & Hyper-V VMBus 콘솔 (`2179`)**: 하드웨어 가속 네이티브 `MsRdpClient` 호스팅, 로그인 전(`LogonUI`)·후 동적 해상도 맞춤, 동일 호스트 다중 세션 탭, 탭 드래그 앤 드롭 분할 뷰(`2분할` / `2×2`), 클릭 확장형 **Citrix VDI 스타일 전체화면 상단 바** (실시간 클립보드·드라이브·오디오·보안키 제어).
  - **대화형 VT100/ANSI 캔버스 터미널 (`SSH` & 로컬 `ConPTY`)**: `vim`/`htop`/색상/탭 자동완성/한글 조합 지원, `~/.ssh/config` 자동 가져오기, PEM/OpenSSH 개인키 Vault 메모리 직접 복호화(디스크 평문 키 파일 생성 없음).
  - **SFTP & Explicit FTPS 파일 전송**: 듀얼 패인 스트리밍 전송 및 경로 이탈(Path Traversal)·평문 다운그레이드 차단.
  - **VNC (`RFB`)**: 표준 사용자 권한 내부에서 격리 실행되는 순수 매니지드 VNC 뷰어.
- **통합 런타임 & 하이퍼바이저 엔진**
  - **Hyper-V**: WMI v2 전원·체크포인트 제어, KVP 게스트 IP 자동 탐색, 포트 `2179` 비관리자 접속 권한 부여 스크립트 미리보기(1회성 감사형 UAC).
  - **WSL2**: 배포판 상태 관리, 즉시 터미널 연결, 캐시 메모리 회수.
  - **Docker & Podman**: 컨테이너 기동/중지, 실시간 로그/쉘 연결, 중지 컨테이너 정리.
  - **Proxmox VE**: API 토큰 인증 + **SHA-256 TLS 인증서 지문 고정(Pinning)** 기반 원격 QEMU/LXC 제어.
- **심층 방어 로컬 자격증명 금고 (Vault)**
  - 자격증명별 독립 **AES-256-GCM** 암호화 (`credentialId`를 AEAD AAD로 바인딩하여 `.vsec` 파일 바꿔치기 공격 원천 차단)
  - 기본 **Windows DPAPI (`CurrentUser`)** 래핑 + 선택형 **마스터 비밀번호** (`PBKDF2-HMAC-SHA512` `600,000`회 반복 + 유휴 시간 자동 잠금 + `ZeroMemory` 즉시 소거)
  - `%APPDATA%\Kekodek` 디렉터리 및 주요 설정/금고 파일 **NTFS ACL 상속 차단** (현재 사용자 SID 전용 격리)
- **Tailscale 전용 모바일·웹 원격 콘솔**
  - 오직 Tailscale 인터페이스(`100.64.0.0/10`, `fd7a:115c:a1e0::/48`)와 `127.0.0.1`에만 소켓 바인딩 (`0.0.0.0` 외부 노출 원천 차단)
  - CSPRNG 6자리 PIN + 지수 백오프 잠금 + `HttpOnly; SameSite=Strict` 서명 쿠키 + DNS Rebinding / CSWSH / CSRF 방어
  - 모바일 소프트 키보드 바로 위에 밀착되는 보조키 바(`Ctrl`·`Shift`·`Alt`·`Win`·`한/영`·방향키), 터미널 활성 줄 자동 리사이즈, Windows 원격 화면 가상 커서·트랙패드/직접 터치·2배 줌 패닝 지원

## 빌드 및 검증 방법

### 포터블 실행 파일 다운로드 및 실행 안내

- **GitHub Releases (무설치 포터블 `.zip`)**: **Releases** 탭에서 `Kekodek-v*-win-x64.zip` (또는 `win-arm64.zip`)을 내려받아 `SHA256SUMS.txt` 해시값을 대조한 뒤 압축을 풀고 `Kekodek.exe`를 바로 실행하세요 (`.NET 10` 런타임 내장 · 관리자 권한 불필요).
  - *SmartScreen 안내*: 현재 Microsoft Store 등록 준비 단계로 포터블 빌드는 미서명 바이너리로 제공됩니다. 첫 실행 시 Windows의 PC 보호 창이 뜨면 **[추가 정보] → [실행]** 을 눌러 실행할 수 있습니다.

### 요구 사항
- Windows 10 / Windows 11 (x64 또는 ARM64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (`10.0.100` 이상)

```powershell
# 잠금 파일(packages.lock.json) 기반 패키지 복원
dotnet restore VDesk.sln --locked-mode

# 전체 14개 프로젝트 빌드 (Kekodek.exe 생성)
dotnet build VDesk.sln -c Release

# 보안 · 라이선스 정책 · 4개 국어 키 정합성 · 단위 테스트 실행
dotnet test tests/VDesk.Tests/VDesk.Tests.csproj -c Release

# NuGet 직·간접 의존성 알려진 취약점(CVE) 검사
dotnet list VDesk.sln package --vulnerable --include-transitive
```

## 라이선스

본 프로젝트는 **[Apache License, Version 2.0](LICENSE)** 하에 배포됩니다. 저작권 및 상표권 고지는 [`NOTICE`](NOTICE), 서드파티 오픈소스 라이선스 목록 및 자동 검증 정책은 [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)를 참고하세요.
