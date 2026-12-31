#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$OutputRoot,
    [string]$BuildRoot,
    [switch]$TestBundles
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$properties = ([xml](Get-Content -Raw -LiteralPath "$repo\Directory.Build.props")).Project.PropertyGroup
$version = $properties.LiteMonitorVersion
$release = $properties.LiteMonitorRelease.Replace('$(LiteMonitorVersion)', $version)
$baseName = "LiteMonitor_v$release-win-x64"
if (!$OutputRoot) { $OutputRoot = Join-Path $repo "artifacts\releases\$release" }
if (!$BuildRoot) { $BuildRoot = Join-Path $repo "artifacts\work\$release" }
$output = [IO.Path]::GetFullPath($OutputRoot)
$stage = [IO.Path]::GetFullPath($BuildRoot)
[IO.Directory]::CreateDirectory($output) | Out-Null
[IO.Directory]::CreateDirectory($stage) | Out-Null

function Invoke-ReleaseDotnet {
    param([string[]]$Arguments)
    & dotnet @Arguments
    if ($LASTEXITCODE) { throw "dotnet failed ($LASTEXITCODE) $($Arguments[0])" }
}

function Write-ReleaseZip {
    param([string]$Path, [System.Collections.IDictionary]$Entries)
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Create, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $Entries.Keys) {
                [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $Entries[$name], $name) | Out-Null
            }
        } finally { $archive.Dispose() }
    } finally { $stream.Dispose() }
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        if ($archive.Entries.Count -ne $Entries.Count) { throw "Unexpected file count in $Path" }
        foreach ($entry in $archive.Entries) {
            $data = $entry.Open()
            try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($data)) }
            finally { $data.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath $Entries[$entry.FullName]).Hash) {
                throw "Content mismatch in $Path ($($entry.FullName))"
            }
        }
    } finally { $archive.Dispose() }
}

# Preserve the actual source identity even when building from a local working tree.
$sourceFiles = @('Directory.Build.props', 'LiteMonitor.csproj', 'app.manifest', 'resources/assets/app.ico')
$sourceFiles += Get-ChildItem -LiteralPath "$repo\src" -Filter '*.cs' -File -Recurse |
    ForEach-Object { [IO.Path]::GetRelativePath($repo, $_.FullName).Replace('\','/') } | Sort-Object
$lines = foreach ($file in $sourceFiles) { "$file $((Get-FileHash -LiteralPath (Join-Path $repo $file)).Hash)" }
$digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes(($lines -join [char]10)))).ToLowerInvariant()
$revision = 'source'
if ((Test-Path -LiteralPath "$repo\.git") -and (Get-Command git -ErrorAction SilentlyContinue)) {
    $revision = & git -C $repo rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Cannot determine the base commit' }
}
$sourceId = "$($revision.Substring(0,[Math]::Min(12,$revision.Length))).src.$($digest.Substring(0,12))"
$common = @('-c','Release','-warnaserror',"-p:LiteMonitorSourceId=$sourceId",'-p:UseSharedCompilation=false')
$tests = "$stage\checks\bin\LiteMonitor.Tests\release\LiteMonitor.Tests.dll"
Invoke-ReleaseDotnet (@('build',"$repo\LiteMonitor.sln",'--artifacts-path',"$stage\checks") + $common)
Invoke-ReleaseDotnet @($tests)
Invoke-ReleaseDotnet @($tests,'--render',"$stage\renders")

