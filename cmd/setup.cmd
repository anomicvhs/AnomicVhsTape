@echo off
setlocal EnableExtensions DisableDelayedExpansion
title AnomicVhsTape Setup
rem Single-file installer. The readable PowerShell implementation is embedded below.
set "ANOMIC_SETUP_FILE=%~f0"
set "ANOMIC_CHECK_ONLY=0"
set "PS=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"
if exist "%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe" set "PS=%SystemRoot%\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
if not exist "%PS%" (
    echo ERROR: Windows PowerShell is missing. Enable or repair Windows PowerShell 5.1.
    pause
    exit /b 1
)

:parse_args
if "%~1"=="" goto run_setup
if /i "%~1"=="-CheckOnly" (
    set "ANOMIC_CHECK_ONLY=1"
    shift
    goto parse_args
)
echo Usage: setup.cmd [-CheckOnly]
pause
exit /b 1

:run_setup
rem Execute the embedded source in memory. No separate .ps1 file is created.
"%PS%" -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference='Stop'; $text=[IO.File]::ReadAllText($env:ANOMIC_SETUP_FILE); $parts=$text -split '(?m)^:__ANOMIC_POWERSHELL__\r?\n',2; if($parts.Count -ne 2){throw 'Embedded setup source is missing.'}; $options=@{}; if($env:ANOMIC_CHECK_ONLY -eq '1'){$options.CheckOnly=$true}; . ([scriptblock]::Create($parts[1])) @options; exit $LASTEXITCODE"
set "RESULT=%ERRORLEVEL%"
echo(
if "%RESULT%"=="2" echo Check complete: dependencies require installation.
if not "%RESULT%"=="0" if not "%RESULT%"=="2" echo Setup did not complete successfully. Exit code: %RESULT%
pause
exit /b %RESULT%

:__ANOMIC_POWERSHELL__
# Source-only bootstrap installer for Windows x64.
# Requires Windows PowerShell 5.1. No package manager or global PATH changes.
[CmdletBinding()]
param([switch]$CheckOnly)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetDirectoryName($env:ANOMIC_SETUP_FILE)) '..'))
$bin = Join-Path $root 'bin'
$runId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8)
$stage = Join-Path $root ('.setup-' + $runId)
$toolNames = @('deno','ffmpeg','ffprobe','yt-dlp')
$nativeSdkFailure = $false
$vcAttempted = $false
$reboot = $false
$exitCode = 1
$mutex = $null
$mutexHeld = $false
$configFile = Join-Path $root 'dependencies.json'

function Say([string]$message) { Write-Host $message }
function Step([string]$message) { Write-Host "`n== $message ==" -ForegroundColor Cyan }

# Run directly, without PowerShell command aliases or a shell. Capture both streams
# concurrently, impose a timeout, and check the real executable's exit code.
function Invoke-Probe([string]$file, [string]$arguments, [int]$timeoutMs = 45000, [string]$workingDirectory = $root) {
    $p = New-Object Diagnostics.Process
    try {
        $p.StartInfo.FileName = $file
        $p.StartInfo.Arguments = $arguments
        $p.StartInfo.WorkingDirectory = $workingDirectory
        $p.StartInfo.UseShellExecute = $false
        $p.StartInfo.CreateNoWindow = $true
        $p.StartInfo.RedirectStandardInput = $true
        $p.StartInfo.RedirectStandardOutput = $true
        $p.StartInfo.RedirectStandardError = $true
        if (-not $p.Start()) { throw 'Process did not start.' }
        $p.StandardInput.Close()
        $out = $p.StandardOutput.ReadToEndAsync()
        $err = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit($timeoutMs)) {
            try { $p.Kill() } catch {}
            return [pscustomobject]@{ Code = -1; Text = 'Process timed out.' }
        }
        if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out,$err),5000)) {
            return [pscustomobject]@{ Code = -1; Text = 'Output pipes did not close.' }
        }
        return [pscustomobject]@{ Code = $p.ExitCode; Text = ($out.Result + "`n" + $err.Result).Trim() }
    } catch {
        return [pscustomobject]@{ Code = -1; Text = $_.Exception.Message }
    } finally { $p.Dispose() }
}

