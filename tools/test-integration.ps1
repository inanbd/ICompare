<#
.SYNOPSIS
Tests the published app together with the real Explorer menu and the real Git.
It turns ICompare on in the menu of the current user, and off again at the end.
#>
param([Parameter(Mandatory)] [string] $App)

$ErrorActionPreference = 'Stop'
$App = (Resolve-Path $App).Path
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (Get-Process ICompare -ErrorAction Ignore) { throw 'Close ICompare first, because this test counts its windows.' }
$git = $null
$between = " $([char]0x2194) "

function Assert($Condition, [string] $Message) {
    if (-not $Condition) { throw $Message }
    Write-Host "ok: $Message"
}

function Invoke-App([string[]] $Arguments) {
    $process = Start-Process $App -ArgumentList $Arguments -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "'$Arguments' ended with code $($process.ExitCode)." }
}

function Get-Texts($Process) {
    $Process.Refresh()
    if ($Process.HasExited -or $Process.MainWindowHandle -eq 0) { return @() }
    $window = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
    $isText = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Text)
    try { @($window.FindAll('Descendants', $isText) | ForEach-Object { $_.Current.Name }) } catch { @() }
}

# Waits until exactly one ICompare is running and its window shows all the texts.
function Wait-Window([string[]] $Texts) {
    $shown = @()
    for ($i = 0; $i -lt 120; $i++) {
        $running = @(Get-Process ICompare -ErrorAction Ignore)
        if ($running.Count -eq 1) {
            $shown = Get-Texts $running[0]
            if (-not ($Texts | Where-Object { $_ -notin $shown })) {
                Write-Host "ok: a window shows $($Texts -join ', ')"
                return $running[0]
            }
        }
        Start-Sleep -Milliseconds 250
    }
    throw "No single window shows '$($Texts -join "', '")'. Running: $($running.Count). The last one shows: $($shown -join ' | ')"
}

function Close-Window($Process) {
    $null = $Process.CloseMainWindow()
    if (-not $Process.WaitForExit(15000)) { throw 'The window did not close.' }
}

function Invoke-Button($Process, [string] $Name) {
    $window = [Windows.Automation.AutomationElement]::FromHandle($Process.MainWindowHandle)
    $hasName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $Name)
    $isButton = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
    $button = $window.FindFirst('Descendants', [Windows.Automation.AndCondition]::new($hasName, $isButton))
    if (-not $button) { throw "There is no button '$Name'." }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

# The verbs that Explorer shows for an item.
function Get-Verbs([string] $Path) {
    $folder = (New-Object -ComObject Shell.Application).Namespace((Split-Path $Path))
    @($folder.ParseName((Split-Path $Path -Leaf)).Verbs())
}

function Invoke-Verb([string] $Path, [string] $Name) {
    $verb = Get-Verbs $Path | Where-Object { $_.Name -like $Name }
    if (@($verb).Count -ne 1) { throw "'$Name' is not in the menu of $Path`: $((Get-Verbs $Path).Name -join ', ')" }
    $verb.DoIt()
}

