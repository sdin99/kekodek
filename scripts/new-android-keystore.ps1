<#
.SYNOPSIS
Generates an Android upload keystore OUTSIDE the repository and copies its Base64
representation to the clipboard (or writes a CurrentUser-only ACL-hardened file if
clipboard is unavailable). Never prints secret key material to stdout/logs!
#>
param(
    [string]$OutputKeystorePath = "$env:USERPROFILE\.kekodek-signing\kekodek-upload.jks",
    [string]$Alias = "kekodek-upload"
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$fullKsPath = [System.IO.Path]::GetFullPath($OutputKeystorePath)
if ($fullKsPath.StartsWith($repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to create keystore inside the Git repository ($repoRoot). Choose a path outside the repo."
}

$dir = Split-Path -Parent $fullKsPath
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$keytool = Get-Command keytool -ErrorAction SilentlyContinue
if (-not $keytool) {
    throw "keytool not found in PATH. Run from a machine with OpenJDK 17+ installed."
}

& $keytool.Source -genkeypair -v `
    -keystore $fullKsPath `
    -alias $Alias `
    -keyalg RSA `
    -keysize 4096 `
    -validity 10000

$b64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($fullKsPath))
Write-Host "`n=== GitHub Environment ('release') Secrets ===" -ForegroundColor Cyan
Write-Host "1. ANDROID_KEY_ALIAS       = $Alias"
Write-Host "2. ANDROID_KEYSTORE_PASS   = (the store password you entered)"
Write-Host "3. ANDROID_KEY_PASS        = (the key password you entered)"

try {
    Set-Clipboard -Value $b64 -ErrorAction Stop
    Write-Host "4. ANDROID_KEYSTORE_BASE64 = [Copied to Clipboard — not printed to terminal]" -ForegroundColor Green
} catch {
    $b64File = "$fullKsPath.b64"
    [System.IO.File]::WriteAllText($b64File, $b64, (New-Object System.Text.UTF8Encoding($false)))
    if ($IsWindows -or $env:OS -eq "Windows_NT") {
        $acl = New-Object System.Security.AccessControl.FileSecurity
        $acl.SetAccessRuleProtection($true, $false)
        $sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule(
            $sid,
            [System.Security.AccessControl.FileSystemRights]::FullControl,
            [System.Security.AccessControl.AccessControlType]::Allow)
        $acl.AddAccessRule($rule)
        Set-Acl -Path $b64File -AclObject $acl
    }
    Write-Host "4. ANDROID_KEYSTORE_BASE64 = [Clipboard unavailable; written with CurrentUser-only ACL to: $b64File]" -ForegroundColor Yellow
    Write-Host "   Delete $b64File immediately after pasting into GitHub Environment ('release') secrets." -ForegroundColor Yellow
}
