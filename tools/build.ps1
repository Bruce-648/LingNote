param([switch]$SkipRestore)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $projectRoot
$releaseVersion = (([xml](Get-Content -LiteralPath 'src/LingNote/LingNote.csproj' -Raw)).SelectSingleNode('//PropertyGroup/Version')).InnerText.Trim()

$releaseDir = Join-Path "artifacts" $releaseVersion
$publishDir = Join-Path $releaseDir "_publish"
if (Test-Path -LiteralPath $publishDir) { Remove-Item -LiteralPath $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force $publishDir | Out-Null

$publishArguments = @('publish','src/LingNote','-c','Release','-r','win-x64','--self-contained','true','-p:PublishSingleFile=false','-o',$publishDir)
if ($SkipRestore) { $publishArguments += '--no-restore' } else { $publishArguments += @('--configfile','NuGet.Config') }
& dotnet @publishArguments
if ($LASTEXITCODE -ne 0) { throw '发布失败' }

# Remove debug symbols from release staging
Get-ChildItem -LiteralPath $publishDir -Filter '*.pdb' -Recurse -File | Remove-Item -Force

# Strip LibVLC plugins unused for local media playback (streaming/mux/visualization/lua)
$vlcRoot = Join-Path $publishDir 'libvlc/win-x64'
foreach ($rel in @('lua','plugins/access_output','plugins/stream_out','plugins/mux','plugins/visualization','plugins/services_discovery','plugins/lua','plugins/video_splitter')) {
    $target = Join-Path $vlcRoot $rel
    if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Recurse -Force }
}

New-Item -ItemType Directory -Force (Join-Path $publishDir 'models'), (Join-Path $publishDir 'licenses') | Out-Null
Copy-Item assets/model-manifest.json (Join-Path $publishDir 'models/')
Copy-Item assets/USER-GUIDE.md (Join-Path $publishDir 'README.md')
Copy-Item assets/THIRD-PARTY-NOTICES.txt $publishDir
Copy-Item assets/Geist-OFL.txt (Join-Path $publishDir 'licenses/')
Copy-Item assets/Markdig-LICENSE.txt (Join-Path $publishDir 'licenses/')
Copy-Item assets/WHISPER-LICENSE.txt (Join-Path $publishDir 'licenses/')
if (Test-Path -LiteralPath '.packages/naudio/2.2.1/license.txt') {
    Copy-Item .packages/naudio/2.2.1/license.txt (Join-Path $publishDir 'licenses/NAudio.txt')
}
if (Test-Path -LiteralPath '.packages/whisper.net/1.9.1/LICENSE') {
    Copy-Item .packages/whisper.net/1.9.1/LICENSE (Join-Path $publishDir 'licenses/Whisper.net.txt')
}
if (Test-Path -LiteralPath '.packages/microsoft.windowsdesktop.app.runtime.win-x64/10.0.12/LICENSE') {
    Copy-Item .packages/microsoft.windowsdesktop.app.runtime.win-x64/10.0.12/LICENSE (Join-Path $publishDir 'licenses/WindowsDesktop.txt')
}

# 1. Build Inno Setup installer (no offline models, no user data)
$publishAbs = (Resolve-Path -LiteralPath $publishDir).Path
& tools/Inno/ISCC.exe "/DAppVersion=$releaseVersion" "/DPublishRoot=$publishAbs" tools/installer.iss
if ($LASTEXITCODE -ne 0) { throw '安装包编译失败' }

$releaseInstaller = Get-Item (Join-Path $releaseDir "LingNote-$releaseVersion-Setup.exe")
$releaseHash = (Get-FileHash -LiteralPath $releaseInstaller.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($releaseInstaller.FullName+'.sha256', $releaseHash+'  '+$releaseInstaller.Name+[Environment]::NewLine, [Text.Encoding]::ASCII)

# 2. Build portable ZIP archive (no offline models, no user data)
$portableStage = Join-Path $releaseDir "_portable_stage"
if (Test-Path -LiteralPath $portableStage) { Remove-Item -LiteralPath $portableStage -Recurse -Force }
$portableRoot = Join-Path $portableStage "LingNote-$releaseVersion-win-x64"
Copy-Item -LiteralPath $publishDir -Destination $portableRoot -Recurse -Force

$portableZipPath = Join-Path $releaseDir "LingNote-$releaseVersion-win-x64-portable.zip"
if (Test-Path -LiteralPath $portableZipPath) { Remove-Item -LiteralPath $portableZipPath -Force }
Compress-Archive -Path $portableRoot -DestinationPath $portableZipPath -CompressionLevel Optimal
Remove-Item -LiteralPath $portableStage -Recurse -Force

$portableZip = Get-Item $portableZipPath
$portableHash = (Get-FileHash -LiteralPath $portableZip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText($portableZip.FullName+'.sha256', $portableHash+'  '+$portableZip.Name+[Environment]::NewLine, [Text.Encoding]::ASCII)

# 3. Sync local app/ folder if LingNote is not currently running
$running = Get-Process -Name 'LingNote' -ErrorAction SilentlyContinue
if (-not $running) {
    try {
        if (Test-Path -LiteralPath 'app') { Remove-Item -LiteralPath 'app' -Recurse -Force }
        Copy-Item -LiteralPath $publishDir -Destination 'app' -Recurse -Force
        if (Test-Path -LiteralPath 'library-location.json') {
            Copy-Item -LiteralPath 'library-location.json' -Destination 'app/library-location.json' -Force
        }
        Write-Host "Updated local app/ directory."
    } catch {
        Write-Warning "Skipped updating local app/ directory (files in use): $($_.Exception.Message)"
    }
} else {
    Write-Warning "LingNote is currently running; skipped updating local app/ directory."
}

# Clean up temporary publish staging folder
Remove-Item -LiteralPath $publishDir -Recurse -Force

Write-Host ""
Write-Host "=== Release $releaseVersion Artifacts ==="
@($releaseInstaller, $portableZip) | ForEach-Object {
    $hash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    [PSCustomObject]@{
        File   = $_.Name
        SizeMB = [math]::Round($_.Length / 1MB, 2)
        SHA256 = $hash
    }
} | Format-Table -AutoSize
