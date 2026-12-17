#Requires -Version 7.0
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\win-x64'),
    [string]$DotNet = 'dotnet',
    [ValidateSet('Disabled', 'NotificationOnly', 'Full')]
    [string]$UpdateProfile = 'Disabled',
    [string]$UpdatePublicKey,
    [string]$FullLayoutSignature,
    [string]$VerificationVersion,
    [switch]$SyntheticFaultFixture,
    [ValidateSet('LocalOnly','Online')]
    [string]$LanguageProfile = 'LocalOnly',
    [string]$LanguagePublicKey
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$isFull = $UpdateProfile -ieq 'Full'
$usesLanguageCatalog = $LanguageProfile -ieq 'Online'
$completing = ![string]::IsNullOrWhiteSpace($FullLayoutSignature)
if ($SyntheticFaultFixture -and (!$isFull -or !$VerificationVersion -or
    ![IO.Path]::GetFullPath($OutputDirectory).StartsWith('G:\RipperWorksReview\RW-V106-APP-UPDATER-01\', [StringComparison]::OrdinalIgnoreCase))) {
    throw 'Test-only synchronization can be packaged only for explicitly versioned isolated Review fixtures.'
}
$testFixture = $SyntheticFaultFixture.IsPresent.ToString().ToLowerInvariant()
if (!$isFull -and ($UpdatePublicKey -or $completing -or $VerificationVersion)) {
    throw 'Only Full builds can use update signing and synthetic-version arguments.'
}
if ($isFull) {
    if (!$UpdatePublicKey) { throw 'A pinned SPKI DER public key is required; production signing is a separate release gate.' }
    $UpdatePublicKey = (Get-Item -LiteralPath $UpdatePublicKey -ErrorAction Stop).FullName
}
if ($usesLanguageCatalog -ne ![string]::IsNullOrWhiteSpace($LanguagePublicKey)) {
    throw 'Only an Online language distribution requires an independent catalog public key.'
}
if ($usesLanguageCatalog) {
    $LanguagePublicKey = (Get-Item -LiteralPath $LanguagePublicKey -ErrorAction Stop).FullName
    $catalogPin = [IO.File]::ReadAllBytes($LanguagePublicKey)
    $catalogVerifier = [Security.Cryptography.ECDsa]::Create()
    try {
        $read = 0
        $catalogVerifier.ImportSubjectPublicKeyInfo($catalogPin,[ref]$read)
        if ($read -ne $catalogPin.Length -or $catalogVerifier.ExportParameters($false).Curve.Oid.Value -cne '1.2.840.10045.3.1.7') {
            throw 'The catalog pin must be a complete P-256 DER SPKI.'
        }
        if ($isFull) {
            $programVerifier = [Security.Cryptography.ECDsa]::Create()
            try {
                $programVerifier.ImportSubjectPublicKeyInfo([IO.File]::ReadAllBytes($UpdatePublicKey),[ref]$read)
                if ([Convert]::ToHexString($catalogVerifier.ExportSubjectPublicKeyInfo()) -ceq
                    [Convert]::ToHexString($programVerifier.ExportSubjectPublicKeyInfo())) { throw 'Language and updater trust keys must differ.' }
            } finally { $programVerifier.Dispose() }
        }
    } finally { $catalogVerifier.Dispose() }
}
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
if ((Test-Path -LiteralPath $output) -ne $completing) {
    throw 'Use an unused output path for publish or the existing unsigned Full output for completion.'
}
for ($dir = [IO.DirectoryInfo]::new($output); $dir; $dir = $dir.Parent) {
    if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Output directory contains a reparse point.'
    }
}

$sdk = (Get-Content -LiteralPath (Join-Path $repo 'global.json') -Raw | ConvertFrom-Json).sdk.version
$props = [xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)
$version = [string]$props.Project.PropertyGroup.Version
if ($VerificationVersion) { $version = $VerificationVersion }
$parsedVersion = $null
if ($version -notmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$' -or
    ![version]::TryParse($version, [ref]$parsedVersion)) { throw 'Expected an explicit canonical release version.' }

$layout = Join-Path $output 'RipperWorks'
$appDir = Join-Path $layout 'app'
$licenseDir = Join-Path $layout 'licenses'
$hostPath = Join-Path $layout 'RipperWorks.exe'
$publish = Join-Path $output 'Publish'
$targets = Join-Path $PSScriptRoot 'PortableAppHost.targets'
$project = Join-Path $repo 'src\RipperWorks.App\RipperWorks.App.csproj'
$archivePath = Join-Path $output "RipperWorks-v$version-win-x64.zip"
if (Test-Path -LiteralPath $archivePath) { throw 'Will not overwrite a completed ZIP.' }

if (!$completing) {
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
        "-p:RipperWorksPortableHost=$hostPath",
        "-p:RipperWorksUpdateProfile=$UpdateProfile",
        "-p:RipperWorksLanguageProfile=$LanguageProfile",
        '-p:RipperWorksSyntheticLanguageFixture=false',
        "-p:Version=$version", "-p:InformationalVersion=$version", "-p:FileVersion=$version.0",
        "-p:RipperWorksSyntheticUpdateFixture=$testFixture"
    )
    if ($isFull) { $publishArguments += "-p:RipperWorksUpdatePublicKey=$UpdatePublicKey" }
    if ($usesLanguageCatalog) { $publishArguments += "-p:RipperWorksLanguagePublicKey=$LanguagePublicKey" }
    & $DotNet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Self-contained publish failed.' }
    if ($isFull) {
        $helperProject = Join-Path $repo 'src\RipperWorks.UpdateHost\RipperWorks.UpdateHost.csproj'
        $helperArguments = @(
            'publish', $helperProject, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
            '--artifacts-path', (Join-Path $output 'BuildArtifacts'), '-o', (Join-Path $output 'HelperPublish'),
            '-p:PublishSingleFile=false', '-p:PublishTrimmed=false', '-p:PublishAot=false',
            '-p:NuGetAudit=true', '-p:NuGetAuditMode=all', "-p:RipperWorksUpdatePublicKey=$UpdatePublicKey",
            "-p:RipperWorksSyntheticUpdateFixture=$testFixture"
        )
        & $DotNet @helperArguments
        if ($LASTEXITCODE -ne 0) { throw 'UpdateHost publish failed.' }
    }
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
if ($isFull) {
    $helperTarget = Join-Path $appDir 'UpdateHost'
    [void][IO.Directory]::CreateDirectory($helperTarget)
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $output 'HelperPublish') -File) {
        if ($file.Extension -ieq '.pdb') { continue }
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected UpdateHost component.' }
        [IO.File]::Copy($file.FullName, (Join-Path $helperTarget $file.Name), $false)
    }
}
}

