#Requires -Version 7.0
# Build the Windows installer from the exact same files as the portable ZIP.
param([string] $PackageDirectory)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Package.ps1"
$root = Split-Path -Parent $PSScriptRoot
$art = if ($PackageDirectory) { (Get-Item -LiteralPath $PackageDirectory).FullName } else { Join-Path $root 'artifacts' }
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Expected a stable version.' }
$app = Join-Path $art 'Wayu'
$zip = Join-Path $art "Wayu-$version-win-x64.zip"
$target = Join-Path $art "Wayu-$version-Setup.exe"
Assert-WayuPackage -Folder $app -Zip $zip
foreach ($dir in $art,$app) {
    if ((Get-Item -LiteralPath $dir).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
}
if (Test-Path -LiteralPath (Join-Path $root 'public') -PathType Container) {
    . "$PSScriptRoot\PublicGuard.ps1"
    Assert-WayuReleaseLanguage -Source $root
    Assert-WayuEmbeddedLanguage ([IO.File]::ReadAllBytes((Join-Path $app 'Wayu.dll'))) $root
}
$cache = Get-WayuSetupCache -Artifacts (Join-Path $root 'artifacts')
$runtimes = Get-WayuRuntimeFiles -Cache $cache
$tools = Get-WayuToolFile $cache 'inno.nupkg' 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg' 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4'
$language = Get-WayuToolFile $cache 'ChineseSimplified.isl' 'https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl' '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278'
$build = (New-Item -ItemType Directory -Path (Join-Path $art ('installer-' + [Guid]::NewGuid().ToString('N')))).FullName
$toolDir = Join-Path $build 'compiler'
[IO.Compression.ZipFile]::ExtractToDirectory($tools, $toolDir)
$compiler = Join-Path $toolDir 'tools\ISCC.exe'
foreach ($name in 'ISCC.exe','ISCmplr.dll','ISPP.dll') {
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $toolDir 'tools' $name)
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|, )O=Pyrsys B\.V\.(,|$)') {
        throw "Inno Setup signature check failed for $name."
    }
}
$script = Join-Path $PSScriptRoot 'Wayu.iss'
if (Select-String -LiteralPath $script -Pattern 'CreateDownloadPage|DownloadTemporaryFile|TDownloadWizardPage|\.Download\b|Flags:[^;]*\bdownload\b') {
    throw 'Setup must work without downloading any files.'
}
$include = Join-Path $build 'files.iss'
$lines = foreach ($name in $WayuPackage) {
    $path = $name.Replace('/','\')
    $parent = [IO.Path]::GetDirectoryName($path)
    $dir = if ($parent) { '{app}\' + $parent } else { '{app}' }
    'Source: "' + (Join-Path $app $path) + '"; DestDir: "' + $dir + '"; Flags: ignoreversion'
}
Set-Content -LiteralPath $include -Value $lines -Encoding utf8BOM
$backupList = Join-Path $build 'backup.iss'
$WayuPackage | ForEach-Object { "    SaveOriginal('$($_.Replace('/','\'))');" } |
    Set-Content -LiteralPath $backupList -Encoding utf8BOM
$arguments = @('/Q',"/DWayuVersion=$version","/DOutput=$build","/DChinese=$language","/DFileList=$include","/DBackupList=$backupList")
foreach ($item in $WayuRuntimes) {
    $arguments += "/D$($item.Kind)File=$($runtimes[$item.Kind])"
    $arguments += "/D$($item.Kind)Hash=$($item.Hash)"
}
# Separate staging-only build. No elevation, shortcuts, uninstaller, registry writes or runtime installation.
$testId = [Guid]::NewGuid().ToString('N')
$testArgs = @('/DWayuCheck=1', "/DTestId=$testId")
& $compiler @arguments @testArgs $script
if ($LASTEXITCODE) { throw 'Cannot build setup check.' }
$testFile = Join-Path $build 'TestSetup.exe'
function Assert-WayuRuntimeTest([string] $LogPath, [string] $Scenario) {
    $lines = Get-Content -LiteralPath $LogPath
    foreach ($item in $WayuRuntimes) {
        $expected = [int]($Scenario -eq 'both' -or $Scenario -eq $item.Kind)
        $verified = @($lines | Select-String -SimpleMatch "Verified embedded runtime: $($item.Name)")
        if ($verified.Count -ne $expected) { throw "Unexpected $($item.Kind) extraction in $Scenario. See $LogPath." }
    }
    Write-Host "Offline prerequisite check passed ($Scenario)."
}
$badLog = Join-Path $build 'corrupt.log'
$bad = Start-Process -FilePath $testFile -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
    '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/RUNTIMETEST=corrupt',('/LOG="' + $badLog + '"'))
if ($bad.ExitCode -eq 0 -or !(Select-String -LiteralPath $badLog -SimpleMatch 'Runtime hash mismatch: desktop.exe') -or
    (Test-Path -LiteralPath (Join-Path $build 'test-install\Wayu.exe'))) {
    throw "Damaged runtime was not rejected before installation. See $badLog."
}
Assert-WayuRuntimeTest $badLog 'corrupt'
$log = Join-Path $build 'check.log'
$check = Start-Process -FilePath $testFile -WindowStyle Hidden -Wait -PassThru -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $log + '"'))
if ($check.ExitCode -ne 0) { throw "Setup test failed. See $log." }
Assert-WayuRuntimeTest $log 'both'
Assert-WayuPackage -Folder (Join-Path $build 'test-install') -Zip $zip
Get-Content -LiteralPath $log | Where-Object {$_ -like '*Desktop needed:*'}
Write-Host 'Setup staging check passed. Extracted files match the Windows ZIP.'
$install = Join-Path $build 'test-install'
foreach ($mode in 'rollback','portable','installed') {
    $updateLog = Join-Path $build "$mode.log"
    $kind = if ($mode -eq 'rollback') { 'portable' } else { $mode }
    $scenario = @{ rollback = 'none'; portable = 'desktop'; installed = 'vc' }[$mode]
    $start = [Diagnostics.ProcessStartInfo]::new($testFile)
    $start.UseShellExecute = $false
    $start.WindowStyle = 'Hidden'
    foreach ($argument in '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOCANCEL',
             "/WAYUUPDATE=$kind","/DIR=$install","/LOG=$updateLog","/RUNTIMETEST=$scenario") {
        $start.ArgumentList.Add($argument)
    }
    if ($mode -eq 'rollback') { $start.ArgumentList.Add('/FAILUPDATE=1') }
    else { [IO.File]::WriteAllText((Join-Path $install 'Wayu.dll'), 'old version') }
    $mutex = [Threading.Mutex]::new($false, "Local\WayuCheck$testId")
    try {
        $locked = [IO.File]::OpenRead($testFile)
        try { $update = [Diagnostics.Process]::Start($start) }
        finally { $locked.Dispose() }
        Start-Sleep -Milliseconds 1200
    } finally { $mutex.Dispose() }
    if (!$update.WaitForExit(90000) -or ($update.ExitCode -eq 0) -eq ($mode -eq 'rollback')) {
        throw "Setup $mode check failed. See $updateLog."
    }
    if ($mode -eq 'rollback' -and !(Select-String -LiteralPath $updateLog -SimpleMatch 'Wayu.deps.json')) {
        throw 'Failed before the rollback check.'
    }
    Assert-WayuRuntimeTest $updateLog $scenario
    Assert-WayuPackage -Folder $install -Zip $zip
    Write-Host "Setup $mode check passed."
}
& $compiler @arguments $script
if ($LASTEXITCODE) { throw 'Cannot build Windows installer.' }
$setup = Join-Path $build ([IO.Path]::GetFileName($target))
Assert-WayuSetup -Path $setup -Version $version
Move-Item -LiteralPath $setup -Destination $target -Force
Get-FileHash -LiteralPath $target
