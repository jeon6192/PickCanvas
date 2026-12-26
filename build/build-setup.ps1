[CmdletBinding()]
param([string]$BuildManifest)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'build.ps1') -FunctionsOnly
if(-not $BuildManifest){$BuildManifest=Join-Path $repoRoot ('dist\win-x64\'+(Get-CrossVersion)+'\build-manifest.json')}
$build=Assert-CrossBuild $BuildManifest
if($build.runtime -cne 'win-x64' -or -not $build.selfContained){throw '설치 EXE는 Windows x64 self-contained 빌드가 필요합니다.'}
$distRoot=Join-Path $repoRoot 'dist';$windowsRoot=Join-Path $buildRoot 'windows'
$name='PickCanvas-'+$build.version+'-Windows-x64-build'+$build.build+'-Setup'
$msiPath=Join-Path $distRoot ($name+'.msi');$output=Join-Path $distRoot ($name+'.exe')
foreach($path in @($output,($output+'.json'),($output+'.sha256'))){if(Test-Path -LiteralPath $path){throw '동일 버전 설치 EXE/기록이 있습니다. 덮어쓰지 않습니다.'}}
$msi=Get-Content -LiteralPath ($msiPath+'.json') -Raw -Encoding UTF8|ConvertFrom-Json
$msiHash=(Get-FileHash -LiteralPath $msiPath).Hash.ToLowerInvariant()
if($msiHash -cne $msi.sha256 -or $msi.binarySHA256 -cne $build.binarySHA256 -or $msi.assemblySHA256 -cne $build.assemblySHA256 -or $msi.upgradeCode -cne '{0F276CD4-C665-4E66-9B3C-D4F4977818B0}'){throw 'MSI payload 버전·해시·UpgradeCode가 다릅니다.'}
$stage=Join-Path $repoRoot ('.tools\cross-setup-'+[Guid]::NewGuid().ToString('N'));[void][IO.Directory]::CreateDirectory($stage)
$framework=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$inputPaths=@('build/windows/Setup.cs','build/windows/UiText.cs','build/windows/app.manifest','assets/icons/AppIcon.ico','assets/icons/AppIcon.png','assets/fonts/IBMPlexSansKR-Regular.ttf','assets/fonts/IBMPlexSansKR-SemiBold.ttf','assets/fonts/IBMPlexSansKR-Bold.ttf','build/build-setup.ps1')
$inputs=@($inputPaths|ForEach-Object{[ordered]@{path=$_;sha256=(Get-FileHash -LiteralPath (Join-Path $repoRoot $_)).Hash.ToLowerInvariant()}})
$resources=Join-Path $stage 'PickCanvasSetup.g.resources';$writer=New-Object Resources.ResourceWriter($resources)
try{foreach($font in @('IBMPlexSansKR-Regular.ttf','IBMPlexSansKR-SemiBold.ttf','IBMPlexSansKR-Bold.ttf')){$writer.AddResource(('fonts/'+$font.ToLowerInvariant()),[IO.File]::OpenRead((Join-Path $repoRoot ('assets\fonts\'+$font))),$true)};$writer.AddResource('resources/appicon.png',[IO.File]::OpenRead((Join-Path $repoRoot 'assets\icons\AppIcon.png')),$true);$writer.Generate()}finally{$writer.Dispose()}
$source=Get-Content -LiteralPath (Join-Path $windowsRoot 'Setup.cs') -Raw -Encoding UTF8
$source=$source.Replace('1.0.3.4',$build.fileVersion)
$derived=Join-Path $stage 'Setup.cs';[IO.File]::WriteAllText($derived,$source,[Text.UTF8Encoding]::new($true))
$nativeManifest=Join-Path $stage 'setup.manifest';[IO.File]::WriteAllText($nativeManifest,((Get-Content -LiteralPath (Join-Path $windowsRoot 'app.manifest') -Raw).Replace('1.0.3.4',$build.fileVersion)),[Text.UTF8Encoding]::new($true))
$generated=Join-Path $stage 'PayloadInfo.cs';[IO.File]::WriteAllText($generated,('namespace PickCanvasSetup { internal static class PayloadInfo { public const string Version="'+$build.version+'"; public const string SHA256="'+$msiHash+'"; public const string AppSHA256="'+$build.binarySHA256+'"; public const string AssemblySHA256="'+$build.assemblySHA256+'"; } }'),[Text.UTF8Encoding]::new($true))
$exe=Join-Path $stage 'PickCanvasSetup.exe'
$arguments=@('/nologo','/nostdlib+','/target:winexe','/platform:x64','/langversion:5','/optimize+','/debug-','/codepage:65001',('/out:"'+$exe+'"'),('/win32manifest:"'+$nativeManifest+'"'),('/win32icon:"'+(Join-Path $repoRoot 'assets\icons\AppIcon.ico')+'"'),('/resource:"'+$resources+'",PickCanvasSetup.g.resources'),('/resource:"'+$msiPath+'",PickCanvas.Setup.Payload.msi'))
foreach($reference in @('mscorlib.dll','System.dll','System.Core.dll','System.Xaml.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll')){$arguments+='/reference:"'+(Join-Path $framework $reference)+'"'}
$arguments+='"'+$derived+'"';$arguments+='"'+(Join-Path $windowsRoot 'UiText.cs')+'"';$arguments+='"'+$generated+'"'
$response=Join-Path $stage 'compiler.rsp';[IO.File]::WriteAllLines($response,$arguments,[Text.UTF8Encoding]::new($true))
& (Join-Path $framework 'csc.exe') /noconfig ('@'+$response)
if($LASTEXITCODE -ne 0){throw '설치 UI 컴파일 실패'}
foreach($entry in $inputs){if((Get-FileHash -LiteralPath (Join-Path $repoRoot $entry.path)).Hash.ToLowerInvariant() -cne $entry.sha256){throw '설치 UI 빌드 중 입력이 바뀌었습니다.'}}
$null=Assert-CrossBuild $BuildManifest
if((Get-FileHash -LiteralPath $msiPath).Hash.ToLowerInvariant() -cne $msiHash){throw '설치 UI 빌드 중 MSI가 바뀌었습니다.'}
[IO.File]::Copy($exe,$output,$false)
$manifest=[ordered]@{schema=2;app='PickCanvas';version=$build.version;fileVersion=$build.fileVersion;build=$build.build;path=[IO.Path]::GetFileName($output);sha256=(Get-FileHash -LiteralPath $output).Hash.ToLowerInvariant();bytes=(Get-Item -LiteralPath $output).Length;payloadMSISHA256=$msiHash;appBinarySHA256=$build.binarySHA256;assemblySHA256=$build.assemblySHA256;productCode=$msi.productCode;upgradeCode=$msi.upgradeCode;inputs=$inputs;derivedSetupSHA256=(Get-FileHash -LiteralPath $derived).Hash.ToLowerInvariant();theme='charcoal; rose/teal partial gradients; bundled IBM Plex Sans KR';scope='native MSI; Program Files x64; explicit Windows UAC';bootstrapRuntime='Windows built-in .NET Framework 4.8';appRuntime='bundled .NET 10; no SDK needed';signing='unsigned';guiExecution='not-run-by-builder';installation='not-run-by-builder';userDataIncluded=$false}
[IO.File]::WriteAllText(($output+'.json'),($manifest|ConvertTo-Json -Depth 8),$utf8)
[IO.File]::WriteAllText(($output+'.sha256'),($manifest.sha256+'  '+$manifest.path+[Environment]::NewLine),[Text.Encoding]::ASCII)
Write-Output ('공유용 설치 파일: '+$output);Write-Output ('SHA256: '+$manifest.sha256)
