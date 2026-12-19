# This list is shared by the staging and ZIP checks. No recursive inclusion of a docs or media folder.
$WayuGuides = @(
    'README.md', 'LICENSE', 'CHANGELOG.md', 'docs/start.md', 'docs/chat.md', 'docs/voice.md',
    'docs/dictation.md', 'docs/privacy.md', 'docs/faq.md', 'docs/images/captions.svg', 'docs/images/routing.svg',
    'support/README.md', 'support/qq-group.txt', 'support/codes/qq.png', 'support/codes/alipay.png', 'support/codes/wechat.png'
)
$WayuPackage = $WayuGuides + @(
    'THIRD-PARTY.md', 'Wayu.exe', 'Wayu.dll', 'Wayu.deps.json', 'Wayu.runtimeconfig.json',
    'Clipper2Lib.dll', 'libSkiaSharp.dll', 'Microsoft.ML.OnnxRuntime.dll', 'NAudio.Core.dll',
    'NAudio.Wasapi.dll', 'onnxruntime_providers_shared.dll', 'onnxruntime_providers_shared.lib',
    'onnxruntime.dll', 'onnxruntime.lib', 'RapidOcrNet.dll', 'SkiaSharp.dll', 'System.Numerics.Tensors.dll',
    'licenses/Clipper2.txt', 'licenses/NAudio.txt', 'licenses/Numerics-Notices.txt', 'licenses/Numerics.txt',
    'licenses/ONNX-Notices.txt', 'licenses/ONNX-Runtime.txt', 'licenses/RapidOcrNet.txt',
    'licenses/PaddleOCR.txt', 'licenses/PaddleOCR-Notice.txt', 'licenses/Silero.txt',
    'licenses/SkiaSharp-Notices.txt', 'licenses/SkiaSharp.txt',
    'Microsoft.Windows.SDK.NET.dll', 'WinRT.Runtime.dll', 'SharpGen.Runtime.dll', 'SharpGen.Runtime.COM.dll',
    'Vortice.Direct3D11.dll', 'Vortice.DirectX.dll', 'Vortice.DXGI.dll', 'Vortice.Mathematics.dll',
    'licenses/WindowsSdk.rtf', 'licenses/CsWinRT.txt', 'licenses/SharpGenTools.txt',
    'licenses/Vortice.Windows.txt', 'licenses/Vortice.Mathematics.txt',
    'models/silero_vad.onnx', 'models/zh.onnx', 'models/zh.txt'
)
function Assert-WayuSetup {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string] $Version)
    $file = Get-Item -LiteralPath $Path
    if ($file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or $file.Name -cne "Wayu-$Version-Setup.exe" -or
        $file.VersionInfo.ProductVersion.Trim() -cne $Version -or $file.VersionInfo.FileVersion.Trim() -cne "$Version.0") {
        throw 'Unexpected installer filename or version.'
    }
}
function Assert-WayuPackage {
    param([Parameter(Mandatory)][string] $Folder, [string] $Zip)
    $paths = @(Get-ChildItem -LiteralPath $Folder -Recurse -Force | ForEach-Object {
        if ($_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected package link.' }
        if (!$_.PSIsContainer) { [IO.Path]::GetRelativePath($Folder, $_.FullName).Replace('\','/') }
    })
    if (Compare-Object -CaseSensitive $WayuPackage $paths) { throw 'Package differs from the exact list in Package.ps1.' }
    if (!$Zip) { return }
    $archive = [IO.Compression.ZipFile]::OpenRead($Zip)
    try {
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $archive.Entries) {
            $name = $entry.FullName
            if (!$seen.Add($name) -or $name -cnotin $WayuPackage) { throw 'Unexpected or duplicate ZIP entry.' }
            $original = Get-Item -LiteralPath (Join-Path $Folder $name)
            if ($entry.Length -ne $original.Length) { throw "ZIP length mismatch for $name." }
            $stream = $entry.Open()
            try { $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
            finally { $stream.Dispose() }
            if ($digest -cne (Get-FileHash -LiteralPath $original.FullName).Hash) { throw "ZIP content mismatch for $name." }
        }
        if ($seen.Count -ne $WayuPackage.Count) { throw 'The ZIP is incomplete.' }
    } finally { $archive.Dispose() }
}
