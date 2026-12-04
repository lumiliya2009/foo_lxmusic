param([ValidateSet('Win32', 'x64')][string]$Platform = 'Win32')
$ErrorActionPreference = 'Stop'
$project = Split-Path -Parent $PSScriptRoot
$testBuild = Join-Path $project "build\input-regression-$Platform"
New-Item -ItemType Directory -Path $testBuild -Force | Out-Null
$inputSource = [IO.File]::ReadAllText((Join-Path $project 'input_lxmusic.cpp'))
if (-not $inputSource.StartsWith('#include "stdafx.h"')) { throw 'Unexpected input source preamble' }
# Substitute only the host boundary; execute the unmodified production class.
$inputSource = $inputSource.Substring($inputSource.IndexOf("`n") + 1)
$streamSource = [IO.File]::ReadAllText((Join-Path $project 'media_stream.cpp'))
if (-not $streamSource.StartsWith('#include "stdafx.h"')) { throw 'Unexpected stream source preamble' }
$streamSource = $streamSource.Substring($streamSource.IndexOf("`n") + 1)
$commands = [IO.File]::ReadAllText((Join-Path $project 'commands.cpp'))
$callbackStart = $commands.IndexOf('class playback_download_callback :')
if ($callbackStart -lt 0) { throw 'Playback download callback not found' }
$callbackEnd = $commands.IndexOf('static play_callback_static_factory_t<playback_download_callback>', $callbackStart)
if ($callbackEnd -lt 0) { throw 'Playback download callback factory not found' }
$callback = "namespace lxmusic {`n" + $commands.Substring($callbackStart, $callbackEnd - $callbackStart) + "}`n"
$harness = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'InputHostDouble.h'))
$checks = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'InputRegression.cpp'))
[IO.File]::WriteAllText((Join-Path $testBuild 'regression.cpp'), $harness + "`n" + $streamSource + "`n" + $inputSource + "`n" + $callback + $checks)
$testProject = @'
<Project DefaultTargets="Build" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
  <ItemGroup Label="ProjectConfigurations"><ProjectConfiguration Include="Release|Win32"><Configuration>Release</Configuration><Platform>Win32</Platform></ProjectConfiguration><ProjectConfiguration Include="Release|x64"><Configuration>Release</Configuration><Platform>x64</Platform></ProjectConfiguration></ItemGroup>
  <PropertyGroup Label="Globals"><WindowsTargetPlatformVersion>10.0</WindowsTargetPlatformVersion></PropertyGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.Default.props" />
  <PropertyGroup Label="Configuration"><ConfigurationType>Application</ConfigurationType><PlatformToolset>v145</PlatformToolset></PropertyGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.props" />
  <PropertyGroup><OutDir>$(ProjectDir)</OutDir><IntDir>$(ProjectDir)obj\</IntDir><TargetName>regression</TargetName></PropertyGroup>
  <ItemDefinitionGroup><ClCompile><LanguageStandard>stdcpp17</LanguageStandard><AdditionalOptions>/utf-8 %(AdditionalOptions)</AdditionalOptions><ExceptionHandling>Sync</ExceptionHandling><RuntimeTypeInfo>false</RuntimeTypeInfo></ClCompile><Link><SubSystem>Console</SubSystem></Link></ItemDefinitionGroup>
  <ItemGroup><ClCompile Include="regression.cpp" /></ItemGroup>
  <Import Project="$(VCTargetsPath)\Microsoft.Cpp.targets" />
</Project>
'@
[IO.File]::WriteAllText((Join-Path $testBuild 'regression.vcxproj'), $testProject)
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsRoot = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
& (Join-Path $vsRoot 'MSBuild\Current\Bin\MSBuild.exe') (Join-Path $testBuild 'regression.vcxproj') /p:Configuration=Release "/p:Platform=$Platform" /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw 'Regression harness build failed' }
& (Join-Path $testBuild 'regression.exe')
if ($LASTEXITCODE -ne 0) { throw 'Playback regression failed' }
