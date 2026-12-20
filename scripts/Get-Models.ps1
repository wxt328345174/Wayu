$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$folder = New-Item -Path (Join-Path $root 'models') -ItemType Directory -Force
$file = Join-Path $folder.FullName 'zh.onnx'
$expected = '6f327246b50388f3c176ae304bd95767ea6dc0c9ae92153ef8cbe210b3c14884'
if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -LiteralPath $file).Hash -ne $expected) {
    $tmp = "$file.part"
    Invoke-WebRequest -UseBasicParsing -Uri 'https://www.modelscope.cn/models/RapidAI/RapidOCR/resolve/v3.10.0/onnx/PP-OCRv6/rec/PP-OCRv6_rec_small.onnx' -OutFile $tmp
    if ((Get-FileHash -LiteralPath $tmp).Hash -ne $expected) { throw 'Unexpected OCR model SHA-256.' }
    Move-Item -LiteralPath $tmp -Destination $file -Force
}
# The pinned model's last metadata field is a UTF-8, newline-delimited CTC alphabet.
$bytes = [IO.File]::ReadAllBytes($file)
$start = [Text.Encoding]::ASCII.GetString($bytes).LastIndexOf('character', [StringComparison]::Ordinal) + 13
if ($start -ne 21159437 -or $bytes.Length -ne 21234383) { throw 'Unexpected ONNX metadata.' }
$dict = [Text.Encoding]::UTF8.GetString($bytes, $start, $bytes.Length - $start)
if ($dict.Split([char]10).Count -ne 18708) { throw 'Unexpected vocabulary.' }
[IO.File]::WriteAllText((Join-Path $folder.FullName 'zh.txt'), $dict, [Text.UTF8Encoding]::new($false))
if ((Get-FileHash -LiteralPath (Join-Path $folder.FullName 'zh.txt')).Hash -ne 'f7aa897ca828a4c7c9e2739c30f9161a33306d532f020bcdb91dcfb664a5507e') {
    throw 'Unexpected embedded character table SHA-256.'
}
Write-Output 'PP-OCRv6 multilingual small model ready.'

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
