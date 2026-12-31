#requires -Version 7.2
# Only the PrepareOnly parameter set can be used on a local workstation.
# The Install set modifies Windows Installer and startup state on a disposable runner.
[CmdletBinding()]
param(
    [Parameter(Mandatory, ParameterSetName='Install')][string]$ReleaseDirectory,
    [Parameter(Mandatory, ParameterSetName='Prepare')][switch]$PrepareOnly
)
$ErrorActionPreference = 'Stop'
$install = $PSCmdlet.ParameterSetName -eq 'Install'
if ($install -and ($env:ISLAND_RUNNER_ENV -ne 'github-hosted' -or !$env:RUNNER_TEMP)) {
    throw 'Use a disposable GitHub-hosted Windows runner for installer integration tests.'
}
$repo = (Resolve-Path "$PSScriptRoot\..").Path
$temp = if ($install) { $env:RUNNER_TEMP } else { [IO.Path]::GetTempPath() }
$work = Join-Path $temp ('island-msi-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
$rollForward = $env:DOTNET_ROLL_FORWARD
try {
    $env:DOTNET_ROLL_FORWARD = 'Major'
    # Build the original installer and payload from the tagged source. No download
    # or execution of an old binary and no change to the checked-out working tree.
    git -C $repo archive --format=zip --output="$work\previous.zip" 814b5c58354984af8edbe6affe6a4b7a28a5ef71 LiteMonitor.csproj app.manifest src resources/assets/app.ico packaging
    if ($LASTEXITCODE) { throw 'Original 1.5.1 sources unavailable' }
    Expand-Archive -LiteralPath "$work\previous.zip" -DestinationPath "$work\previous"
    dotnet publish "$work\previous\LiteMonitor.csproj" -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$work\app"
    if ($LASTEXITCODE) { throw 'Cannot build previous application' }
    dotnet build "$work\previous\packaging\Installer.wixproj" -c Release "-p:AppDir=$work\app" "-p:OutputPath=$work\old/"
    if ($LASTEXITCODE) { throw 'Cannot build previous MSI' }
    $previous = (Get-ChildItem "$work\old" -Filter '*.msi' -Recurse -File | Select-Object -First 1).FullName
    if (!$previous -or [Diagnostics.FileVersionInfo]::GetVersionInfo("$work\app\LiteMonitor.exe").FileVersion -ne '1.5.1.0') {
        throw 'Unexpected previous version'
    }
} finally { $env:DOTNET_ROLL_FORWARD = $rollForward }
if (!$install) {
    Write-Output "PASS prepared 1.5.1 installer for upgrade tests at $previous"
    return
}

$installed = Join-Path $work 'program'
$exe = Join-Path $installed 'LiteMonitor.exe'
$marker = Join-Path $installed 'installed.mode'
$settings = Join-Path $installed 'settings.json'
$version = ([xml](Get-Content -Raw "$repo\Directory.Build.props")).Project.PropertyGroup.LiteMonitorVersion
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty -Path $runKey -Name LiteMonitor -ErrorAction SilentlyContinue) {
    throw 'Unexpected pre-existing login entry'
}
if (!(Test-Path $runKey)) { New-Item -Path $runKey -Force | Out-Null }

function Invoke-InstallerTest {
    param([string]$Operation, [string]$Package, [string]$Name)
    $arguments = @($Operation, ('"' + $Package + '"'), '/qn', '/norestart', '/L*v', ('"' + "$work\$Name.log" + '"'))
    if ($Operation -eq '/i') { $arguments += ('INSTALLFOLDER="' + $installed + '"') }
    $result = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($result.ExitCode -notin 0,3010) {
        Get-Content "$work\$Name.log" -Tail 40
        throw "Windows Installer $Name returned $($result.ExitCode)"
    }
}

$current = (Get-ChildItem $ReleaseDirectory -Filter '*.msi' -File | Select-Object -First 1).FullName
$active = $null
$owned = '"' + $exe + '"'
$foreign = '"' + (Join-Path $work 'another\LiteMonitor.exe') + '"'
try {
    Invoke-InstallerTest '/i' $previous 'first'
    $active = $previous
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne '1.5.1.0' -or (Test-Path $marker)) {
        throw 'Unexpected previous payload'
    }
    Set-Content -LiteralPath $settings -Value '{"RefreshMs":500}' -NoNewline
    New-ItemProperty -LiteralPath $runKey -Name LiteMonitor -PropertyType String -Value $owned | Out-Null
    Invoke-InstallerTest '/i' $current 'upgrade'
    $active = $current
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne "$version.0" -or !(Test-Path $marker) -or
        (Get-Content -Raw -LiteralPath $settings) -ne '{"RefreshMs":500}' -or
        (Get-ItemPropertyValue -LiteralPath $runKey -Name LiteMonitor) -ne $owned) { throw 'Upgrade changed user state' }
    Invoke-InstallerTest '/x' $current 'uninstall'
    $active = $null
    if ((Test-Path $exe) -or (Test-Path $marker) -or !(Test-Path $settings) -or
        (Get-ItemProperty -LiteralPath $runKey -Name LiteMonitor -ErrorAction SilentlyContinue)) {
        throw 'Uninstall must remove its own login entry and retain user files'
    }
    Invoke-InstallerTest '/i' $current 'reinstall'
    $active = $current
    New-ItemProperty -LiteralPath $runKey -Name LiteMonitor -PropertyType String -Value $foreign | Out-Null
    Invoke-InstallerTest '/x' $current 'remove-other'
    $active = $null
    if ((Get-ItemPropertyValue -LiteralPath $runKey -Name LiteMonitor) -ne $foreign) {
        throw 'Uninstall touched a different portable copy'
    }
    Write-Output 'PASS MSI upgrade, personal data retention, owned and foreign login entries'
} finally {
    if ($active) { Invoke-InstallerTest '/x' $active 'cleanup' }
    $value = Get-ItemPropertyValue -LiteralPath $runKey -Name LiteMonitor -ErrorAction SilentlyContinue
    if ($value -in $owned,$foreign) { Remove-ItemProperty -LiteralPath $runKey -Name LiteMonitor }
}
