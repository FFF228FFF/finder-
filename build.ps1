$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$raw = Join-Path $root 'raw'

function Read-JsonList([string]$name) {
    Get-Content (Join-Path $raw $name) -Raw -Encoding utf8 | ConvertFrom-Json
}

function Normalize-Phrase([string]$s) {
    if ([string]::IsNullOrWhiteSpace($s)) { return '' }
    # Приводим дефисы, подчёркивания и повторные пробелы к одиночному пробелу в нижнем регистре,
    # сохраняя буквы, цифры и эмодзи.
    $n = ($s.Trim().ToLowerInvariant() -replace '[-_\s]+', ' ').Trim()
    return $n
}

$rawPhraseList = [System.Collections.Generic.List[string]]::new()
foreach ($file in 'blocklist-nsfw.json', 'blocklist.json', 'words-poi.json') {
    foreach ($item in (Read-JsonList $file)) {
        $n = Normalize-Phrase "$item"
        if ($n.Length -gt 0) { $rawPhraseList.Add($n) }
    }
}
$phrases = @($rawPhraseList | Sort-Object -Unique)

$young = Read-JsonList 'words-young.json'

$harmRaw = Get-Content (Join-Path $raw 'harmful-combinations.ts') -Raw -Encoding utf8
$harmMatches = [regex]::Matches(
    $harmRaw,
    "pattern:\s*/([^\r\n/]+)/i,\s*type:\s*'(\w+)'",
    [System.Text.RegularExpressions.RegexOptions]::Singleline
)
$harmPatterns = @($harmMatches | ForEach-Object { $_.Groups[1].Value.Trim() } | Where-Object { $_.Length -gt 0 })

$out = [System.Collections.Generic.List[string]]::new()
$out.Add('# Запрещённые теги Civitai (github.com/civitai/civitai, src/utils/metadata/lists).')
$out.Add('# Автоматически собирается скриптом build.ps1 из каталога raw/.')
$out.Add('# [phrases] — точные слова/фразы (NSFW-блоклист, оскорбления, реальные люди);')
$out.Add('# остальные секции — регулярные выражения. Строки с # — комментарии.')

$out.Add('[phrases]')
foreach ($p in $phrases) { $out.Add($p) }

$out.Add('[young-nouns]')
foreach ($item in $young.nouns) {
    $v = "$item".Trim()
    if ($v.Length -gt 0) { $out.Add($v) }
}

$out.Add('[young-partial]')
foreach ($item in $young.partialNouns) {
    $v = "$item".Trim()
    if ($v.Length -gt 0) { $out.Add($v) }
}

$out.Add('[young-adjectives]')
foreach ($item in $young.adjectives) {
    $v = "$item".Trim()
    if ($v.Length -gt 0) { $out.Add($v) }
}

$out.Add('[harmful]')
foreach ($h in $harmPatterns) { $out.Add($h) }

$resDir = Join-Path $root 'Resources'
if (-not (Test-Path $resDir)) { New-Item -ItemType Directory -Path $resDir | Out-Null }
$targetPath = Join-Path $resDir 'BlockedTags.txt'
[System.IO.File]::WriteAllLines($targetPath, $out, [System.Text.UTF8Encoding]::new($false))
"Updated $targetPath ($($out.Count) lines: $($phrases.Count) phrases, $($harmPatterns.Count) harmful patterns)"
