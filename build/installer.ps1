[CmdletBinding()]
param([string]$BuildManifest)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'build.ps1') -FunctionsOnly
if(-not $BuildManifest){$BuildManifest=Join-Path $repoRoot ('dist\win-x64\'+(Get-CrossVersion)+'\build-manifest.json')}
$build=Assert-CrossBuild $BuildManifest
if($build.runtime -cne 'win-x64' -or -not $build.selfContained){throw '설치는 Windows x64 self-contained 빌드만 허용합니다.'}
$payloadRoot=Split-Path -Parent (Resolve-Path -LiteralPath $BuildManifest).Path
$distRoot=Join-Path $repoRoot 'dist';$windowsRoot=Join-Path $buildRoot 'windows'
$productCode='{'+[Guid]::NewGuid().ToString().ToUpperInvariant()+'}'
$upgradeCode='{0F276CD4-C665-4E66-9B3C-D4F4977818B0}'
$packageName='PickCanvas-'+$build.version+'-Windows-x64-build'+$build.build+'-Setup.msi'
$destination=Join-Path $distRoot $packageName
foreach($path in @($destination,($destination+'.json'),($destination+'.sha256'))){if(Test-Path -LiteralPath $path){throw '동일 버전 MSI/기록이 있습니다. 덮어쓰지 않습니다.'}}
$stage=Join-Path $repoRoot ('.tools\cross-installer-'+[Guid]::NewGuid().ToString('N'));[void][IO.Directory]::CreateDirectory($stage)
$msiPath=Join-Path $stage $packageName
$files=@();$directories=[ordered]@{}
function ComponentGuid([string]$relative){$sha=[Security.Cryptography.SHA256]::Create();try{$bytes=$sha.ComputeHash([Text.Encoding]::UTF8.GetBytes('PickCanvas.CrossPlatform/'+$relative.ToLowerInvariant()));$raw=($bytes[0..15]|ForEach-Object {$_.ToString('x2')}) -join '';return '{'+([Guid]::ParseExact($raw,'N')).ToString().ToUpperInvariant()+'}'}finally{$sha.Dispose()}}
function DirectoryId([string]$relative){if(-not $relative){return 'INSTALLDIR'};if(-not $directories.Contains($relative)){$parent=Split-Path -Parent $relative;$parentId=DirectoryId $parent;$directories[$relative]=[ordered]@{id=('D'+$directories.Count);parent=$parentId;name=[IO.Path]::GetFileName($relative)}};return $directories[$relative].id}
function Assert-MsiVersion([string]$versionString){
    if([string]::IsNullOrEmpty($versionString)){return}
    if($versionString -notmatch '^[0-9]+(\.[0-9]+){0,3}$'){throw ('MSI Version 형식 오류: '+$versionString)}
    foreach($part in $versionString.Split('.')){[long]$number=0;if(-not [long]::TryParse($part,[ref]$number) -or $number -gt 65535){throw ('MSI Version 16-bit 범위 초과: '+$versionString)}}
}
function Get-MsiFileVersion([string]$filePath){
    $info=[Diagnostics.FileVersionInfo]::GetVersionInfo($filePath)
    $parts=@($info.FileMajorPart,$info.FileMinorPart,$info.FileBuildPart,$info.FilePrivatePart)
    if([string]::IsNullOrEmpty($info.FileVersion) -and @($parts|Where-Object {$_ -ne 0}).Count -eq 0){return $null}
    foreach($part in $parts){if($part -lt 0 -or $part -gt 65535){throw ('PE 고정 버전 범위 오류: '+$filePath)}}
    $value=$parts -join '.';Assert-MsiVersion $value;return $value
}
$cabLines=@('.OPTION EXPLICIT','.Set CabinetNameTemplate=payload.cab',('.Set DiskDirectoryTemplate="'+$stage+'"'),'.Set Cabinet=on','.Set Compress=on','.Set CompressionType=MSZIP','.Set MaxDiskSize=0')
$payloadFiles=@($build.files)+@([pscustomobject]@{path='build-manifest.json';sha256=(Get-FileHash -LiteralPath $BuildManifest).Hash.ToLowerInvariant();bytes=(Get-Item -LiteralPath $BuildManifest).Length})
foreach($entry in $payloadFiles){$source=Join-Path $payloadRoot $entry.path;$index=$files.Count;$id='F'+$index;$directory=DirectoryId (Split-Path -Parent $entry.path);$fileVersion=Get-MsiFileVersion $source;$files+=[ordered]@{id=$id;component=('C'+$index);componentGuid=(ComponentGuid $entry.path);directory=$directory;relative=$entry.path;name=[IO.Path]::GetFileName($entry.path);sha256=$entry.sha256;bytes=$entry.bytes;fileVersion=$fileVersion;displayFileVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo($source).FileVersion};$cabLines+='"'+$source+'" '+$id}
$ddf=Join-Path $stage 'payload.ddf';[IO.File]::WriteAllLines($ddf,$cabLines,[Text.Encoding]::Default)
Push-Location $stage
try{& "$env:WINDIR\System32\makecab.exe" /F $ddf | Out-Null;if($LASTEXITCODE -ne 0){throw '설치 CAB 생성 실패'}}finally{Pop-Location}
$expanded=Join-Path $stage 'cab-verify';[void][IO.Directory]::CreateDirectory($expanded)
& "$env:WINDIR\System32\expand.exe" '-F:*' (Join-Path $stage 'payload.cab') $expanded | Out-Null
if($LASTEXITCODE -ne 0 -or @(Get-ChildItem -LiteralPath $expanded -File).Count -ne $files.Count){throw 'CAB 허용 목록 검증 실패'}
foreach($file in $files){if((Get-FileHash -LiteralPath (Join-Path $expanded $file.id)).Hash.ToLowerInvariant() -cne $file.sha256){throw ('CAB 내부 해시 불일치: '+$file.relative)}}
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase($msiPath, 3)
$quote = [char]96
function Invoke-Sql([string]$sql) { try { $view = $database.OpenView($sql); try { $view.Execute() } finally { $view.Close(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view) } } catch { throw ('MSI SQL 실패: '+$sql+' / '+$_.Exception.Message) } }
function Add-Row([string]$table, [object[]]$values) {
    $sql = "SELECT * FROM $quote$table$quote"
    try { $view = $database.OpenView($sql) } catch { throw ('MSI INSERT 실패: '+$sql+' / '+$_.Exception.Message) }
    $record = $installer.CreateRecord($values.Count)
    try {
        for ($index = 0; $index -lt $values.Count; $index++) {
            if ($null -eq $values[$index]) { continue }
            $property = if ($values[$index] -is [int]) { 'IntegerData' } else { 'StringData' }
            [void]$record.GetType().InvokeMember($property, [Reflection.BindingFlags]::SetProperty, $null, $record, @(($index + 1), $values[$index]))
        }
        $view.Execute(); $view.Modify(1,$record)
    } finally { $view.Close(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record) }
}
try {
    $codepageFile = Join-Path $stage '_ForceCodepage.idt'
    [IO.File]::WriteAllText($codepageFile, "`r`n`r`n949`t_ForceCodepage`r`n", [Text.Encoding]::ASCII)
    $database.Import($stage, '_ForceCodepage.idt')
    $schemas = @(
        'CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` CHAR(0) LOCALIZABLE PRIMARY KEY `Property`)',
        'CREATE TABLE `Directory` (`Directory` CHAR(72) NOT NULL, `Directory_Parent` CHAR(72), `DefaultDir` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Directory`)',
        'CREATE TABLE `Component` (`Component` CHAR(72) NOT NULL, `ComponentId` CHAR(38), `Directory_` CHAR(72) NOT NULL, `Attributes` SHORT NOT NULL, `Condition` CHAR(255), `KeyPath` CHAR(72) PRIMARY KEY `Component`)',
        'CREATE TABLE `Feature` (`Feature` CHAR(38) NOT NULL, `Feature_Parent` CHAR(38), `Title` CHAR(64) LOCALIZABLE, `Description` CHAR(255) LOCALIZABLE, `Display` SHORT, `Level` SHORT NOT NULL, `Directory_` CHAR(72), `Attributes` SHORT NOT NULL PRIMARY KEY `Feature`)',
        'CREATE TABLE `FeatureComponents` (`Feature_` CHAR(38) NOT NULL, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Feature_`, `Component_`)',
        'CREATE TABLE `File` (`File` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) NOT NULL LOCALIZABLE, `FileSize` LONG NOT NULL, `Version` CHAR(72), `Language` CHAR(20), `Attributes` SHORT, `Sequence` SHORT NOT NULL PRIMARY KEY `File`)',
        'CREATE TABLE `Media` (`DiskId` SHORT NOT NULL, `LastSequence` LONG NOT NULL, `DiskPrompt` CHAR(64) LOCALIZABLE, `Cabinet` CHAR(255), `VolumeLabel` CHAR(32), `Source` CHAR(72) PRIMARY KEY `DiskId`)',
        'CREATE TABLE `Registry` (`Registry` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL LOCALIZABLE, `Name` CHAR(255) LOCALIZABLE, `Value` CHAR(0) LOCALIZABLE, `Component_` CHAR(72) NOT NULL PRIMARY KEY `Registry`)',
        'CREATE TABLE `Shortcut` (`Shortcut` CHAR(72) NOT NULL, `Directory_` CHAR(72) NOT NULL, `Name` CHAR(128) NOT NULL LOCALIZABLE, `Component_` CHAR(72) NOT NULL, `Target` CHAR(255) NOT NULL, `Arguments` CHAR(255), `Description` CHAR(255) LOCALIZABLE, `Hotkey` SHORT, `Icon_` CHAR(72), `IconIndex` SHORT, `ShowCmd` SHORT, `WkDir` CHAR(72) PRIMARY KEY `Shortcut`)',
        'CREATE TABLE `RemoveFile` (`FileKey` CHAR(72) NOT NULL, `Component_` CHAR(72) NOT NULL, `FileName` CHAR(255) LOCALIZABLE, `DirProperty` CHAR(72) NOT NULL, `InstallMode` SHORT NOT NULL PRIMARY KEY `FileKey`)',
        'CREATE TABLE `Upgrade` (`UpgradeCode` CHAR(38) NOT NULL, `VersionMin` CHAR(20), `VersionMax` CHAR(20), `Language` CHAR(255), `Attributes` LONG NOT NULL, `Remove` CHAR(255), `ActionProperty` CHAR(72) NOT NULL PRIMARY KEY `UpgradeCode`, `VersionMin`, `VersionMax`, `Language`, `Attributes`)',
        'CREATE TABLE `LaunchCondition` (`Condition` CHAR(255) NOT NULL, `Description` CHAR(255) NOT NULL LOCALIZABLE PRIMARY KEY `Condition`)',
        'CREATE TABLE `InstallExecuteSequence` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)',
        'CREATE TABLE `InstallUISequence` (`Action` CHAR(72) NOT NULL, `Condition` CHAR(255), `Sequence` SHORT PRIMARY KEY `Action`)',
        'CREATE TABLE `Dialog` (`Dialog` CHAR(72) NOT NULL, `HCentering` SHORT NOT NULL, `VCentering` SHORT NOT NULL, `Width` SHORT NOT NULL, `Height` SHORT NOT NULL, `Attributes` LONG, `Title` CHAR(128) LOCALIZABLE, `Control_First` CHAR(50) NOT NULL, `Control_Default` CHAR(50), `Control_Cancel` CHAR(50) PRIMARY KEY `Dialog`)',
        'CREATE TABLE `Control` (`Dialog_` CHAR(72) NOT NULL, `Control` CHAR(50) NOT NULL, `Type` CHAR(20) NOT NULL, `X` SHORT NOT NULL, `Y` SHORT NOT NULL, `Width` SHORT NOT NULL, `Height` SHORT NOT NULL, `Attributes` LONG, `Property` CHAR(72), `Text` CHAR(0) LOCALIZABLE, `Control_Next` CHAR(50), `Help` CHAR(50) LOCALIZABLE PRIMARY KEY `Dialog_`, `Control`)',
        'CREATE TABLE `ControlEvent` (`Dialog_` CHAR(72) NOT NULL, `Control_` CHAR(50) NOT NULL, `Event` CHAR(50) NOT NULL, `Argument` CHAR(255) NOT NULL, `Condition` CHAR(255), `Ordering` SHORT PRIMARY KEY `Dialog_`, `Control_`, `Event`, `Argument`, `Condition`)',
        'CREATE TABLE `TextStyle` (`TextStyle` CHAR(72) NOT NULL, `FaceName` CHAR(32) NOT NULL, `Size` SHORT NOT NULL, `Color` LONG, `StyleBits` SHORT PRIMARY KEY `TextStyle`)',
        'CREATE TABLE `AppSearch` (`Property` CHAR(72) NOT NULL, `Signature_` CHAR(72) NOT NULL PRIMARY KEY `Property`, `Signature_`)',
        'CREATE TABLE `RegLocator` (`Signature_` CHAR(72) NOT NULL, `Root` SHORT NOT NULL, `Key` CHAR(255) NOT NULL, `Name` CHAR(255), `Type` SHORT PRIMARY KEY `Signature_`)',
        'CREATE TABLE `Signature` (`Signature` CHAR(72) NOT NULL, `FileName` CHAR(255), `MinVersion` CHAR(20), `MaxVersion` CHAR(20), `MinSize` LONG, `MaxSize` LONG, `MinDate` LONG, `MaxDate` LONG, `Languages` CHAR(255) PRIMARY KEY `Signature`)',
        'CREATE TABLE `Icon` (`Name` CHAR(72) NOT NULL, `Data` OBJECT NOT NULL PRIMARY KEY `Name`)',
        'CREATE TABLE `CustomAction` (`Action` CHAR(72) NOT NULL, `Type` SHORT NOT NULL, `Source` CHAR(72), `Target` CHAR(255) PRIMARY KEY `Action`)'
    )
    foreach ($schema in $schemas) { Invoke-Sql $schema }
    $properties = [ordered]@{
        ProductCode = $productCode; UpgradeCode = $upgradeCode; ProductName = 'PickCanvas'; ProductVersion = $build.installerVersion; ProductLanguage = '1042'; Manufacturer = 'PickCanvas'
        ALLUSERS = '1'; INSTALLLEVEL = '1'; DefaultUIFont = 'Body'; ARPNOMODIFY = '1'; ARPNOREPAIR = '1'; ARPCOMMENTS = '화면 캡처 및 이미지 편집기'; ARPPRODUCTICON = 'PickCanvas.ico'
        SecureCustomProperties = 'OLDERPRODUCTS;NEWERPRODUCTS'; REBOOT = 'ReallySuppress'; MSIRESTARTMANAGERCONTROL = 'Disable'
    }
    foreach ($key in $properties.Keys) { Add-Row 'Property' @($key, $properties[$key]) }
    Add-Row 'Directory' @('TARGETDIR', $null, 'SourceDir')
    Add-Row 'Directory' @('ProgramFiles64Folder', 'TARGETDIR', '.')
    Add-Row 'Directory' @('INSTALLDIR', 'ProgramFiles64Folder', 'PickCanvas')
    Add-Row 'Directory' @('ProgramMenuFolder', 'TARGETDIR', '.')
    Add-Row 'Directory' @('AppMenu', 'ProgramMenuFolder', 'PickCanvas')
    foreach($directory in $directories.Values){Add-Row 'Directory' @($directory.id,$directory.parent,$directory.name)}
    Add-Row 'Feature' @('Main', $null, 'PickCanvas', '캡처 및 이미지 편집기', 1, 1, 'INSTALLDIR', 0)
    Add-Row 'Component' @('App', '{13F846BE-6E60-4A3A-9EB1-FC5FB9A1B991}', 'INSTALLDIR', 260, $null, 'InstallMarker')
    Add-Row 'FeatureComponents' @('Main', 'App')
    Add-Row 'Registry' @('InstallMarker', 2, 'Software\PickCanvas\Installer', 'InstallDir', '[INSTALLDIR]', 'App')
    for ($i = 0; $i -lt $files.Count; $i++) {
        $file=$files[$i]
        Add-Row 'Component' @($file.component,$file.componentGuid,$file.directory,256,$null,$file.id)
        Add-Row 'FeatureComponents' @('Main',$file.component)
        Add-Row 'File' @($file.id,$file.component,('P'+$i+'.dat|'+$file.name),[int]$file.bytes,$file.fileVersion,$null,16384,($i+1))
    }
    Add-Row 'Media' @(1, $files.Count, $null, '#payload.cab', $null, $null)
    Add-Row 'Shortcut' @('AppShortcut', 'AppMenu', 'PickCanvas', 'App', '[INSTALLDIR]PickCanvas.exe', $null, 'PickCanvas 실행', $null, 'PickCanvas.ico', 0, 1, 'INSTALLDIR')
    Add-Row 'RemoveFile' @('RemoveMenu', 'App', $null, 'AppMenu', 2)
    foreach($directory in $directories.Values){Add-Row 'RemoveFile' @(('Remove'+$directory.id),'App',$null,$directory.id,2)}
    Add-Row 'RemoveFile' @('RemoveAppDir', 'App', $null, 'INSTALLDIR', 2)
    Add-Row 'Upgrade' @($upgradeCode, $null, $build.installerVersion, $null, 1, $null, 'OLDERPRODUCTS')
    Add-Row 'Upgrade' @($upgradeCode, $build.installerVersion, $null, $null, 258, $null, 'NEWERPRODUCTS')
    Add-Row 'LaunchCondition' @('Installed OR VersionNT64', 'Windows x64가 필요합니다.')
    Add-Row 'LaunchCondition' @('NOT NEWERPRODUCTS', '같거나 더 최신 버전의 PickCanvas가 설치되어 있습니다. 기존 설치를 먼저 확인하십시오.')
    Add-Row 'AppSearch' @('INSTALLDIR', 'PreviousInstallDir')
    Add-Row 'RegLocator' @('PreviousInstallDir', 2, 'Software\PickCanvas\Installer', 'InstallDir', 18)
    Add-Row 'CustomAction' @('SetInstallLocation', 51, 'ARPINSTALLLOCATION', '[INSTALLDIR]')
    $execute = [ordered]@{
        FindRelatedProducts = 25; AppSearch = 50; LaunchConditions = 100; ValidateProductID = 700; CostInitialize = 800; FileCost = 900; CostFinalize = 1000; SetInstallLocation = 1001; MigrateFeatureStates = 1200
        InstallValidate = 1400; InstallInitialize = 1500; RemoveExistingProducts = 1600; ProcessComponents = 1700; UnpublishFeatures = 1800; RemoveShortcuts = 3200; RemoveRegistryValues = 3300
        RemoveFiles = 3500; RemoveFolders = 3600; InstallFiles = 4000; CreateShortcuts = 4500; WriteRegistryValues = 5000; RegisterUser = 6000; RegisterProduct = 6100; PublishFeatures = 6300; PublishProduct = 6400; InstallFinalize = 6600
    }
    foreach ($action in $execute.Keys) { Add-Row 'InstallExecuteSequence' @($action, $(if ($action -eq 'RemoveExistingProducts') { 'OLDERPRODUCTS' } else { $null }), $execute[$action]) }
    foreach ($pair in @(@('FindRelatedProducts',25),@('AppSearch',50),@('LaunchConditions',100),@('CostInitialize',800),@('FileCost',900),@('CostFinalize',1000),@('ExecuteAction',1300))) { Add-Row 'InstallUISequence' @($pair[0],$null,$pair[1]) }
    Add-Row 'InstallUISequence' @('Welcome', 'NOT REMOVE', 1230)
    Add-Row 'InstallUISequence' @('Progress', $null, 1280)
    Add-Row 'InstallUISequence' @('Finished', $null, -1)
    Add-Row 'InstallUISequence' @('Cancelled', $null, -2)
    Add-Row 'InstallUISequence' @('Failed', $null, -3)
    Add-Row 'TextStyle' @('Body', '맑은 고딕', 10, 0, 0)
    Add-Row 'TextStyle' @('Heading', '맑은 고딕', 16, 0, 1)
    foreach ($dialog in @('Welcome','Progress','Finished','Cancelled','Failed')) {
        $button = if ($dialog -eq 'Welcome') { 'Install' } elseif ($dialog -eq 'Progress') { 'Cancel' } else { 'Close' }
        Add-Row 'Dialog' @($dialog, 50, 50, 390, 230, $(if($dialog -eq 'Progress'){1}else{3}), 'PickCanvas 설치', $button, $button, $(if($dialog -eq 'Welcome' -or $dialog -eq 'Progress'){'Cancel'}else{'Close'}))
        $heading = switch ($dialog) { Welcome {'PickCanvas를 설치합니다'} Progress {'작업 진행 중'} Finished {'작업이 완료되었습니다'} Cancelled {'설치를 취소했습니다'} Failed {'설치를 완료하지 못했습니다'} }
        $body = switch ($dialog) {
            Welcome { "Windows $($build.version) · 빌드 $($build.build)`n`nProgram Files에 설치하고 시작 메뉴에 PickCanvas를 추가합니다. 관리자 권한이 필요합니다.`n`n설치 위치: [INSTALLDIR]`n`n캡처·개인 설정은 별도로 보관되며 제거 시에도 삭제하지 않습니다." }
            Progress { '설치 또는 제거 작업을 처리하고 있습니다. 잠시 기다려 주십시오.' }
            Finished { '설치한 경우 시작 메뉴에서 PickCanvas를 실행하십시오. 제거한 경우 기존 캡처·문서·설정은 보존됩니다.' }
            Cancelled { '설치가 취소되었습니다. 기존 캡처·문서·설정은 삭제하지 않았습니다.' }
            Failed { '설치 작업이 실패했습니다. 실행 중인 PickCanvas를 종료하고 다시 시도하십시오. 문제가 계속되면 설치 로그를 확인하십시오.' }
        }
        Add-Row 'Control' @($dialog,'Title','Text',20,18,350,32,3,$null,('{\Heading}'+$heading),$null,$null)
        Add-Row 'Control' @($dialog,'Body','Text',20,62,350,117,3,$null,$body,$null,$null)
        Add-Row 'Control' @($dialog,'Line','Line',0,189,390,1,1,$null,$null,$null,$null)
        Add-Row 'Control' @($dialog,$button,'PushButton',275,201,95,20,3,$null,$(if($dialog -eq 'Welcome'){'설치(&I)'}elseif($dialog -eq 'Progress'){'취소(&C)'}else{'닫기(&C)'}),$(if($dialog -eq 'Welcome'){'Cancel'}else{$button}),$null)
        if ($dialog -eq 'Welcome') { Add-Row 'Control' @($dialog,'Cancel','PushButton',170,201,95,20,3,$null,'취소(&C)','Install',$null); Add-Row 'ControlEvent' @($dialog,'Cancel','EndDialog','Exit','1',1) }
        Add-Row 'ControlEvent' @($dialog,$button,'EndDialog',$(if($dialog -eq 'Welcome'){'Return'}elseif($dialog -eq 'Progress'){'Exit'}else{'Return'}),'1',1)
    }
    $cabView=$database.OpenView('SELECT `Name`, `Data` FROM `_Streams`')
    $cabRecord=$installer.CreateRecord(2)
    [void]$cabRecord.GetType().InvokeMember('StringData',[Reflection.BindingFlags]::SetProperty,$null,$cabRecord,@(1,'payload.cab'))
    $cabRecord.SetStream(2,(Join-Path $stage 'payload.cab')); $cabView.Execute(); $cabView.Modify(1,$cabRecord); $cabView.Close()
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($cabRecord); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($cabView)
    $iconView=$database.OpenView('SELECT `Name`, `Data` FROM `Icon`'); $iconRecord=$installer.CreateRecord(2)
    [void]$iconRecord.GetType().InvokeMember('StringData',[Reflection.BindingFlags]::SetProperty,$null,$iconRecord,@(1,'PickCanvas.ico'))
    $iconRecord.SetStream(2,(Join-Path $repoRoot 'assets\icons\AppIcon.ico')); $iconView.Execute(); $iconView.Modify(1,$iconRecord); $iconView.Close()
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($iconRecord); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($iconView)
    $summary=$database.SummaryInformation(20)
    foreach($entry in @(@(1,949),@(2,'PickCanvas 설치 프로그램'),@(3,'Windows x64 Program Files installation'),@(4,'PickCanvas'),@(7,'x64;1042'),@(9,('{'+[Guid]::NewGuid().ToString().ToUpperInvariant()+'}')),@(14,500),@(15,2),@(18,'PickCanvas native MSI builder'),@(19,2))) {
        [void]$summary.GetType().InvokeMember('Property',[Reflection.BindingFlags]::SetProperty,$null,$summary,@($entry[0],$entry[1]))
    }
    $summary.Persist(); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($summary)
    $database.Commit()
} finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database); [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer) }
$verifyInstaller=New-Object -ComObject WindowsInstaller.Installer
$verifyDb=$verifyInstaller.OpenDatabase($msiPath,0)
function Read-MsiText($record,[int]$field){return $record.GetType().InvokeMember('StringData',[Reflection.BindingFlags]::GetProperty,$null,$record,@($field))}
function Read-MsiRows($db,[string]$table,[string[]]$columns){
    $tick=[char]96;$names=@($columns|ForEach-Object {$tick+$_+$tick}) -join ', '
    $query='SELECT '+$names+' FROM '+$tick+$table+$tick;$cursor=$db.OpenView($query);[void]$cursor.Execute()
    try{while($null -ne ($record=$cursor.Fetch())){try{$fields=[ordered]@{};for($i=0;$i -lt $columns.Count;$i++){$fields[$columns[$i]]=Read-MsiText $record ($i+1)};[pscustomobject]$fields}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($record)}}}finally{[void]$cursor.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($cursor)}
}
function Assert-MsiReferences($db){
    $dirs=@{};foreach($d in @(Read-MsiRows $db 'Directory' @('Directory','Directory_Parent'))){$dirs.Add($d.Directory,$d.Directory_Parent)}
    foreach($id in @($dirs.Keys)){$current=$id;$chain=@{};while($current){if(-not $dirs.ContainsKey($current) -or $chain.ContainsKey($current)){throw ('MSI Directory 부모/순환 오류: '+$id)};$chain[$current]=$true;$current=$dirs[$current]}}
    $components=@{};$guids=@{};foreach($c in @(Read-MsiRows $db 'Component' @('Component','ComponentId','Directory_','Attributes','KeyPath'))){if(-not $dirs.ContainsKey($c.Directory_)){throw 'Component Directory 참조 오류'};if($c.ComponentId){$guid=[Guid]::Parse($c.ComponentId).ToString('D');if($guids.ContainsKey($guid)){throw 'Component GUID 중복'};$guids[$guid]=$true};$components.Add($c.Component,$c)}
    $fileKeys=@{};$sequence=@{};foreach($f in @(Read-MsiRows $db 'File' @('File','Component_','Version','Sequence'))){if(-not $components.ContainsKey($f.Component_)){throw 'File Component 참조 오류'};Assert-MsiVersion $f.Version;[int]$number=$f.Sequence;if($number -lt 1 -or $number -gt 32767 -or $sequence.ContainsKey($number)){throw 'File Sequence 범위/중복 오류'};$sequence[$number]=$true;$fileKeys.Add($f.File,$f)}
    $registry=@{};foreach($r in @(Read-MsiRows $db 'Registry' @('Registry','Component_'))){if(-not $components.ContainsKey($r.Component_)){throw 'Registry Component 참조 오류'};$registry[$r.Registry]=$true}
    foreach($c in $components.Values){if($c.KeyPath){if(([int]$c.Attributes -band 4) -ne 0){if(-not $registry.ContainsKey($c.KeyPath)){throw 'Registry KeyPath 참조 오류'}}else{if(-not $fileKeys.ContainsKey($c.KeyPath) -or $fileKeys[$c.KeyPath].Component_ -cne $c.Component){throw 'File KeyPath 참조 오류'}}}}
    $features=@{};foreach($f in @(Read-MsiRows $db 'Feature' @('Feature'))){$features[$f.Feature]=$true}
    foreach($link in @(Read-MsiRows $db 'FeatureComponents' @('Feature_','Component_'))){if(-not $features.ContainsKey($link.Feature_) -or -not $components.ContainsKey($link.Component_)){throw 'FeatureComponents 참조 오류'}}
    foreach($s in @(Read-MsiRows $db 'Shortcut' @('Directory_','Component_','WkDir'))){if(-not $dirs.ContainsKey($s.Directory_) -or -not $components.ContainsKey($s.Component_) -or ($s.WkDir -and -not $dirs.ContainsKey($s.WkDir))){throw 'Shortcut 참조 오류'}}
    foreach($r in @(Read-MsiRows $db 'RemoveFile' @('Component_','DirProperty','FileName'))){if(-not $components.ContainsKey($r.Component_) -or -not $dirs.ContainsKey($r.DirProperty) -or $r.FileName){throw 'RemoveFile 참조/미지 파일 삭제 오류'}}
}
try {
    Assert-MsiReferences $verifyDb
    $view=$verifyDb.OpenView('SELECT `File`, `Component_`, `FileName`, `FileSize`, `Version`, `Sequence` FROM `File`');$view.Execute();$seen=@{}
    try{while($null -ne ($row=$view.Fetch())){try{$id=Read-MsiText $row 1;$expected=@($files|Where-Object {$_.id -ceq $id});if($expected.Count -ne 1){throw 'MSI File 허용 목록이 다릅니다.'};$f=$expected[0];if((Read-MsiText $row 2) -cne $f.component -or (Read-MsiText $row 3) -cne ('P'+($id.Substring(1))+'.dat|'+$f.name) -or [long](Read-MsiText $row 4) -ne $f.bytes){throw ('MSI File 메타데이터 불일치: '+$f.relative)};$seen[$id]=$true}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($row)}}}finally{$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)}
    if($seen.Count -ne $files.Count){throw 'MSI File 항목이 누락되었습니다.'}
    foreach($f in @(Read-MsiRows $verifyDb 'File' @('File','Version'))){$expected=@($files|Where-Object {$_.id -ceq $f.File})[0];if([string]$f.Version -cne [string]$expected.fileVersion){throw ('MSI 고정 숫자 버전 readback 불일치: '+$f.File)}}
    foreach($pair in @(@('ProductCode',$productCode),@('UpgradeCode',$upgradeCode),@('ProductVersion',$build.installerVersion),@('ALLUSERS','1'),@('MSIRESTARTMANAGERCONTROL','Disable'))){$view=$verifyDb.OpenView(('SELECT `Value` FROM `Property` WHERE `Property` = '''+$pair[0]+''''));try{$view.Execute();$row=$view.Fetch();if($null -eq $row -or (Read-MsiText $row 1) -cne $pair[1]){throw ('MSI Property 불일치: '+$pair[0])}}finally{if($row){[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($row)};$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)}}
    $view=$verifyDb.OpenView('SELECT `FileName` FROM `RemoveFile`');$view.Execute();try{while($null -ne ($row=$view.Fetch())){try{if(Read-MsiText $row 1){throw '미지 파일을 지울 수 있는 RemoveFile 항목이 있습니다.'}}finally{[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($row)}}}finally{$view.Close();[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)}
} finally {[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($verifyDb);[void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($verifyInstaller)}
$null=Assert-CrossBuild $BuildManifest
[IO.File]::Copy($msiPath,$destination,$false)
$manifest=[ordered]@{schema=2;app='PickCanvas';version=$build.version;installerVersion=$build.installerVersion;assemblyVersion=$build.assemblyVersion;build=$build.build;runtime=$build.runtime;productCode=$productCode;upgradeCode=$upgradeCode;scope='per-machine; administrator consent required';defaultDirectory='ProgramFiles64Folder/PickCanvas';targetFramework=$build.framework;selfContained=$true;signing='unsigned';inputs=$build.inputs;binarySHA256=$build.binarySHA256;assemblySHA256=$build.assemblySHA256;buildManifestSHA256=(Get-FileHash -LiteralPath $BuildManifest).Hash.ToLowerInvariant();files=$files;cabEntriesVerified=$true;msiDatabaseVerified=$true;numericFileVersionsVerified=$true;tableReferencesVerified=$true;installation='not-run-by-builder';unknownFiles='no wildcard deletion; only empty owned directories removed';appShutdown='no shutdown custom action; Restart Manager disabled';userDataIncluded=$false;installerScriptSHA256=(Get-FileHash -LiteralPath $PSCommandPath).Hash.ToLowerInvariant();path=$packageName;sha256=(Get-FileHash -LiteralPath $destination).Hash.ToLowerInvariant();bytes=(Get-Item -LiteralPath $destination).Length}
[IO.File]::WriteAllText((Join-Path $distRoot ($packageName+'.json')),($manifest | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
[IO.File]::WriteAllText((Join-Path $distRoot ($packageName+'.sha256')),($manifest.sha256+'  '+$packageName+"`r`n"),[Text.Encoding]::ASCII)
Write-Output ('설치 파일: '+$destination)
Write-Output ('SHA256: '+$manifest.sha256)
# CAB/SQL staging은 .tools에서 검토용으로 보존한다. 설치/UAC는 실행하지 않는다.
