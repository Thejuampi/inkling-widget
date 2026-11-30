$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$dist = (New-Item -ItemType Directory -Force -Path (Join-Path $project 'dist')).FullName
$temp = (New-Item -ItemType Directory -Path (Join-Path $dist ('.backend-check-' + [Guid]::NewGuid().ToString('N')))).FullName
$build = Join-Path $project 'installer\build-widget.ps1'

try {
    $checks = Join-Path $temp 'BackendChecks.exe'
    & $build -BackendChecks -OutputPath $checks
    & $checks $temp (Join-Path $project 'opencode\opencode.jsonc')
    if ($LASTEXITCODE -ne 0) { throw 'Native backend checks failed.' }

    $isolated = (New-Item -ItemType Directory -Path (Join-Path $temp 'standalone')).FullName
    $app = Join-Path $isolated 'InklingWidget.exe'
    & $build -OutputPath $app
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $app
    $start.Arguments = '--backend --once'
    $start.WorkingDirectory = $isolated
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.EnvironmentVariables['PATH'] = ''
    $start.EnvironmentVariables['INKLING_WIDGET_STATE'] = Join-Path $temp 'runtime'
    $process = [Diagnostics.Process]::Start($start)
    try {
        $process.StandardInput.Close()
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(15000)) {
            $process.Kill()
            $process.WaitForExit()
            throw 'The standalone backend timed out.'
        }
        if ($process.ExitCode -ne 0) { throw "The standalone backend failed. $($errors.Result)" }
        $view = $output.Result | ConvertFrom-Json
        if (!$view.PSObject.Properties['models'] -or !$view.PSObject.Properties['power']) {
            throw 'The standalone executable did not emit a widget view.'
        }
        'The standalone executable ran the backend with an empty PATH.'
    } finally {
        $process.Dispose()
    }
} finally {
    $resolved = (Resolve-Path -LiteralPath $temp).Path
    if ((Split-Path -Parent $resolved) -eq $dist -and (Split-Path -Leaf $resolved) -like '.backend-check-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
