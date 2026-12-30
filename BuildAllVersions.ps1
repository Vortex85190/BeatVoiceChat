param(
    [string]$BSInstancesRoot = "D:\BSManager\BSInstances",
    [string]$OutDir = ".\dist"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$csproj = Join-Path $PSScriptRoot "BeatVoiceChat.csproj"
$lic = Join-Path $PSScriptRoot "LICENSE"

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

$allInstances = Get-ChildItem $BSInstancesRoot -Directory | Where-Object {
    (Test-Path (Join-Path $_.FullName "Plugins\SiraUtil.dll")) -and
    (Test-Path (Join-Path $_.FullName "Plugins\BSML.dll"))
}
# Fallback MultiplayerCore.dll (compile-time reference only) for instances that do not ship it (e.g. 1.44.1)
$fallbackCore = $allInstances | Where-Object { Test-Path (Join-Path $_.FullName "Plugins\MultiplayerCore.dll") } |
    Where-Object { $_.Name -ne "Beat Saber" } | Sort-Object Name -Descending | Select-Object -First 1
$instances = $allInstances

foreach ($inst in $instances) {
    $verName = if ($inst.Name -eq "Beat Saber") { "1.47.0" } else { $inst.Name }
    Write-Host "Building BeatVoiceChat for Beat Saber $verName..." -ForegroundColor Cyan

    $corePath = Join-Path $inst.FullName "Plugins\MultiplayerCore.dll"
    if (-not (Test-Path $corePath)) { $corePath = Join-Path $fallbackCore.FullName "Plugins\MultiplayerCore.dll" }
    dotnet build $csproj -c Release -p:BeatSaberDir="$($inst.FullName)" -p:MultiplayerCorePath="$corePath" --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $verName" }

    $dll = Join-Path $PSScriptRoot "bin\Release\netstandard2.1\BeatVoiceChat.dll"
    $zipPath = Join-Path $OutDir "BeatVoiceChat-BS$verName.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    $zip = [System.IO.Compression.ZipFile]::Open($zipPath, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $dll, "Plugins/BeatVoiceChat.dll", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $zip, $lic, "LICENSE", [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
    finally { $zip.Dispose() }
    Write-Host "Created $zipPath" -ForegroundColor Green
}

$sumsPath = Join-Path $OutDir "SHA256SUMS.txt"
$lines = Get-ChildItem $OutDir -Filter "BeatVoiceChat-BS*.zip" | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$h  $($_.Name)"
}
Set-Content -Path $sumsPath -Value $lines -Encoding ASCII
Write-Host "Created $sumsPath" -ForegroundColor Cyan
