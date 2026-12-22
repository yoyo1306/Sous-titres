param(
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$pub  = Join-Path $root "publish"
$dist = Join-Path $root "dist"

Get-Process SousTitres, SousTitresFR -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 400

if (Test-Path $pub) { Remove-Item $pub -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dist | Out-Null
Get-ChildItem $dist -Filter "*.exe" | Remove-Item -Force -ErrorAction SilentlyContinue

Write-Host "[1/3] Publication WinUI 3 self-contained (.NET 10 win-x64)..." -ForegroundColor Cyan
dotnet publish (Join-Path $root "SousTitresFR.csproj") `
    -c Release -r win-x64 --self-contained true `
    -p:Platform=x64 `
    -p:WindowsAppSDKSelfContained=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -o $pub
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[2/3] Nettoyage des langues et runtimes inutilises..." -ForegroundColor Cyan
$linuxRt = Join-Path $pub "runtimes\vulkan\linux-x64"
if (Test-Path $linuxRt) { Remove-Item $linuxRt -Recurse -Force }
$keepDirs = @("runtimes", "assets", "fr", "fr-FR", "en", "en-US", "Microsoft.UI.Xaml")
Get-ChildItem -Path $pub -Directory | Where-Object { $keepDirs -notcontains $_.Name } | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

if (-not $SkipInstaller) {
    $iscc = Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
    if (-not $iscc) {
        $candidates = @(
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        )
        $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    }

    if ($iscc) {
        Write-Host "[3/3] Compilation de l'installateur Inno Setup 6..." -ForegroundColor Cyan
        & $iscc (Join-Path $root "installer\SousTitresFR.iss")
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        $setup = Get-ChildItem $dist -Filter "Sous-titres-Setup-*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($setup) {
            $mb = [math]::Round($setup.Length / 1MB, 1)
            Write-Host "Installateur genere : $($setup.FullName) ($mb Mo)" -ForegroundColor Green
        }
    } else {
        Write-Warning "Inno Setup 6 (ISCC.exe) introuvable : seul publish\SousTitres.exe a ete genere."
    }
}