if ($isFull) {
    if (!(Test-Path -LiteralPath (Join-Path $appDir 'UpdateHost\RipperWorks.UpdateHost.exe') -PathType Leaf)) {
        throw 'Signed Full layout requires the self-contained UpdateHost.'
    }
    $draft = Join-Path $output 'layout-to-sign.json'
    $buildPinReceipt = Join-Path $output 'layout-key.sha256'
    $buildProfileReceipt = Join-Path $output 'layout-fixture-profile.txt'
    $languageReceipt = Join-Path $output 'layout-language-profile.txt'
    $languageIdentity = if ($usesLanguageCatalog) { 'Online:' + (Get-FileHash -LiteralPath $LanguagePublicKey -Algorithm SHA256).Hash } else { 'LocalOnly' }
    $files = @(Get-ChildItem -LiteralPath $layout -File -Recurse | Sort-Object -Property FullName)
    $inventory = @(
        foreach ($file in $files) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Redirected layout file.' }
            [ordered]@{
                path = [IO.Path]::GetRelativePath($layout, $file.FullName).Replace('\', '/')
                size = $file.Length
                sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
            }
        }
    )
    $value = [ordered]@{ format=1; repository='GloomyClaw/RipperWorks'; dataContract='RipperWorks-data-1'; version=$version; files=$inventory }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($value | ConvertTo-Json -Compress -Depth 8))
    if (!$completing) {
        [IO.File]::WriteAllBytes($draft, $bytes)
        [IO.File]::WriteAllText($buildPinReceipt, (Get-FileHash -LiteralPath $UpdatePublicKey -Algorithm SHA256).Hash)
        [IO.File]::WriteAllText($languageReceipt, $languageIdentity)
        [IO.File]::WriteAllText($buildProfileReceipt, $testFixture)
        [pscustomobject]@{ UnsignedLayout=$draft; Files=$files.Count; UpdateProfile=$UpdateProfile; Version=$version }
        return
    }
    $sig = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $FullLayoutSignature).FullName)
    $pin = [IO.File]::ReadAllBytes($UpdatePublicKey)
    if ([IO.File]::ReadAllText($languageReceipt) -cne $languageIdentity) {
        throw 'Full layout language capability or key differs from the original build.'
    }
    if ([IO.File]::ReadAllText($buildProfileReceipt) -cne $testFixture) {
        throw 'Full layout fixture profile differs from the original build.'
    }
    if ([IO.File]::ReadAllText($buildPinReceipt) -cne (Get-FileHash -LiteralPath $UpdatePublicKey -Algorithm SHA256).Hash) {
        throw 'Full layout public key differs from the key pinned during publish.'
    }
    $read = 0
    $verifier = [Security.Cryptography.ECDsa]::Create()
    try {
        $verifier.ImportSubjectPublicKeyInfo($pin, [ref]$read)
        if ($read -ne $pin.Length -or $verifier.KeySize -ne 256 -or $sig.Length -ne 64 -or
            !$verifier.VerifyData($bytes, $sig, [Security.Cryptography.HashAlgorithmName]::SHA256,
                [Security.Cryptography.DSASignatureFormat]::IeeeP1363FixedFieldConcatenation)) {
            throw 'Full layout signature does not match the exact current program inventory.'
        }
    } finally { $verifier.Dispose() }
    [IO.File]::WriteAllBytes((Join-Path $appDir 'update-layout.json'), $bytes)
    [IO.File]::WriteAllBytes((Join-Path $appDir 'update-layout.sig'), $sig)
}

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
[pscustomobject]@{ Archive = $archivePath; Files = $paths.Count; SHA256 = $sha; UpdateProfile = $UpdateProfile }
