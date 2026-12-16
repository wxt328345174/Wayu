#Requires -Version 7.0
# Build the Windows installer from the exact same files as the portable ZIP.
param([switch] $CheckDownloads)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Package.ps1"
$root = Split-Path -Parent $PSScriptRoot
$art = Join-Path $root 'artifacts'
$version = ([xml][IO.File]::ReadAllText((Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw 'Expected a stable version.' }
$app = Join-Path $art 'Wayu'
$zip = Join-Path $art "Wayu-$version-win-x64.zip"
$target = Join-Path $art "Wayu-$version-Setup.exe"
Assert-WayuPackage -Folder $app -Zip $zip
foreach ($dir in $art,$app) {
    if ((Get-Item -LiteralPath $dir).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
}
$cache = if ($env:WAYU_SETUP_CACHE) { [IO.Path]::GetFullPath($env:WAYU_SETUP_CACHE) } else { Join-Path $art 'setup-cache' }
[void][IO.Directory]::CreateDirectory($cache)
if ((Get-Item -LiteralPath $cache).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected cache link.' }
$build = (New-Item -ItemType Directory -Path (Join-Path $art ('installer-' + [Guid]::NewGuid().ToString('N')))).FullName
function Get-WayuToolFile([string]$Name, [string]$Url, [string]$Digest) {
    $path = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $path)) {
        $temp = Join-Path $cache ([Guid]::NewGuid().ToString('N') + '.tmp')
        Invoke-WebRequest -Uri $Url -OutFile $temp -TimeoutSec 240
        if ((Get-FileHash -LiteralPath $temp).Hash -cne $Digest) { throw "Bad download for $Name." }
        Move-Item -LiteralPath $temp -Destination $path
    }
    if ((Get-Item -LiteralPath $path).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $path).Hash -cne $Digest) { throw "Bad dependency $Name." }
    return $path
}
$tools = Get-WayuToolFile 'inno.nupkg' 'https://api.nuget.org/v3-flatcontainer/tools.innosetup/6.7.3/tools.innosetup.6.7.3.nupkg' 'F780898E402FF80612CC8D9FCB8C6E02932BD1CB4C900FFDAA31F9341CFB49F4'
$language = Get-WayuToolFile 'ChineseSimplified.isl' 'https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_3/Files/Languages/Unofficial/ChineseSimplified.isl' '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278'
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
$iss = [IO.File]::ReadAllText($script)
foreach ($kind in 'Desktop','Vc') {
    $url = [regex]::Match($iss, "$kind"+"Url = '(https://(?:builds\.dotnet|download\.visualstudio)\.microsoft\.com/[^']+)'").Groups[1].Value
    $hash = [regex]::Match($iss, "$kind"+"Hash = '([0-9A-F]{64})'").Groups[1].Value
    if (!$url -or !$hash) { throw 'Expected pinned runtime downloads.' }
    $runtime = Get-WayuToolFile ($kind.ToLowerInvariant()+'.exe') $url $hash
    $sig = Get-AuthenticodeSignature -LiteralPath $runtime
    if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
        throw "Invalid Microsoft signature for $kind."
    }
}
$include = Join-Path $build 'files.iss'
$lines = foreach ($name in $WayuPackage) {
    $path = $name.Replace('/','\')
    $parent = [IO.Path]::GetDirectoryName($path)
    $dir = if ($parent) { '{app}\' + $parent } else { '{app}' }
    'Source: "' + (Join-Path $app $path) + '"; DestDir: "' + $dir + '"; Flags: ignoreversion'
}
Set-Content -LiteralPath $include -Value $lines -Encoding utf8BOM
$arguments = @('/Q',"/DWayuVersion=$version","/DOutput=$build","/DChinese=$language","/DFileList=$include")
# Separate staging-only build. No elevation, shortcuts, uninstaller, registry writes or runtime installation.
$testArgs = @('/DWayuCheck=1', "/DPrereqs=$cache")
if ($CheckDownloads) { $testArgs += '/DCheckDownloads=1' }
& $compiler @arguments @testArgs $script
if ($LASTEXITCODE) { throw 'Cannot build setup check.' }
$testFile = Join-Path $build 'TestSetup.exe'
$log = Join-Path $build 'check.log'
$check = Start-Process -FilePath $testFile -WindowStyle Hidden -Wait -PassThru -ArgumentList @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $log + '"'))
if ($check.ExitCode -ne 0) { throw "Setup test failed. See $log." }
Assert-WayuPackage -Folder (Join-Path $build 'test-install') -Zip $zip
Get-Content -LiteralPath $log | Where-Object {$_ -like '*Desktop needed:*'}
Write-Host 'Setup staging check passed. Extracted files match the Windows ZIP.'
& $compiler @arguments $script
if ($LASTEXITCODE) { throw 'Cannot build Windows installer.' }
$setup = Join-Path $build ([IO.Path]::GetFileName($target))
Assert-WayuSetup -Path $setup -Version $version
Move-Item -LiteralPath $setup -Destination $target -Force
Get-FileHash -LiteralPath $target