function Test-Tool([string]$name, [string]$file) {
    if (-not $file -or -not (Test-Path -LiteralPath $file -PathType Leaf)) {
        return [pscustomobject]@{ OK = $false; Detail = 'not found' }
    }
    $arguments = if ($name -in @('ffmpeg','ffprobe')) { '-version' } else { '--version' }
    $v = Invoke-Probe $file $arguments
    $first = ($v.Text -split '\r?\n' | Where-Object { $_.Trim() } | Select-Object -First 1)
    if ($v.Code -ne 0 -or -not $first) {
        return [pscustomobject]@{ OK = $false; Detail = "exit $($v.Code): $first" }
    }
    switch ($name) {
        'deno' {
            if ($v.Text -notmatch '(?m)^deno\s+(\d+\.\d+\.\d+)') {
                return [pscustomobject]@{ OK = $false; Detail = 'unrecognized Deno version' }
            }
            if ([version]$Matches[1] -lt [version]'2.3.0') {
                return [pscustomobject]@{ OK = $false; Detail = "$first (requires Deno 2.3.0 or newer)" }
            }
        }
        'ffmpeg' {
            if ($v.Text -notmatch '(?im)^ffmpeg version ') {
                return [pscustomobject]@{ OK = $false; Detail = 'not FFmpeg' }
            }
            $enc = Invoke-Probe $file '-hide_banner -encoders'
            if ($enc.Code -ne 0 -or $enc.Text -notmatch '(?m)^\s*V\S*\s+libx264\b' -or
                $enc.Text -notmatch '(?m)^\s*A\S*\s+aac\b' -or
                $enc.Text -notmatch '(?m)^\s*V\S*\s+png\b') {
                return [pscustomobject]@{ OK = $false; Detail = "$first (missing H.264, AAC or PNG encoders)" }
            }
            $filters = Invoke-Probe $file '-hide_banner -filters'
            if ($filters.Code -ne 0) { return [pscustomobject]@{ OK = $false; Detail = 'cannot list FFmpeg filters' } }
            foreach ($filter in @('crop','scale','fps','setsar','setpts','tpad','split','format')) {
                if ($filters.Text -notmatch ("(?m)^\s*\S+\s+" + $filter + '\s+')) {
                    return [pscustomobject]@{ OK = $false; Detail = "$first (missing $filter filter)" }
                }
            }
        }
        'ffprobe' {
            if ($v.Text -notmatch '(?im)^ffprobe version ') {
                return [pscustomobject]@{ OK = $false; Detail = 'not FFprobe' }
            }
        }
        'yt-dlp' {
            if ($first -notmatch '^\d{4}\.\d{2}\.\d{2}') {
                return [pscustomobject]@{ OK = $false; Detail = 'unrecognized yt-dlp version' }
            }
            $help = Invoke-Probe $file '--ignore-config --help'
            if ($help.Code -ne 0 -or $help.Text -notmatch '--js-runtimes') {
                return [pscustomobject]@{ OK = $false; Detail = "$first (missing JavaScript runtime support)" }
            }
        }
    }
    return [pscustomobject]@{ OK = $true; Detail = $first }
}

function Inspect-Tool([string]$name) {
    $local = Join-Path $bin ($name + '.exe')
    $candidates = @($local) + @(Get-Command ($name + '.exe') -CommandType Application -All -ErrorAction SilentlyContinue | ForEach-Object { $_.Source })
    foreach ($file in ($candidates | Select-Object -Unique)) {
        $test = Test-Tool $name $file
        if ($test.OK) {
            # An incompatible local executable would shadow a working PATH executable.
            if ($file -ine $local -and (Test-Path -LiteralPath $local)) {
                return [pscustomobject]@{ Name=$name; Local=$local; Mode='system-copy'; Staged=$null; Resolved=$file }
            }
            Say "  $name : $($test.Detail) ($file)"
            return [pscustomobject]@{ Name=$name; Local=$local; Mode='keep'; Staged=$null; Resolved=$file }
        }
    }
    return [pscustomobject]@{ Name=$name; Local=$local; Mode='download'; Staged=$null; Resolved=$local }
}

