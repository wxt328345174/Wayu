$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$folder = New-Item -Path (Join-Path $root 'models') -ItemType Directory -Force
$file = Join-Path $folder.FullName 'zh.onnx'
$expected = '5825fc7ebf84ae7a412be049820b4d86d77620f204a041697b0494669b1742c5'
if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $expected) {
    $tmp = "$file.part"
    Invoke-WebRequest -UseBasicParsing -Uri 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv5/rec/ch_PP-OCRv5_rec_mobile.onnx' -OutFile $tmp
    if ((Get-FileHash -LiteralPath $tmp).Hash -ne $expected) { throw 'Unexpected OCR model SHA-256.' }
    Move-Item -LiteralPath $tmp -Destination $file -Force
}
# The pinned model's last metadata field is a UTF-8, newline-delimited CTC alphabet.
$bytes = [IO.File]::ReadAllBytes($file)
$start = [Text.Encoding]::ASCII.GetString($bytes).LastIndexOf('character', [StringComparison]::Ordinal) + 13
if ($start -ne 16557295 -or $bytes.Length -ne 16631306) { throw 'Unexpected ONNX metadata.' }
$dict = [Text.Encoding]::UTF8.GetString($bytes, $start, $bytes.Length - $start)
if ($dict.Split([char]10).Count -ne 18383) { throw 'Unexpected vocabulary.' }
[IO.File]::WriteAllText((Join-Path $folder.FullName 'zh.txt'), $dict, [Text.UTF8Encoding]::new($false))
if ((Get-FileHash -LiteralPath (Join-Path $folder.FullName 'zh.txt')).Hash -ne '17665d27ed39f0deb82007859992d626d3105d0ee4578c120b7c72138dc04d05') {
    throw 'Unexpected embedded character table SHA-256.'
}
Write-Output 'PP-OCRv5 Chinese mobile model ready.'

# Use only the 16 kHz-capable ONNX model from the pinned Silero wheel. No Python runtime required.
$vad = Join-Path $folder.FullName 'silero_vad.onnx'
$vadHash = 'f6f4407b41e05e277e7f5cfd9b9ae957b1dfe763c6076a934734c0b448e09b31'
if (-not (Test-Path -LiteralPath $vad) -or (Get-FileHash -LiteralPath $vad).Hash -ne $vadHash) {
    $wheel = Join-Path $folder.FullName ([IO.Path]::GetRandomFileName())
    $part = "$wheel.onnx"
    try {
        Invoke-WebRequest -Uri 'https://files.pythonhosted.org/packages/45/e4/5b8e7edbd7dd64c56a5f2b6794cef3479a9cf6953cd369386a94e5a45f21/silero_vad-6.3-py3-none-any.whl' -OutFile $wheel
        if ((Get-FileHash -LiteralPath $wheel).Hash -ne '4ac390372ab796e13051684f3f61bb87e2ee49ed947626285f4d55a19e6a3b90') {
            throw 'Unexpected Silero package SHA-256.'
        }
        $archive = [IO.Compression.ZipFile]::OpenRead($wheel)
        try {
            $entry = $archive.GetEntry('silero_vad/data/silero_vad.onnx')
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $part)
        } finally { $archive.Dispose() }
        if ((Get-FileHash -LiteralPath $part).Hash -ne $vadHash) { throw 'Unexpected Silero model SHA-256.' }
        Move-Item -LiteralPath $part -Destination $vad -Force
    } finally {
        Remove-Item -LiteralPath $wheel,$part -ErrorAction SilentlyContinue
    }
}
Write-Output 'Silero VAD 6.3 ready.'
