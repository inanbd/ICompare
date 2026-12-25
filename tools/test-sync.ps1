<#
.SYNOPSIS
Tests automatic synchronising with the published app and the real Task Scheduler of Windows.
Only for computers that are thrown away afterwards, because it replaces the saved comparisons of the current user.
#>
param([Parameter(Mandatory)] [string] $App, [string] $Screenshots)

$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
if (Get-Process ICompare -ErrorAction Ignore) { throw 'Close ICompare first.' }

function Assert($Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    Write-Host "ok: $Message"
}

function Wait-Until([scriptblock] $Condition, [string] $Message) {
    for ($i = 0; $i -lt 120; $i++) {
        if (& $Condition) { Write-Host "ok: $Message"; return }
        Start-Sleep -Milliseconds 250
    }
    throw "Waited too long: $Message"
}

# Starts it from a batch file, like somebody who writes a script. Returns the exit code, and leaves the text in $output.
function Invoke-Sync([string] $Arguments) {
    "@`"$App`" --sync $Arguments > `"$folder\output.txt`" 2>&1`r`n@exit /b %errorlevel%" | Set-Content "$folder\run.cmd" -Encoding ascii

    # From its own folder, because cmd takes the quotes off a path that has both spaces and an ampersand.
    Push-Location $folder
    cmd /c run.cmd
    Pop-Location
    $script:output = Get-Content "$folder\output.txt" -Raw
    Write-Host $output
    $LASTEXITCODE
}

function Get-Notices { @(Get-CimInstance Win32_Process -Filter "Name = 'ICompare.exe'" | Where-Object CommandLine -Like '*--sync-notice*') }

function Start-Window {
    $process = Start-Process $App -PassThru
    Wait-Until { $process.Refresh(); $process.MainWindowHandle -ne 0 } 'the window is open'
    $process
}

function Close-Window($Process) {
    $null = $Process.CloseMainWindow()
    if (-not $Process.WaitForExit(15000)) { throw 'The window did not close.' }
}

function Save-Screenshot([string] $Name) {
    if (-not $Screenshots) { return }
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    $null = New-Item -ItemType Directory $Screenshots -Force
    $bounds = [Windows.Forms.Screen]::PrimaryScreen.Bounds
    $picture = [Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($picture)
    $graphics.CopyFromScreen($bounds.Location, [Drawing.Point]::Empty, $bounds.Size)
    $graphics.Dispose()
    $picture.Save((Join-Path (Resolve-Path $Screenshots) "$Name.png"))
}

# Windows Server does not like to be disturbed, and then the message is not in the picture.
function Enable-Messages {
    try {
        Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
        Start-Process 'ms-actioncenter:'
        Start-Sleep -Seconds 4
        $isButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
        $windows = [Windows.Automation.AutomationElement]::RootElement.FindAll('Children', [Windows.Automation.Condition]::TrueCondition)
        $buttons = @($windows | Where-Object { $_.Current.ClassName -notlike 'Cascadia*' } | ForEach-Object { $_.FindAll('Descendants', $isButton) })
        $buttons | ForEach-Object { Write-Host "Button: $($_.Current.Name) [$($_.Current.AutomationId)]" }
        $quiet = $buttons | Where-Object { $_.Current.Name -like '*disturb*' } | Select-Object -First 1
        $pattern = $null
        if ($quiet.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref] $pattern)) { if ($pattern.Current.ToggleState -eq 'On') { $pattern.Toggle() } }
        else { $quiet.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
        Start-Sleep -Seconds 1
        Save-Screenshot 'notification-centre'
        [Windows.Forms.SendKeys]::SendWait('{ESC}')
        Start-Sleep -Seconds 1
    }
    catch { Write-Host "The message will not be in the picture: $_" }
}

