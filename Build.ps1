$ErrorActionPreference = 'Stop'

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The .NET Framework C# compiler was not found.'
}

$output = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$exe = Join-Path $output 'MchoseDockLight.exe'
$sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.cs' -File | ForEach-Object FullName)
& $compiler /nologo /unsafe /optimize+ /debug- /codepage:65001 /target:winexe `
    /reference:System.Drawing.dll /reference:System.Windows.Forms.dll /reference:System.ServiceProcess.dll `
    "/out:$exe" @sources
if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }

$package = @($exe)
foreach ($file in 'Setup.ps1', 'Install.cmd', 'Uninstall.cmd', 'README.md', 'LICENSE') {
    $target = Join-Path $output $file
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $target -Force
    $package += $target
}
Compress-Archive -LiteralPath $package -DestinationPath (Join-Path $output 'MCHOSE-Dock-Light-Windows.zip') -Force
