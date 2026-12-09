$ErrorActionPreference = 'Stop'
$driverPath = Join-Path $PSScriptRoot 'Original_Driver\hiddriver_1.dll'
if (-not (Test-Path -LiteralPath $driverPath -PathType Leaf)) {
    $driverPath = Join-Path $PSScriptRoot 'MouseControl\hiddriver_1.dll'
}
if (-not (Test-Path -LiteralPath $driverPath -PathType Leaf)) {
    Write-Error "hiddriver_1.dll was not found in Original_Driver or MouseControl." -ErrorAction Continue
    exit 1
}

$source = @"
using System;
using System.Runtime.InteropServices;

public class NativeDriver {
    [DllImport(@"$driverPath", CallingConvention = CallingConvention.StdCall)]
    public static extern void Set_VIDPID(int vid, int pid);

    [DllImport(@"$driverPath", CallingConvention = CallingConvention.StdCall)]
    public static extern int Open_FeatureDevice();

    [DllImport(@"$driverPath", CallingConvention = CallingConvention.StdCall)]
    public static extern int Close_FeatureDevice();

    [DllImport(@"$driverPath", CallingConvention = CallingConvention.StdCall)]
    public static extern int SetFeature(IntPtr buffer, int length);
}
"@

Add-Type -TypeDefinition $source

function Confirm-ReportSent([int]$reportId, [int]$result) {
    if ($result -eq 0) {
        [void][NativeDriver]::Close_FeatureDevice()
        Write-Error "Report $reportId failed. The mouse may have received only part of the reset." -ErrorAction Continue
        exit 1
    }
}

Write-Host "Trying wireless VID: 0x1D57, PID: 0xFA60..."
[NativeDriver]::Set_VIDPID(0x1D57, 0xFA60)
$res = [NativeDriver]::Open_FeatureDevice()

if ($res -eq 0) {
    Write-Host "Wireless failed. Trying wired VID: 0x1D57, PID: 0x2015..."
    [NativeDriver]::Set_VIDPID(0x1D57, 0x2015)
    $res = [NativeDriver]::Open_FeatureDevice()
}

if ($res -eq 0) {
    Write-Host "Failed to open FeatureDevice. Is dongle/mouse connected?"
    exit 1
}

Write-Host "SUCCESS: FeatureDevice opened! Sending Factory Reset Report (Report 12)..."
# Report 12 (0x0C): 10 bytes: 0x0C, 0x0A, 0x01, 0xFE, 0x01, 0xFE, 0, 0, 0, 0
[byte[]]$rep12 = 0x0C, 0x0A, 0x01, 0xFE, 0x01, 0xFE, 0x00, 0x00, 0x00, 0x00
$pRep12 = [System.Runtime.InteropServices.Marshal]::AllocHGlobal($rep12.Length)
[System.Runtime.InteropServices.Marshal]::Copy($rep12, 0, $pRep12, $rep12.Length)
$set12 = [NativeDriver]::SetFeature($pRep12, $rep12.Length)
[System.Runtime.InteropServices.Marshal]::FreeHGlobal($pRep12)

Start-Sleep -Milliseconds 600
Confirm-ReportSent 12 $set12

Write-Host "Sending Clean Default Sensor Report (Report 4)..."
[byte[]]$rep4 = New-Object byte[] 56
$rep4[0] = 0x04
$rep4[1] = 0x38
$rep4[2] = 0x01
$rep4[3] = 0x00 # Angle Snapping (0 = Off per Mouse.exe 0x4141d5)
$rep4[4] = 0x00 # Ripple Control (0 = Off per Mouse.exe 0x4141df)
$rep4[5] = 0x3F # stages 1-6 enabled mask (0b00111111)
$rep4[6] = 0x00
$rep4[7] = 0x00

# Stages 1-6 PAW3311 register calibrations from Mouse.exe lookup table:
# 400 DPI (step 8) -> 0x09, flag 0
# 800 DPI (step 16) -> 0x12, flag 0
# 1600 DPI (step 32) -> 0x25, flag 0
# 3200 DPI (step 64) -> 0x4B, flag 0
# 6400 DPI (step 128) -> 0x96, flag 0
# 12000 DPI (step 220) -> 0x8D, flag 1
$rep4[8]  = 0x09
$rep4[9]  = 0x12
$rep4[10] = 0x25
$rep4[11] = 0x4B
$rep4[12] = 0x96
$rep4[13] = 0x8D
$rep4[14] = 0x00
$rep4[15] = 0x00

$rep4[16] = 0x00
$rep4[17] = 0x00
$rep4[18] = 0x00
$rep4[19] = 0x00
$rep4[20] = 0x00
$rep4[21] = 0x01 # high DPI flag for stage 6 (12000)
$rep4[22] = 0x00
$rep4[23] = 0x00

$rep4[24] = 0x01 # Active DPI stage 1 (1-based)

# Colors (8 stages * 3 bytes RGB):
# 1: Yellow (255, 255, 0)
# 2: Red (255, 0, 0)
# 3: Green (0, 255, 0)
# 4: Blue (0, 0, 255)
# 5: Cyan (0, 255, 255)
# 6: Magenta (255, 0, 255)
# 7: Orange (255, 128, 0)
# 8: White (255, 255, 255)
$colors = @(
    @(255, 255, 0),
    @(255, 0, 0),
    @(0, 255, 0),
    @(0, 0, 255),
    @(0, 255, 255),
    @(255, 0, 255),
    @(255, 128, 0),
    @(255, 255, 255)
)
for ($i = 0; $i -lt 8; $i++) {
    $rep4[25 + $i*3] = $colors[$i][0]
    $rep4[26 + $i*3] = $colors[$i][1]
    $rep4[27 + $i*3] = $colors[$i][2]
}

$rep4[49] = 0x01
[int]$sum = 0
for ($i = 3; $i -lt 50; $i++) {
    $sum += $rep4[$i]
}
$rep4[50] = [byte](($sum -shr 8) -band 0xFF)
$rep4[51] = [byte]($sum -band 0xFF)

$pRep4 = [System.Runtime.InteropServices.Marshal]::AllocHGlobal($rep4.Length)
[System.Runtime.InteropServices.Marshal]::Copy($rep4, 0, $pRep4, $rep4.Length)
$set4 = [NativeDriver]::SetFeature($pRep4, $rep4.Length)
[System.Runtime.InteropServices.Marshal]::FreeHGlobal($pRep4)

Start-Sleep -Milliseconds 300
Confirm-ReportSent 4 $set4

Write-Host "Sending 1000 Hz Polling Rate Report (Report 6)..."
[byte[]]$rep6 = 0x06, 0x09, 0x01, 0x01, 0xFE, 0x00, 0x00, 0x00, 0x00
$pRep6 = [System.Runtime.InteropServices.Marshal]::AllocHGlobal($rep6.Length)
[System.Runtime.InteropServices.Marshal]::Copy($rep6, 0, $pRep6, $rep6.Length)
$set6 = [NativeDriver]::SetFeature($pRep6, $rep6.Length)
[System.Runtime.InteropServices.Marshal]::FreeHGlobal($pRep6)

Start-Sleep -Milliseconds 300
Confirm-ReportSent 6 $set6

[NativeDriver]::Close_FeatureDevice()
Write-Host "ALL FACTORY SETTINGS RESTORED SUCCESSFULLY!"