$folder = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "icompare test & $(New-Guid)")).FullName
$left = "$folder\Documents"
$right = "$folder\Backup"
$logs = "$env:LOCALAPPDATA\ICompare\Logs"
$job = (New-Guid).Guid
$task = "ICompare sync $job"
try {
    $null = New-Item -ItemType Directory $left, $right, "$left\plans"
    'one' | Set-Content "$left\letter.txt"
    'two' | Set-Content "$left\plans\garden.txt"
    'three' | Set-Content "$right\old.txt"
    $settings = (New-Item -ItemType Directory "$env:APPDATA\ICompare" -Force).FullName
    @{ comparisons = @(@{
        name = 'Nightly backup'
        comparison = @{ kind = 'Folders'; left = $left; right = $right }
        sync = @{ id = $job; mode = 'mirrorToRight'; maxLost = 50; keepsOldVersions = $true; schedule = @{ time = (Get-Date).AddHours(-2).ToString('HH:mm:ss'); days = 'all' } }
    }) } | ConvertTo-Json -Depth 5 | Set-Content "$settings\saved.json" -Encoding utf8

    Write-Host "`n--- From a script"
    Assert ((Invoke-Sync '"Nightly backup" --preview') -eq 0) 'the preview ends with code 0'
    Assert ($output -like '*Would delete*old.txt*' -and $output -like '*Would copy*letter.txt*') 'it says what it would do'
    Assert (-not (Test-Path "$right\letter.txt") -and (Test-Path "$right\old.txt")) 'nothing was changed'
    Assert ((Invoke-Sync '"nightly backup"') -eq 0) 'synchronising ends with code 0'
    Assert ($output -like '*2 files copied, 1 file deleted*') 'it says what was done'
    Assert ((Get-Content "$right\plans\garden.txt") -eq 'two' -and -not (Test-Path "$right\old.txt")) 'the folders are the same'
    Assert ((Invoke-Sync 'something') -eq 2) 'an unknown name ends with code 2'
    Assert ($output -like '*no saved comparison*something*') 'it says why'
    Assert (-not (Get-Process ICompare -ErrorAction Ignore)) 'no program is left'

    Write-Host "`n--- From the Task Scheduler"
    Assert (-not (Get-ScheduledTask $task -ErrorAction Ignore)) 'Windows does not know the job yet'
    $window = Start-Window
    Wait-Until { Get-ScheduledTask $task -ErrorAction Ignore } 'the window tells Windows about it'
    Close-Window $window
    Get-ScheduledTask $task | Select-Object TaskName, State, Description | Format-List | Out-String | Write-Host
    Get-ScheduledTaskInfo $task | Select-Object NextRunTime | Format-List | Out-String | Write-Host
    'four' | Set-Content "$left\new.txt"
    Start-ScheduledTask $task
    Wait-Until { Test-Path "$right\new.txt" } 'Windows has synchronised the folders'
    Wait-Until { (Get-ScheduledTask $task).State -eq 'Ready' } 'the job is finished'
    Assert ((Get-ScheduledTaskInfo $task).LastTaskResult -eq 0) 'the job has ended with code 0'
    Assert (-not (Get-Notices)) 'there is no message'

    Write-Host "`n--- With a problem"
    if ($Screenshots) { Enable-Messages }
    Rename-Item $left "$left away"
    Start-ScheduledTask $task
    Wait-Until { (Get-Notices).Count -eq 1 } 'there is a message'
    Assert (Test-Path "$right\new.txt") 'nothing was deleted'
    Start-Sleep -Seconds 3

    Save-Screenshot 'sync-notice'
    Wait-Until { (Get-ScheduledTask $task).State -eq 'Ready' } 'the job does not wait for the message'
    Start-ScheduledTask $task
    Start-Sleep -Seconds 3
    Wait-Until { (Get-ScheduledTask $task).State -eq 'Ready' } 'the job could start again'
    Assert ((Get-Notices).Count -eq 1) 'there is still one message only'
    Rename-Item "$left away" $left
    Start-ScheduledTask $task
    Wait-Until { -not (Get-Notices) } 'the message is gone when all is well again'

    Rename-Item $left "$left away"
    Start-ScheduledTask $task
    Wait-Until { (Get-Notices).Count -eq 1 } 'there is a message again'
    $window = Start-Window
    Wait-Until { -not (Get-Notices) } 'the message is gone when ICompare is opened'
    Save-Screenshot 'sync-window'
    Close-Window $window
    Get-ChildItem "$logs\*.log" | Sort-Object LastWriteTime | Select-Object -Last 1 | Get-Content | Write-Host

    $process = Start-Process $App -ArgumentList '--uninstall' -PassThru -Wait
    Assert ($process.ExitCode -eq 0 -and -not (Get-ScheduledTask $task -ErrorAction Ignore)) 'nothing is left in the Task Scheduler'
}
finally {
    Get-Process ICompare -ErrorAction Ignore | Where-Object Path -EQ $App | Stop-Process
    if (Get-ScheduledTask $task -ErrorAction Ignore) { Unregister-ScheduledTask $task -Confirm:$false }
    Remove-Item "$env:APPDATA\ICompare\saved.json", $logs -Recurse -Force -ErrorAction Ignore
    Start-Sleep -Milliseconds 500
    Remove-Item $folder -Recurse -Force -ErrorAction Continue
}

# The last one that was started had to end with another code.
$global:LASTEXITCODE = 0
