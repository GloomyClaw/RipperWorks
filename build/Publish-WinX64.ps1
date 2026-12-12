#Requires -Version 7.0
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\win-x64'),
    [string]$DotNet = 'dotnet'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$output = [IO.Path]::GetFullPath($OutputDirectory)
$artifacts = Join-Path $repo 'artifacts'
if (-not $IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
    throw 'Build the portable Windows x64 package on Windows x64.'
}
if ($output -ieq $repo -or ($output.StartsWith($repo + '\', [StringComparison]::OrdinalIgnoreCase) -and
    !$output.StartsWith($artifacts + '\', [StringComparison]::OrdinalIgnoreCase))) {
    throw 'Use an output directory outside the checkout or under artifacts/.'
}
if (Test-Path -LiteralPath $output) { throw 'Output directory must not already exist.' }
for ($dir = [IO.DirectoryInfo]::new($output); $dir; $dir = $dir.Parent) {
    if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Output directory contains a reparse point.'
    }
}

$sdk = (Get-Content -LiteralPath (Join-Path $repo 'global.json') -Raw | ConvertFrom-Json).sdk.version
$props = [xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
$version = [string]$props.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected an explicit product release version.' }

$layout = Join-Path $output 'RipperWorks'
$appDir = Join-Path $layout 'app'
$licenseDir = Join-Path $layout 'licenses'
$hostPath = Join-Path $layout 'RipperWorks.exe'
$publish = Join-Path $output 'Publish'
$targets = Join-Path $PSScriptRoot 'PortableAppHost.targets'
$project = Join-Path $repo 'src\RipperWorks.App\RipperWorks.App.csproj'

Push-Location -LiteralPath $repo
try {
    $currentSdk = & $DotNet --version
    if ($LASTEXITCODE -ne 0 -or $currentSdk -cne $sdk) { throw "Expected .NET SDK $sdk." }
    [void][IO.Directory]::CreateDirectory($layout)
    $publishArguments = @(
        'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
        '--artifacts-path', (Join-Path $output 'BuildArtifacts'), '-o', $publish,
        '-p:PublishSingleFile=false', '-p:PublishTrimmed=false', '-p:PublishAot=false',
        '-p:NuGetAudit=true', '-p:NuGetAuditMode=all',
        "-p:CustomAfterMicrosoftCommonTargets=$targets",
        "-p:RipperWorksPortableHost=$hostPath"
    )
    & $DotNet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish failed.' }
}
finally {
    Pop-Location
}

if (!(Test-Path -LiteralPath $hostPath -PathType Leaf) -or
    [Diagnostics.FileVersionInfo]::GetVersionInfo($hostPath).ProductVersion -cne $version) {
    throw 'Relocated apphost is missing or has the wrong version resources.'
}
foreach ($required in 'RipperWorks.dll', 'RipperWorks.deps.json', 'RipperWorks.runtimeconfig.json',
                      'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll', 'e_sqlite3.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $publish $required) -PathType Leaf)) {
        throw "Missing self-contained publish file: $required"
    }
}

foreach ($file in Get-ChildItem -LiteralPath $publish -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($publish, $file.FullName)
    if ($relative -ieq 'RipperWorks.exe' -or $file.Extension -ieq '.pdb') { continue }
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Redirected publish file: $relative" }
    $target = Join-Path $appDir $relative
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    [IO.File]::Copy($file.FullName, $target, $false)
}

$thirdPartyLicenseDir = Join-Path $licenseDir 'ThirdParty'
[void][IO.Directory]::CreateDirectory($thirdPartyLicenseDir)
$licenses = @(Get-ChildItem -LiteralPath (Join-Path $repo 'ThirdParty') -File)
if ($licenses.Count -eq 0) { throw 'No third-party license files found.' }
foreach ($file in $licenses) {
    if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Redirected license: $($file.Name)" }
    [IO.File]::Copy($file.FullName, (Join-Path $thirdPartyLicenseDir $file.Name), $false)
}
[IO.File]::Copy((Join-Path $repo 'THIRD-PARTY-NOTICES.md'), (Join-Path $licenseDir 'THIRD-PARTY-NOTICES.md'), $false)

$archivePath = Join-Path $output "RipperWorks-v$version-win-x64.zip"
$fileMap = @{}
foreach ($file in Get-ChildItem -LiteralPath $layout -File -Recurse) {
    $relative = [IO.Path]::GetRelativePath($layout, $file.FullName).Replace('\', '/')
    $fileMap.Add("RipperWorks/$relative", $file)
}
$paths = [string[]]@($fileMap.Keys)
[Array]::Sort($paths, [StringComparer]::Ordinal)
$archive = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($path in $paths) {
        $entry = $archive.CreateEntry($path, [IO.Compression.CompressionLevel]::Optimal)
        $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
        $source = [IO.File]::OpenRead($fileMap[$path].FullName)
        try {
            $destination = $entry.Open()
            try { $source.CopyTo($destination) }
            finally { $destination.Dispose() }
        }
        finally { $source.Dispose() }
    }
}
finally {
    $archive.Dispose()
}

$sha = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash
[IO.File]::WriteAllText((Join-Path $output 'SHA256SUMS.txt'), "$($sha.ToLowerInvariant())  $(Split-Path -Leaf $archivePath)`n")
[IO.File]::WriteAllLines((Join-Path $output 'archive-paths.txt'), $paths)
[pscustomobject]@{ Archive = $archivePath; Files = $paths.Count; SHA256 = $sha }
