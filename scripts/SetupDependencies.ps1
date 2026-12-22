# The only network access for prerequisites is on the packaging machine.
# The same pinned bytes go into Setup and the portable offline kit.
$WayuRuntimes = @(
    [pscustomobject]@{
        Kind = 'Desktop'
        Name = 'desktop.exe'
        ZipPath = 'runtimes/windowsdesktop-runtime-10.0.16-win-x64.exe'
        Url = 'https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/10.0.16/windowsdesktop-runtime-10.0.16-win-x64.exe'
        Hash = 'CB64D47D25E65B95D9A33ACACABC8742BF432DB2CC687E0642765566FC3A3FD3'
    }
    [pscustomobject]@{
        Kind = 'Vc'
        Name = 'vc.exe'
        ZipPath = 'runtimes/VC_redist.x64.exe'
        Url = 'https://download.visualstudio.microsoft.com/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835/VC_redist.x64.exe'
        Hash = '7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835'
    }
)

function Get-WayuSetupCache([string] $Artifacts) {
    $cache = if ($env:WAYU_SETUP_CACHE) { [IO.Path]::GetFullPath($env:WAYU_SETUP_CACHE) } else { Join-Path $Artifacts 'setup-cache' }
    $folder = [IO.Directory]::CreateDirectory($cache)
    if ($folder.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected cache link.' }
    return $folder.FullName
}

function Get-WayuToolFile([string] $Cache, [string] $Name, [string] $Url, [string] $Digest) {
    $path = Join-Path $Cache $Name
    if (!(Test-Path -LiteralPath $path)) {
        $temp = Join-Path $Cache ([Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            Invoke-WebRequest -Uri $Url -OutFile $temp -TimeoutSec 240 -ErrorAction Stop
            if ((Get-FileHash -LiteralPath $temp).Hash -cne $Digest) { throw "Bad download for $Name." }
            [IO.File]::Move($temp, $path)
        } finally {
            if (Test-Path -LiteralPath $temp -PathType Leaf) { Remove-Item -LiteralPath $temp }
        }
    }
    $file = Get-Item -LiteralPath $path -Force
    if ($file.PSIsContainer -or $file.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or
        (Get-FileHash -LiteralPath $path).Hash -cne $Digest) { throw "Bad dependency $Name." }
    return $path
}

function Get-WayuRuntimeFiles([string] $Cache) {
    $paths = @{}
    foreach ($item in $WayuRuntimes) {
        $path = Get-WayuToolFile $Cache $item.Name $item.Url $item.Hash
        $sig = Get-AuthenticodeSignature -LiteralPath $path
        if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
            throw "Invalid Microsoft signature for $($item.Kind)."
        }
        $paths[$item.Kind] = $path
    }
    return $paths
}
