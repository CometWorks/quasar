#!/usr/bin/env pwsh
# Installs native main/updater services. Run elevated; neither service needs a password.
[CmdletBinding()]
param(
    [string]$InstallDir,
    [string]$DataDir,
    [string]$ServiceName = 'Quasar',
    [string]$UpdaterServiceName,
    [string]$TaskName,
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$RepairSupervision,
    [switch]$MigrateScheduledTask,
    [switch]$NoBuild,
    [switch]$NoEnable,
    [switch]$Start
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
function Copy-InstallationItem([string]$Source, [string]$Destination) {
    $item = Get-Item -LiteralPath $Source -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation source is a reparse point: $Source" }
    if (Test-Path -LiteralPath $Destination) {
        $target = Get-Item -LiteralPath $Destination -Force
        if ($target.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation destination is a reparse point: $Destination" }
        if ($item.PSIsContainer -ne $target.PSIsContainer) { throw "Installation file/directory conflict: $Destination" }
    }
    if ($item.PSIsContainer) {
        # Merge contents into the exact destination, including on reinstall and recovery.
        # Copy-Item -Recurse nests the source when the destination already exists.
        New-Item -ItemType Directory -Path $Destination -Force | Out-Null
        foreach ($child in Get-ChildItem -LiteralPath $Source -Force) {
            Copy-InstallationItem $child.FullName (Join-Path $Destination $child.Name)
        }
    } else {
        New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force | Out-Null
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
    }
}
function Set-InstallationAcl {
    param([Parameter(ValueFromRemainingArguments=$true)][string[]]$AclArguments)
    $output = & icacls @AclArguments 2>&1
    if ($LASTEXITCODE) { throw "Cannot apply required installation permissions to $($AclArguments[0]): $($output -join ' ')" }
    Write-Verbose ($output -join [Environment]::NewLine)
}
function Get-InstallationGrant([hashtable]$ServiceAccess) {
    $grants = [ordered]@{ 'S-1-5-32-544' = 'FullControl'; 'S-1-5-18' = 'FullControl' }
    foreach ($account in $ServiceAccess.Keys) {
        # Well-known groups are passed as SIDs; their names are localized.
        $sid = if ($account -is [Security.Principal.SecurityIdentifier]) { $account } else { (New-Object Security.Principal.NTAccount($account)).Translate([Security.Principal.SecurityIdentifier]) }
        $grants[$sid.Value] = $ServiceAccess[$account]
    }
    return $grants
}
function Add-InstallationGrant($Acl, $Grants, [bool]$Container) {
    # Files need effective grants without directory inheritance flags.
    $inheritance = if ($Container) { [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit' } else { [Security.AccessControl.InheritanceFlags]::None }
    foreach ($sid in $Grants.Keys) {
        $rule = New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($sid)), $Grants[$sid], $inheritance, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow)
        [void]$Acl.AddAccessRule($rule)
    }
}
# Paths that need tighter access than their folder: every item gets its own
# protected DACL with exactly these grants and Administrators as owner.
function Set-InstallationTreeAcl([string]$Path, $Grants) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation ACL path is a reparse point: $Path" }
    $acl = if ($item.PSIsContainer) { New-Object Security.AccessControl.DirectorySecurity } else { New-Object Security.AccessControl.FileSecurity }
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
    $acl.SetAccessRuleProtection($true, $false)
    Add-InstallationGrant $acl $Grants $item.PSIsContainer
    # Publish each complete DACL, including recovery access, before visiting children.
    Set-Acl -LiteralPath $Path -AclObject $acl
    if ($item.PSIsContainer) {
        foreach ($child in Get-ChildItem -LiteralPath $Path -Force) { Set-InstallationTreeAcl $child.FullName $Grants }
    }
}
# A folder that already exists before installation must not belong to another
# account: its owner can rewrite its DACL at any time, and may have left files
# or links in it that the services would then load or write through.
function Assert-InstallationRootOwner([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $owner = (Get-Acl -LiteralPath $Path).GetOwner([Security.Principal.SecurityIdentifier])
    $trusted = @('S-1-5-32-544', 'S-1-5-18', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', [Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
    if ($trusted -contains $owner.Value) { return }
    $ownerName = try { $owner.Translate([Security.Principal.NTAccount]).Value } catch { $owner.Value }
    throw ("$Path already exists and belongs to $ownerName, not to Administrators, SYSTEM or the account running this installer. " +
        "Another account may have prepared it. Check its contents, then delete it or take it over with " +
        "icacls `"$Path`" /setowner *S-1-5-32-544 /T /C and icacls `"$Path`" /reset /T /C, and run the installer again.")
}
function Get-InstallationDescendant([string]$Path, [string[]]$ExcludedPaths) {
    foreach ($child in Get-ChildItem -LiteralPath $Path -Force) {
        if ($ExcludedPaths -contains $child.FullName) { continue }
        if ($child.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation ACL path is a reparse point: $($child.FullName)" }
        $child
        if ($child.PSIsContainer) { Get-InstallationDescendant $child.FullName $ExcludedPaths }
    }
}
# Earlier installers gave every item under a root its own protected copy
# of the root grants. Such an item blocks later root grants and stays as it is
# on later runs. Return it to inheritance once, keeping unrelated explicit rules.
# A protected item missing one of the grants was restricted on purpose and stays.
function Reset-InstallationItemAcl([string]$Path, $Grants) {
    $acl = Get-Acl -LiteralPath $Path
    if (-not $acl.AreAccessRulesProtected) { return }
    $explicit = @($acl.GetAccessRules($true, $false, [Security.Principal.SecurityIdentifier]) | Where-Object { $_.AccessControlType -eq 'Allow' })
    foreach ($sid in $Grants.Keys) {
        if (-not @($explicit | Where-Object { $_.IdentityReference.Value -eq $sid }).Count) { return }
    }
    foreach ($rule in $explicit) {
        if ($Grants.Contains($rule.IdentityReference.Value)) { [void]$acl.RemoveAccessRuleSpecific($rule) }
    }
    $acl.SetAccessRuleProtection($false, $false)
    Set-Acl -LiteralPath $Path -AclObject $acl
}
# Data and application folders: only the root gets a protected DACL, so its
# grants, and any an administrator adds to it, reach every descendant by
# inheritance. Unrelated explicit rules on the root are kept.
function Set-InstallationRootAcl([string]$Path, [hashtable]$ServiceAccess, [string[]]$ExcludedPaths = @()) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Installation ACL path is a reparse point: $Path" }
    Assert-InstallationRootOwner $Path
    $grants = Get-InstallationGrant $ServiceAccess
    # Windows writes a changed root DACL through to every inheriting descendant,
    # so check the whole tree for links first.
    $descendants = @(Get-InstallationDescendant $Path $ExcludedPaths)
    $acl = Get-Acl -LiteralPath $Path
    $current = $acl.Sddl
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
    $acl.SetAccessRuleProtection($true, $false)
    Add-InstallationGrant $acl $grants $true
    # An unchanged root is not written again, so its descendants are left alone.
    if ($acl.Sddl -ne $current) {
        # Windows keeps the inherited grants of a descendant whose DACL lacks the
        # auto-inherited flag as explicit grants when the root changes. Items created
        # under %TEMP% and other profile folders have no such flag. Writing the DACL
        # back unchanged sets the flag, so the root change replaces those grants.
        foreach ($descendant in $descendants) {
            $itemAcl = Get-Acl -LiteralPath $descendant.FullName
            $flags = [Security.AccessControl.RawSecurityDescriptor]::new($itemAcl.Sddl).ControlFlags
            if (-not $itemAcl.AreAccessRulesProtected -and -not ($flags -band [Security.AccessControl.ControlFlags]::DiscretionaryAclAutoInherited)) {
                Set-Acl -LiteralPath $descendant.FullName -AclObject $itemAcl
            }
        }
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
    # Parents first: a folder returned to inheritance passes the root grants on
    # to its children before they are visited.
    foreach ($descendant in $descendants) { Reset-InstallationItemAcl $descendant.FullName $grants }
}
if (-not $IsWindows -and $PSVersionTable.PSEdition -ne 'Desktop') { throw 'Windows only.' }
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not (New-Object Security.Principal.WindowsPrincipal($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run this installer in an elevated PowerShell.' }
if ($ServiceName -notmatch '^[A-Za-z0-9_.-]+$') { throw 'Invalid service name.' }
if (-not $UpdaterServiceName) { $UpdaterServiceName = $ServiceName + 'Updater' }
if (-not $TaskName) { $TaskName = $ServiceName }
if ($UpdaterServiceName -notmatch '^[A-Za-z0-9_.-]+$' -or $UpdaterServiceName -eq $ServiceName) { throw 'Invalid updater service name.' }
$scriptDir = $PSScriptRoot
$repo = Split-Path -Parent $scriptDir
$packaged = Test-Path -LiteralPath (Join-Path $scriptDir 'Quasar.exe')
if (-not $InstallDir) { $InstallDir = if ($packaged) { $scriptDir } else { Join-Path $env:ProgramFiles 'Quasar' } }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)
$existingMetadata = Join-Path $InstallDir 'service-installation.json'
$old = if (Test-Path -LiteralPath $existingMetadata) { Get-Content -LiteralPath $existingMetadata -Raw | ConvertFrom-Json } else { $null }
if ($old -and -not $old.installDirectory -and $old.metadataPath) { $old = Get-Content -LiteralPath $old.metadataPath -Raw | ConvertFrom-Json }
if ($old -and ($old.mainService -ne $ServiceName -or $old.updaterService -ne $UpdaterServiceName)) { throw 'Use the existing service names when repairing/upgrading this installation.' }
if (-not $DataDir) { $DataDir = if ($old) { $old.dataDirectory } elseif (Test-Path -LiteralPath (Join-Path $InstallDir 'appsettings.json')) { $InstallDir } else { Join-Path $InstallDir 'Data' } }
$DataDir = [IO.Path]::GetFullPath($DataDir)
$unsafeDirectories = @([IO.Path]::GetPathRoot($InstallDir), [IO.Path]::GetPathRoot($DataDir), $env:SystemRoot, $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData, $env:USERPROFILE) |
    Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\','/') }
foreach ($directory in @($InstallDir, $DataDir)) {
    if ($unsafeDirectories -contains $directory.TrimEnd('\','/')) { throw "Choose a dedicated Quasar folder, not a system or drive root: $directory" }
    # Refuse before anything is stopped or copied; checked again when the root is secured.
    Assert-InstallationRootOwner $directory
}
$legacy = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($legacy -and -not $MigrateScheduledTask) { throw 'An existing Scheduled Task needs -MigrateScheduledTask. Save worlds and stop that installation first; task-job migration may require a one-time game-server restart.' }
if ($legacy -and $MigrateScheduledTask) {
    $actions = @($legacy.Actions)
    if ($actions.Count -ne 1 -or [IO.Path]::GetFullPath([string]$actions[0].Execute) -ine (Join-Path $InstallDir 'Quasar.exe') -or
        [IO.Path]::GetFullPath([string]$actions[0].WorkingDirectory) -ine $InstallDir) {
        throw 'The selected legacy task does not directly run this installation. Check TaskName/InstallDir and migrate a custom wrapper explicitly.'
    }
}
if ($legacy -and $legacy.State -eq 'Running') { throw 'Stop the old Quasar task and its game servers before migration. The old task is retained until the new service passes health checks.' }
foreach ($name in @($ServiceName, $UpdaterServiceName)) {
    $existing = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if ($existing -and $existing.StartName -ine ('NT SERVICE\' + $name)) { throw "Service $name uses another account. Migrate its account explicitly before using this virtual-account installer." }
    if ($existing -and $existing.State -ne 'Stopped') { Stop-Service -Name $name; (Get-Service $name).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(90)) }
}
$backup = $null
$legacyEnabled = $legacy -and $legacy.State -ne 'Disabled'
if ($legacy -and $MigrateScheduledTask -and -not $Start) { throw 'Scheduled Task migration requires -Start so the replacement can be health-checked before completion.' }
if ($legacy -and $MigrateScheduledTask) { Disable-ScheduledTask -TaskName $TaskName | Out-Null }
if ((Test-Path -LiteralPath (Join-Path $InstallDir 'Quasar.exe')) -and ($legacy -or $old -or $InstallDir -ine $scriptDir)) {
    $backup = Join-Path ([IO.Path]::GetTempPath()) ('quasar-previous-installation-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $backup | Out-Null
    $oldManifest = Join-Path $InstallDir 'launcher-files.txt'
    $oldFiles = if (Test-Path -LiteralPath $oldManifest) { @(Get-Content -LiteralPath $oldManifest) } else { @('Quasar.exe','WebService','Host') }
    foreach ($file in ($oldFiles + @('launcher-files.txt','service-installation.json','Updater'))) {
        $source = [IO.Path]::GetFullPath((Join-Path $InstallDir $file))
        if (-not $source.StartsWith($InstallDir.TrimEnd('\') + '\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid previous package manifest.' }
        if (Test-Path -LiteralPath $source) {
            $destination = Join-Path $backup $file
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Copy-InstallationItem $source $destination
        }
    }
}
$staging = Join-Path ([IO.Path]::GetTempPath()) ('quasar-install-' + [guid]::NewGuid().ToString('N'))
try {
    if (-not $RepairSupervision) {
        New-Item -ItemType Directory -Path $staging | Out-Null
        if ($packaged -or $NoBuild) {
            $source = if ($packaged) { $scriptDir } else { Join-Path $repo "Quasar\bin\$Configuration\net10.0\$Runtime\publish" }
            $manifest = Join-Path $source 'launcher-files.txt'
            if (-not (Test-Path -LiteralPath $manifest)) { throw 'Use a complete current platform package.' }
            foreach ($name in @((Get-Content -LiteralPath $manifest)) + @('launcher-files.txt', 'Updater')) {
                $sourceFile = Join-Path $source $name
                $target = Join-Path $staging $name
                New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                Copy-InstallationItem $sourceFile $target
            }
            Copy-Item -LiteralPath (Join-Path $source 'appsettings.json') -Destination $staging
        } else {
            foreach ($component in @('Quasar', 'Quasar.Updater', 'Quasar.Host')) {
                $target = if ($component -eq 'Quasar') { $staging } elseif ($component -eq 'Quasar.Updater') { Join-Path $staging 'Updater' } else { Join-Path $staging 'Host' }
                & dotnet publish (Join-Path $repo "$component/$component.csproj") -c $Configuration -r $Runtime -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $target -v quiet
                if ($LASTEXITCODE) { throw "Publish failed: $component" }
            }
            $releaseVersion = & (Join-Path $staging 'Quasar.exe') --version
            if ($LASTEXITCODE) { throw 'Cannot read the published release version.' }
            @{version=$releaseVersion.Trim();updaterProtocol=1}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $staging 'release.json') -Encoding utf8
            Copy-Item -LiteralPath (Join-Path $repo 'Quasar/appsettings.json') -Destination $staging -Force
            Copy-Item -LiteralPath $PSCommandPath -Destination (Join-Path $staging 'install.ps1')
            Copy-Item -LiteralPath (Join-Path $scriptDir 'uninstall.ps1') -Destination $staging
            $files = Get-ChildItem -LiteralPath $staging -File -Recurse | ForEach-Object { $_.FullName.Substring($staging.Length).TrimStart('\','/').Replace('\','/') } | Where-Object { $_ -notlike 'Updater/*' -and $_ -notin @('appsettings.json','launcher-files.txt') }
            [IO.File]::WriteAllLines((Join-Path $staging 'launcher-files.txt'), [string[]]$files)
        }
        & (Join-Path $staging 'Updater/Quasar.Updater.exe') check-stopped --root $InstallDir --data-dir $DataDir
        if ($LASTEXITCODE) { throw 'Stop the existing Quasar application before copying files.' }
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
        Get-ChildItem -LiteralPath $staging -Force | Where-Object { $_.Name -ne 'appsettings.json' } | ForEach-Object { Copy-InstallationItem $_.FullName (Join-Path $InstallDir $_.Name) }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $InstallDir 'Updater/Quasar.Updater.exe'))) { throw 'Updater missing. Replace the complete platform package before repair.' }
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    $settings = Join-Path $DataDir 'appsettings.json'
    if (-not (Test-Path -LiteralPath $settings)) {
        $defaults = if (Test-Path -LiteralPath (Join-Path $staging 'appsettings.json')) { Join-Path $staging 'appsettings.json' } else { Join-Path $InstallDir 'appsettings.json' }
        Copy-Item -LiteralPath $defaults -Destination $settings
    }
    $mainAccount = 'NT SERVICE\' + $ServiceName
    $updaterAccount = 'NT SERVICE\' + $UpdaterServiceName
    $metadataDir = Join-Path $env:ProgramData 'Quasar-ServiceInstallations'
    New-Item -ItemType Directory -Path $metadataDir -Force | Out-Null
    $metadata = Join-Path $metadataDir ($ServiceName + '.json')
    # Register first so virtual service SIDs exist before their ACLs are granted.
    $mainCommand = '"' + (Join-Path $InstallDir 'Quasar.exe') + '" serve --service'
    $updaterCommand = '"' + (Join-Path $InstallDir 'Updater/Quasar.Updater.exe') + '" --installation "' + $metadata + '"'
    foreach ($definition in @(@($ServiceName,$mainCommand,$mainAccount), @($UpdaterServiceName,$updaterCommand,$updaterAccount))) {
        $name,$command,$account = $definition
        # Windows PowerShell 5.1 and PowerShell's Legacy native argument mode
        # consume embedded quotes unless escaped for the native command-line parser.
        $nativeCommand = if ($PSNativeCommandArgumentPassing -in @('Standard', 'Windows')) { $command } else { $command.Replace('"', '\"') }
        if (Get-Service -Name $name -ErrorAction SilentlyContinue) { & sc.exe config $name binPath= $nativeCommand obj= $account start= auto | Out-Null }
        else { & sc.exe create $name binPath= $nativeCommand obj= $account start= auto | Out-Null }
        if ($LASTEXITCODE) { throw "Cannot register $name" }
        & sc.exe sidtype $name unrestricted | Out-Null
        & sc.exe failure $name reset= 86400 actions= restart/5000/restart/15000/restart/60000 | Out-Null
        if ($LASTEXITCODE) { throw "Cannot configure failure recovery for $name" }
        if (-not [Diagnostics.EventLog]::SourceExists($name)) { New-EventLog -LogName Application -Source $name }
        # Graceful service stops remain stopped; only failures trigger recovery.
        & sc.exe failureflag $name 1 | Out-Null
        if ($LASTEXITCODE) { throw "Cannot configure reported-failure recovery for $name" }
    }
    Set-InstallationAcl $metadataDir /setowner '*S-1-5-32-544' | Out-Null
    Set-InstallationAcl $metadataDir /inheritance:r /remove:g '*S-1-1-0' '*S-1-5-11' '*S-1-5-32-545' /grant:r 'SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' | Out-Null
    & (Join-Path $InstallDir 'Updater/Quasar.Updater.exe') configure --install-dir $InstallDir --data-dir $DataDir --metadata $metadata --main-service $ServiceName --updater-service $UpdaterServiceName --account $mainAccount --updater-account $updaterAccount
    if ($LASTEXITCODE) { throw 'Cannot configure service installation.' }
    # Main owns its data. Updater may replace application files, but its own binary
    # and protected service metadata are never writable by the application account.
    $updaterDir = Join-Path $InstallDir 'Updater'
    # The archive checked by the updater must remain private through extraction
    # and replacement, even when legacy data lives in the application directory.
    $privateCache = Join-Path (Join-Path $InstallDir 'Updates') 'Package'
    # Updaters before this release kept that private copy in a hidden .update-cache folder.
    # With both services stopped nothing reads it: recovery restores from
    # Updates\LauncherTransaction and the updater copies a package again when it applies one.
    $legacyCache = Join-Path $InstallDir '.update-cache'
    if (Test-Path -LiteralPath $legacyCache) {
        if ((Get-Item -LiteralPath $legacyCache -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            Write-Warning "Leaving $legacyCache in place because it is a link. Remove it by hand."
        } else {
            # .NET removes nested links without following them.
            try { [IO.Directory]::Delete($legacyCache, $true) }
            catch { Write-Warning "Could not remove the old update cache ${legacyCache}: $($_.Exception.Message) The updater service removes it when it starts." }
        }
    }
    # Paths that need tighter access than their folder are secured first: a root
    # grant then never reaches them, not even briefly on a fresh installation,
    # where detached processes may still run as the main service account.
    $protectedPaths = @($updaterDir, $privateCache, $metadata, (Join-Path $InstallDir 'service-installation.json'))
    Set-InstallationTreeAcl $updaterDir (Get-InstallationGrant @{ $updaterAccount = 'ReadAndExecute' })
    New-Item -ItemType Directory -Path $privateCache -Force | Out-Null
    Set-InstallationTreeAcl $privateCache (Get-InstallationGrant @{ $updaterAccount = 'Modify' })
    Set-InstallationAcl $metadataDir /inheritance:r /grant:r 'SYSTEM:(OI)(CI)F' 'BUILTIN\Administrators:(OI)(CI)F' | Out-Null
    Set-InstallationAcl $metadataDir /grant "${mainAccount}:RX" "${updaterAccount}:RX" | Out-Null
    Set-InstallationTreeAcl $metadata (Get-InstallationGrant @{ $mainAccount = 'Read'; $updaterAccount = 'Read' })
    Set-InstallationTreeAcl (Join-Path $InstallDir 'service-installation.json') (Get-InstallationGrant @{ $mainAccount = 'Read'; $updaterAccount = 'Read' })
    # Each root leaves the other alone when one is nested in the other.
    $dataExclusions = $protectedPaths
    if ($DataDir.TrimEnd('\','/') -ine $InstallDir.TrimEnd('\','/')) { $dataExclusions += $InstallDir.TrimEnd('\','/') }
    Set-InstallationRootAcl $DataDir @{ $mainAccount = 'Modify'; $updaterAccount = 'Modify' } -ExcludedPaths $dataExclusions
    # Inherited access is removed: a folder directly under a drive root, such as
    # C:\Quasar, would otherwise inherit Modify for Authenticated Users. Local users
    # keep the read access Program Files gives them, never on co-located data.
    $applicationAccess = @{ $mainAccount = 'ReadAndExecute'; $updaterAccount = 'Modify' }
    $applicationExclusions = $protectedPaths
    if ($DataDir.TrimEnd('\','/') -ine $InstallDir.TrimEnd('\','/')) {
        $applicationAccess[(New-Object Security.Principal.SecurityIdentifier('S-1-5-32-545'))] = 'ReadAndExecute'
        # Nested data is a root of its own and does not inherit from the application folder.
        $applicationExclusions += $DataDir.TrimEnd('\','/')
    }
    Set-InstallationRootAcl $InstallDir $applicationAccess -ExcludedPaths $applicationExclusions
    # Grant the updater query/start/stop rights for this one service, not SCM-wide administration.
    $sid = (New-Object Security.Principal.NTAccount($updaterAccount)).Translate([Security.Principal.SecurityIdentifier])
    $securityOutput = & sc.exe sdshow $ServiceName
    if ($LASTEXITCODE) { throw "Cannot read $ServiceName service permissions: $securityOutput" }
    $sddl = ($securityOutput | Where-Object { $_ -match '^D:' }).Trim()
    $descriptor = [Security.AccessControl.CommonSecurityDescriptor]::new($false, $false, $sddl)
    # AddAccess merges an existing grant. Appending SDDL text can put an allow ACE
    # in the SACL when sdshow includes S:, which Windows rejects as invalid.
    $descriptor.DiscretionaryAcl.AddAccess([Security.AccessControl.AccessControlType]::Allow, $sid, 0xB5,
        [Security.AccessControl.InheritanceFlags]::None, [Security.AccessControl.PropagationFlags]::None)
    $securityOutput = & sc.exe sdset $ServiceName $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
    if ($LASTEXITCODE) { throw "Cannot grant updater service-control permissions: $securityOutput" }
    if ($NoEnable) { Set-Service -Name $ServiceName -StartupType Manual; Set-Service -Name $UpdaterServiceName -StartupType Manual }
    if ($Start) {
        Start-Service -Name $UpdaterServiceName
        Start-Service -Name $ServiceName
        $installationSettings = Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json
        $deadline = [DateTime]::UtcNow.AddSeconds(90)
        $releaseMetadata = Join-Path $InstallDir 'release.json'
        $expectedVersion = if (Test-Path -LiteralPath $releaseMetadata) { (Get-Content -LiteralPath $releaseMetadata -Raw | ConvertFrom-Json).version } else { $null }
        $healthy = $false
        do {
            try {
                $response = Invoke-RestMethod ($installationSettings.healthUrl + '/api/internal/update-health') -Headers @{'X-Quasar-Launcher-Token'=$installationSettings.healthToken} -TimeoutSec 2
                $service = Get-CimInstance Win32_Service -Filter "Name='$ServiceName'"
                $healthy = $response.pid -eq $service.ProcessId -and $service.State -eq 'Running' -and (-not $expectedVersion -or $response.version -eq $expectedVersion)
            } catch { }
            if (-not $healthy) { Start-Sleep -Milliseconds 500 }
        } while (-not $healthy -and [DateTime]::UtcNow -lt $deadline)
        if (-not $healthy) { throw 'The new main service failed health checks. The legacy Scheduled Task has been retained; inspect service logs before retrying migration.' }
        if ($legacy -and $MigrateScheduledTask) { Disable-ScheduledTask -TaskName $TaskName | Out-Null }
    }
    $setupAddress = (Get-Content -LiteralPath $metadata -Raw | ConvertFrom-Json).healthUrl.TrimEnd('/') + '/setup'
    Write-Host "Post-install setup: $setupAddress (after starting Quasar). Choose Self-deploy or Use hosted panel."
    Write-Host 'Self-deploy opens Security. Nebula confirms enrollment and any billing; wait for hosted readiness. Resume incomplete setup at /setup; reopen later from Security > Manage access setup.'
    Write-Host "Installed native services $ServiceName and $UpdaterServiceName. Data: $DataDir. Use Quasar.exe update --status for supervision and update status."
    # The copy of the previous application only serves the restore below; a finished installation no longer needs it.
    if ($backup) {
        try { Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Could not remove the temporary copy of the previous application ${backup}: $($_.Exception.Message) It is safe to delete." }
    }
} catch {
    $failure = $_
    $restoreSucceeded = $true
    Write-Warning ("Installation failed before recovery: " + $failure.Exception.Message)
    foreach ($name in @($UpdaterServiceName,$ServiceName)) {
        $service = Get-Service -Name $name -ErrorAction SilentlyContinue
        if ($service) {
            try {
                Stop-Service -Name $name -ErrorAction Stop
                $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(90))
                Set-Service -Name $name -StartupType Manual
            } catch {
                $restoreSucceeded = $false
                Write-Warning ("Cannot stop/disable " + $name + " for recovery: " + $_.Exception.Message)
            }
        }
    }
    if ($backup -and $restoreSucceeded) {
        try {
            Get-ChildItem -LiteralPath $backup -Force | ForEach-Object { Copy-InstallationItem $_.FullName (Join-Path $InstallDir $_.Name) }
            if (-not (Test-Path -LiteralPath (Join-Path $backup 'service-installation.json'))) {
                Remove-Item -LiteralPath (Join-Path $InstallDir 'service-installation.json') -ErrorAction SilentlyContinue
            }
            Write-Warning "Previous complete application restored. Retained recovery copy: $backup"
        } catch {
            $restoreSucceeded = $false
            Write-Warning ("Automatic restoration is incomplete. Retained recovery copy: " + $backup + ". " + $_.Exception.Message)
        }
    }
    if ($legacyEnabled -and $restoreSucceeded) {
        if (Test-Path -LiteralPath (Join-Path $DataDir 'Updates/bootstrap-update-request.json')) {
            Write-Warning 'The old task remains disabled because a legacy activation request could not be safely quarantined. Inspect it before manually starting the old installation.'
        } else { Enable-ScheduledTask -TaskName $TaskName | Out-Null }
    }
    if (-not $restoreSucceeded) { Write-Warning "Keep the legacy task disabled and inspect the retained recovery copy before restarting. Original failure follows." }
    throw $failure
} finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
