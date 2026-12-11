# ToDooo release helper.
# Keeps version numbers in one place (csproj + app.manifest), builds, tests, packs a ZIP and an installer.
# ASCII-only on purpose: Windows PowerShell 5.1 reads BOM-less scripts as ANSI.
#
# Usage:
#   pwsh scripts/release.ps1 -Version 1.4.0
#   pwsh scripts/release.ps1 -Version 1.4.1 -SkipTests
#   pwsh scripts/release.ps1 -Version 1.5.0 -Deploy

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [switch]$SkipTests,
    [switch]$Deploy,
    [string]$DeployDir = 'C:\apps\ToDooo'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $root 'src/ToDooo.App/ToDooo.csproj'
$manifest = Join-Path $root 'src/ToDooo.App/app.manifest'
$tests = Join-Path $root 'tests/ToDooo.Tests/ToDooo.Tests.csproj'
$cliProj = Join-Path $root 'src/ToDooo.Cli/ToDooo.Cli.csproj'
$publishDir = Join-Path $root 'src/ToDooo.App/bin/Release/net11.0-windows10.0.26100.0/win-x64/publish'
$zipDir = Join-Path $root 'publish'

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must be MAJOR.MINOR.PATCH (e.g. 1.4.0). Got: '$Version'"
}

function Update-CsprojVersion {
    param([string]$Path, [string]$Version)
    $text = Get-Content $Path -Raw
    $text = [regex]::Replace($text, '<Version>[^<]*</Version>', "<Version>$Version</Version>")
    $text = [regex]::Replace($text, '<AssemblyVersion>[^<]*</AssemblyVersion>', "<AssemblyVersion>$Version.0</AssemblyVersion>")
    $text = [regex]::Replace($text, '<FileVersion>[^<]*</FileVersion>', "<FileVersion>$Version.0</FileVersion>")
    $text = [regex]::Replace($text, '<InformationalVersion>[^<]*</InformationalVersion>', "<InformationalVersion>$Version</InformationalVersion>")
    Set-Content -Path $Path -Value $text -NoNewline -Encoding UTF8
}

function Update-ManifestVersion {
    param([string]$Path, [string]$Version)
    $text = Get-Content $Path -Raw
    $text = [regex]::Replace($text, 'assemblyIdentity version="[^"]*"', 'assemblyIdentity version="' + $Version + '.0"')
    Set-Content -Path $Path -Value $text -NoNewline -Encoding UTF8
}

Write-Host "[1/7] Version -> $Version"
Update-CsprojVersion -Path $csproj -Version $Version
Update-ManifestVersion -Path $manifest -Version $Version

# 从 CHANGELOG.md 抽出本版本一节，写成 RELEASE_NOTES.md：
# CI 用它当 GitHub Release 正文，所以缺这一节就直接失败，免得又发出「没有更新内容」的版本。
Write-Host "[2/7] Release notes -> $Version"
$changelog = Join-Path $root 'CHANGELOG.md'
$notesPath = Join-Path $root 'RELEASE_NOTES.md'
if (-not (Test-Path $changelog)) { throw "CHANGELOG.md not found: $changelog" }
$lines = @(Get-Content $changelog)
$start = -1
$end = -1
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -notmatch '^##\s') { continue }
    if ($start -lt 0) {
        if ($lines[$i] -match ('^##\s+' + [regex]::Escape($Version) + '(\s|$)')) { $start = $i }
    } else {
        $end = $i
        break
    }
}
if ($start -lt 0) { throw "CHANGELOG.md has no section for $Version. Add one before releasing." }
if ($end -lt 0) { $end = $lines.Count }
$body = (($lines[($start + 1)..($end - 1)]) -join "`n").Trim()
if ($body.Length -lt 10) { throw "CHANGELOG.md section for $Version is empty." }
Set-Content -Path $notesPath -Value $body -Encoding UTF8
Write-Host "  $($body.Length) chars"

if ($SkipTests) {
    Write-Host '[3/7] Tests skipped'
} else {
    Write-Host '[3/7] Running tests'
    dotnet test $tests
    if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE" }
}

Write-Host '[4/7] Publishing self-contained Release (win-x64)'
dotnet publish $csproj -c Release -p:Platform=x64 -p:PublishProfile=win-x64
if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE" }

# 命令行入口单独发布成单文件，放进 <app>\cli\：安装包和 ZIP 都会把它带上，
# 安装目录里 {app}\cli 会被加进用户 PATH，所以 td 可以直接敲。
Write-Host '[5/7] Publishing CLI (td.exe, single file)'
$cliDir = Join-Path $publishDir 'cli'
if (Test-Path $cliDir) { Remove-Item $cliDir -Recurse -Force }
dotnet publish $cliProj -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $cliDir
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed with exit code $LASTEXITCODE" }

Write-Host '[6/7] Packing ZIP'
New-Item -ItemType Directory -Path $zipDir -Force | Out-Null
$zip = Join-Path $zipDir "ToDooo-$Version-win-x64.zip"
$stage = Join-Path ([System.IO.Path]::GetTempPath()) ('todooo-stage-' + [guid]::NewGuid().ToString('N'))
$stageApp = Join-Path $stage 'ToDooo'
New-Item -ItemType Directory -Path $stageApp -Force | Out-Null
Copy-Item -Path (Join-Path $publishDir '*') -Destination $stageApp -Recurse -Force
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $stage -Recurse -Force

$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
Set-Content -Path ($zip + '.sha256') -Value $hash -Encoding ASCII

Write-Host ''
Write-Host "ZIP  : $zip"
Write-Host ("SIZE : {0:N1} MB" -f ((Get-Item $zip).Length / 1MB))
Write-Host "SHA  : $hash"

Write-Host '[7/7] Building installer (skipped when Inno Setup is absent)'
$iscc = @(
    'C:\Program Files (x86)\Inno Setup 6\ISCC.exe',
    'C:\Program Files\Inno Setup 6\ISCC.exe'
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if ($iscc) {
    & $iscc "/DAppVersion=$Version" "/DSourceDir=$publishDir" (Join-Path $root 'installer\ToDooo.iss')
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed with exit code $LASTEXITCODE" }

    $setup = Join-Path $zipDir "ToDooo-$Version-setup.exe"
    $setupHash = (Get-FileHash $setup -Algorithm SHA256).Hash
    Set-Content -Path ($setup + '.sha256') -Value $setupHash -Encoding ASCII
    Write-Host ''
    Write-Host "SETUP: $setup"
    Write-Host ("SIZE : {0:N1} MB" -f ((Get-Item $setup).Length / 1MB))
    Write-Host "SHA  : $setupHash"
} else {
    Write-Host 'Inno Setup not found, installer skipped'
}

if ($Deploy) {
    if (-not (Test-Path $DeployDir)) { throw "Deploy dir not found: $DeployDir" }
    Write-Host "[deploy] Replacing $DeployDir"
    $running = Get-Process ToDooo -ErrorAction SilentlyContinue
    if ($running) {
        $running | Stop-Process -Force
        Start-Sleep -Milliseconds 500
    }
    robocopy $publishDir $DeployDir /MIR /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }
    Start-Process (Join-Path $DeployDir 'ToDooo.exe')
    Write-Host '[deploy] Done'
}

Write-Host ''
Write-Host 'Next steps:'
Write-Host "  git add -A"
Write-Host "  git commit -m ""release: v$Version"""
Write-Host "  git tag v$Version"
Write-Host '  git push github main --tags'