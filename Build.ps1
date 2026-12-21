#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$Iscc = "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    [switch]$AppOnly
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = 'ZapretUI/ZapretUI.csproj'
    $version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid project version' }
    $v = [version]$version
    if ($v.Major -eq 1 -and $v.Minor -eq 0 -and $v.Build -ge 45) { throw '1.0.45 already shipped. Use 1.1.0 or later.' }
    $releaseTag = if ($v.Major -eq 1 -and $v.Minor -eq 0 -and $v.Build -ge 5) { "v1.0.$($v.Build + 45)" } else { "v$version" }
    if ($env:GITHUB_REF_TYPE -eq 'tag' -and $env:GITHUB_REF_NAME -cne $releaseTag) {
        throw "Expected $releaseTag for this build"
    }
    foreach ($line in Get-Content dependencies.sha256) {
        if ($line -notmatch '^([A-F0-9]{64})  (.+)$') { throw 'Invalid dependency manifest' }
        $file = $Matches[2]
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $Matches[1]) {
            throw "Dependency mismatch: $file"
        }
    }
    foreach ($line in Get-Content ZapretUI/runtime.sha256) {
        if ($line -notmatch '^([A-F0-9]{64})  (.+)$') { throw 'Invalid runtime manifest' }
        $expected=$Matches[1]
        $component=$Matches[2]
        if ((Get-FileHash -LiteralPath "ZapretUI/core/$component").Hash -ne $expected) {
            throw "Runtime mismatch: $component"
        }
    }
    $stage = Join-Path $PSScriptRoot "artifacts/$version-$([guid]::NewGuid().ToString('N'))"
    $app = Join-Path $stage publish
    $dist = Join-Path $stage release
    New-Item -ItemType Directory -Path $app,$dist | Out-Null
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:DebugType=None -o $app --nologo
    if ($LASTEXITCODE) { throw 'dotnet publish failed' }
    dotnet publish Broker/Broker.csproj -c Release -r win-x64 --self-contained true "-p:Version=$version" -p:PublishSingleFile=true -p:DebugType=None -o $app --nologo
    if ($LASTEXITCODE) { throw 'Service publish failed' }
    foreach ($file in 'LICENSE','THIRD_PARTY_NOTICES.md','THIRD_PARTY_LICENSES.txt') {
        if ((Get-FileHash $file).Hash -ne (Get-FileHash "$app/$file").Hash) { throw "Missing or modified $file" }
    }
    foreach ($file in 'ZapretUI.exe','ZapretUI.Service.exe',"core/v$version/bin/winws2.exe","core/v$version/ai/xray.exe","core/v$version/bin/WinDivert64.sys") {
        if (!(Test-Path "$app/$file" -PathType Leaf)) { throw "Missing $file" }
    }
    if (Get-ChildItem $app -File -Recurse -Include '*-user.txt','*.backup','*.pdb') { throw 'Unexpected local files' }
    Write-Host "Application: $app"
    if ($AppOnly) { return }
    if (!(Test-Path -LiteralPath $Iscc -PathType Leaf)) { throw 'Install Inno Setup 7 or pass -Iscc' }
    $label = if (([version]$version).Build) { $version } else { ([version]$version).ToString(2) }
    & $Iscc /Q "/DReleaseVersion=$label" "/DPublishRoot=$app" "/O$dist" /FZapretUI-Setup "$PSScriptRoot/setup.iss"
    if ($LASTEXITCODE) { throw 'Inno Setup failed' }
    $exe = Get-Item "$dist/ZapretUI-Setup.exe"
    if ($exe.Length -lt 1 -or $exe.Length -gt 268435456) { throw 'Unexpected installer size' }
    "$((Get-FileHash $exe.FullName -Algorithm SHA256).Hash)  ZapretUI-Setup.exe" | Set-Content "$dist/SHA256.txt" -Encoding ascii
    Write-Host "Installer: $dist"
    if ($env:GITHUB_ACTIONS -eq 'true') { "dist=$dist" >> $env:GITHUB_OUTPUT }
} finally {
    Pop-Location
}