function Get-Download([string]$url, [string]$destination) {
    Say "  GET $url"
    # Windows PowerShell's native download progress remains visible.
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $destination -TimeoutSec 900 -UserAgent 'AnomicVhsTape-Setup/1.0'
    $bytes = (Get-Item -LiteralPath $destination).Length
    if ($bytes -le 0) { throw "Empty download: $url" }
    Say ('  Downloaded {0:N1} MB' -f ($bytes / 1MB))
}

function Assert-Hash([string]$file, [string]$expected) {
    if ($expected -notmatch '^[a-fA-F0-9]{64}$') { throw 'Missing or invalid publisher SHA-256 checksum.' }
    $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($actual -ine $expected) { throw "SHA-256 mismatch for $file. Download rejected; retry setup." }
    Say "  SHA-256 verified: $actual"
}

function Get-Checksum([string]$url, [string]$asset = '') {
    $file = Join-Path $stage ([Guid]::NewGuid().ToString('N') + '.sha256')
    Get-Download $url $file
    if ($asset) {
        foreach ($line in (Get-Content -LiteralPath $file)) {
            if ($line -match ('^\s*([0-9a-fA-F]{64})\s+\*?' + [regex]::Escape($asset) + '\s*$')) { return $Matches[1] }
        }
    } else {
        $value = Get-Content -LiteralPath $file -Raw
        if ($value -match '^\s*([0-9a-fA-F]{64})(?:\s|$)') { return $Matches[1] }
    }
    throw "Checksum not found: $url"
}

function Expand-ToolZip([string]$archive, [string]$destination) {
    Say "  Extracting $([IO.Path]::GetFileName($archive))"
    Expand-Archive -LiteralPath $archive -DestinationPath $destination -Force
}

function Find-Extracted([string]$folder, [string]$name) {
    $matches = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter ($name + '.exe'))
    if ($matches.Count -ne 1) { throw "Expected one $name.exe in the downloaded archive; found $($matches.Count)." }
    return $matches[0].FullName
}

# Editable version selectors are distinct from the generated, trusted hashes.
function Read-Config {
    if (-not (Test-Path -LiteralPath $configFile -PathType Leaf)) { throw 'Missing dependencies.json.' }
    $value = Get-Content -LiteralPath $configFile -Raw | ConvertFrom-Json
    $patterns = [ordered]@{
        deno = '^(?:latest|v?[0-9]+\.[0-9]+\.[0-9]+)$'
        'yt-dlp' = '^(?:latest|[0-9]{4}\.[0-9]{2}\.[0-9]{2})$'
        ffmpeg = '^(?:latest|[0-9]+\.[0-9]+(?:\.[0-9]+)?)$'
        dotnetSdk = '^(?:latest|8\.0\.[0-9]+)$'
    }
    $selectors = [ordered]@{}
    foreach ($name in $patterns.Keys) {
        $entry = $value.PSObject.Properties[$name]
        $version = 'latest'
        $hash = ''
        $algorithm = if ($name -eq 'dotnetSdk') { 'sha512' } else { 'sha256' }
        if ($null -ne $entry) {
            if ($entry.Value -isnot [pscustomobject]) { throw "Invalid dependency object: $name" }
            foreach ($property in $entry.Value.PSObject.Properties) {
                if ($property.Name -cnotin @('version', $algorithm)) { throw "Unknown dependency field: $name/$($property.Name)" }
            }
            $v = $entry.Value.PSObject.Properties['version']
            $h = $entry.Value.PSObject.Properties[$algorithm]
            if ($null -ne $v) { $version = $v.Value }
            if ($null -ne $h) {
                $pattern = if ($algorithm -eq 'sha512') { '^[a-fA-F0-9]{128}$' } else { '^[a-fA-F0-9]{64}$' }
                if ($h.Value -isnot [string] -or $h.Value -notmatch $pattern) { throw "Invalid pinned checksum: $name" }
                $hash = $h.Value.ToLowerInvariant()
            }
        }
        if ($version -isnot [string] -or $version -cnotmatch $patterns[$name]) { throw "Invalid dependency version: $name" }
        if ($name -eq 'deno' -and $version -ne 'latest' -and -not $version.StartsWith('v')) { $version = 'v' + $version }
        $selectors[$name] = $version
        $selectors["$name-$algorithm"] = $hash
    }
    return [pscustomobject]$selectors
}



