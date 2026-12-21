#Requires -Version 5
# Builds the LiveNBT release into installer\dist:
#   LiveNBT-Setup.exe      - Windows installer wizard (self-contained, embeds the agent jar)
#   LiveNBT-Setup-linux    - the same wizard for Linux servers (self-contained, x64)
#   livenbt-agent.jar      - the agent on its own (servers, manual installs)
#   livenbt-release.json   - which Minecraft version this release supports (read by the installer
#                            and the app's update check; attach it to the GitHub release)
#   app\LiveNBT.App.exe    - the self-contained desktop app the Windows installer drops in
# Attach LiveNBT-Setup.exe, LiveNBT-Setup-linux, livenbt-agent.jar, livenbt-release.json and
# app\LiveNBT.App.exe to the GitHub release.
#
#   .\build.ps1                       full build (gradle shadowJar, app, both installers)
#   .\build.ps1 -AgentJar <jar>       reuse an agent jar that is already built
#   .\build.ps1 -SkipApp              installers only
param(
    [string]$AgentJar,
    [switch]$SkipApp
)
$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $PSCommandPath
$repo = (Resolve-Path (Join-Path $here "..")).Path
$dist = Join-Path $here "dist"
Remove-Item $dist -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $dist | Out-Null

# version facts come from the mod build, so the release manifest can never disagree with the jar
$props = @{}
Get-Content (Join-Path $repo "mod\gradle.properties") | ForEach-Object {
    if ($_ -match '^\s*([^#=]+?)\s*=\s*(.*?)\s*$') { $props[$matches[1]] = $matches[2] }
}
$version = $props["mod_version"]
$minecraft = $props["minecraft_version"]
if (-not $version -or -not $minecraft) { throw "mod_version / minecraft_version missing from mod\gradle.properties" }

if ($AgentJar) {
    # stage a private copy first: the jar may already be one of the embed locations below
    $staged = Join-Path $here "staging\agent"
    New-Item -ItemType Directory -Force $staged | Out-Null
    Copy-Item (Resolve-Path $AgentJar) (Join-Path $staged "livenbt-agent.jar") -Force
    $jar = Get-Item (Join-Path $staged "livenbt-agent.jar")
    Write-Host "==> Using the agent jar $AgentJar" -ForegroundColor Cyan
} else {
    Write-Host "==> Building the agent jar (gradlew shadowJar)" -ForegroundColor Cyan
    # drop old jars first so a failed build can never stage a stale one
    Remove-Item (Join-Path $repo "mod\build\libs\livenbt-agent-*.jar") -Force -ErrorAction SilentlyContinue
    Push-Location (Join-Path $repo "mod")
    try {
        & .\gradlew.bat --no-daemon shadowJar --console=plain
        if ($LASTEXITCODE -ne 0) { throw "gradlew shadowJar failed (exit $LASTEXITCODE)" }
    } finally { Pop-Location }
    $jar = Get-ChildItem (Join-Path $repo "mod\build\libs") -Filter "livenbt-agent-*.jar" |
           Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $jar) { throw "agent jar not found under mod/build/libs" }
}

Write-Host "==> Writing livenbt-release.json (v$version, Minecraft $minecraft)" -ForegroundColor Cyan
# built by hand: Windows PowerShell's ConvertTo-Json unrolls one-element arrays
$manifest = @"
{
  "version": "$version",
  "minecraft": "$minecraft",
  "kind": "agent",
  "agentAsset": "livenbt-agent.jar",
  "appAsset": "LiveNBT.App.exe",
  "setupAssets": ["LiveNBT-Setup.exe", "LiveNBT-Setup-linux"]
}
"@
$utf8 = New-Object System.Text.UTF8Encoding $false
[System.IO.File]::WriteAllText((Join-Path $dist "livenbt-release.json"), $manifest + "`n", $utf8)

Write-Host "==> Embedding the agent jar into the installer and the app" -ForegroundColor Cyan
$res = Join-Path $here "LiveNBT.Installer\Resources"
New-Item -ItemType Directory -Force $res | Out-Null
Copy-Item $jar.FullName (Join-Path $res "livenbt-agent.jar") -Force
Copy-Item (Join-Path $dist "livenbt-release.json") (Join-Path $res "livenbt-release.json") -Force
# the desktop app embeds the same jar so "Attach to Minecraft" is self-contained
$appRes = Join-Path $repo "app\LiveNBT.App\Resources"
New-Item -ItemType Directory -Force $appRes | Out-Null
Copy-Item $jar.FullName (Join-Path $appRes "livenbt-agent.jar") -Force
Copy-Item (Join-Path $dist "livenbt-release.json") (Join-Path $appRes "livenbt-release.json") -Force
Copy-Item $jar.FullName (Join-Path $dist "livenbt-agent.jar") -Force

if (-not $SkipApp) {
    Write-Host "==> Publishing the desktop app (self-contained, no .NET prereq)" -ForegroundColor Cyan
    dotnet publish (Join-Path $repo "app\LiveNBT.App\LiveNBT.App.csproj") -c Release -r win-x64 --self-contained `
      -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o (Join-Path $dist "app")
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (app) failed (exit $LASTEXITCODE)" }
}

$installer = Join-Path $here "LiveNBT.Installer\LiveNBT.Installer.csproj"
Write-Host "==> Publishing the Windows installer (self-contained, single file)" -ForegroundColor Cyan
dotnet publish $installer -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o $dist
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (installer win-x64) failed (exit $LASTEXITCODE)" }

Write-Host "==> Publishing the Linux installer (self-contained, single file)" -ForegroundColor Cyan
$linuxOut = Join-Path $here "staging\linux-x64"
Remove-Item $linuxOut -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $installer -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o $linuxOut
if ($LASTEXITCODE -ne 0) { throw "dotnet publish (installer linux-x64) failed (exit $LASTEXITCODE)" }
Copy-Item (Join-Path $linuxOut "LiveNBT-Setup") (Join-Path $dist "LiveNBT-Setup-linux") -Force

# single-file publishes drop a .pdb or two next to the exe; they are not release assets
Get-ChildItem $dist -Recurse -Filter "*.pdb" | Remove-Item -Force

Write-Host ""
Write-Host "Release staged in: $dist" -ForegroundColor Green
Get-ChildItem $dist -File | ForEach-Object {
    $sha = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("  {0,-22} {1,12:N0} bytes  sha256 {2}" -f $_.Name, $_.Length, $sha)
}
if (-not $SkipApp) { Write-Host "  app\LiveNBT.App.exe    <- bundled desktop app (also attach it as LiveNBT.App.exe)" }
Write-Host "On Linux: chmod +x LiveNBT-Setup-linux, then ./LiveNBT-Setup-linux (or --server <folder>)."
