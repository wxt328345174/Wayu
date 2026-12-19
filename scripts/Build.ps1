$ErrorActionPreference = 'Stop'
. "$PSScriptRoot\Package.ps1"
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    & "$PSScriptRoot\Get-Models.ps1"
    dotnet restore Wayu.slnx --locked-mode
    if ($LASTEXITCODE) { throw 'Package restore failed.' }
    dotnet test Wayu.slnx --no-restore --configuration Release --nologo
    if ($LASTEXITCODE) { throw 'Tests failed.' }
    $artifacts = New-Item -ItemType Directory -Path (Join-Path $root 'artifacts') -Force
    if ($artifacts.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected artifacts link.' }
    $out = Join-Path $artifacts.FullName 'Wayu'
    $props = ([xml](Get-Content -LiteralPath 'Directory.Build.props' -Raw)).Project.PropertyGroup
    $version = $props.Version
    if ($version -cnotmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw 'Expected X.Y.Z.' }
    $revision = if (Test-Path -LiteralPath '.git') { git rev-parse --verify HEAD }
    $tested = Join-Path $root 'tests\Wayu.Tests\bin\Release' $props.TargetFramework $props.RuntimeIdentifier
    $zip = Join-Path $artifacts.FullName "Wayu-$version-$($props.RuntimeIdentifier).zip"
    $staging = Join-Path $artifacts.FullName ('publish-' + [Guid]::NewGuid().ToString('N'))
    dotnet publish src\Wayu\Wayu.csproj --no-build --no-restore -c Release --self-contained false -p:CopyOutputSymbolsToPublishDirectory=false -o $staging
    if ($LASTEXITCODE) { throw 'Publish failed.' }
    & "$PSScriptRoot\Assert-WayuManifest.ps1" -Path "$staging\Wayu.exe" -ExpectedVersion $version
    foreach ($name in 'Wayu.exe','Wayu.dll') {
        $file = Get-Item -LiteralPath (Join-Path $staging $name)
        if ($file.VersionInfo.FileVersion -cne "$version.0" -or $file.VersionInfo.ProductVersion.Split('+')[0] -cne $version) {
            throw "Unexpected version in $name. Expected $version."
        }
        if ($revision -and $file.VersionInfo.ProductVersion -cne "$version+$revision") {
            throw "The tested $name does not match HEAD."
        }
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $tested $name)).Hash) {
            throw "Published $name differs from the tested build."
        }
    }

    # The WinRT projection must support the Windows 11 capture border API.
    foreach ($name in 'Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll') {
        if ((Get-FileHash -LiteralPath (Join-Path $staging $name)).Hash -ne (Get-FileHash -LiteralPath (Join-Path $tested $name)).Hash) {
            throw "Published $name differs from the tested Windows SDK."
        }
    }
    $nuget = (Get-Content -LiteralPath 'src\Wayu\obj\project.assets.json' -Raw -Encoding UTF8 | ConvertFrom-Json).packageFolders.PSObject.Properties.Name | Select-Object -First 1
    $licenses = New-Item -Path (Join-Path $staging 'licenses') -ItemType Directory -Force
    $files = @{
        'microsoft.ml.onnxruntime\1.29.0\LICENSE' = 'ONNX-Runtime.txt'
        'microsoft.ml.onnxruntime\1.29.0\ThirdPartyNotices.txt' = 'ONNX-Notices.txt'
        'system.numerics.tensors\9.0.0\LICENSE.TXT' = 'Numerics.txt'
        'system.numerics.tensors\9.0.0\THIRD-PARTY-NOTICES.TXT' = 'Numerics-Notices.txt'
        'skiasharp\3.119.1\LICENSE.txt' = 'SkiaSharp.txt'
        'skiasharp.nativeassets.win32\3.119.1\THIRD-PARTY-NOTICES.txt' = 'SkiaSharp-Notices.txt'
        'clipper2\2.0.0\License.txt' = 'Clipper2.txt'
    }
    foreach ($entry in $files.GetEnumerator()) {
        Copy-Item -LiteralPath (Join-Path $nuget $entry.Key) -Destination (Join-Path $licenses.FullName $entry.Value)
    }
    Copy-Item -LiteralPath 'third_party\NAudio\LICENSE' -Destination (Join-Path $licenses.FullName 'NAudio.txt')

    $graphicsLicenses = @{
        'third_party\WindowsSdk\LICENSE' = 'WindowsSdk.rtf'
        'third_party\CsWinRT\LICENSE' = 'CsWinRT.txt'
        'third_party\SharpGenTools\LICENSE' = 'SharpGenTools.txt'
        'third_party\VorticeWindows\LICENSE' = 'Vortice.Windows.txt'
        'third_party\VorticeMathematics\LICENSE' = 'Vortice.Mathematics.txt'
    }
    foreach ($entry in $graphicsLicenses.GetEnumerator()) {
        Copy-Item -LiteralPath $entry.Key -Destination (Join-Path $licenses.FullName $entry.Value)
    }
    $guideRoot = if (Test-Path -LiteralPath 'public' -PathType Container) { Join-Path $root 'public' } else { $root }
    foreach ($document in $WayuGuides) {
        $destination = Join-Path $staging $document
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        $sourceRoot = if ($document -eq 'CHANGELOG.md') { $root } else { $guideRoot }
        Copy-Item -LiteralPath (Join-Path $sourceRoot $document) -Destination $destination
    }
    $heading = Select-String -LiteralPath (Join-Path $staging 'CHANGELOG.md') -Pattern '^## ' | Select-Object -First 1
    if ($heading.Line -cne "## $version") { throw 'Release notes do not match the build version.' }
    Copy-Item -LiteralPath 'THIRD-PARTY.md' -Destination $staging
    foreach ($model in 'zh.onnx','zh.txt','silero_vad.onnx') {
        if ((Get-FileHash -LiteralPath "$staging\models\$model").Hash -ne (Get-FileHash -LiteralPath "models\$model").Hash) {
            throw "Missing or invalid model file $model."
        }
    }
    foreach ($component in 'Silero','RapidOcrNet','PaddleOCR') {
        if ((Get-FileHash -LiteralPath "$staging\licenses\$component.txt").Hash -ne (Get-FileHash -LiteralPath "third_party\$component\LICENSE").Hash) {
            throw "Missing or invalid $component license."
        }
    }
    Assert-WayuPackage -Folder $staging
    if ((Resolve-Path -LiteralPath $staging).Path -ne $staging -or
        (Get-Item -LiteralPath $staging).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected staging path.' }
    $candidate = "$staging.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($staging, $candidate)
    Assert-WayuPackage -Folder $staging -Zip $candidate
    Move-Item -LiteralPath $candidate -Destination $zip -Force
    $prior = $null
    if (Test-Path -LiteralPath $out) {
        $prior = Join-Path $artifacts.FullName "previous-$(Get-Date -Format 'yyyyMMdd-HHmmss')-before-$version"
        if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($prior)) -ne $artifacts.FullName) { throw 'Unexpected backup path.' }
        if (Test-Path -LiteralPath $prior) { throw 'Backup path already exists.' }
        if ((Resolve-Path -LiteralPath $out).Path -ne $out -or
            (Get-Item -LiteralPath $out).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected output path.' }
        try { Move-Item -LiteralPath $out -Destination $prior }
        catch [System.IO.IOException] {
            Write-Warning 'Existing output is busy. The ZIP and the new build are available without interrupting the running app.'
            Write-Output "$staging\Wayu.exe"
            Get-FileHash -LiteralPath $zip
            return
        }
        Write-Output "Backup: $prior"
    }
    try { Move-Item -LiteralPath $staging -Destination $out }
    catch {
        if ($prior -and !(Test-Path -LiteralPath $out) -and (Resolve-Path -LiteralPath $prior).Path -eq $prior) {
            Move-Item -LiteralPath $prior -Destination $out
        }
        throw
    }
    Write-Output "$out\Wayu.exe"
    Get-FileHash -LiteralPath $zip
} finally {
    Pop-Location
}
