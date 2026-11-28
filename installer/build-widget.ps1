[CmdletBinding()]
param([string]$OutputPath)

$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
if (!$OutputPath) { $OutputPath = Join-Path $project 'InklingWidget.exe' }
$OutputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw "The Windows .NET Framework C# compiler was not found at $compiler."
}

$widget = Join-Path $project 'widget'
$manifest = Join-Path $widget 'app.manifest'
$compilerArgs = @(
    '/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001'
    '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll', '/reference:System.Web.Extensions.dll'
    "/win32manifest:$manifest", "/out:$OutputPath", (Join-Path $widget 'Dashboard.cs')
)
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "C# compilation failed with exit code $LASTEXITCODE." }
