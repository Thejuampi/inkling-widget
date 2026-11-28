[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version = '0.1.0',
    [string]$InnoCompiler,
    [string]$PythonArchive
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
    $pythonVersion = '3.14.10'
    $archiveName = "python-$pythonVersion-embed-amd64.zip"
    $expectedHash = '90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159'
    if (!$PythonArchive) {
        $PythonArchive = Join-Path $stageDir $archiveName
        $uri = "https://www.python.org/ftp/python/$pythonVersion/$archiveName"
        Invoke-WebRequest -UseBasicParsing -Uri $uri -OutFile $PythonArchive -TimeoutSec 120
    }
    if ((Get-FileHash -LiteralPath $PythonArchive -Algorithm SHA256).Hash -ne $expectedHash) {
        throw "The Python archive must match the official x64 embeddable package for $pythonVersion."
    }
    $pythonDir = Join-Path $stageDir 'python'
    Expand-Archive -LiteralPath $PythonArchive -DestinationPath $pythonDir
    # Make the backend package in the application directory importable.
    Add-Content -LiteralPath (Join-Path $pythonDir 'python314._pth') -Value ([Environment]::NewLine + '..') -Encoding ASCII

    $backend = Join-Path $project 'backend'
    $stagedBackend = (New-Item -ItemType Directory -Path (Join-Path $stageDir 'backend')).FullName
    foreach ($file in Get-ChildItem -LiteralPath $backend -Filter '*.py' -File) {
        Copy-Item -LiteralPath $file.FullName -Destination $stagedBackend
    }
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