function Get-StableFfmpegTag {
    # The Gyan repository also publishes rolling git builds. Select only a
    # stable, numeric release with the Windows essentials ZIP.
    for ($page=1; $page -le 5; $page++) {
        $releases = Invoke-RestMethod -Uri "https://api.github.com/repos/GyanD/codexffmpeg/releases?per_page=100&page=$page" -UserAgent 'AnomicVhsTape-Setup/1.0' -Headers @{Accept='application/vnd.github+json'}
        foreach ($release in @($releases)) {
            $tag = [string]$release.tag_name
            if ($release.draft -or $release.prerelease -or $tag -notmatch '^[0-9]+\.[0-9]+(?:\.[0-9]+)?$') { continue }
            if (@($release.assets | Where-Object { $_.name -eq "ffmpeg-$tag-essentials_build.zip" }).Count -eq 1) { return $tag }
        }
        if (@($releases).Count -lt 100) { break }
    }
    throw 'No stable Gyan FFmpeg essentials ZIP found; specify an exact version in dependencies.json.'
}

# Only lock initialization or an intentional selector/lock refresh consults release metadata.
function Get-ReleaseAsset([string]$repo, [string]$tag, [string]$assetName) {
    $api = if ($tag) { "https://api.github.com/repos/$repo/releases/tags/$tag" }
           else { "https://api.github.com/repos/$repo/releases/latest" }
    $release = Invoke-RestMethod -Uri $api -UserAgent 'AnomicVhsTape-Setup/1.0' -Headers @{Accept='application/vnd.github+json'}
    $resolvedTag = [string]$release.tag_name
    if ($tag -and $resolvedTag -cne $tag) { throw "Unexpected release tag for $repo." }
    $tag = $resolvedTag
    if ($release.draft -or $release.prerelease) { throw "Not a stable release: $repo/$tag" }
    if ($tag -notmatch '^[A-Za-z0-9._-]+$') { throw "Invalid release tag: $repo" }
    $asset = @($release.assets | Where-Object { $_.name -eq $assetName })
    if ($asset.Count -ne 1 -or $asset[0].digest -notmatch '^sha256:([a-fA-F0-9]{64})$') {
        throw "Missing publisher release asset digest: $repo/$assetName"
    }
    $hash = $Matches[1]
    $url = "https://github.com/$repo/releases/download/$tag/$assetName"
    if ($asset[0].browser_download_url -cne $url) { throw "Unexpected release URL: $repo" }
    return [pscustomobject]@{ version=$tag; url=$url; sha256=$hash }
}

