[CmdletBinding()]
param([string]$Compiler)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $Compiler) {
    $Compiler = @(
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue).Source
        (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
}
if (-not $Compiler) { throw 'Install Inno Setup 6 or supply -Compiler.' }
$artifacts = Join-Path $repo 'artifacts'
$scratch = Join-Path $artifacts ('publish-' + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $scratch 'app'
$build = Join-Path $scratch 'build'
$project = Join-Path $repo 'src\MusicPlayer.Desktop\MusicPlayer.Desktop.csproj'
New-Item -ItemType Directory -Path $stage -Force | Out-Null
try {
    dotnet publish $project -c Release -r win-x64 --self-contained true --artifacts-path $build -o $stage -m:1 -p:MSBuildEnableWorkloadResolver=false -p:NuGetAudit=false -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    $required = 'MusicPlayer.Desktop.exe','coreclr.dll','PresentationFramework.dll','e_sqlite3.dll',
        'Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll',
        'libvlc\win-x64\libvlc.dll','libvlc\win-x64\plugins\codec\libavcodec_plugin.dll'
    foreach ($item in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $item))) { throw "Missing file: $item" }
    }
    # The short-lived process also releases native plugins that LibVLC keeps loaded after scanning.
    $shellName = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
    $cacheGenerator = Join-Path $PSScriptRoot 'New-VlcPluginCache.ps1'
    & (Join-Path $PSHOME $shellName) -NoLogo -NoProfile -NonInteractive -File $cacheGenerator -VlcDirectory (Join-Path $stage 'libvlc\win-x64')
    if ($LASTEXITCODE -ne 0) { throw 'LibVLC plugin cache generation failed.' }
    if (Get-ChildItem $stage -Recurse -File | Where-Object { $_.Name -match '^(xunit|testhost|MusicPlayer\.Tests|Microsoft\.TestPlatform)' }) {
        throw 'Unexpected test files in the release.'
    }
    Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'licenses') -Destination $stage -Recurse
    $assets = Get-Content (Join-Path $build 'obj\MusicPlayer.Desktop\project.assets.json') -Raw | ConvertFrom-Json
    $packages = @($assets.libraries.PSObject.Properties | Where-Object { $_.Value.type -eq 'package' } | ForEach-Object { $_.Value.path })
    $runtime = Get-Content (Join-Path $stage 'MusicPlayer.Desktop.runtimeconfig.json') -Raw | ConvertFrom-Json
    foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
        $packages += $framework.name.ToLowerInvariant() + '.runtime.win-x64/' + $framework.version
    }
    foreach ($package in $packages) {
        foreach ($folder in $assets.packageFolders.PSObject.Properties.Name) {
            $directory = Join-Path $folder $package
            if (-not (Test-Path -LiteralPath $directory)) { continue }
            $docs = Get-ChildItem $directory -File | Where-Object { $_.Name -match '^(license|copying|third-party-notices)(\..*)?$' }
            foreach ($doc in $docs) {
                $name = $package.Replace('/', '-') + '-' + $doc.Name
                Copy-Item -LiteralPath $doc.FullName -Destination (Join-Path $stage "licenses\$name")
            }
            break
        }
    }
    & $Compiler '/Qp' "/DPublishDir=$stage" (Join-Path $PSScriptRoot 'MusicPlayer.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE" }
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $artifacts 'MusicPlayer-Setup.exe')
}
finally {
    $actual = (Resolve-Path -LiteralPath $scratch).Path
    if ([IO.Path]::GetDirectoryName($actual) -eq (Resolve-Path -LiteralPath $artifacts).Path -and
        [IO.Path]::GetFileName($actual) -match '^publish-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $actual -Recurse -Force
    }
}
