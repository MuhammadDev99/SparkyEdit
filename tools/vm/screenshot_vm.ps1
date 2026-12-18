#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Capture a live PNG screenshot of a running Hyper-V VM's display without interrupting the user.
#>

[CmdletBinding()]
param(
    [string]$VmName = "SparkyTestWin11",
    [string]$OutPath = "tools\vm\collected\vm_screen.png",
    [int]$Width = 1280,
    [int]$Height = 720
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$outDir = Split-Path -Parent $OutPath
if ($outDir) {
    New-Item -ItemType Directory -Path $outDir -Force | Out-Null
}

$vm = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_ComputerSystem -Filter "ElementName='$VmName'"
if (-not $vm) {
    throw "Hyper-V VM '$VmName' not found."
}

$vsms = Get-CimInstance -Namespace root\virtualization\v2 -ClassName Msvm_VirtualSystemManagementService
$setting = Get-CimAssociatedInstance -InputObject $vm -ResultClassName Msvm_VirtualSystemSettingData |
    Where-Object { $_.VirtualSystemType -eq "Microsoft:Hyper-V:System:Realized" } |
    Select-Object -First 1

$res = Invoke-CimMethod -InputObject $vsms -MethodName GetVirtualSystemThumbnailImage -Arguments @{
    TargetSystem = $setting
    WidthPixels  = [uint16]$Width
    HeightPixels = [uint16]$Height
}
if ($res.ReturnValue -ne 0 -or -not $res.ImageData) {
    throw "GetVirtualSystemThumbnailImage failed (ReturnValue=$($res.ReturnValue))."
}

$expectedBytes = $Width * $Height * 2
if ($res.ImageData.Length -lt $expectedBytes) {
    throw "Unexpected thumbnail buffer size: $($res.ImageData.Length) < $expectedBytes"
}

Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap($Width, $Height, [System.Drawing.Imaging.PixelFormat]::Format16bppRgb565)
try {
    $rect = New-Object System.Drawing.Rectangle(0, 0, $Width, $Height)
    $bmpData = $bmp.LockBits($rect, [System.Drawing.Imaging.ImageLockMode]::WriteOnly, $bmp.PixelFormat)
    try {
        [System.Runtime.InteropServices.Marshal]::Copy([byte[]]$res.ImageData, 0, $bmpData.Scan0, $expectedBytes)
    }
    finally {
        $bmp.UnlockBits($bmpData)
    }
    $fullOut = [System.IO.Path]::GetFullPath($OutPath)
    $bmp.Save($fullOut, [System.Drawing.Imaging.ImageFormat]::Png)
    Write-Output "Saved screenshot: $fullOut"
}
finally {
    $bmp.Dispose()
}
