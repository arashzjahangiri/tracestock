#Requires -Version 7
# Converts an article's Markdown into HTML that Medium's editor accepts on paste:
# tables become lists (Medium has no tables), Mermaid blocks become mermaid.ink PNG images.
# -PiecesFile also writes a JSON array of paste-sized pieces, because one big paste crashes Medium's
# editor. Paste each text piece into a fresh empty paragraph, or its first block merges into the last one.
param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$OutFile,
    [string]$PiecesFile = '', [int]$PieceSize = 3500)

function ConvertTo-Html([string]$s) { [Net.WebUtility]::HtmlEncode($s) }

function Format-Inline([string]$text) {
    $codes = [Collections.Generic.List[string]]::new()
    $text = [regex]::Replace($text, '`([^`]+)`', { param($m) $codes.Add($m.Groups[1].Value); "@@CODE$($codes.Count - 1)@@" })
    $text = ConvertTo-Html $text
    $text = [regex]::Replace($text, '\[([^\]]+)\]\(([^)]+)\)', '<a href="$2">$1</a>')
    $text = [regex]::Replace($text, '\*\*([^*]+)\*\*', '<strong>$1</strong>')
    $text = [regex]::Replace($text, '(?<![*\w])\*([^*]+)\*(?![*\w])', '<em>$1</em>')
    for ($i = 0; $i -lt $codes.Count; $i++) { $text = $text.Replace("@@CODE$i@@", "<code>$(ConvertTo-Html $codes[$i])</code>") }
    $text
}

function Get-MermaidUrl([string]$code) {
    $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($code)).Replace('+', '-').Replace('/', '_').TrimEnd('=')
    "https://mermaid.ink/img/$($b64)?type=png&bgColor=ffffff&width=1400"
}

# Each block: Kind (p, h, figure, list, pre, quote) and its Html.
$blocks = [Collections.Generic.List[object]]::new()
function Add-Block([string]$kind, [string]$html) { $blocks.Add([pscustomobject]@{ Kind = $kind; Html = $html }) }

$lines = (Get-Content $Path -Raw) -split "`r?`n"
$i = 0
while ($i -lt $lines.Count) {
    $line = $lines[$i]
    if ($line -match '^```(\w*)') {
        $lang = $Matches[1]; $buf = @(); $i++
        while ($i -lt $lines.Count -and $lines[$i] -notmatch '^```') { $buf += $lines[$i]; $i++ }
        $i++
        if ($lang -eq 'mermaid') { Add-Block 'figure' "<figure><img src=`"$(Get-MermaidUrl ($buf -join "`n"))`"></figure>" }
        # Medium splits a code block at an empty line, so empty lines carry one non-breaking space.
        else { Add-Block 'pre' "<pre><code>$((ConvertTo-Html ($buf -join "`n")) -replace '(?m)^$', '&nbsp;')</code></pre>" }
        continue
    }
    if ($line -match '^\|') {
        $rows = @()
        while ($i -lt $lines.Count -and $lines[$i] -match '^\|') { $rows += , (($lines[$i].Trim().Trim('|') -split '\|') | ForEach-Object { $_.Trim() }); $i++ }
        $head = $rows[0]; $body = $rows | Select-Object -Skip 2
        $items = foreach ($r in $body) {
            $rest = for ($c = 1; $c -lt $r.Count; $c++) {
                $v = $r[$c]; if ($v -notmatch '[.?!]$') { $v += '.' }
                "$(Format-Inline $head[$c]): $(Format-Inline $v)"
            }
            $first = Format-Inline $r[0]
            if ($first -notmatch '<strong>') { $first = "<strong>$first</strong>" }
            "<li>$first. $($rest -join ' ')</li>"
        }
        Add-Block 'list' "<ul>$($items -join '')</ul>"
        continue
    }
    if ($line -match '^(#{1,3}) (.+)$') {
        # Medium has two heading sizes: h1/h2 become its large heading, h4 its small one.
        $tag = @{ 1 = 'h1'; 2 = 'h2'; 3 = 'h4' }[$Matches[1].Length]
        Add-Block 'h' "<$tag>$(Format-Inline $Matches[2])</$tag>"; $i++; continue
    }
    if ($line -match '^> ?(.*)$') {
        $buf = @(); while ($i -lt $lines.Count -and $lines[$i] -match '^> ?(.*)$') { $buf += $Matches[1]; $i++ }
        Add-Block 'quote' "<blockquote>$(Format-Inline ($buf -join ' '))</blockquote>"; continue
    }
    # Medium restarts every numbered list at 1, so a list that starts later keeps its numbers as text.
    if ($line -match '^\s*(\d+)\. ' -and [int]$Matches[1] -ne 1) {
        while ($i -lt $lines.Count -and $lines[$i] -match '^\s*(\d+\.) (.+)$') {
            Add-Block 'p' "<p>$($Matches[1]) $(Format-Inline $Matches[2])</p>"; $i++
        }
        continue
    }
    if ($line -match '^(\s*)([-*]|\d+\.) ') {
        $tag = if ($line -match '^\s*\d+\. ') { 'ol' } else { 'ul' }
        $items = while ($i -lt $lines.Count -and $lines[$i] -match '^\s*([-*]|\d+\.) (.+)$') { "<li>$(Format-Inline $Matches[2])</li>"; $i++ }
        Add-Block 'list' "<$tag>$($items -join '')</$tag>"
        continue
    }
    if ($line.Trim() -eq '') { $i++; continue }
    $buf = @()
    while ($i -lt $lines.Count -and $lines[$i].Trim() -ne '' -and $lines[$i] -notmatch '^(#|```|\||> |\s*([-*]|\d+\.) )') { $buf += $lines[$i].Trim(); $i++ }
    Add-Block 'p' "<p>$(Format-Inline ($buf -join ' '))</p>"
}

[IO.File]::WriteAllText($OutFile, ($blocks.Html -join ''))
"wrote $OutFile ($(($blocks.Html -join '').Length) chars, $($blocks.Count) blocks)"

if ($PiecesFile) {
    # A figure is always its own piece; otherwise cut only after a paragraph, once the piece is big enough.
    $pieces = [Collections.Generic.List[string]]::new()
    $current = ''
    for ($b = 0; $b -lt $blocks.Count; $b++) {
        $block = $blocks[$b]
        if ($block.Kind -eq 'figure') {
            if ($current) { $pieces.Add($current); $current = '' }
            $pieces.Add($block.Html); continue
        }
        $current += $block.Html
        $next = if ($b + 1 -lt $blocks.Count) { $blocks[$b + 1] } else { $null }
        $safeCut = $block.Kind -eq 'p' -and $next -and $next.Kind -ne 'figure'
        if ($safeCut -and $current.Length -ge $PieceSize) { $pieces.Add($current); $current = '' }
    }
    if ($current) { $pieces.Add($current) }
    $pieces | ConvertTo-Json -AsArray | Set-Content $PiecesFile -Encoding utf8
    "wrote $PiecesFile ($($pieces.Count) pieces: $(($pieces | ForEach-Object Length) -join ', ') chars)"
}