$folder = (New-Item -ItemType Directory (Join-Path ([IO.Path]::GetTempPath()) "icompare test & $(New-Guid)")).FullName
$env:GIT_CONFIG_GLOBAL = Join-Path $folder 'git-settings'
try {
    Write-Host "`n--- Explorer"
    $files = 1
    foreach ($name in 'version 9', 'version 10', 'version 11') {
        $null = New-Item -ItemType Directory (Join-Path $folder $name)
        "text of $name" | Set-Content (Join-Path $folder "$name.txt")
        "text of $name" * $files | Set-Content (Join-Path $folder $name 'inside.txt')
        $files++
    }

    Invoke-App '--enable', 'explorer'
    $names = (Get-Verbs "$folder\version 9.txt").Name
    Assert ($names -contains 'Compare in ICompare' -and $names -contains 'Select left side to compare') 'the menu has the entries'
    Assert (-not ($names -like 'Compare with*')) 'the menu has no left side yet'

    Invoke-Verb "$folder\version 10.txt" 'Select left side*'
    for ($i = 0; $i -lt 60 -and -not ((Get-Verbs "$folder\version 9.txt").Name -like 'Compare with*'); $i++) { Start-Sleep -Milliseconds 250 }
    Assert (-not ((Get-Verbs "$folder\version 9").Name -like 'Compare with*')) 'a folder cannot be compared with a file'
    Invoke-Verb "$folder\version 9.txt" 'Compare with*version 10.txt*'
    $window = Wait-Window "version 10.txt${between}version 9.txt", '1 difference'

    # Both items at once. The window that is already open takes them.
    $items = (New-Object -ComObject Shell.Application).Namespace($folder).Items()
    $items.Filter(0x40, 'version 1?.txt')
    Assert ($items.Count -eq 2) 'two files are selected'
    $items.InvokeVerbEx('ICompare.Compare')
    $same = Wait-Window "version 10.txt${between}version 9.txt", "version 10.txt${between}version 11.txt"
    Assert ($same.Id -eq $window.Id) 'it is the same window'
    Close-Window $window

    # Two folders, when no window is open yet.
    $items = (New-Object -ComObject Shell.Application).Namespace($folder).Items()
    $items.Filter(0x20, 'version 1?')
    Assert ($items.Count -eq 2) 'two folders are selected'
    $items.InvokeVerbEx('ICompare.Compare')
    Close-Window (Wait-Window "version 10${between}version 11", '1 different')

    # A folder and an archive.
    Compress-Archive "$folder\version 9\*" "$folder\version 9.zip"
    Invoke-Verb "$folder\version 9" 'Select left side*'
    for ($i = 0; $i -lt 60 -and -not ((Get-Verbs "$folder\version 9.zip").Name -like 'Compare with*version 9*'); $i++) { Start-Sleep -Milliseconds 250 }
    Assert (-not ((Get-Verbs "$folder\version 9.txt").Name -like 'Compare with*')) 'a text file cannot be compared with a folder'
    Invoke-Verb "$folder\version 9.zip" 'Compare with*version 9*'
    Close-Window (Wait-Window "version 9${between}version 9.zip", '1 the same', 'ZIP archive, read-only')
    Invoke-Verb "$folder\version 9.zip" 'Select left side*'
    for ($i = 0; $i -lt 60 -and -not ((Get-Verbs "$folder\version 10").Name -like 'Compare with*.zip*'); $i++) { Start-Sleep -Milliseconds 250 }
    Invoke-Verb "$folder\version 10" 'Compare with*version 9.zip*'
    Close-Window (Wait-Window "version 9.zip${between}version 10", '1 different')

    # A double click on a snapshot compares it with the folder that it was made of.
    $file = [IO.File]::Create("$folder\before.icsnap")
    $start = [Text.Encoding]::ASCII.GetBytes("ICompare snapshot`n")
    $file.Write($start, 0, $start.Length)
    $writer = [IO.StreamWriter]::new([IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionMode]::Compress))
    $writer.Write((@{
        version = 1; folder = "$folder\version 9"; created = '2026-05-01T12:00:00Z'; date = '2026-05-01T12:00:00Z'
        items = @(@{ name = 'gone.txt'; date = '2026-05-01T12:00:00Z'; size = 5 }, @{ name = 'inside.txt'; date = '2026-05-01T12:00:00Z'; size = 5 })
    } | ConvertTo-Json -Depth 5))
    $writer.Dispose()
    Invoke-Item "$folder\before.icsnap"
    Close-Window (Wait-Window "before.icsnap${between}version 9", '1 different, 1 only on the left')

    Write-Host "`n--- Git"
    Invoke-App '--enable', 'git'
    Get-Content $env:GIT_CONFIG_GLOBAL
    $repository = (New-Item -ItemType Directory (Join-Path $folder 'repository')).FullName
    Push-Location $repository
    git init --quiet
    git config user.name Test
    git config user.email test@example.com
    'one' | Set-Content 'changed file.txt'
    'one' | Set-Content deleted.txt
    git add .
    git commit --quiet -m 'First'
    'two' | Set-Content 'changed file.txt'
    Remove-Item deleted.txt
    'quite another text, or Git would call it a renamed file' | Set-Content added.txt
    git add --intent-to-add added.txt

    # Git waits for each window before it shows the next file.
    $git = Start-Process git -ArgumentList 'difftool', '-y' -PassThru -NoNewWindow
    $null = $git.Handle
    Close-Window (Wait-Window "(no file)${between}added.txt", 'The file exists only on the right')
    Close-Window (Wait-Window 'changed file.txt', '1 difference')
    Close-Window (Wait-Window "deleted.txt${between}(no file)", 'The file exists only on the left')
    Assert ($git.WaitForExit(15000) -and $git.ExitCode -eq 0) 'git difftool has ended without an error'

    $git = Start-Process git -ArgumentList 'difftool', '-d' -PassThru -NoNewWindow
    $null = $git.Handle
    Close-Window (Wait-Window "left${between}right", '1 different, 1 only on the left, 1 only on the right')
    Assert ($git.WaitForExit(15000) -and $git.ExitCode -eq 0) 'git difftool -d has ended without an error'

    # Both branches change the second line, and only one of them the last.
    'one', 'two', 'three', 'four' | Set-Content 'changed file.txt'
    git commit --quiet --all -m 'Base'
    git switch --quiet --create other
    'one', 'theirs', 'three', 'four' | Set-Content 'changed file.txt'
    git commit --quiet --all -m 'Theirs'
    git switch --quiet -
    'one', 'ours', 'three', 'five' | Set-Content 'changed file.txt'
    git commit --quiet --all -m 'Ours'
    git merge --quiet other
    Assert ($LASTEXITCODE -eq 1 -and (git diff --name-only --diff-filter=U)) 'the merge has a conflict'

    # A window that is closed without a decision leaves the conflict to the user.
    $git = Start-Process git -ArgumentList 'mergetool' -PassThru -NoNewWindow
    $null = $git.Handle
    Close-Window (Wait-Window 'Merge: changed file.txt', '1 conflict to decide, 1 change merged automatically')
    Assert ($git.WaitForExit(15000) -and $git.ExitCode -eq 1) 'git mergetool knows that nothing was decided'
    Assert (git diff --name-only --diff-filter=U) 'the file still has a conflict'

    $git = Start-Process git -ArgumentList 'mergetool' -PassThru -NoNewWindow
    $null = $git.Handle
    $window = Wait-Window 'Merge: changed file.txt', '1 conflict to decide, 1 change merged automatically'
    Invoke-Button $window 'Take the right version'
    $null = Wait-Window 'The conflict is decided, 1 change merged automatically'
    Invoke-Button $window 'Save the result'
    Close-Window (Wait-Window 'The merged file is saved')
    Assert ($git.WaitForExit(15000) -and $git.ExitCode -eq 0) 'git mergetool has ended without an error'
    Assert (-not (git diff --name-only --diff-filter=U)) 'Git sees no conflict any more'
    Assert (((Get-Content 'changed file.txt') -join ' ') -eq 'one theirs three five') 'the file has the changes of both branches'
    Pop-Location

    Invoke-App '--disable', 'git'
    Assert (-not (Select-String -Quiet -SimpleMatch icompare $env:GIT_CONFIG_GLOBAL)) 'the Git settings are as before'
    Invoke-App '--disable', 'explorer'
    Assert (-not ((Get-Verbs "$folder\version 9.txt").Name -like '*ICompare*')) 'the menu is as before'
}
finally {
    if ($git -and -not $git.HasExited) { Stop-Process $git }
    Get-Process ICompare -ErrorAction Ignore | Where-Object Path -EQ $App | Stop-Process
    Start-Process $App -ArgumentList '--disable', 'explorer' -Wait
    Set-Location $PSScriptRoot
    Start-Sleep -Milliseconds 500
    Remove-Item $folder -Recurse -Force -ErrorAction Continue
}
