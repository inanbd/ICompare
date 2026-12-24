<#
.SYNOPSIS
Builds what is published: the installer, and the portable program as a single file.
#>
param([Parameter(Mandatory)] [string] $Version, [Parameter(Mandatory)] [string] $Output)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$null = New-Item $Output -ItemType Directory -Force
$Output = (Resolve-Path $Output).Path

function Publish([string] $Folder, [bool] $IsCompressed) {
    dotnet publish "$root/src/ICompare.App" -c Release -r win-x64 --self-contained -o $Folder "-p:Version=$Version" `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded "-p:EnableCompressionInSingleFile=$IsCompressed"
    if ($LASTEXITCODE) { throw 'The program could not be built.' }
}

# Compressed, it is half as large to download, but takes a little longer to start. The installer compresses it itself.
Publish "$Output/portable" $true
Publish "$Output/program" $false
Move-Item "$Output/portable/ICompare.exe" "$Output/ICompare-portable.exe" -Force

$compiler = (Get-Command iscc -ErrorAction Ignore)?.Source ?? "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $compiler)) {
    choco install innosetup --yes --no-progress
    if ($LASTEXITCODE) { throw 'Inno Setup could not be installed.' }
}
& $compiler /Qp "/DAppVersion=$Version" "/DProgram=$Output\program\ICompare.exe" "/O$Output" "$root\installer\ICompare.iss"
if ($LASTEXITCODE) { throw 'The installer could not be built.' }
Get-ChildItem $Output -File | ForEach-Object { '{0}: {1:N0} MB' -f $_.Name, ($_.Length / 1MB) }
