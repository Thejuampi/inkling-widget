[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.1.0',
    [string]$InnoCompiler
)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot

if (!$InnoCompiler) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    $candidates = @($command.Source)
    foreach ($programs in @($env:ProgramFiles, [Environment]::GetEnvironmentVariable('ProgramFiles(x86)'))) {
        if ($programs) {
            $candidates += Join-Path $programs 'Inno Setup 7\ISCC.exe'
            $candidates += Join-Path $programs 'Inno Setup 6\ISCC.exe'
        }
    }
    $InnoCompiler = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } |
        Select-Object -First 1
    if (!$InnoCompiler) { throw 'Install Inno Setup 6 or 7, or pass the path to ISCC.exe with -InnoCompiler.' }
}
$InnoCompiler = (Resolve-Path -LiteralPath $InnoCompiler).Path

$outputDir = (New-Item -ItemType Directory -Force -Path (Join-Path $project 'dist')).FullName
$stageDir = Join-Path $outputDir ('.stage-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stageDir | Out-Null
try {
    $executable = Join-Path $stageDir 'InklingWidget.exe'
    & (Join-Path $PSScriptRoot 'build-widget.ps1') -OutputPath $executable

    & $InnoCompiler "/DWidgetVersion=$Version" "/DStageDir=$stageDir" "/O$outputDir" (Join-Path $PSScriptRoot 'installer.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed with exit code $LASTEXITCODE." }
} finally {
    $resolvedStage = (Resolve-Path -LiteralPath $stageDir).Path
    if ((Split-Path -Parent $resolvedStage) -eq $outputDir -and (Split-Path -Leaf $resolvedStage) -like '.stage-*') {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
