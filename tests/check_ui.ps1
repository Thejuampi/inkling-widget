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
$shortcut = Join-Path ([Environment]::GetFolderPath('DesktopDirectory')) 'Modelos locales.lnk'

function Wait-For([scriptblock]$Check, [int]$Seconds, [string]$Name) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $result = & $Check
        if ($result) { return $result }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "No se verificó $Name."
}

function Find-Control([string]$Name) {
    $condition = New-Object System.Windows.Automation.PropertyCondition(
        [System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Invoke-Button([string]$Name) {
    $button = Wait-For { Find-Control $Name } 5 $Name
    if (!$button.Current.IsEnabled) { throw "$Name no está habilitado." }
    $pattern = $null
    if ($button.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
    } elseif (![WidgetControlTest]::PostMessage([IntPtr]$button.Current.NativeWindowHandle, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)) {
        throw "Windows no pudo enviar el clic de $Name."
    }
}

function Get-Listeners {
    netstat.exe -ano -p tcp | Select-String '^\s*TCP\s+127\.0\.0\.1:809[01]\s+\S+\s+LISTENING\s+'
}

if (Get-Listeners) { throw 'Ya hay un servidor activo. La prueba de encendido se omitió.' }
Start-Process -FilePath $shortcut
$widget = Wait-For {
    Get-Process -Name InklingWidget -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $app -and $_.MainWindowHandle -ne 0 } |
        Select-Object -First 1
} 8 'la ventana del widget'
$window = [System.Windows.Automation.AutomationElement]::FromHandle($widget.MainWindowHandle)
$compact = $window.Current.BoundingRectangle.Height
if (!(Find-Control 'Entrada') -or !(Find-Control 'Salida')) { throw 'Faltan los rótulos de velocidad.' }
$unit = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, 'tok/s')
if ($window.FindAll([System.Windows.Automation.TreeScope]::Descendants, $unit).Count -ne 2) {
    throw 'Cada valor de velocidad debe tener su propia unidad.'
}
if (!([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8)) {
    throw 'El widget debe empezar sobre las demás ventanas.'
}
Invoke-Button 'Siempre visible'
Wait-For { !([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8) } 5 'el pin desactivado' | Out-Null
Invoke-Button 'Siempre visible'
Wait-For { ([WidgetControlTest]::GetWindowLongPtr($widget.MainWindowHandle, -20).ToInt64() -band 8) } 5 'el pin activado' | Out-Null
Write-Output 'El pin de la cabecera activa y desactiva Siempre visible.'
if (Find-Control 'Sesiones observadas') { throw 'Las sesiones deben quedar ocultas al abrir.' }
Invoke-Button 'Detalles'
Wait-For { ($window.Current.BoundingRectangle.Height -gt $compact) -and (Find-Control 'Sesiones observadas') } 5 'la vista de detalles' | Out-Null
Invoke-Button 'Ocultar detalles'
Wait-For { $window.Current.BoundingRectangle.Height -eq $compact } 5 'la vista compacta' | Out-Null
Write-Output 'Detalles se expanden y se ocultan con el botón real de Windows.'

$started = $false
try {
    Invoke-Button 'Encender'
    $started = $true
    $running = Wait-For {
        $state = Get-Content -LiteralPath $runtime -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
        if ($state.state -eq 'error') { throw $state.error }
        if ($state.state -eq 'running') { $state }
    } 100 'el servidor local'
    if (!(Get-Listeners)) { throw 'El PID del servidor no abrió los puertos.' }
    Wait-For { [WidgetControlTest]::Models($widget.MainWindowHandle) -contains 'Inkling 2 Mini' } 10 'el modelo informado por el backend' | Out-Null
    Write-Output ('El botón Encender inició Inkling con PID ' + $running.pid + '.')
    Push-Location -LiteralPath $project
    try {
        $usage = & 'C:/Python314/python.exe' -B -m tests.check_lifecycle --request-only
    } finally {
        Pop-Location
    }
    if ($LASTEXITCODE -ne 0) { throw 'La solicitud de telemetría local falló.' }
    $metrics = $usage | ConvertFrom-Json
    if (!$metrics.completion_tokens) { throw 'La solicitud no emitió tokens.' }
    $lastContext = [string][char]0xDA + 'ltimo contexto'
    Wait-For { (Find-Control $lastContext) -and ([WidgetControlTest]::Models($widget.MainWindowHandle) -contains 'Inkling 2 Mini') } 8 'la telemetría recibida por la UI' | Out-Null
    Write-Output 'La vista conserva el modelo al recibir los cambios de contexto y velocidad.'
    Invoke-Button 'Apagar'
    Wait-For { !(Get-Listeners) } 15 'el cierre del modelo y el conector' | Out-Null
    Wait-For { Find-Control 'Encender' } 5 'el rearmado del botón' | Out-Null
    $started = $false
    Write-Output 'El mismo botón apagó Inkling y volvió a Encender.'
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
