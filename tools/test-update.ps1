<#
.SYNOPSIS
Starts an old version, lets it find a new one, and clicks "Update", like a user would.
Tries it with the portable program, and installed for one user and for all users.
Only for computers that are thrown away afterwards.
.DESCRIPTION
With -Tag, both versions come from GitHub: the release with this tag, and the one before it.
With -Old and -New, they come from folders that build-release.ps1 has made, and this computer plays the part of GitHub.
#>
param(
    [Parameter(Mandatory, ParameterSetName = 'Published')] [string] $Tag,
    [Parameter(Mandatory, ParameterSetName = 'Rehearsal')] [string] $Old,
    [Parameter(Mandatory, ParameterSetName = 'Rehearsal')] [string] $New,
    [string] $Repository = 'inanbd/ICompare',
    [string] $Screenshots = 'screenshots')

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
$null = New-Item $Screenshots -ItemType Directory -Force
$answer = "$env:APPDATA\ICompare\updates.json"
$history = "$env:APPDATA\ICompare\history.json"
$saved = "$env:APPDATA\ICompare\saved.json"
$settings = "$env:APPDATA\ICompare\settings.json"
$gitHub = $null

function Assert($Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    Write-Host "ok: $Message"
}

function Get-Version([string] $Name) { if ($Name -match '^v?(\d+\.\d+\.\d+)$') { [version] $Matches[1] } }

function Get-FileVersion([string] $Path) { $v = [version] (Get-Item $Path).VersionInfo.FileVersion; [version]::new($v.Major, $v.Minor, $v.Build) }

# Answers on this computer like GitHub does. Everything else that asks for api.github.com ends up here too.
function Start-FakeGitHub([string] $Folder, [version] $Version) {
    $certificate = New-SelfSignedCertificate -DnsName api.github.com -CertStoreLocation Cert:\LocalMachine\My
    $trusted = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
    $trusted.Open('ReadWrite')
    $trusted.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData))
    $trusted.Close()
    netsh http add sslcert ipport=0.0.0.0:443 "certhash=$($certificate.Thumbprint)" "appid={$([guid]::NewGuid())}" | Out-Host
    if ($LASTEXITCODE) { throw 'The certificate cannot be used.' }
    Add-Content "$env:SystemRoot\System32\drivers\etc\hosts" "`r`n127.0.0.1 api.github.com"

    $assets = foreach ($file in Get-ChildItem $Folder -File -Filter 'ICompare-*.exe') {
        @{
            name = $file.Name
            size = $file.Length
            digest = 'sha256:' + (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
            browser_download_url = "https://api.github.com/files/$($file.Name)"
        }
    }
    $answer = ConvertTo-Json -Depth 4 @{
        tag_name = "v$Version"
        html_url = "https://github.com/$Repository/releases/tag/v$Version"
        body = "## What's new`n- This is only a rehearsal`n- Nothing of it is on GitHub"
        assets = @($assets)
    }
    $listener = [Net.HttpListener]::new()
    $listener.Prefixes.Add('https://api.github.com:443/')
    $listener.Start()
    $script:gitHub = $listener
    $null = Start-ThreadJob -ArgumentList $listener, $answer, $Folder, "/repos/$Repository/releases/latest" {
        param($listener, $answer, $folder, $latest)
        while ($listener.IsListening) {
            $context = $listener.GetContext()
            try {
                $path = $context.Request.Url.AbsolutePath
                $bytes = if ($path -eq $latest) { [Text.Encoding]::UTF8.GetBytes($answer) } else { [IO.File]::ReadAllBytes((Join-Path $folder (Split-Path $path -Leaf))) }
                $context.Response.ContentLength64 = $bytes.Length
                $context.Response.OutputStream.Write($bytes, 0, $bytes.Length)
            }
            catch { $context.Response.StatusCode = 404 }
            finally { $context.Response.Close() }
        }
    }
}

function Find-Control($Process, [string] $Name, $Type) {
    $Process.Refresh()
    if ($Process.HasExited -or $Process.MainWindowHandle -eq 0) { return }
    $window = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
    $hasName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $hasType = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, $Type)
    $window.FindFirst('Descendants', [Windows.Automation.AndCondition]::new($hasName, $hasType))
}

function Find-Button($Process, [string] $Name) { Find-Control $Process $Name ([Windows.Automation.ControlType]::Button) }

function Find-Recent($Process, [string] $Name) { Find-Control $Process $Name ([Windows.Automation.ControlType]::ListItem) }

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