function Get-SdkAsset([string]$selector) {
    $metaFile = Join-Path $stage 'dotnet-releases.json'
    Get-Download 'https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json' $metaFile
    $metadata = Get-Content -LiteralPath $metaFile -Raw | ConvertFrom-Json
    $version = if ($selector -eq 'latest') { $metadata.'latest-sdk' } else { $selector }
    if ($version -notmatch '^8\.0\.\d+$') { throw 'Invalid SDK version.' }
    foreach ($release in $metadata.releases) {
        $sdks = @()
        if ($release.PSObject.Properties['sdks']) { $sdks += @($release.sdks) }
        if ($release.PSObject.Properties['sdk']) { $sdks += @($release.sdk) }
        foreach ($entry in $sdks) {
            if ($null -eq $entry -or $entry.version -ne $version) { continue }
            $asset = $entry.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -eq 'dotnet-sdk-win-x64.zip' } | Select-Object -First 1
            if ($asset -and $asset.hash -match '^[a-fA-F0-9]{128}$' -and
                $asset.url -match '^https://(?:builds\.dotnet\.microsoft\.com|download\.visualstudio\.microsoft\.com|dotnetcli\.blob\.core\.windows\.net)/') {
                return [pscustomobject]@{ version=$version; url=$asset.url; sha512=$asset.hash }
            }
        }
    }
    throw 'Official .NET SDK checksum not found.'
}

function Resolve-Asset([string]$key) {
    if ($script:assets.ContainsKey($key)) { return $script:assets[$key] }
    $selector = $requested.PSObject.Properties[$key].Value
    $tag = if ($selector -eq 'latest') { '' } else { $selector }
    switch ($key) {
        'deno' { $entry = Get-ReleaseAsset 'denoland/deno' $tag 'deno-x86_64-pc-windows-msvc.zip' }
        'yt-dlp' { $entry = Get-ReleaseAsset 'yt-dlp/yt-dlp' $tag 'yt-dlp.exe' }
        'ffmpeg' {
            if (-not $tag) { $tag = Get-StableFfmpegTag }
            $entry = Get-ReleaseAsset 'GyanD/codexffmpeg' $tag "ffmpeg-$tag-essentials_build.zip"
        }
        'dotnetSdk' { $entry = Get-SdkAsset $selector }
    }
    $algorithm = if ($key -eq 'dotnetSdk') { 'sha512' } else { 'sha256' }
    $pin = $requested.PSObject.Properties["$key-$algorithm"].Value
    if ($pin -and $pin -ine $entry.PSObject.Properties[$algorithm].Value) { throw "Pinned checksum mismatch: $key" }
    $script:assets[$key] = $entry
    return $entry
}

function Stage-Tool($plan) {
    $name = $plan.Name
    $key = if ($name -eq 'ffprobe') { 'ffmpeg' } else { $name }
    $entry = Resolve-Asset $key
    $download = Join-Path $stage ($key + $(if ($key -eq 'yt-dlp') {'.exe'} else {'.zip'}))
    if (-not (Test-Path -LiteralPath $download)) { Get-Download $entry.url $download }
    Assert-Hash $download $entry.sha256
    $source = $download
    if ($key -ne 'yt-dlp') {
        $folder = Join-Path $stage ($key + '-extracted')
        if (-not (Test-Path -LiteralPath $folder)) { Expand-ToolZip $download $folder }
        $source = Find-Extracted $folder $name
    }
    $target = Join-Path $stage ('install-' + $name + '.exe')
    Copy-Item -LiteralPath $source -Destination $target
    $test = Test-Tool $name $target
    if (-not $test.OK) { throw "Downloaded $name failed validation: $($test.Detail)" }
    $plan.Staged = $target
}

function Install-VCRuntime {
    Step 'Microsoft Visual C++ runtime repair'
    Say 'The SDK failed to load a native runtime component. Only the x64 v14 redistributable will be attempted.'
    Say 'This is a small system prerequisite, not Visual Studio. Windows may request administrator permission.'
    $redist = Join-Path $stage 'vc_redist.x64.exe'
    Get-Download 'https://aka.ms/vc14/vc_redist.x64.exe' $redist
    $signature = Get-AuthenticodeSignature -LiteralPath $redist
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=Microsoft Corporation(?:,|$)') {
        throw 'Microsoft redistributable signature is not valid. Installation refused.'
    }
    Say '  Microsoft Authenticode signature verified.'
    $p = Start-Process -FilePath $redist -ArgumentList '/install','/passive','/norestart' -Verb RunAs -Wait -PassThru
    Say "  Redistributable exit code: $($p.ExitCode)"
    if ($p.ExitCode -in @(3010,1641)) { $script:reboot = $true }
    elseif ($p.ExitCode -notin @(0,1638,-2147023258)) { throw "Visual C++ installer failed (exit $($p.ExitCode))." }
}

