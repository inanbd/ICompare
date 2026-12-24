<#
.SYNOPSIS
Starts the version before a release, lets it find the release on GitHub, and clicks "Update", like a user would.
Tries it with the portable program, and installed for one user and for all users.
Only for computers that are thrown away afterwards.
#>
param([Parameter(Mandatory)] [string] $Tag, [string] $Repository = 'inanbd/ICompare', [string] $Screenshots = 'screenshots')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
$null = New-Item $Screenshots, old -ItemType Directory -Force
$answer = "$env:APPDATA\ICompare\updates.json"

function Assert($Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    Write-Host "ok: $Message"
}

function Get-Version([string] $Name) { if ($Name -match '^v?(\d+\.\d+\.\d+)$') { [version] $Matches[1] } }

$new = Get-Version $Tag
$releases = gh api "repos/$Repository/releases?per_page=30" | ConvertFrom-Json
if ($releases | Where-Object { $_.tag_name -eq $Tag -and $_.prerelease }) { Write-Host 'This is a trial version, which nobody is offered.'; return }
$before = $releases | Where-Object { -not $_.draft -and $_.assets.name -contains 'ICompare-setup.exe' -and (Get-Version $_.tag_name) -lt $new } |
    Sort-Object { Get-Version $_.tag_name } -Descending | Select-Object -First 1
if (-not $before) { Write-Host 'There is no version before this one.'; return }
$old = Get-Version $before.tag_name
gh release download $before.tag_name --repo $Repository --dir old --clobber
if ($LASTEXITCODE) { throw 'The version before could not be downloaded.' }
Write-Host "From $old to $new"

function Get-FileVersion([string] $Path) { $v = [version] (Get-Item $Path).VersionInfo.FileVersion; [version]::new($v.Major, $v.Minor, $v.Build) }

function Find-Button($Process, [string] $Name) {
    $Process.Refresh()
    if ($Process.HasExited -or $Process.MainWindowHandle -eq 0) { return }
    $window = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
    $hasName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $isButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
    $window.FindFirst('Descendants', [Windows.Automation.AndCondition]::new($hasName, $isButton))
}

function Save-Screen([string] $Name) {
    $area = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [Drawing.Bitmap]::new($area.Width, $area.Height)
    $graphics = [Drawing.Graphics]::FromImage($picture)
    $graphics.CopyFromScreen($area.Location, [Drawing.Point]::Empty, $area.Size)
    $picture.Save((Join-Path (Resolve-Path $Screenshots) "$Name.png"))
    $graphics.Dispose()
    $picture.Dispose()
}

function Wait-Until([scriptblock] $Condition, [int] $Seconds, [string] $Problem) {
    for ($i = 0; $i -lt $Seconds * 4; $i++) {
        $found = & $Condition
        if ($found) { return $found }
        Start-Sleep -Milliseconds 250
    }
    Save-Screen 'problem'
    throw $Problem
}

function Test-Update([string] $Name, [string] $Program) {
    Assert ((Get-FileVersion $Program) -eq $old) "$Name starts with version $old"

    # GitHub answers only 60 questions an hour from one address, which other computers there may have used up.
    for ($attempt = 1; ; $attempt++) {
        Remove-Item $answer -ErrorAction Ignore
        $first = Start-Process $Program -PassThru
        try { $button = Wait-Until { Find-Button $first 'Update' } 20 'The new version is not offered.'; break }
        catch { if ($attempt -eq 5) { throw } }
        $null = $first.CloseMainWindow()
        $null = $first.WaitForExit(15000)
        Start-Sleep -Seconds 20
    }
    Start-Sleep -Seconds 1
    Save-Screen "$Name-1-offered"
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 700
    Save-Screen "$Name-2-downloading"
    $null = Wait-Until { $first.HasExited } 120 'The old version is still running.'
    $second = Wait-Until { Get-Process ICompare -ErrorAction Ignore | Where-Object { $_.MainWindowHandle -ne 0 } } 90 'The new version did not start.'
    Assert ($second.Path -eq $Program) 'the new version has started by itself, from the same place'
    Assert ((Get-FileVersion $Program) -eq $new) "$Name is version $new now"
    Start-Sleep -Seconds 3
    Save-Screen "$Name-3-updated"
    Assert (-not (Find-Button $second 'Update')) 'it does not offer itself again'
    $null = $second.CloseMainWindow()
    if (-not $second.WaitForExit(15000)) { throw 'The window did not close.' }
}

Write-Host '--- portable'
$folder = (New-Item portable -ItemType Directory -Force).FullName
Copy-Item old/ICompare-portable.exe "$folder\ICompare.exe"
Test-Update 'portable' "$folder\ICompare.exe"
Assert (@(Get-ChildItem $folder).Count -eq 1) 'nothing is left of the old version'

foreach ($case in @(@{ Name = 'one-user'; Option = '/CURRENTUSER'; Folder = "$env:LOCALAPPDATA\Programs\ICompare" }, @{ Name = 'all-users'; Option = '/ALLUSERS'; Folder = "$env:ProgramFiles\ICompare" })) {
    Write-Host "--- $($case.Name)"
    $setup = Start-Process old/ICompare-setup.exe -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', $case.Option -PassThru -Wait
    if ($setup.ExitCode) { throw "The installer ended with code $($setup.ExitCode)." }
    Test-Update $case.Name "$($case.Folder)\ICompare.exe"
    Start-Process "$($case.Folder)\unins000.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
    for ($i = 0; $i -lt 40 -and (Test-Path $case.Folder); $i++) { Start-Sleep -Milliseconds 250 }
    Assert (-not (Test-Path $case.Folder)) 'it can be removed'
}
