<#
.SYNOPSIS
Installs ICompare for this user and for all users, and removes it again. Also starts the portable program.
Only for computers that are thrown away afterwards.
#>
param([Parameter(Mandatory)] [string] $Release, [Parameter(Mandatory)] [string] $Version)

$ErrorActionPreference = 'Stop'
$setup = (Resolve-Path "$Release/ICompare-setup.exe").Path
$portable = (Resolve-Path "$Release/ICompare-portable.exe").Path
$menu = 'HKCU:\Software\Classes\Directory\shell\ICompare.Compare\command'

function Assert($Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    Write-Host "ok: $Message"
}

function Invoke-Program([string] $Path, [string[]] $Arguments) {
    $process = Start-Process $Path -ArgumentList $Arguments -PassThru
    if (-not $process.WaitForExit(120000)) { $process.Kill(); throw "'$Path $Arguments' did not end." }
    if ($process.ExitCode) { throw "'$Path $Arguments' ended with code $($process.ExitCode)." }
}

function Test-Start([string] $Path) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = Start-Process $Path -PassThru
    while ($process.MainWindowHandle -eq 0) {
        if ($process.HasExited -or $watch.Elapsed.TotalSeconds -gt 60) { throw "'$Path' shows no window." }
        Start-Sleep -Milliseconds 20
        $process.Refresh()
    }
    Write-Host ('ok: {0} shows a window after {1:N1} seconds' -f (Split-Path $Path -Leaf), $watch.Elapsed.TotalSeconds)
    $null = $process.CloseMainWindow()
    if (-not $process.WaitForExit(15000)) { throw 'The window did not close.' }
}

foreach ($case in @(
    @{ Option = '/CURRENTUSER'; Folder = "$env:LOCALAPPDATA\Programs\ICompare"; Key = 'HKCU:'; StartMenu = "$env:APPDATA\Microsoft\Windows\Start Menu\Programs" },
    @{ Option = '/ALLUSERS'; Folder = "$env:ProgramFiles\ICompare"; Key = 'HKLM:'; StartMenu = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs" })) {
    Write-Host "--- $($case.Option)"
    $program = "$($case.Folder)\ICompare.exe"
    $entry = "$($case.Key)\Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E3C1C0B-6B0F-4D53-9E0C-2B8A3F5B7D41}_is1"
    Invoke-Program $setup '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', $case.Option
    Assert ((Get-Item $program).VersionInfo.FileVersion -eq "$Version.0") "version $Version is in $($case.Folder)"
    Assert ((Get-ItemProperty $entry).InstallLocation.TrimEnd('\') -eq $case.Folder) 'Windows lists it as installed'
    Assert (Test-Path "$($case.StartMenu)\ICompare.lnk") 'it is in the start menu'
    Assert ((Get-ItemProperty $menu).'(default)'.StartsWith("`"$program`"")) 'it is in the menu of Explorer'
    Test-Start $program
    Test-Start $program

    Invoke-Program "$($case.Folder)\unins000.exe" '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART'
    for ($i = 0; $i -lt 40 -and (Test-Path $case.Folder); $i++) { Start-Sleep -Milliseconds 250 }
    Assert (-not (Test-Path $case.Folder)) 'nothing is left of it'
    Assert (-not (Test-Path $entry)) 'Windows does not list it any more'
    Assert (-not (Test-Path $menu)) 'it is not in the menu of Explorer any more'
}

Write-Host '--- portable'
Test-Start $portable
Test-Start $portable
