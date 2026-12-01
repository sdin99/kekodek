<#
.SYNOPSIS
Generates an Android upload keystore OUTSIDE the repository and prints the Base64 value
for configuring GitHub Environment ('release') secrets. Never store .jks/.keystore files inside Git!
#>
param(
    [string]$OutputKeystorePath = "$env:USERPROFILE\.kekodek-signing\kekodek-upload.jks",
    [string]$Alias = "kekodek-upload"
)

$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $OutputKeystorePath
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$keytool = Get-Command keytool -ErrorAction SilentlyContinue
if (-not $keytool) {
    throw "keytool not found in PATH. Run from a machine with OpenJDK 17+ installed."
}

& $keytool.Source -genkeypair -v `
    -keystore $OutputKeystorePath `
    -alias $Alias `
    -keyalg RSA `
    -keysize 4096 `
    -validity 10000

$b64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($OutputKeystorePath))
Write-Host "`n=== GitHub Environment ('release') Secrets ===" -ForegroundColor Cyan
Write-Host "1. ANDROID_KEY_ALIAS       = $Alias"
Write-Host "2. ANDROID_KEYSTORE_PASS   = (the store password you entered)"
Write-Host "3. ANDROID_KEY_PASS        = (the key password you entered)"
Write-Host "4. ANDROID_KEYSTORE_BASE64 = (copied to clipboard if Set-Clipboard is available)"
try {
    Set-Clipboard -Value $b64
    Write-Host "-> Base64 keystore copied to clipboard! Back up $OutputKeystorePath securely per Security Team policy." -ForegroundColor Green
} catch {
    Write-Host $b64
}
