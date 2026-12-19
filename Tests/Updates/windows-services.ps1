# Real isolated native SCM services, virtual accounts and production updater code.
# Fixture app and sealed local package provider replace Quasar/GitHub; no live installs.
param([switch]$NestedData, [switch]$SpaceFreePath)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
& dotnet build (Join-Path $PSScriptRoot 'UpdateIntegration.csproj') -v quiet
if($LASTEXITCODE){throw 'Fixture build failed'}
$bin=Join-Path $PSScriptRoot 'bin/Debug/net10.0'
$dll=Join-Path $bin 'Quasar.UpdateIntegration.dll'
& dotnet $dll self-test
if($LASTEXITCODE){throw 'Shared tests failed'}
$root=if($SpaceFreePath){Join-Path ($env:SystemDrive+'\') ('QuasarUpdateFixture'+[guid]::NewGuid().ToString('N'))}else{Join-Path ([IO.Path]::GetTempPath()) ('quasar native services '+[guid]::NewGuid().ToString('N'))}
$data=if($NestedData){Join-Path $root 'Data'}else{$root}
$name='QuasarUpdateFixture'+[guid]::NewGuid().ToString('N')
$updater=$name+'Updater'
$task=$name+'Legacy'
$previous=$env:QUASAR_INSTALL_DIR
$sentinel=$null
function Wait-Until([scriptblock]$Predicate,[string]$Message,[int]$Seconds=100){
 $deadline=[DateTime]::UtcNow.AddSeconds($Seconds)
 do{try{if(& $Predicate){return}}catch{};Start-Sleep -Milliseconds 100}while([DateTime]::UtcNow -lt $deadline)
 throw $Message
}
function State{Get-Content -LiteralPath (Join-Path $data 'Updates/operation.json') -Raw|ConvertFrom-Json}
function Phase{(Get-Content -LiteralPath (Join-Path $root 'Updates/LauncherTransaction/phase') -Raw).Trim()}
function Request-Package([string]$Payload,[switch]$StageOnly){
 & dotnet $dll seal $Payload
 if($LASTEXITCODE){throw 'Sealing failed'}
 $id=if($StageOnly){& dotnet $dll request $Payload --stage-only}else{& dotnet $dll request $Payload}
 if($LASTEXITCODE){throw 'Request failed'}
 return $id
}
function Set-ServiceCommand([string]$ServiceName,[string]$Command){
 # Start-Process takes a raw argument string in both PowerShell 5.1 and 7.
 $process=Start-Process -FilePath "$env:SystemRoot/System32/sc.exe" -ArgumentList ('config '+$ServiceName+' binPath= "'+$Command.Replace('"','\"')+'"') -NoNewWindow -Wait -PassThru
 if($process.ExitCode){throw "Cannot configure fixture command for $ServiceName"}
}
function Assert-ServiceCommands {
 $metadata=Join-Path $env:ProgramData ('Quasar-ServiceInstallations/'+$name+'.json')
 foreach($entry in @(@($name,('"'+(Join-Path $root 'Quasar.exe')+'" serve --service')),
                     @($updater,('"'+(Join-Path $root 'Updater/Quasar.Updater.exe')+'" --installation "'+$metadata+'"')))){
  $serviceName,$expected=$entry
  $actual=(Get-CimInstance Win32_Service -Filter "Name='$serviceName'").PathName
  if($actual -cne $expected){throw "Installer did not preserve quoted SCM command: $actual"}
 }
 & dotnet $dll verify
 if($LASTEXITCODE){throw 'Installed service commands did not verify'}
}
# The CLI needs the main service's worker: running under SCM, with a service manifest naming that process.
function Main-WorkerRunning{
 $service=Get-CimInstance Win32_Service -Filter "Name='$name'"
 $manifest=Get-Content -LiteralPath (Join-Path $data 'service-manifest.json') -Raw|ConvertFrom-Json
 return $service.State -eq 'Running' -and $service.ProcessId -and $manifest.processId -eq $service.ProcessId
}
function Assert-Sentinel{if(-not(Get-Process -Id $sentinel -ErrorAction SilentlyContinue)){throw 'Detached server-process sentinel died'}}
function Service-Security {
 $output=& sc.exe sdshow $name
 if($LASTEXITCODE){throw "Cannot read fixture service permissions: $output"}
 return [Security.AccessControl.CommonSecurityDescriptor]::new($false,$false,($output|Where-Object{$_ -match '^D:'}).Trim())
}
function Assert-ServiceControl {
 $security=Service-Security
 if($security.GetSddlForm([Security.AccessControl.AccessControlSections]::Audit) -ne $originalAudit){throw 'Installer changed service audit rules'}
 $sid=(New-Object Security.Principal.NTAccount('NT SERVICE\'+$updater)).Translate([Security.Principal.SecurityIdentifier])
 $grants=@($security.DiscretionaryAcl|Where-Object{$_.SecurityIdentifier -eq $sid -and $_.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed})
 if($grants.Count -ne 1 -or $grants[0].AccessMask -ne 0xB5){throw 'Updater must have exactly one query/start/stop/interrogate grant, without administrative rights'}
}
function Assert-InstallationAccess {
 foreach($role in @('main','updater')){
  $serviceName=if($role -eq 'main'){$name}else{$updater}
  $receipt=Get-Content -LiteralPath (Join-Path $data ("acl-$role.json")) -Raw|ConvertFrom-Json
  $service=Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
  $account='NT SERVICE\'+$serviceName
  $sid=(New-Object Security.Principal.NTAccount($account)).Translate([Security.Principal.SecurityIdentifier]).Value
  if($receipt.account -ine $account -or $receipt.sid -ne $sid -or $receipt.pid -ne $service.ProcessId -or $receipt.coLocated -ne (-not $NestedData)){
   throw "Missing current real-identity ACL evidence for $serviceName"
  }
 }
 $adminSid='S-1-5-32-544';$systemSid='S-1-5-18'
 $updaterSid=(New-Object Security.Principal.NTAccount('NT SERVICE\'+$updater)).Translate([Security.Principal.SecurityIdentifier]).Value
 $mainSid=(New-Object Security.Principal.NTAccount('NT SERVICE\'+$name)).Translate([Security.Principal.SecurityIdentifier]).Value
 $metadata=Join-Path $env:ProgramData ('Quasar-ServiceInstallations/'+$name+'.json')
 foreach($entry in @(@((Join-Path $root 'Updater'),$updaterSid,'ReadAndExecute'),
                     @((Join-Path $root 'Updates/Package'),$updaterSid,'Modify'),
                     @((Join-Path $root 'Updater/acl-probe.txt'),$updaterSid,'ReadAndExecute'),
                     @((Join-Path $root 'Updates/Package/acl-probe.txt'),$updaterSid,'Modify'),
                     @($metadata,$mainSid,'Read'), @((Join-Path $root 'service-installation.json'),$mainSid,'Read'))){
  $path,$serviceSid,$rights=$entry
  $item=Get-Item -LiteralPath $path -Force
  $inheritance=if($item.PSIsContainer){[Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'}else{[Security.AccessControl.InheritanceFlags]::None}
  $acl=Get-Acl -LiteralPath $path
  $expected=@{ $adminSid='FullControl';$systemSid='FullControl';$serviceSid=$rights }
  if($path -eq $metadata -or $path -eq (Join-Path $root 'service-installation.json')){$expected[$updaterSid]='Read'}
  $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
  if(-not $acl.AreAccessRulesProtected -or $rules.Count -ne $expected.Count){throw "Unexpected protected ACL: $path $($acl.Sddl)"}
  foreach($rule in $rules){
   $id=$rule.IdentityReference.Value
   $mask=[int]$rule.FileSystemRights -band (-bnot [int][Security.AccessControl.FileSystemRights]::Synchronize)
   if(-not $expected.ContainsKey($id) -or $rule.IsInherited -or $rule.AccessControlType -ne 'Allow' -or
      $rule.InheritanceFlags -ne $inheritance -or $rule.PropagationFlags -ne 'None' -or
      $mask -ne ([int][Security.AccessControl.FileSystemRights]$expected[$id] -band (-bnot [int][Security.AccessControl.FileSystemRights]::Synchronize))){
    throw "Unexpected protected grant: $path $($acl.Sddl)"
   }
  }
  # Recovery must work under the actual elevated administrator too; open without modifying bytes.
  if($item.PSIsContainer){
   if($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $adminSid){throw "Protected tree is not owned by Administrators: $path"}
   $scratch=Join-Path $path 'acl-admin-probe.tmp';[IO.File]::WriteAllText($scratch,'recovery access');[IO.File]::Delete($scratch)
  }else{
   $stream=[IO.File]::Open($path,'Open','ReadWrite','ReadWrite, Delete');$stream.Dispose()
  }
 }
 # Only the data and application roots carry their own protected grants. Space-free roots
 # sit directly under the system drive, whose ACL hands Authenticated Users Modify to new
 # folders: nothing inherited may survive on a root, and broad groups may only read:
 # Users on nested-data roots, nobody on data. Everything below a root inherits its grants.
 $broad=@('S-1-1-0','S-1-5-11','S-1-5-32-545','S-1-3-0')
 $write=0x50000000 -bor [int][Security.AccessControl.FileSystemRights]'WriteData, AppendData, WriteExtendedAttributes, WriteAttributes, Delete, DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
 foreach($path in @($root,(Join-Path $root 'release.json'),(Join-Path $root 'fixture-release.txt'),(Join-Path $root 'Quasar.exe'),$data,(Join-Path $data 'appsettings.json'))){
  $acl=Get-Acl -LiteralPath $path
  $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
  $isRoot=$path -eq $root -or $path -eq $data
  if($isRoot){
   if(-not $acl.AreAccessRulesProtected -or @($rules|Where-Object{$_.IsInherited}).Count){throw "Installation root still inherits parent access: $path $($acl.Sddl)"}
   if($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne $adminSid){throw "Installation root is not owned by Administrators: $path $($acl.Sddl)"}
  }elseif($acl.AreAccessRulesProtected){throw "Installation item has its own protected ACL instead of inheriting from its root: $path $($acl.Sddl)"}
  foreach($sid in @($adminSid,$systemSid,$mainSid,$updaterSid)){
   $grants=@($rules|Where-Object{$_.IdentityReference.Value -eq $sid -and $_.AccessControlType -eq 'Allow'})
   if(-not @($grants|Where-Object{$_.IsInherited -ne $isRoot -and (-not $isRoot -or $_.InheritanceFlags -eq 'ContainerInherit, ObjectInherit')}).Count){
    throw "Missing $(if($isRoot){'inheritable root'}else{'inherited'}) grant for $sid on $path $($acl.Sddl)"
   }
   if(-not $isRoot -and @($grants|Where-Object{-not $_.IsInherited}).Count){throw "Installer left its own grant for $sid on $path $($acl.Sddl)"}
  }
  foreach($rule in $rules){
   if($rule.AccessControlType -eq 'Allow' -and $broad -contains $rule.IdentityReference.Value -and ([int]$rule.FileSystemRights -band $write)){
    throw "Broad group can write installation path: $path $($acl.Sddl)"
   }
  }
  $usersRead=@($rules|Where-Object{$_.IdentityReference.Value -eq 'S-1-5-32-545' -and $_.AccessControlType -eq 'Allow'}).Count -gt 0
  $applicationOnly=$NestedData -and -not $path.StartsWith($data,[StringComparison]::OrdinalIgnoreCase)
  if($usersRead -ne $applicationOnly){throw "Unexpected local Users access ($usersRead): $path $($acl.Sddl)"}
 }
 foreach($file in @('release.json','fixture-release.txt')){
  $stream=[IO.File]::Open((Join-Path $root $file),'Open','ReadWrite','ReadWrite, Delete');$stream.Dispose()
 }
 if(-not @((Get-Acl -LiteralPath (Join-Path $root 'release.json')).GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])|Where-Object{$_.IdentityReference.Value -eq 'S-1-5-32-546' -and $_.AccessControlType -eq 'Deny'}).Count){
  throw 'Installer removed an unrelated explicit deny from the application file'
 }
 Write-Host "PASS actual main/updater identity access, protected roots with inherited descendants, protected updater paths and administrator recovery access (nested data: $NestedData)"
}
try{
 New-Item -ItemType Directory -Path $root|Out-Null
 # SE-2896: %TEMP% on the runners has a DACL without the auto-inherited flag, and so does every item
 # created under it. Give the root such a DACL in every layout, with a broad write grant, written with
 # the legacy API that keeps the descriptor as given. The installer must not turn the grants the items
 # inherit from it into explicit ones.
 Add-Type -Namespace QuasarFixture -Name LegacyAcl -MemberDefinition '[DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern bool SetFileSecurity(string name,int information,byte[] descriptor);'
 $legacy=[Security.AccessControl.RawSecurityDescriptor]::new('D:(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)(A;OICIID;0x1301bf;;;AU)')
 $bytes=New-Object byte[] $legacy.BinaryLength;$legacy.GetBinaryForm($bytes,0)
 if(-not [QuasarFixture.LegacyAcl]::SetFileSecurity($root,4,$bytes)){throw 'Cannot write the legacy fixture root DACL'}
 Get-ChildItem -LiteralPath $bin|Copy-Item -Destination $root -Recurse
 Copy-Item -LiteralPath (Join-Path $bin 'Quasar.UpdateIntegration.exe') -Destination (Join-Path $root 'Quasar.exe')
 Copy-Item -LiteralPath $bin -Destination (Join-Path $root 'Updater') -Recurse
 Copy-Item -LiteralPath (Join-Path $bin 'Quasar.UpdateIntegration.exe') -Destination (Join-Path $root 'Updater/Quasar.Updater.exe')
 [IO.File]::WriteAllText((Join-Path $root 'fixture-release.txt'),'1.4.1')
 [IO.File]::WriteAllText((Join-Path $root 'release.json'),'{"version":"1.4.1","updaterProtocol":1}')
 if((Get-Acl -LiteralPath (Join-Path $root 'fixture-release.txt')).Sddl -notmatch 'D:\(A;ID;FA;;;SY\)\(A;ID;FA;;;BA\)\(A;ID;0x1301bf;;;AU\)$'){
  throw "Fixture items did not get the legacy inherited DACL: $((Get-Acl -LiteralPath (Join-Path $root 'fixture-release.txt')).Sddl)"
 }
 $files=Get-ChildItem -LiteralPath $root -File -Recurse|ForEach-Object{$_.FullName.Substring($root.Length).TrimStart('\','/').Replace('\','/')}|Where-Object{$_ -notlike 'Updater/*'}
 [IO.File]::WriteAllLines((Join-Path $root 'launcher-files.txt'),[string[]]$files)
 [IO.File]::WriteAllText((Join-Path $root 'Updater/acl-probe.txt'),'protected updater probe')
 New-Item -ItemType Directory -Path (Join-Path $root 'Updates/Package')|Out-Null
 [IO.File]::WriteAllText((Join-Path $root 'Updates/Package/acl-probe.txt'),'private cache probe')
 # #3249: the installer removes the private copy an older updater left in the hidden cache.
 New-Item -ItemType Directory -Path (Join-Path $root ('.update-cache/'+('0'*32)))|Out-Null
 [IO.File]::WriteAllText((Join-Path $root ('.update-cache/'+('0'*32)+'/payload.bin')),'old updater copy')
 $acl=Get-Acl -LiteralPath (Join-Path $root 'release.json')
 $guests=New-Object Security.Principal.SecurityIdentifier('S-1-5-32-546')
 $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($guests,'Write','Deny')))
 Set-Acl -LiteralPath (Join-Path $root 'release.json') -AclObject $acl
 $listener=New-Object Net.Sockets.TcpListener([Net.IPAddress]::Loopback,0);$listener.Start();$port=$listener.LocalEndpoint.Port;$listener.Stop()
 [IO.File]::WriteAllText((Join-Path $root 'appsettings.json'),('{"Quasar":{"Port":'+$port+'},"adminValue":42}'))
 # Fixture CLI locates service metadata at the install root, then loads DataDirectory.
 $env:QUASAR_INSTALL_DIR=$root
 # A real retained Scheduled Task exercises explicit migration and account transition.
 $action=New-ScheduledTaskAction -Execute (Join-Path $root 'Quasar.exe') -Argument 'serve --service' -WorkingDirectory $root
 Register-ScheduledTask -TaskName $task -Action $action -Settings (New-ScheduledTaskSettingsSet) |Out-Null
 Disable-ScheduledTask -TaskName $task|Out-Null
 # A real service descriptor includes an audit SACL after its access DACL.
 # Keep those audit rules intact while granting the updater control rights.
 # The installer configures this placeholder before any attempt to start it.
 & sc.exe create $name binPath= unused obj= ('NT SERVICE\'+$name) start= demand|Out-Null
 if($LASTEXITCODE){throw 'Cannot create fixture service'}
 $originalAudit=(Service-Security).GetSddlForm([Security.AccessControl.AccessControlSections]::Audit)
 if(-not $originalAudit){throw 'Fixture requires native service audit rules'}
 & (Join-Path $repo 'scripts/install.ps1') -RepairSupervision -InstallDir $root -DataDir $data -ServiceName $name -UpdaterServiceName $updater -MigrateScheduledTask -TaskName $task -Start
 Assert-ServiceCommands
 Assert-ServiceControl
 Assert-InstallationAccess
 if(Test-Path -LiteralPath (Join-Path $root '.update-cache')){throw 'Installer kept the legacy .update-cache'}
 Wait-Until {Test-Path -LiteralPath (Join-Path $data 'server.pid')} 'Native main service did not start'
 $sentinel=[int](Get-Content -LiteralPath (Join-Path $data 'server.pid') -Raw)
 if((Get-Process -Id $sentinel).Path -ieq (Join-Path $root 'Quasar.exe')){throw 'Detached server sentinel must use a separate executable from Quasar'}
 # Earlier installers gave every item under a root a protected copy of the root grants.
 # The next run returns such items to inheritance once and keeps their unrelated rules,
 # keeps an item an administrator restricted on purpose, and keeps an administrator's
 # grant on the root, which then reaches existing descendants.
 $sids=@{}
 foreach($entry in @(@('admin','S-1-5-32-544'),@('system','S-1-5-18'),@('backup','S-1-5-32-551'),@('guests','S-1-5-32-546'))){$sids[$entry[0]]=New-Object Security.Principal.SecurityIdentifier($entry[1])}
 $sids.main=(New-Object Security.Principal.NTAccount('NT SERVICE\'+$name)).Translate([Security.Principal.SecurityIdentifier])
 $sids.updater=(New-Object Security.Principal.NTAccount('NT SERVICE\'+$updater)).Translate([Security.Principal.SecurityIdentifier])
 $installerSids=@($sids.admin.Value,$sids.system.Value,$sids.main.Value,$sids.updater.Value)
 $legacyFile=Join-Path $data 'legacy-acl/nested/legacy.txt'
 $legacyPaths=@((Join-Path $data 'legacy-acl'),(Join-Path $data 'legacy-acl/nested'),$legacyFile)
 New-Item -ItemType Directory -Path $legacyPaths[1]|Out-Null
 [IO.File]::WriteAllText($legacyFile,'legacy')
 foreach($path in $legacyPaths){
  $container=Test-Path -LiteralPath $path -PathType Container
  $acl=if($container){New-Object Security.AccessControl.DirectorySecurity}else{New-Object Security.AccessControl.FileSecurity}
  $flags=if($container){[Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'}else{[Security.AccessControl.InheritanceFlags]::None}
  $acl.SetAccessRuleProtection($true,$false)
  foreach($grant in @(@($sids.admin,'FullControl'),@($sids.system,'FullControl'),@($sids.main,'Modify'),@($sids.updater,'Modify'))){
   $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($grant[0],$grant[1],$flags,'None','Allow')))
  }
  if(-not $container){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sids.guests,'Write','Deny')))}
  Set-Acl -LiteralPath $path -AclObject $acl
 }
 $restricted=Join-Path $data 'admin-private'
 New-Item -ItemType Directory -Path $restricted|Out-Null
 $acl=New-Object Security.AccessControl.DirectorySecurity
 $acl.SetAccessRuleProtection($true,$false)
 foreach($sid in @($sids.admin,$sids.system)){$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,'FullControl','ContainerInherit, ObjectInherit','None','Allow')))}
 Set-Acl -LiteralPath $restricted -AclObject $acl
 $restrictedSddl=(Get-Acl -LiteralPath $restricted).Sddl
 $acl=Get-Acl -LiteralPath $data
 $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sids.backup,'ReadAndExecute','ContainerInherit, ObjectInherit','None','Allow')))
 Set-Acl -LiteralPath $data -AclObject $acl
 & (Join-Path $repo 'scripts/install.ps1') -RepairSupervision -InstallDir $root -DataDir $data -ServiceName $name -UpdaterServiceName $updater -MigrateScheduledTask -TaskName $task -Start
 Assert-ServiceCommands
 Assert-ServiceControl
 Assert-InstallationAccess
 Assert-Sentinel
 Write-Host 'PASS native service DACL grant preserves audit rules and remains idempotent after repair'
 foreach($path in $legacyPaths+@((Join-Path $data 'appsettings.json'))){
  $acl=Get-Acl -LiteralPath $path
  $rules=@($acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier]))
  if($acl.AreAccessRulesProtected){throw "Installer kept an earlier installer's per-item protected ACL: $path $($acl.Sddl)"}
  if(@($rules|Where-Object{-not $_.IsInherited -and $_.AccessControlType -eq 'Allow' -and $installerSids -contains $_.IdentityReference.Value}).Count){throw "Installer kept an earlier per-item grant: $path $($acl.Sddl)"}
  foreach($sid in $installerSids+@($sids.backup.Value)){
   if(-not @($rules|Where-Object{$_.IsInherited -and $_.AccessControlType -eq 'Allow' -and $_.IdentityReference.Value -eq $sid}).Count){throw "Root grant for $sid did not reach $path $($acl.Sddl)"}
  }
 }
 if(-not @((Get-Acl -LiteralPath $legacyFile).GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])|Where-Object{$_.IdentityReference.Value -eq $sids.guests.Value -and $_.AccessControlType -eq 'Deny'}).Count){throw 'Installer removed an unrelated explicit deny while restoring inheritance'}
 if((Get-Acl -LiteralPath $restricted).Sddl -ne $restrictedSddl){throw "Installer changed a folder an administrator restricted: $((Get-Acl -LiteralPath $restricted).Sddl)"}
 if(-not @((Get-Acl -LiteralPath $data).GetAccessRules($true,$false,[Security.Principal.SecurityIdentifier])|Where-Object{$_.IdentityReference.Value -eq $sids.backup.Value}).Count){throw 'Installer removed an administrator grant from the data root'}
 Write-Host 'PASS earlier per-item ACLs return to inheritance once; administrator root grants and restricted folders survive repair'
 # A folder another account prepared before installation is refused before anything changes.
 $foreign=$root+'-foreign'
 New-Item -ItemType Directory -Path $foreign|Out-Null
 $output=& icacls $foreign /setowner '*S-1-5-32-546' 2>&1
 if($LASTEXITCODE){throw "Cannot prepare a folder owned by another account: $output"}
 $refused=$false
 try{& (Join-Path $repo 'scripts/install.ps1') -RepairSupervision -InstallDir $root -DataDir $foreign -ServiceName $name -UpdaterServiceName $updater -MigrateScheduledTask -TaskName $task -Start}
 catch{if($_.Exception.Message -notlike '*already exists and belongs to*'){throw};$refused=$true}
 if(-not $refused){throw 'Installer accepted a data folder owned by another account'}
 if((Get-Service $name).Status -ne 'Running'){throw 'Refused installation stopped the running main service'}
 Assert-Sentinel
 Write-Host 'PASS pre-existing folder owned by another account is refused before services stop'
 # Verify the security gates still fail on actual ownership/account mismatches.
 foreach($invalid in @('--wrong-pid','--wrong-account')){
  & dotnet $dll verify $invalid
  if($LASTEXITCODE -ne 4){throw "Verifier accepted $invalid"}
 }
 if($SpaceFreePath){
  # Reproduce the legacy PowerShell 5.1 result independently of native quote passing.
  $metadata=Join-Path $env:ProgramData ('Quasar-ServiceInstallations/'+$name+'.json')
  if($metadata -match '\s'){throw 'Space-free regression needs a space-free ProgramData path'}
  Set-ServiceCommand $name ((Join-Path $root 'Quasar.exe')+' serve --service')
  Set-ServiceCommand $updater ((Join-Path $root 'Updater/Quasar.Updater.exe')+' --installation '+$metadata)
  & dotnet $dll verify
  if($LASTEXITCODE){throw 'Equivalent legacy unquoted service commands did not verify'}
  Write-Host 'PASS legacy unquoted space-free SCM commands; subsequent updates use these commands'
 }

 if((Get-ScheduledTask -TaskName $task).State -ne 'Disabled'){throw 'Legacy task was not retained disabled'}
 & dotnet $dll token-create
 if($LASTEXITCODE){throw 'Credential fixture creation failed'}
 Restart-Service $updater
 Wait-Until {Test-Path -LiteralPath (Join-Path $data 'token-reader-ok')} 'Saved token/keyring must be readable by updater virtual account'
 $beforeStarts=@(Get-Content -LiteralPath (Join-Path $data 'starts.txt')).Count
 [IO.File]::WriteAllText((Join-Path $data 'fatal-background'),'fail')
 Wait-Until {@(Get-Content -LiteralPath (Join-Path $data 'starts.txt')).Count -gt $beforeStarts} 'Reported background failure must trigger SCM recovery'
 Assert-Sentinel
 Write-Host 'PASS virtual-account saved token/keyring sharing and reported-failure SCM recovery'
 $payload=Join-Path $root 'fixture-payload';New-Item -ItemType Directory -Path $payload|Out-Null
 foreach($file in @(Get-Content -LiteralPath (Join-Path $root 'launcher-files.txt'))+@('launcher-files.txt')){
  $target=Join-Path $payload $file;New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force|Out-Null
  Copy-Item -LiteralPath (Join-Path $root $file) -Destination $target
 }
 # This test provider is local; allow the updater to read these administrator-created fixture files.
 $updaterAccount='NT SERVICE\'+$updater
 & icacls $payload /grant "${updaterAccount}:(OI)(CI)RX" /T /C|Out-Null
 [IO.File]::WriteAllText((Join-Path $payload 'fixture-release.txt'),'1.5.0')
 $original=[IO.File]::ReadAllBytes((Join-Path $payload 'Quasar.exe'))
 [IO.File]::WriteAllText((Join-Path $payload 'Quasar.exe'),'invalid executable')
 $id=Request-Package $payload
 if((Request-Package $payload) -ne $id){throw 'Duplicate operation created another activation'}
 Wait-Until {(State).stage -eq 'Failed'} 'Failed service launch did not record failure'
 Wait-Until {(Phase) -eq 'rolled-back' -and -not(Test-Path -LiteralPath (Join-Path $data 'Updates/application-maintenance'))} 'Complete previous service recovery'
 Assert-Sentinel
 Write-Host 'PASS real virtual-account services, legacy-task migration, duplicate requests and invalid-executable rollback'
 [IO.File]::WriteAllBytes((Join-Path $payload 'Quasar.exe'),$original)
 # #3253: stage without activating. A pre-activated request let the updater stop the main service just
 # after the rollback restarted it, before the CLI below found it running. The CLI selects the staged
 # release for activation itself, as it does for any release staged earlier.
 Request-Package $payload -StageOnly|Out-Null
 Wait-Until {Main-WorkerRunning} 'Main service did not run after rollback'
 # Run the production CLI from the application being replaced, retaining its real image mappings.
 & (Join-Path $root 'Quasar.exe') update --version 1.5.0
 if($LASTEXITCODE){throw 'CLI did not confirm the healthy requested service release'}
 Wait-Until {(State).stage -eq 'Healthy' -and (State).version -eq '1.5.0'} 'Exact requested native service health'
 Assert-Sentinel
 Write-Host 'PASS external updater replaces stopped main files and acknowledges exact healthy release; sentinel survives'
 # #3249: the CLI above ran from the replaced images, so some retired files may have been locked when the
 # update committed. A restarted updater removes the rest; the previous application stays for rollback.
 $transaction=Join-Path $root 'Updates/LauncherTransaction'
 Restart-Service $updater
 Wait-Until {-not @(Get-ChildItem -LiteralPath $transaction -Filter '*.retired' -File).Count} 'Retired files removed after a healthy commit'
 if((Get-Content -LiteralPath (Join-Path $transaction 'previous/fixture-release.txt') -Raw).Trim() -ne '1.4.1'){throw 'Previous application not kept for rollback'}
 if(-not (Test-Path -LiteralPath (Join-Path $root 'Updates/Package/acl-probe.txt'))){throw 'Cleanup removed a file it does not own from Updates/Package'}
 Assert-Sentinel
 Write-Host 'PASS committed update removes retired files, keeps the previous application and the protected package folder'
 [IO.File]::WriteAllText((Join-Path $payload 'fixture-release.txt'),'1.6.0')
 [IO.File]::WriteAllText((Join-Path $data 'hold-health'),'1.6.0')
 Request-Package $payload|Out-Null
 Wait-Until {(Phase) -eq 'attempted' -and (State).stage -eq 'Restarting'} 'Uncommitted replacement'
 $updaterPid=(Get-CimInstance Win32_Service -Filter "Name='$updater'").ProcessId
 Stop-Process -Id $updaterPid -Force
 [IO.File]::WriteAllText((Join-Path $root 'fixture-release.txt'),'partial corruption')
 Remove-Item -LiteralPath (Join-Path $data 'hold-health')
 Wait-Until {(State).stage -eq 'Failed' -and (Phase) -eq 'rolled-back' -and -not(Test-Path -LiteralPath (Join-Path $data 'Updates/application-maintenance'))} 'Native updater restart recovery'
 if((Get-Content -LiteralPath (Join-Path $root 'fixture-release.txt') -Raw) -ne '1.5.0'){throw 'Incomplete rollback'}
 Assert-Sentinel
 Write-Host 'PASS real updater crash/restart recovers interrupted full replacement'
 # Real Windows locked-file behavior, exercised inside the actual updater service.
 $locked=[IO.File]::Open((Join-Path $root 'fixture-release.txt'),'Open','Read','Read')
 try{
  Request-Package $payload|Out-Null
  Wait-Until {(State).stage -eq 'Failed'} 'Windows locked file must fail replacement'
 }finally{$locked.Dispose()}
 Wait-Until {-not(Test-Path -LiteralPath (Join-Path $data 'Updates/application-maintenance'))} 'Locked-file recovery after handle released'
 Assert-Sentinel
 Write-Host 'PASS real Windows file locking and deferred complete recovery'
 # Deny destination writes specifically to the updater's virtual account.
 $acl=Get-Acl -LiteralPath $root
 $rule=New-Object Security.AccessControl.FileSystemAccessRule($updaterAccount,'Write','None','None','Deny')
 $acl.AddAccessRule($rule);Set-Acl -LiteralPath $root -AclObject $acl
 try{
  Request-Package $payload|Out-Null
  Wait-Until {(State).stage -eq 'Failed'} 'Updater permissions must be enforced'
 }finally{$acl.RemoveAccessRuleSpecific($rule);Set-Acl -LiteralPath $root -AclObject $acl}
 Wait-Until {-not(Test-Path -LiteralPath (Join-Path $data 'Updates/application-maintenance'))} 'Recovery after ACL repair'
 Assert-Sentinel
 Write-Host 'PASS real insufficient updater permissions and recovery'
 [IO.File]::WriteAllText((Join-Path $data 'exit'),'0')
 Wait-Until {(Get-Service $name).Status -eq 'Stopped'} 'Intentional service shutdown'
 Start-Sleep -Seconds 2
 if((Get-Service $name).Status -ne 'Stopped'){throw 'Intentional shutdown restarted'}
 Assert-Sentinel
 Write-Host 'PASS intentional native shutdown remains stopped and preserves detached server sentinel'
}catch{
 $failure=$_
 Write-Warning ("Native Windows fixture failed: " + $failure.Exception.Message)
 foreach($serviceName in @($name,$updater)){
  Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue |
   Select-Object Name,StartName,ProcessId,State,PathName | Format-List | Out-Host
 }
 foreach($path in @($root,$data,(Join-Path $root 'release.json'),(Join-Path $root 'fixture-release.txt'),
                    (Join-Path $root 'Updater'),(Join-Path $root 'Updater/acl-probe.txt'),
                    (Join-Path $root 'Updates/Package'),(Join-Path $root 'Updates/Package/acl-probe.txt'),
                    (Join-Path $root 'service-installation.json'),
                    (Join-Path $env:ProgramData ('Quasar-ServiceInstallations/'+$name+'.json')))){
  try{
   $acl=Get-Acl -LiteralPath $path
   Write-Host "ACL $path attributes=$((Get-Item -LiteralPath $path -Force).Attributes) owner=$($acl.Owner) protected=$($acl.AreAccessRulesProtected) SDDL=$($acl.Sddl)"
  }catch{Write-Warning "Cannot inspect ACL for ${path}: $($_.Exception.Message)"}
 }
 foreach($source in @($name,$updater)){
  Get-WinEvent -FilterHashtable @{LogName='Application';ProviderName=$source} -MaxEvents 8 -ErrorAction SilentlyContinue |
   Select-Object TimeCreated,ProviderName,Message | Format-List | Out-Host
 }
 throw $failure
}finally{
 foreach($service in @($updater,$name)){
  if(Get-Service -Name $service -ErrorAction SilentlyContinue){Stop-Service $service -ErrorAction SilentlyContinue;& sc.exe delete $service|Out-Null}
 }
 if(Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue){Unregister-ScheduledTask -TaskName $task -Confirm:$false}
 if($sentinel){Stop-Process -Id $sentinel -Force -ErrorAction SilentlyContinue}
 Remove-Item -LiteralPath (Join-Path $env:ProgramData ('Quasar-ServiceInstallations/'+$name+'.json')) -ErrorAction SilentlyContinue
 $env:QUASAR_INSTALL_DIR=$previous
 Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
 Remove-Item -LiteralPath ($root+'-foreign') -Recurse -Force -ErrorAction SilentlyContinue
}