$packages = [Collections.Generic.List[string]]::new()
$symbols = [ordered]@{}
foreach ($kind in @('portable','standalone')) {
    $self = ($kind -eq 'standalone').ToString().ToLowerInvariant()
    $publish = "$stage\publish\$kind"
    Invoke-ReleaseDotnet (@('publish',"$repo\LiteMonitor.csproj",'-r','win-x64','--self-contained',$self,
        '--artifacts-path',"$stage\build-$kind",'-o',$publish,'-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true',"-p:EnableCompressionInSingleFile=$self") + $common)
    $exe = "$publish\LiteMonitor.exe"
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    if ($info.FileVersion -ne "$version.0" -or $info.ProductVersion -ne "$release+$sourceId") {
        throw "Inconsistent application version $($info.FileVersion) $($info.ProductVersion)"
    }
    Invoke-ReleaseDotnet @($tests,'--manifest',$exe)
    if ($TestBundles) { Invoke-ReleaseDotnet @($tests,'--package',$exe) }
    $zip = Join-Path $output "$baseName-$kind.zip"
    # Only ship the known release files. Never package settings, logs, history or installer markers.
    Write-ReleaseZip $zip ([ordered]@{
        'LiteMonitor.exe' = $exe
        '使用说明.txt' = "$PSScriptRoot\guide.txt"
        '第三方说明.txt' = "$PSScriptRoot\third-party.txt"
    })
    $packages.Add($zip)
    $symbols["$kind/LiteMonitor.pdb"] = "$publish\LiteMonitor.pdb"
}
$oldRollForward = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    Invoke-ReleaseDotnet @('build',"$PSScriptRoot\Installer.wixproj",'-c','Release','-warnaserror',
        "-p:AppDir=$stage\publish\standalone", "-p:BaseIntermediateOutputPath=$stage\wixobj/",
        "-p:OutputPath=$stage\installer/")
    $msi = "$stage\installer\$baseName.msi"
    $sdk = ([xml](Get-Content -LiteralPath "$PSScriptRoot\Installer.wixproj" -Raw)).Project.Sdk.Split('/')[1]
    $cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' }
    $wix = Join-Path $cache "wixtoolset.sdk\$sdk\tools\net6.0\wix.dll"
    $unpacked = Join-Path $stage ("extracted-" + [Guid]::NewGuid().ToString('N'))
    $definition = "$stage\verify.wxs"
    Invoke-ReleaseDotnet @($wix,'msi','decompile','-sui','-x',$unpacked,'-o',$definition,$msi)
    $document = [xml](Get-Content -LiteralPath $definition -Raw)
    $package = $document.Wix.Package
    $cleanup = $document.SelectSingleNode("//*[local-name()='Custom' and @Action='RemoveOwnedStartup']")
    if ($package.Version -ne $version -or $package.UpgradeCode -ne '{E7D9111A-758B-4EB5-90D6-E035B5E03E08}' -or
        !$document.SelectSingleNode("//*[local-name()='MajorUpgrade']") -or !$cleanup -or
        $cleanup.Condition -notmatch 'NOT UPGRADINGPRODUCTCODE' -or $cleanup.Before -ne 'RemoveFiles') {
        throw 'Inconsistent MSI upgrade or removal rules'
    }
    $expected = @{
        'LiteMonitor.exe' = "$stage\publish\standalone\LiteMonitor.exe"
        'installed.mode' = "$PSScriptRoot\installed.mode"
        '使用说明.txt' = "$PSScriptRoot\guide.txt"
        '第三方说明.txt' = "$PSScriptRoot\third-party.txt"
    }
    $files = $document.SelectNodes("//*[local-name()='File']")
    if ($files.Count -ne $expected.Count) { throw 'Unexpected MSI file count' }
    foreach ($file in $files) {
        $fromMsi = Join-Path "$unpacked\File" $file.Id
        if (!$expected.Contains($file.Name) -or
            (Get-FileHash -LiteralPath $fromMsi).Hash -ne (Get-FileHash -LiteralPath $expected[$file.Name]).Hash) {
            throw "Incorrect MSI file $($file.Name)"
        }
    }
    Copy-Item -LiteralPath $msi -Destination (Join-Path $output "$baseName.msi") -Force
    $packages.Add((Join-Path $output "$baseName.msi"))
    $symbols["installer/$baseName.wixpdb"] = "$stage\installer\$baseName.wixpdb"
} finally { $env:DOTNET_ROLL_FORWARD = $oldRollForward }

$symbolZip = Join-Path $output "$baseName-symbols.zip"
Write-ReleaseZip $symbolZip $symbols
$packages.Add($symbolZip)
$metadata = Join-Path $output 'build-info.json'
[ordered]@{
    version = $release
    productVersion = $info.ProductVersion
    baseCommit = $revision
    sourceSHA256 = $digest
    sdk = (& dotnet --version)
    framework = $properties.LiteMonitorFramework
    signed = ([bool]([int](Get-AuthenticodeSignature -FilePath $exe).Status -eq 0))
    testedBundles = [bool]$TestBundles
} | ConvertTo-Json | Set-Content -LiteralPath $metadata -Encoding utf8
$packages.Add($metadata)
$packages | ForEach-Object { "$((Get-FileHash -LiteralPath $_).Hash)  $([IO.Path]::GetFileName($_))" } |
    Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding utf8
Write-Output "Verified release $output"
