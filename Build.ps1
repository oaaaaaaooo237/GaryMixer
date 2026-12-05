$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework 64-bit compiler is unavailable.' }
$output = Join-Path $PSScriptRoot 'GpuPowerTray.exe'
$hostBinary = Join-Path $PSScriptRoot 'GaryMixerPowerHost.exe'
$sources = 'Program.cs', 'Gpu.cs', 'NvidiaPowerPolicy.cs', 'MainWindow.cs' | ForEach-Object { Join-Path $PSScriptRoot $_ }
$framework = Split-Path $compiler
$wpf = 'WindowsBase.dll', 'PresentationCore.dll', 'PresentationFramework.dll' | ForEach-Object { "/reference:$framework\WPF\$_" }
$common = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    "/win32manifest:$(Join-Path $PSScriptRoot 'app.manifest')")
& $compiler @common "/out:$hostBinary" (Join-Path $PSScriptRoot 'PowerHost.cs') (Join-Path $PSScriptRoot 'NvidiaPowerPolicy.cs')
if ($LASTEXITCODE -ne 0) { throw 'Background host build failed.' }
$options = $common + @(
    '/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Core.dll',
    '/reference:Microsoft.CSharp.dll', "/reference:$framework\System.Xaml.dll",
    "/win32icon:$(Join-Path $PSScriptRoot 'docs\gary-mixer.ico')",
    "/resource:$hostBinary,GaryMixerPowerHost.exe") + $wpf
& $compiler @options "/out:$output" "/resource:$(Join-Path $PSScriptRoot 'Mixer.xaml'),Mixer.xaml" $sources
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
$setup = Join-Path $PSScriptRoot 'GaryMixerSetup.exe'
& $compiler @options /main:Installer "/out:$setup" "/resource:$output,GaryMixer.exe" $sources (Join-Path $PSScriptRoot 'Installer.cs')
if ($LASTEXITCODE -ne 0) { throw 'Setup build failed.' }
Get-Item -LiteralPath $output, $setup | Select-Object FullName, Length
