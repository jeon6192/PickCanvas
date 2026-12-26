[CmdletBinding()]
param([switch]$UseExistingBuild,[string]$BuildManifest)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'build.ps1') -FunctionsOnly
if(-not $UseExistingBuild -and -not $BuildManifest){& (Join-Path $buildRoot 'build.ps1') -Runtime win-x64}
if(-not $BuildManifest){$BuildManifest=Join-Path $repoRoot ('dist\win-x64\'+(Get-CrossVersion)+'\build-manifest.json')}
$build=Assert-CrossBuild $BuildManifest
if($build.runtime -cne 'win-x64' -or -not $build.selfContained){throw 'Windows 공유 ZIP은 win-x64 self-contained publish로 만드십시오.'}
$payloadRoot=Split-Path -Parent (Resolve-Path -LiteralPath $BuildManifest).Path
$distRoot=Join-Path $repoRoot 'dist';$name='PickCanvas-'+$build.version+'-Windows-x64-build'+$build.build+'.zip'
$destination=Join-Path $distRoot $name
foreach($path in @($destination,($destination+'.json'),($destination+'.sha256'))){if(Test-Path -LiteralPath $path){throw '동일 버전 ZIP/기록이 있습니다. 덮어쓰지 않습니다.'}}
$stage=Join-Path $repoRoot ('.tools\cross-package-'+[Guid]::NewGuid().ToString('N'));$bundle=Join-Path $stage 'PickCanvas'
[void][IO.Directory]::CreateDirectory($bundle)
$expected=@($build.files.path)+@('build-manifest.json')
foreach($relative in $expected){$target=Join-Path $bundle $relative;[void][IO.Directory]::CreateDirectory((Split-Path -Parent $target));Copy-Item -LiteralPath (Join-Path $payloadRoot $relative) -Destination $target}
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.IO.Compression
$temporary=Join-Path $stage $name
$zipStream=[IO.File]::Open($temporary,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
$zip=[IO.Compression.ZipArchive]::new($zipStream,[IO.Compression.ZipArchiveMode]::Create,$false)
try{
    foreach($relative in $expected){$entry=$zip.CreateEntry(('PickCanvas/'+$relative.Replace('\','/')),[IO.Compression.CompressionLevel]::Optimal);$inputFile=[IO.File]::OpenRead((Join-Path $bundle $relative));$outputFile=$entry.Open();try{$inputFile.CopyTo($outputFile)}finally{$inputFile.Dispose();$outputFile.Dispose()}}
}finally{$zip.Dispose();$zipStream.Dispose()}
$archive=[IO.Compression.ZipFile]::OpenRead($temporary)
try {
    $entries=@($archive.Entries | Where-Object {-not $_.FullName.EndsWith('/')})
    if(@(Compare-Object -ReferenceObject @($expected|ForEach-Object {'PickCanvas/'+$_}) -DifferenceObject @($entries.FullName)).Count){throw 'ZIP 허용 목록과 실제 항목이 다릅니다.'}
    foreach($entry in $entries){$sha=[Security.Cryptography.SHA256]::Create();$stream=$entry.Open();try{$hash=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','').ToLowerInvariant()}finally{$sha.Dispose();$stream.Dispose()};if($hash -cne (Get-FileHash -LiteralPath (Join-Path $bundle $entry.FullName.Substring(11))).Hash.ToLowerInvariant()){throw ('ZIP 내부 해시 불일치: '+$entry.FullName)}}
} finally {$archive.Dispose()}
$null=Assert-CrossBuild $BuildManifest
$manifest=[ordered]@{schema=2;app='PickCanvas';version=$build.version;build=$build.build;runtime=$build.runtime;selfContained=$true;path=$name;sha256=(Get-FileHash -LiteralPath $temporary).Hash.ToLowerInvariant();bytes=(Get-Item -LiteralPath $temporary).Length;binarySHA256=$build.binarySHA256;assemblySHA256=$build.assemblySHA256;buildManifestSHA256=(Get-FileHash -LiteralPath $BuildManifest).Hash.ToLowerInvariant();files=$build.files;zipEntriesVerified=$true;signing='unsigned';userDataIncluded=$false;verification='contents/hashes verified; installation and OS execution are separate';createdUtc=[DateTime]::UtcNow.ToString('o')}
[IO.File]::Copy($temporary,$destination,$false)
[IO.File]::WriteAllText(($destination+'.json'),($manifest|ConvertTo-Json -Depth 9),$utf8)
[IO.File]::WriteAllText(($destination+'.sha256'),($manifest.sha256+'  '+$name+[Environment]::NewLine),[Text.Encoding]::ASCII)
Write-Output ('공유 ZIP: '+$destination);Write-Output ('SHA256: '+$manifest.sha256)