# A runtime-only dotnet.exe is not sufficient. Reuse only the locked SDK version.
function Find-Sdk {
    $dirs = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $localRoot = Join-Path $root '.dotnet'
    $dirs.Add($localRoot)
    if (Test-Path -LiteralPath $localRoot -PathType Container) {
        foreach ($directory in (Get-ChildItem -LiteralPath $localRoot -Directory)) { $dirs.Add($directory.FullName) }
    }
    foreach ($directory in ($env:Path -split ';')) {
        $d = $directory.Trim().Trim('"')
        if ($d -match '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/]+[\\/][^\\/]+)') { $dirs.Add($d) }
    }
    foreach ($d in @($env:DOTNET_ROOT_X64, $env:DOTNET_ROOT,
        (Join-Path $env:ProgramFiles 'dotnet'),
        (Join-Path $env:USERPROFILE '.dotnet'),
        (Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet'))) {
        if ($d) { $dirs.Add($d) }
    }
    $found = @()
    foreach ($directory in $dirs) {
        try {
            $file = [IO.Path]::GetFullPath((Join-Path $directory 'dotnet.exe'))
            if (-not (Test-Path -LiteralPath $file -PathType Leaf) -or -not $seen.Add($file)) { continue }
        } catch { continue }
        $result = Invoke-Probe $file '--list-sdks'
        if ($result.Code -ne 0) {
            Say "  SDK check failed: $file (exit $($result.Code))"
            if (Test-NativeFailure $result) { $script:nativeSdkFailure = $true }
            continue
        }
        foreach ($line in ($result.Text -split '\r?\n')) {
            if ($line -match '^\s*(\d+\.\d+\.\d+)\s+\[') {
                $version = [version]$Matches[1]
                Say "  Found SDK $version at $file"
                if ($version.Major -eq 8) { $found += [pscustomobject]@{ File=$file; Version=$version; Major=$version.Major } }
            }
        }
    }
    return ($found | Sort-Object -Property @{Expression='Major';Descending=$false},@{Expression='Version';Descending=$true} | Select-Object -First 1)
}

function Test-NativeFailure($result) {
    return ($result.Code -in @(-1073741515,-1073741511) -or
        $result.Text -match '(?i)vcruntime|msvcp140|visual c\+\+|failed to (?:load|initialize) coreclr|failed to load.*hostfxr')
}

function Repair-NativeRuntime {
    if ($script:vcAttempted) { throw 'Native runtime repair was already attempted. Restart Windows if requested and rerun setup.' }
    $script:vcAttempted = $true
    Install-VCRuntime
}

function Install-Sdk {
    Step 'Installing local .NET 8 SDK'
    $asset = Resolve-Asset 'dotnetSdk'
    $latest = $asset.version
    $zip = Join-Path $stage 'dotnet-sdk.zip'
    Get-Download $asset.url $zip
    $actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA512).Hash
    if ($actual -ine $asset.sha512) { throw '.NET SDK SHA-512 mismatch; installation refused.' }
    Say "  SHA-512 verified: $actual"
    $localRoot = Join-Path $root '.dotnet'
    $destination = Join-Path $localRoot $latest
    $extracted = Join-Path $stage 'sdk-extracted'
    Expand-ToolZip $zip $extracted
    $test = Invoke-Probe (Join-Path $extracted 'dotnet.exe') '--list-sdks'
    if ($test.Code -ne 0 -and (Test-NativeFailure $test)) {
        Repair-NativeRuntime
        $test = Invoke-Probe (Join-Path $extracted 'dotnet.exe') '--list-sdks'
    }
    if ($test.Code -ne 0 -or $test.Text -notmatch ('(?m)^' + [regex]::Escape($latest) + '\s+\[')) {
        throw "Downloaded SDK could not start: $($test.Text)"
    }
    New-Item -ItemType Directory -Path $localRoot -Force | Out-Null
    if (Test-Path -LiteralPath $destination) {
        # The selected local SDK version was not usable. The replacement is verified.
        Say "  Replacing unusable local SDK: $destination"
        Remove-Item -LiteralPath $destination -Recurse -Force
    }
    Move-Item -LiteralPath $extracted -Destination $destination
    Say "  Installed SDK $latest at $destination (no system PATH changes)."
    return [pscustomobject]@{ File=(Join-Path $destination 'dotnet.exe'); Version=[version]$latest; Major=8 }
}

# Verify an actual SDK activation without compiling anything.
function Confirm-Sdk($sdk) {
    @{ sdk = @{ version = $sdk.Version.ToString(); rollForward = 'disable'; allowPrerelease = $false } } |
        ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $stage 'global.json') -Encoding ASCII
    $env:DOTNET_ROOT = Split-Path -Parent $sdk.File
    $env:DOTNET_MULTILEVEL_LOOKUP = '0'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
    $test = Invoke-Probe $sdk.File '--version' 45000 $stage
    if ($test.Code -ne 0 -and (Test-NativeFailure $test) -and -not $CheckOnly) {
        Repair-NativeRuntime
        $test = Invoke-Probe $sdk.File '--version' 45000 $stage
    }
    if ($test.Code -ne 0 -or $test.Text -notmatch ('(?m)^' + [regex]::Escape($sdk.Version.ToString()) + '\s*$')) {
        throw "Selected SDK did not activate (expected $($sdk.Version)): $($test.Text)"
    }
    Say "  OK SDK $($sdk.Version)"
}