# What somebody has compared and chosen before the update.
function Set-UserFiles {
    $null = New-Item (Split-Path $history) -ItemType Directory -Force
    $now = [DateTime]::UtcNow.ToString('o')
    Set-Content $history (ConvertTo-Json -Depth 4 @{
        comparisons = @(
            @{ kind = 'Folders'; left = 'C:\Old\Shop'; right = 'C:\New\Shop'; base = ''; output = ''; isKindChosen = $false; lastUsedUtc = $now },
            @{ kind = 'Text'; left = 'C:\Old\Prices.txt'; right = 'C:\New\Prices.txt'; base = ''; output = ''; isKindChosen = $false; lastUsedUtc = $now })
    })
    Set-Content $saved (ConvertTo-Json -Depth 4 @{
        comparisons = @(@{ name = 'Only code'; comparison = @{ kind = 'Folders'; left = 'C:\Old\Web'; right = 'C:\New\Web' }; folders = @{ filter = '*.cs'; ignored = @('bin') } })
    })
    Set-Content $settings (ConvertTo-Json @{ theme = 'light'; checksForUpdates = $true })
}

function Test-Update([string] $Name, [string] $Program) {
    Assert ((Get-FileVersion $Program) -eq $oldVersion) "$Name starts with version $oldVersion"
    Set-UserFiles
    $before = (Get-FileHash $history, $saved, $settings).Hash -join ' '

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
    Assert ((Get-FileVersion $Program) -eq $newVersion) "$Name is version $newVersion now"
    Start-Sleep -Seconds 3
    Save-Screen "$Name-3-updated"
    Assert (-not (Find-Button $second 'Update')) 'it does not offer itself again'
    Assert ((Find-Recent $second 'Shop') -and (Find-Recent $second 'Prices.txt')) 'the recent comparisons are still on the start page'
    Assert (Find-Recent $second 'Only code') 'and so is a saved comparison'
    $null = $second.CloseMainWindow()
    if (-not $second.WaitForExit(15000)) { throw 'The window did not close.' }
    Assert (((Get-FileHash $history, $saved, $settings).Hash -join ' ') -eq $before) 'recent and saved comparisons and settings are the same as before'
}

if ($Tag) {
    $newVersion = Get-Version $Tag
    $releases = gh api "repos/$Repository/releases?per_page=30" | ConvertFrom-Json
    if ($releases | Where-Object { $_.tag_name -eq $Tag -and $_.prerelease }) { Write-Host 'This is a trial version, which nobody is offered.'; return }
    $before = $releases | Where-Object { -not $_.draft -and $_.assets.name -contains 'ICompare-setup.exe' -and (Get-Version $_.tag_name) -lt $newVersion } |
        Sort-Object { Get-Version $_.tag_name } -Descending | Select-Object -First 1
    if (-not $before) { Write-Host 'There is no version before this one.'; return }
    $Old = (New-Item old -ItemType Directory -Force).FullName
    gh release download $before.tag_name --repo $Repository --dir $Old --clobber
    if ($LASTEXITCODE) { throw 'The version before could not be downloaded.' }
}
else {
    $newVersion = Get-FileVersion "$New/ICompare-portable.exe"
    Start-FakeGitHub (Resolve-Path $New).Path $newVersion
}
$oldVersion = Get-FileVersion "$Old/ICompare-portable.exe"
Write-Host "From $oldVersion to $newVersion"

try {
    Write-Host '--- portable'
    $folder = (New-Item portable -ItemType Directory -Force).FullName
    Copy-Item "$Old/ICompare-portable.exe" "$folder\ICompare.exe"
    Test-Update 'portable' "$folder\ICompare.exe"
    Assert (@(Get-ChildItem $folder).Count -eq 1) 'nothing is left of the old version'

    foreach ($case in @(@{ Name = 'one-user'; Option = '/CURRENTUSER'; Folder = "$env:LOCALAPPDATA\Programs\ICompare" }, @{ Name = 'all-users'; Option = '/ALLUSERS'; Folder = "$env:ProgramFiles\ICompare" })) {
        Write-Host "--- $($case.Name)"
        $setup = Start-Process "$Old/ICompare-setup.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', $case.Option -PassThru -Wait
        if ($setup.ExitCode) { throw "The installer ended with code $($setup.ExitCode)." }
        Test-Update $case.Name "$($case.Folder)\ICompare.exe"
        Start-Process "$($case.Folder)\unins000.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
        for ($i = 0; $i -lt 40 -and (Test-Path $case.Folder); $i++) { Start-Sleep -Milliseconds 250 }
        Assert (-not (Test-Path $case.Folder)) 'it can be removed'
        Assert ((Test-Path $history) -and (Test-Path $saved)) 'the recent and saved comparisons stay for the next time'
    }
}
finally {
    # PowerShell does not end as long as something is listening.
    if ($gitHub) { $gitHub.Stop() }
}
