[CmdletBinding()]
param([ValidateSet('win-x64','osx-arm64','osx-x64')][string]$Runtime='win-x64',[switch]$FrameworkDependent,[switch]$FunctionsOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
if(-not [string]::IsNullOrEmpty($env:PICKCANVAS_VALIDATION_FILTER)){throw '선택 검사 설정을 해제한 뒤 전체 검증 빌드를 실행하십시오.'}
$buildRoot=$PSScriptRoot
$repoRoot=Split-Path -Parent $buildRoot
$crossRoot=Join-Path $repoRoot 'src\PickCanvas'
$utf8=[Text.UTF8Encoding]::new($false)
function Get-CrossVersion {
    [xml]$project=Get-Content -LiteralPath (Join-Path $crossRoot 'PickCanvas.csproj') -Raw
    $node=$project.SelectSingleNode('/Project/PropertyGroup/Version')
    if($null -eq $node){throw '프로젝트의 Version 속성이 없습니다.'}
    [string]$value=$node.InnerText
    if($value -notmatch '^\d+\.\d+\.\d+(?:-[A-Za-z0-9.]+)?$'){throw '프로젝트의 앱 버전을 확인하십시오.'}
    return $value
}
function Get-CrossInputs {
    $policy=Get-Content -LiteralPath (Join-Path $buildRoot 'input-policy.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $files=@()
    foreach($rule in $policy.roots){
        $base=Join-Path $repoRoot $rule.path
        if(-not (Test-Path -LiteralPath $base -PathType Container)){throw ('입력 폴더가 없습니다: '+$rule.path)}
        if(((Get-Item -LiteralPath $base).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw '입력 루트 링크는 허용하지 않습니다.'}
        $queue=New-Object 'System.Collections.Generic.Queue[string]';$queue.Enqueue($base)
        while($queue.Count){
            $directory=$queue.Dequeue()
            foreach($item in @(Get-ChildItem -LiteralPath $directory -Force)){
                if(($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw ('입력에 링크가 있습니다: '+$item.FullName)}
                if($item.PSIsContainer){if($item.Name -cnotin @($rule.excludeDirectories)){$queue.Enqueue($item.FullName)};continue}
                $relative=$item.FullName.Substring($base.Length+1).Replace('\','/')
                $inPreservedDirectory=@($rule.includeDirectories | Where-Object {$relative.StartsWith($_+'/',[StringComparison]::Ordinal)}).Count -gt 0
                if($inPreservedDirectory -or $item.Extension.ToLowerInvariant() -cin @($rule.extensions)){$files+=$item}
            }
        }
    }
    foreach($relative in $policy.files){$files+=Get-Item -LiteralPath (Join-Path $repoRoot $relative)}
    @($files | Sort-Object FullName -Unique | ForEach-Object{
        if(($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0){throw '입력 파일 링크는 허용하지 않습니다.'}
        [ordered]@{path=$_.FullName.Substring($repoRoot.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant();bytes=$_.Length}
    })
}
function Get-CrossFiles([string]$Directory) {
    $resolved=(Resolve-Path -LiteralPath $Directory).Path.TrimEnd('\','/')
    $all=@(Get-ChildItem -LiteralPath $resolved -Recurse -Force)
    if(@($all | Where-Object {($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0}).Count){throw '배포 트리에 재분석 지점이 있습니다.'}
    @($all | Where-Object {-not $_.PSIsContainer} | Sort-Object FullName | ForEach-Object{[ordered]@{path=$_.FullName.Substring($resolved.Length+1).Replace('\','/');sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant();bytes=$_.Length}})
}
function Assert-CrossLicenses {
    $directory=Join-Path $crossRoot 'Licenses'
    $index=Get-Content -LiteralPath (Join-Path $directory 'sources.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $lock=Get-Content -LiteralPath (Join-Path $crossRoot 'packages.lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach($framework in $lock.dependencies.PSObject.Properties){foreach($package in $framework.Value.PSObject.Properties){$name=$package.Name+'/'+$package.Value.resolved;if($name -notin @($index.packages.package)){throw ('전이 의존 라이선스 고지가 없습니다: '+$name)}}}
    foreach($record in @($index.sources)+@($index.packages|ForEach-Object {$_.files})) {if((Get-FileHash -LiteralPath (Join-Path $directory $record.path)).Hash.ToLowerInvariant() -cne $record.sha256){throw ('라이선스 원문 해시가 다릅니다: '+$record.path)}}
    foreach($required in @('IBM-Plex-Sans-KR-OFL.txt','Inter-OFL.txt','dotnet-MIT.txt','dotnet-THIRD-PARTY-NOTICES.txt')){if(-not (Test-Path -LiteralPath (Join-Path $directory $required))){throw ('런타임/폰트 라이선스 누락: '+$required)}}
}
function Assert-CrossBuild([string]$ManifestPath) {
    $record=Get-Content -LiteralPath $ManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $payloadRoot=Split-Path -Parent (Resolve-Path -LiteralPath $ManifestPath).Path
    if($record.app -cne 'PickCanvas' -or $record.version -cne (Get-CrossVersion) -or $record.framework -cne 'net10.0' -or $record.avalonia -cne '12.1.4'){throw '빌드 버전/대상과 현재 프로젝트가 다릅니다.'}
    if((ConvertTo-Json -InputObject @(Get-CrossInputs) -Depth 5 -Compress) -cne (ConvertTo-Json -InputObject @($record.inputs) -Depth 5 -Compress)){throw '빌드 입력 목록 또는 해시가 바뀌었습니다. 소스를 동결하고 다시 빌드하십시오.'}
    $actual=@(Get-CrossFiles $payloadRoot | Where-Object {$_.path -cne 'build-manifest.json'})
    if((ConvertTo-Json -InputObject $actual -Depth 5 -Compress) -cne (ConvertTo-Json -InputObject @($record.files) -Depth 5 -Compress)){throw 'publish 파일 허용 목록/크기/해시가 빌드 manifest와 다릅니다.'}
    foreach($file in $record.files){if($file.path -match '(^|/)(\.\.|\.git|profile|diagnostics|validation)(/|$)' -or [IO.Path]::IsPathRooted($file.path)){throw '허용하지 않은 배포 경로입니다.'}}
    return $record
}
if($FunctionsOnly){return}
$localSdk=Join-Path $repoRoot '.tools\dotnet\dotnet.exe'
if(-not (Test-Path -LiteralPath $localSdk)){throw '작업용 .tools/dotnet/dotnet.exe SDK가 없습니다. 전역 SDK를 임의 사용하지 않습니다.'}
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:DOTNET_ROOT=Split-Path -Parent $localSdk;$env:NUGET_PACKAGES=Join-Path $repoRoot '.tools\nuget'
$env:DOTNET_CLI_HOME=Join-Path $repoRoot '.tools\dotnet-home'
$env:NUGET_HTTP_CACHE_PATH=Join-Path $repoRoot '.tools\nuget-http-cache'
$env:NUGET_PLUGINS_CACHE_PATH=Join-Path $repoRoot '.tools\nuget-plugins-cache'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:DOTNET_NOLOGO='1'
$sdk=(& $localSdk --version).Trim();if($sdk -cne '10.0.402'){throw ('검증한 SDK 10.0.402와 다릅니다: '+$sdk)}
$version=Get-CrossVersion
$output=Join-Path $repoRoot ('dist\'+$Runtime+'\'+$version)
if(Test-Path -LiteralPath $output){throw '동일 버전 산출 경로가 있습니다. 완료/실패 산출물을 덮어쓰지 않습니다.'}
foreach($required in @('Licenses\sources.json','packages.lock.json')){if(-not (Test-Path -LiteralPath (Join-Path $crossRoot $required))){throw ('배포 입력이 없습니다: '+$required)}}
if(@(Get-ChildItem -LiteralPath $crossRoot -Recurse -File -Filter 'PlatformIntegration.cs' | Where-Object {$_.FullName -notmatch '[\\/](bin|obj|dist)[\\/]'}).Count -ne 1){throw '플랫폼 연결 소스가 아직 준비되지 않았습니다. 중간 앱을 최종 publish로 만들지 않습니다.'}
Assert-CrossLicenses
$before=@(Get-CrossInputs);$beforeJson=ConvertTo-Json -InputObject $before -Depth 5 -Compress
$stage=Join-Path $repoRoot ('.tools\cross-build-'+[Guid]::NewGuid().ToString('N'))
$payload=Join-Path $stage 'payload';[void][IO.Directory]::CreateDirectory($payload)
$contained=if($FrameworkDependent){'false'}else{'true'}
# --runtime을 restore에 넘기면 3RID lock이 단일 RID로 바뀐다. 전체 그래프를 먼저 잠근다.
& $localSdk restore (Join-Path $crossRoot 'PickCanvas.csproj') --locked-mode --configfile (Join-Path $crossRoot 'NuGet.Config') --verbosity minimal -p:Configuration=Release -p:SelfContained=$contained -p:RuntimeFrameworkVersion=10.0.13
if($LASTEXITCODE -ne 0){throw '3RID 전체 그래프 locked restore 실패'}
& $localSdk publish (Join-Path $crossRoot 'PickCanvas.csproj') --configuration Release --runtime $Runtime --self-contained $contained --no-restore --output $payload --verbosity minimal -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -p:DebugSymbols=false -p:RuntimeFrameworkVersion=10.0.13
if($LASTEXITCODE -ne 0){throw ('공통 앱 publish 실패. 실패 staging: '+$stage)}
$excludedSymbols=@()
$payloadPrefix=[IO.Path]::GetFullPath($payload).TrimEnd('\')+'\'
foreach($symbol in @(Get-ChildItem -LiteralPath $payload -Recurse -File -Filter '*.pdb')){
    if(-not $symbol.FullName.StartsWith($payloadPrefix,[StringComparison]::OrdinalIgnoreCase)){throw '심볼 제외 대상이 staging 밖입니다.'}
    $excludedSymbols+=[ordered]@{path=$symbol.FullName.Substring($payloadPrefix.Length).Replace('\','/');bytes=$symbol.Length;sha256=(Get-FileHash -LiteralPath $symbol.FullName).Hash.ToLowerInvariant()}
    Remove-Item -LiteralPath $symbol.FullName
}
$licenseRoot=Join-Path $crossRoot 'Licenses'
foreach($license in @(Get-CrossFiles $licenseRoot)){$target=Join-Path $payload ('Licenses/'+$license.path);[void][IO.Directory]::CreateDirectory((Split-Path -Parent $target));[IO.File]::Copy((Join-Path $licenseRoot $license.path),$target,$true)}
[void][IO.Directory]::CreateDirectory((Join-Path $payload 'docs'))
foreach($name in @('guide.md','release-notes.md')){Copy-Item -LiteralPath (Join-Path $repoRoot ('docs\'+$name)) -Destination (Join-Path $payload ('docs\'+$name))}
Copy-Item -LiteralPath (Join-Path $repoRoot 'assets\icons\AppIcon.ico') -Destination (Join-Path $payload 'AppIcon.ico')
if($beforeJson -cne (ConvertTo-Json -InputObject @(Get-CrossInputs) -Depth 5 -Compress)){throw ('빌드 중 입력이 바뀌었습니다. 배포하지 않은 staging: '+$stage)}
$assembly=[Reflection.AssemblyName]::GetAssemblyName((Join-Path $payload 'PickCanvas.dll')).Version.ToString()
$fileVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $payload 'PickCanvas.dll')).FileVersion
$entry=if($Runtime -eq 'win-x64'){'PickCanvas.exe'}else{'PickCanvas'}
if(-not (Test-Path -LiteralPath (Join-Path $payload $entry))){throw '실행 apphost가 없습니다.'}
if(-not $FrameworkDependent){$core=if($Runtime -eq 'win-x64'){'coreclr.dll'}else{'libcoreclr.dylib'};if(-not (Test-Path -LiteralPath (Join-Path $payload $core))){throw 'self-contained 런타임이 없습니다.'}}
$files=@(Get-CrossFiles $payload)
$manifest=[ordered]@{schema=2;app='PickCanvas';version=$version;assemblyVersion=$assembly;fileVersion=$fileVersion;installerVersion=($assembly.Split('.')[0..2] -join '.');build=1;runtime=$Runtime;framework='net10.0';avalonia='12.1.4';selfContained=(-not $FrameworkDependent);sdk=$sdk;inputs=$before;files=$files;excludedDebugSymbols=$excludedSymbols;entryPoint=$entry;binarySHA256=(Get-FileHash -LiteralPath (Join-Path $payload $entry)).Hash.ToLowerInvariant();assemblySHA256=(Get-FileHash -LiteralPath (Join-Path $payload 'PickCanvas.dll')).Hash.ToLowerInvariant();totalBytes=($files|ForEach-Object {[long]$_.bytes}|Measure-Object -Sum).Sum;builtUtc=[DateTime]::UtcNow.ToString('o');verification=[ordered]@{compilation='pass';platformIntegrationIncluded=$true;osExecution='not-run-by-build';physicalIME='not-run-by-build';capture='not-run-by-build';performance='not-run-by-build';macNativeHelper='not-built-by-windows-publish'};signing='unsigned';userDataIncluded=$false}
[IO.File]::WriteAllText((Join-Path $payload 'build-manifest.json'),($manifest|ConvertTo-Json -Depth 9),$utf8)
[void][IO.Directory]::CreateDirectory((Split-Path -Parent $output));[IO.Directory]::Move($payload,$output)
$null=Assert-CrossBuild (Join-Path $output 'build-manifest.json')
Write-Output ('공통 앱 빌드: '+$output)
Write-Output ('실제 어셈블리/파일 버전: '+$assembly+' / '+$fileVersion)
Write-Output ('배포 파일 합계: '+$manifest.totalBytes+' bytes')