# Downloads are verified in staging first. No copies of replaced files are saved.
function Apply-Tool($plan) {
    $local = $plan.Local
    if ($plan.Mode -eq 'keep') { return }
    $exists = Test-Path -LiteralPath $local
    if ($exists -and -not (Test-Path -LiteralPath $local -PathType Leaf)) {
        throw "Expected a file, found a directory: $local"
    }
    if (-not $plan.Staged) { throw "No verified download for $($plan.Name)." }
    if (-not (Test-Path -LiteralPath $bin -PathType Container)) { New-Item -ItemType Directory -Path $bin -Force | Out-Null }
    if ($exists) {
        [IO.File]::Replace($plan.Staged, $local, [NullString]::Value)
    } else {
        Move-Item -LiteralPath $plan.Staged -Destination $local
    }
    Say "  Installed: $local"
}

try {
    Step 'AnomicVhsTape | portable setup'
    Say "Folder: $root"
    if (-not [Environment]::Is64BitOperatingSystem -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
        throw 'The application and tool downloads require Windows x64 (AMD64).'
    }
    $windowsBuild = [int](Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').CurrentBuildNumber
    if ($windowsBuild -lt 10240) { throw 'Windows 10 or 11 is required.' }
    if ($PSVersionTable.PSVersion -lt [version]'5.1') { throw 'Windows PowerShell 5.1 is required.' }
    if (-not (Test-Path -LiteralPath (Join-Path $root 'src\AnomicVhsTape.csproj') -PathType Leaf)) { throw 'Missing source project. Extract the complete package before running setup.' }
    if (-not (Test-Path -LiteralPath (Join-Path $env:SystemRoot 'System32\clip.exe') -PathType Leaf)) {
        throw 'Windows clipboard utility clip.exe is missing. Repair Windows before continuing.'
    }
    # OS-managed mutex: prevents concurrent setup/publish without creating a file.
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($root.ToUpperInvariant()))).Replace('-','')
    } finally { $sha.Dispose() }
    $mutex = [Threading.Mutex]::new($false, ('Local\AnomicVhsTape-' + $key))
    try { $mutexHeld = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $mutexHeld = $true }
    if (-not $mutexHeld) { throw 'Another setup or publish process is already running for this project.' }
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    Step 'Application prerequisites'
    Say '  OK Windows PowerShell and clipboard utility.'
    Say '  Visual Studio, Python and a separate .NET runtime are not required.'
    Say '  Setup installs dependencies only. Compile separately with publish.cmd.'
    $script:assets = @{}
    $requested = $null

    Step 'Detecting .NET SDK'
    $sdk = Find-Sdk
    if (-not $sdk -and $nativeSdkFailure -and -not $CheckOnly) {
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        Repair-NativeRuntime
        $sdk = Find-Sdk
    }
    if ($sdk) { Say "  Selected SDK $($sdk.Version) at $($sdk.File) (no SDK download)." }
    else { Say '  No compatible .NET 8 SDK detected; it will be installed.' }

    $plans = @{}
    Step 'Detecting external tools'
    foreach ($name in $toolNames) { $plans[$name] = Inspect-Tool $name }
    Step 'Setup plan'
    foreach ($name in $toolNames) {
        $entry = $plans[$name]
        switch ($entry.Mode) {
            'keep' { Say "  $name : KEEP $($entry.Resolved)" }
            'system-copy' { Say "  $name : remove incompatible local shadow; use system executable" }
            'download' { Say "  $name : DOWNLOAD to bin" }
        }
    }
    if ($CheckOnly) {
        if (-not $sdk -or
            @($plans.Values | Where-Object { $_.Mode -ne 'keep' }).Count -gt 0) {
            Say 'Setup changes are required. No dependency files were changed.'
            $exitCode = 2
        } else {
            New-Item -ItemType Directory -Path $stage -Force | Out-Null
            Confirm-Sdk $sdk
            Say 'All required dependencies are present.'
            $exitCode = 0
        }
    } else {
        New-Item -ItemType Directory -Path $stage -Force | Out-Null
        if (-not $sdk -or @($plans.Values | Where-Object { $_.Mode -eq 'download' }).Count -gt 0) { $requested = Read-Config }
        if (-not $sdk) { $sdk = Install-Sdk }
        Step 'Verifying SDK'
        Confirm-Sdk $sdk
        Step 'Downloading missing or incompatible tools'
        foreach ($name in $toolNames) {
            $entry = $plans[$name]
            if ($entry.Mode -eq 'download') {
                Say ''
                Say $name
                Stage-Tool $entry
                # Install each validated dependency immediately so a later download
                # can fail without losing already completed installations.
                Apply-Tool $entry
            } elseif ($entry.Mode -eq 'system-copy') {
                Remove-Item -LiteralPath $entry.Local -Force
            } else { Say "$name : skipped (already usable)" }
        }
        Step 'Final tool verification'
        foreach ($name in $toolNames) {
            $local = Join-Path $bin ($name + '.exe')
            $resolved = $plans[$name].Resolved
            $test = Test-Tool $name $resolved
            if (-not $test.OK) { throw "Final check failed for $name : $($test.Detail)" }
            Say "  OK $name : $($test.Detail)"
            Say "     $resolved"
        }
        if ($reboot) { Say 'Windows reported that a restart may be needed.' }
        Step 'Setup complete'
        Say 'All dependencies are ready. Run cmd\publish.cmd to build the application.'
        Say 'AnomicVhsTape.exe and global PATH settings were not changed.'
        $exitCode = 0
    }
} catch {
    Write-Host "`nERROR: $($_.Exception.Message)" -ForegroundColor Red
    Say 'Correct the issue and rerun setup.'
} finally {
    if (Test-Path -LiteralPath $stage) {
        try { Remove-Item -LiteralPath $stage -Recurse -Force } catch { Say "Temporary files remain: $stage" }
    }
    if ($null -ne $mutex) {
        try { if ($mutexHeld) { $mutex.ReleaseMutex() } }
        finally { $mutex.Dispose() }
    }
}
exit $exitCode
