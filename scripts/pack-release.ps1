param(
    [string]$Version = "0.1.0",
    [string]$OutputDir = "publish/release",
    [string[]]$Runtimes = @("win-x64", "win-arm64"),
    [switch]$BuildMsix,
    [string]$StoreIdentityName = "sdin99.Kekodek",
    [string]$StorePublisher = "CN=755E8139-1D91-4703-8DE9-FD3527AE09CF",
    [string]$StorePublisherDisplayName = "sdin99",
    [string]$StoreDisplayName = "Kekodek"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$desktopProj = Join-Path $repoRoot "src/VDesk.App.Desktop/VDesk.App.Desktop.csproj"
$outFull = if ([System.IO.Path]::IsPathRooted($OutputDir)) { $OutputDir } else { Join-Path $repoRoot $OutputDir }

if (Test-Path $outFull) {
    Remove-Item -Recurse -Force $outFull
}
New-Item -ItemType Directory -Force -Path $outFull | Out-Null

$checksumLines = New-Object System.Collections.Generic.List[string]

foreach ($rid in $Runtimes) {
    $stageDir = Join-Path $outFull "stage-$rid"
    Write-Host "==> Publishing self-contained Kekodek $Version ($rid)..."
    dotnet publish $desktopProj `
        -c Release `
        -r $rid `
        --self-contained true `
        -p:AppVersion=$Version `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -o $stageDir

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $rid"
    }

    foreach ($docFile in @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.md", "README.md", "README.ko.md")) {
        $srcDoc = Join-Path $repoRoot $docFile
        if (Test-Path $srcDoc) {
            Copy-Item -LiteralPath $srcDoc -Destination (Join-Path $stageDir $docFile) -Force
        }
    }

    $zipName = "Kekodek-v$Version-$rid.zip"
    $zipPath = Join-Path $outFull $zipName
    Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $zipPath -Force

    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines.Add("$hash  $zipName")
    Write-Host "    Created $zipName ($hash)"

    if ($BuildMsix) {
        $msixStage = Join-Path $outFull "msix-stage-$rid"
        Copy-Item -Path $stageDir -Destination $msixStage -Recurse -Force
        $msixAssetsDst = Join-Path $msixStage "Assets"
        New-Item -ItemType Directory -Force -Path $msixAssetsDst | Out-Null
        Copy-Item -Path (Join-Path $repoRoot "packaging/msix/Assets/*.png") -Destination $msixAssetsDst -Force

        $arch = if ($rid -eq "win-arm64") { "arm64" } else { "x64" }
        $numericVer = ($Version -split '-')[0]
        $msixVer = if (($numericVer -split '\.').Count -eq 3) { "$numericVer.0" } else { $numericVer }
        $tpl = [System.IO.File]::ReadAllText((Join-Path $repoRoot "packaging/msix/Package.appxmanifest.template"), [System.Text.Encoding]::UTF8)
        $manifestXml = $tpl.
            Replace("__IDENTITY_NAME__", $StoreIdentityName).
            Replace("__PUBLISHER_CN__", $StorePublisher).
            Replace("__PUBLISHER_DISPLAY_NAME__", $StorePublisherDisplayName).
            Replace("__DISPLAY_NAME__", $StoreDisplayName).
            Replace("__MSIX_VERSION__", $msixVer).
            Replace("__ARCH__", $arch)

        [System.IO.File]::WriteAllText(
            (Join-Path $msixStage "AppxManifest.xml"),
            $manifestXml,
            (New-Object System.Text.UTF8Encoding($false)))

        $makeAppx = Get-Command "makeappx.exe" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
        if (-not $makeAppx) {
            $sdkHits = Get-ChildItem -Path "${env:ProgramFiles(x86)}\Windows Kits\10\bin" -Filter "makeappx.exe" -Recurse -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } |
                Sort-Object FullName -Descending
            $makeAppx = $sdkHits | Select-Object -ExpandProperty FullName -First 1
        }

        if ($makeAppx) {
            $msixName = "Kekodek-v$Version-$rid.msix"
            $msixPath = Join-Path $outFull $msixName
            & $makeAppx pack /d $msixStage /p $msixPath /o | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "makeappx.exe failed for $rid" }
            Write-Host "    Created Microsoft Store package: $msixName"
            Remove-Item -Recurse -Force $msixStage -ErrorAction SilentlyContinue
        } else {
            Write-Warning "Windows 10/11 SDK (makeappx.exe) not found; staged MSIX layout kept at $msixStage"
        }
    }

    Remove-Item -Recurse -Force $stageDir
}

$sumsPath = Join-Path $outFull "SHA256SUMS.txt"
[System.IO.File]::WriteAllLines($sumsPath, $checksumLines, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "==> Wrote $sumsPath"
