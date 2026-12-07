[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$outputDirectory = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows'
$assemblyPath = Join-Path $outputDirectory 'Architectus.RevitAddin.dll'
$contractsPath = Join-Path $outputDirectory 'Architectus.Contracts.dll'
foreach ($path in $assemblyPath, $contractsPath) {
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Arquivo ausente: $path. Compile o projeto em Release antes de instalar."
    }
}

foreach ($name in 'RevitAPI.dll', 'RevitAPIUI.dll') {
    if (Test-Path -LiteralPath (Join-Path $outputDirectory $name)) {
        throw "A DLL $name pertence ao Revit e deve ficar fora da pasta de compilacao do add-in."
    }
}

$manifest = [System.Xml.XmlDocument]::new()
$manifest.Load((Join-Path $PSScriptRoot 'Architectus.RevitAddin.addin.template'))
$manifest.SelectSingleNode('/RevitAddIns/AddIn/Assembly').InnerText = $assemblyPath

$appData = [Environment]::GetFolderPath([Environment+SpecialFolder]::ApplicationData)
$manifestDirectory = Join-Path $appData 'Autodesk\Revit\Addins\2027'
[void][System.IO.Directory]::CreateDirectory($manifestDirectory)
$manifestPath = Join-Path $manifestDirectory 'Architectus.RevitAddin.addin'
$temporaryPath = Join-Path $manifestDirectory ([System.IO.Path]::GetRandomFileName() + '.tmp')
try {
    $manifest.Save($temporaryPath)
    if ([System.IO.File]::Exists($manifestPath)) {
        [System.IO.File]::Replace($temporaryPath, $manifestPath, [NullString]::Value)
    } else {
        [System.IO.File]::Move($temporaryPath, $manifestPath)
    }
} finally {
    [System.IO.File]::Delete($temporaryPath)
}

Write-Output $manifestPath
