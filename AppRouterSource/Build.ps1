[CmdletBinding()]
param([switch]$TestOnly)
$ErrorActionPreference='Stop'
$root = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $root 'ZapretUI\core\bin'
$inc = Join-Path $root 'EngineSource\src\nfq2\windows\windivert'
$dll = Join-Path $bin 'WinDivert.dll'
$obj = Join-Path $PSScriptRoot 'obj'
$finder = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $finder -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) {throw 'MSVC for Windows x64 is required.'}
$devShell = Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1'
New-Item -ItemType Directory -Force -Path $obj | Out-Null
& $devShell -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
Push-Location -LiteralPath $obj
try {
    if (!(($env:INCLUDE -split ';') | Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $_ 'winsock2.h')) })) {
        # Optional offline SDK, verified NuGet archives from Microsoft. No installs.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $sdk = Join-Path $obj 'sdk'
        $sha = @{
            'microsoft.windows.sdk.cpp.10.0.26100.9457.nupkg'='1C8B332ABBA402808880DDBA4D70E663F834DED44CF4771A2C191E9485E7CDCD'
            'microsoft.windows.sdk.cpp.x64.10.0.26100.9457.nupkg'='52BD17C63D3B6D268F385C358F34D0EB595B9C1DEB3273855ABD2EC5C095D132'
        }
        foreach($key in $sha.Keys) {
            $package = Join-Path $obj $key
            if(!(Test-Path -LiteralPath $package) -or (Get-FileHash -LiteralPath $package).Hash -ne $sha[$key]) {
                throw 'Install Windows SDK or provide the verified Microsoft SDK packages. See README.'
            }
            if((Test-Path -LiteralPath "$package.ok") -and (Test-Path -LiteralPath "$sdk\c\bin\10.0.26100.0\x64\ServicingCommon.dll")){continue}
            $zip=[System.IO.Compression.ZipFile]::OpenRead($package)
            try {
                foreach($entry in $zip.Entries) {
                    if($entry.FullName -notmatch '^c/(Include/10\.0\.26100\.0/(um|shared|ucrt)/.+|(?:um|ucrt)/x64/[^/]+\.lib|bin/10\.0\.26100\.0/x64/(rc\.exe|rcdll\.dll|mt\.exe|ServicingCommon\.dll))$') {continue}
                    $dest=[System.IO.Path]::GetFullPath((Join-Path $sdk $entry.FullName))
                    if(!$dest.StartsWith("$sdk\",[StringComparison]::OrdinalIgnoreCase)) {throw 'Bad SDK path'}
                    [System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dest)) | Out-Null
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$dest,$true)
                }
            } finally { $zip.Dispose() }
            New-Item -ItemType File -Path "$package.ok" -Force | Out-Null
        }
        $headers="$sdk\c\Include\10.0.26100.0"
        $env:INCLUDE+=";$headers\ucrt;$headers\shared;$headers\um"
        $env:LIB+=";$sdk\c\ucrt\x64;$sdk\c\um\x64"
        $env:PATH="$sdk\c\bin\10.0.26100.0\x64;$env:PATH"
    }
    $exports = & dumpbin.exe /nologo /exports $dll
    if ($LASTEXITCODE) {throw 'Cannot read WinDivert exports.'}
    $names = @($exports | ForEach-Object { if ($_ -match '^\s+\d+\s+[a-fA-F0-9]+\s+[a-fA-F0-9]+\s+(WinDivert\w+)\s*$') { $Matches[1] } })
    if ($names -notcontains 'WinDivertOpen') {throw 'Incorrect WinDivert build.'}
    @('LIBRARY WinDivert.dll','EXPORTS') + $names | Set-Content -LiteralPath WinDivert.def -Encoding ascii
    & lib.exe /nologo /machine:x64 /def:WinDivert.def /out:WinDivert.lib
    if ($LASTEXITCODE) {throw 'Import library build failed.'}
    $common = @('/nologo','/c','/O2','/MT','/W4','/WX','/GS','/guard:cf','/Gy','/utf-8','/D_WIN32_WINNT=0x0A00','/DWIN32_LEAN_AND_MEAN','/DNOMINMAX',"/I$inc")
    & cl.exe @common ..\pb_relay.c
    if ($LASTEXITCODE) {throw 'Relay build failed.'}
    $options = @('/nologo','/machine:x64','/subsystem:console','/DYNAMICBASE','/HIGHENTROPYVA','/NXCOMPAT','/CETCOMPAT','/guard:cf','/OPT:REF','/OPT:ICF','/Brepro','/INCREMENTAL:NO','/MANIFEST:EMBED','WinDivert.lib','Ws2_32.lib','Iphlpapi.lib','Advapi32.lib','pb_relay.obj')
    & cl.exe @common /std:c++20 /EHsc /permissive- ..\Router.cpp
    if ($LASTEXITCODE) {throw 'Router build failed.'}
    & link.exe @options Router.obj /OUT:ZapretUI.AppRouter.exe
    if ($LASTEXITCODE) {throw 'Router link failed.'}
    & cl.exe @common /std:c++20 /EHsc /permissive- /wd4505 ..\Tests.cpp
    if ($LASTEXITCODE) {throw 'Test build failed.'}
    & link.exe @options Tests.obj /OUT:Tests.exe
    if ($LASTEXITCODE) {throw 'Test link failed.'}
    Copy-Item -LiteralPath $dll -Destination $obj -Force
    & .\Tests.exe
    if ($LASTEXITCODE) {throw "Offline tests failed ($LASTEXITCODE)."}
    if (!$TestOnly) {
        Copy-Item -LiteralPath '.\ZapretUI.AppRouter.exe' -Destination $bin -Force
        Get-FileHash -LiteralPath (Join-Path $bin 'ZapretUI.AppRouter.exe')
    }
} finally {Pop-Location}
