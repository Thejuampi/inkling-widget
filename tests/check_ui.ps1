$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class WidgetControlTest {
    private delegate bool Visit(IntPtr handle, IntPtr context);
    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint="GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);
    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr window, Visit visitor, IntPtr context);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll", EntryPoint="SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint="SendMessageW", CharSet=CharSet.Unicode)]
    private static extern IntPtr ReadText(IntPtr window, uint message, IntPtr wParam, StringBuilder text);

    public static string[] Models(IntPtr window) {
        IntPtr list = IntPtr.Zero;
        EnumChildWindows(window, delegate(IntPtr child, IntPtr unused) {
            var name = new StringBuilder(128);
            GetClassName(child, name, name.Capacity);
            if (!IsWindowVisible(child) || name.ToString().IndexOf("LISTBOX", StringComparison.OrdinalIgnoreCase) < 0) return true;
            list = child;
            return false;
        }, IntPtr.Zero);
        var rows = new List<string>();
        if (list == IntPtr.Zero) return rows.ToArray();
        int count = SendMessage(list, 0x018B, IntPtr.Zero, IntPtr.Zero).ToInt32();
        for (int i = 0; i < count; i++) {
            IntPtr index = new IntPtr(i);
            int size = SendMessage(list, 0x018A, index, IntPtr.Zero).ToInt32();
            if (size < 1 || size > 4096) continue;
            var text = new StringBuilder(size + 1);
            if (ReadText(list, 0x0189, index, text).ToInt32() >= 0) rows.Add(text.ToString());
        }
        return rows.ToArray();
    }
}
'@

$project = Split-Path -Parent $PSScriptRoot
$app = (Resolve-Path -LiteralPath (Join-Path $project 'InklingWidget.exe')).Path
$runtime = Join-Path $project 'state\runtime.json'
$telemetry = Join-Path $project 'state\telemetry.json'

function Wait-For([scriptblock]$Check, [int]$Seconds, [string]$Name) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Timed out waiting for $Name."
}

function Find-Control([string]$Name) {
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Invoke-Button([string]$Name) {
    $button = Wait-For { Find-Control $Name } 5 $Name
    if (!$button.Current.IsEnabled) { throw "$Name is disabled." }
    $pattern = $null
    if ($button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
    } elseif (![WidgetControlTest]::PostMessage([IntPtr]$button.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw "Windows could not click $Name."
    }
}

function Get-Listeners {
    netstat.exe -ano -p tcp | Select-String '^\s*TCP\s+127\.0\.0\.1:809[01]\s+\S+\s+LISTENING\s+'
}

if (Get-Listeners) { throw 'An Inkling server is already running. Stop it before running this test.' }
Start-Process -FilePath $app -WorkingDirectory $project
$widget = Wait-For {
    Get-Process -Name InklingWidget -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $app -and $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
} 8 'the widget window'
$window = [System.Windows.Automation.AutomationElement]::FromHandle($widget.MainWindowHandle)
$compact = $window.Current.BoundingRectangle.Height
if (!(Find-Control 'Input') -or !(Find-Control 'Output')) { throw 'The throughput labels are missing.' }
$unit = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, 'tok/s')
if ($window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $unit).Count -ne 2) {
    throw 'Each throughput value should display its own unit.'
}
if (!([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8)) {
    throw 'The widget should start on top of other windows.'
}
Invoke-Button 'Always on top'
Wait-For { !([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8) } 5 'always on top to turn off' | Out-Null
Invoke-Button 'Always on top'
Wait-For { ([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8) } 5 'always on top to turn on' | Out-Null
Write-Output 'The pin toggles Always on top.'
if (Find-Control 'Copilot sessions') { throw 'Sessions should be hidden when the widget opens.' }
Invoke-Button 'Details'
Wait-For { ($window.Current.BoundingRectangle.Height -gt $compact) -and (Find-Control 'Copilot sessions') } 5 'the details view' | Out-Null
Invoke-Button 'Hide details'
Wait-For { $window.Current.BoundingRectangle.Height -eq $compact } 5 'the compact view' | Out-Null
Write-Output 'The native Details button opens and closes the details view.'

$started = $false
try {
    Invoke-Button 'Start'
    $started = $true
    $running = Wait-For {
        $state = Get-Content -LiteralPath $runtime -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
        if ($state.state -eq 'error') { throw $state.error }
        if ($state.state -eq 'running') { $state }
    } 100 'the local server'
    if (!(Get-Listeners)) { throw 'The server did not open its ports.' }
    Wait-For { [WidgetControlTest]::Models($widget.MainWindowHandle) -contains 'Inkling 2 Mini' } 10 'the model reported by the backend' | Out-Null
    Write-Output ('The Start button launched Inkling with PID ' + $running.pid + '.')
    Push-Location -LiteralPath $project
    try {
        $usage = & 'C:/Python314/python.exe' -B -m tests.check_lifecycle --request-only
    } finally {
        Pop-Location
    }
    if ($LASTEXITCODE -ne 0) { throw 'The local telemetry request failed.' }
    $metrics = $usage | ConvertFrom-Json
    if (!$metrics.completion_tokens) { throw 'The request generated no tokens.' }
    Wait-For { (Find-Control 'Last context') -and ([WidgetControlTest]::Models($widget.MainWindowHandle) -contains 'Inkling 2 Mini') } 8 'the telemetry update in the widget' | Out-Null
    Write-Output 'The widget keeps the selected model as context and throughput update.'
    Invoke-Button 'Stop'
    Wait-For { !(Get-Listeners) } 15 'the model and relay to stop' | Out-Null
    Wait-For { Find-Control 'Start' } 5 'the Start button to return' | Out-Null
    $started = $false
    Write-Output 'The same button stopped Inkling and returned to Start.'
}
finally {
    if ($started) {
        $active = Get-Content -LiteralPath $telemetry -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
        if (!($active.requests | Where-Object phase -ne 'done')) {
            $signal = $null
            if ([Threading.EventWaitHandle]::TryOpenExisting('Local\InklingWidget.Stop', [ref]$signal)) {
                try { $null = $signal.Set() } finally { $signal.Dispose() }
            }
        }
    }
}
