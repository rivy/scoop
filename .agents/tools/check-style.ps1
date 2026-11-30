<#
.SYNOPSIS
Check (and optionally fix) this repository's text-file style rules.

.DESCRIPTION
Mirrors the 'Style constraints for non-binary project files' block of `test/00-Project.Tests.ps1`
without needing Pester, and works under both Windows PowerShell 5.1 and PowerShell 7+.

Rules: valid UTF-8; no UTF-8 BOM; file ends with a newline; CRLF newlines only; no trailing whitespace;
leading whitespace is spaces only (makefiles excepted). Files under `.git/` and `vendor/`,
`*.exe`, `*.zip`, empty files, and files containing NUL bytes (binary) are skipped.

Inputs:
  -Path <path...>  files and/or directories to check (directories are expanded recursively)
  -Changed         check only files changed vs. HEAD plus untracked (non-ignored) files
  (neither)        check all tracked + untracked (non-ignored) files, per `git ls-files`
  -Fix             rewrite violating files in place: strip BOM, normalize to CRLF, trim
                   trailing whitespace, add a final newline (TAB indentation is reported only).
                   Files that are not valid UTF-8 are reported and NEVER rewritten (decoding them
                   as UTF-8 would destroy their non-ASCII bytes).

Outputs: one line per violation (`<path>:<line>: <rule>`) and a summary line.
Exit code: 0 if no violations remain; 1 otherwise, or if a path or git query fails.
Permissions: read-only unless -Fix is given (then writes only to the violating files).

Note: unlike this tool, the Pester test also scans git-ignored files (e.g. build output in
`supporting/shimexe/obj/`), so it can report violations this tool deliberately ignores.

.EXAMPLE
.agents\tools\check-style.ps1 -Changed
.EXAMPLE
.agents\tools\check-style.ps1 docs .agents -Fix
#>
param(
    [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
    [string[]] $Path,
    [switch] $Changed,
    [switch] $Fix
)

$repoRoot = & git rev-parse --show-toplevel 2>$null
if (-not $repoRoot) { throw 'check-style: not inside a git repository' }
$repoRoot = [System.IO.Path]::GetFullPath(($repoRoot -replace '/', '\'))

function Get-GitPathList {
    param([string[]] $GitArgument)
    $raw = & git -C $repoRoot @GitArgument
    # a failed query must not look like "no files, no violations"
    if ($LASTEXITCODE -ne 0) { throw "check-style: git $($GitArgument -join ' ') failed (exit $LASTEXITCODE)" }
    $list = @()
    if ($raw) {
        $list = @(([string]::Join("`n", @($raw))) -split "`0" | Where-Object { $_ -and $_.Trim() } | ForEach-Object { $_.Trim() })
    }
    $list
}

$candidates = @()
if ($Path) {
    foreach ($p in $Path) {
        if (-not (Test-Path -LiteralPath $p)) { throw "check-style: no such path: $p" }
        $item = Get-Item -LiteralPath $p -Force
        if ($item.PSIsContainer) {
            $candidates += @(Get-ChildItem -LiteralPath $item.FullName -Recurse -Force | Where-Object { -not $_.PSIsContainer } | ForEach-Object { $_.FullName })
        } else {
            $candidates += $item.FullName
        }
    }
} else {
    if ($Changed) {
        $relative = @(Get-GitPathList -GitArgument @('diff', '--name-only', '-z', 'HEAD')) + @(Get-GitPathList -GitArgument @('ls-files', '-z', '--others', '--exclude-standard'))
    } else {
        $relative = @(Get-GitPathList -GitArgument @('ls-files', '-z', '--cached', '--others', '--exclude-standard'))
    }
    $candidates = @($relative | ForEach-Object { Join-Path -Path $repoRoot -ChildPath ($_ -replace '/', '\') })
}

$excludePattern = '^(\.git|vendor)\\|\.(exe|zip)$'
# strict: throws on invalid bytes instead of silently substituting U+FFFD
$utf8NoBom = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false, $true

$checked = 0
$skipped = 0
$violations = 0
$fixedFiles = 0

foreach ($full in ($candidates | Sort-Object -Unique)) {
    if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
    $full = [System.IO.Path]::GetFullPath($full)
    $rel = $full
    if ($full.StartsWith($repoRoot + '\', [System.StringComparison]::OrdinalIgnoreCase)) { $rel = $full.Substring($repoRoot.Length + 1) }
    if ($rel -imatch $excludePattern) { $skipped++; continue }

    $bytes = [System.IO.File]::ReadAllBytes($full)
    if ($bytes.Length -eq 0 -or ([Array]::IndexOf($bytes, [byte]0) -ge 0)) { $skipped++; continue }
    $checked++

    $problems = @()
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    if ($hasBom) { $problems += "${rel}:1: leading UTF-8 BOM" }

    $text = $null
    try { $text = $utf8NoBom.GetString($bytes) } catch { $text = $null }
    if ($null -eq $text) {
        Write-Output "${rel}: not valid UTF-8 (never rewritten; convert it by hand)"
        $violations++
        continue
    }
    if ($hasBom) { $text = $text.Substring(1) }

    if (-not $text.EndsWith("`n")) { $problems += "${rel}: does not end with a newline" }
    if ([regex]::IsMatch($text, "(?<!`r)`n|`r(?!`n)")) { $problems += "${rel}: non-CRLF newline(s)" }

    $lines = [regex]::Split($text, "`r`n|`n|`r")
    $isMakefile = ((Split-Path -Path $full -Leaf) -match '^[Mm]akefile')
    for ($i = 0; $i -lt $lines.Length; $i++) {
        if ($lines[$i] -match '\s+$') { $problems += "${rel}:$($i + 1): trailing whitespace" }
        if ((-not $isMakefile) -and ($lines[$i] -notmatch '^[ ]*(\S|$)')) { $problems += "${rel}:$($i + 1): TAB in leading whitespace" }
    }

    if ($problems.Count -eq 0) { continue }

    if ($Fix) {
        $body = [regex]::Replace($text, "`r`n|`n|`r", "`n")
        $body = [regex]::Replace($body, '[ \t\f\v]+(?=\n|$)', '')
        if (-not $body.EndsWith("`n")) { $body += "`n" }
        $body = $body.Replace("`n", "`r`n")
        [System.IO.File]::WriteAllBytes($full, $utf8NoBom.GetBytes($body))
        $fixedFiles++
        $problems = @($problems | Where-Object { $_ -match 'TAB in leading whitespace' })
    }

    foreach ($problem in $problems) { Write-Output $problem }
    $violations += $problems.Count
}

$summary = "check-style: $checked file(s) checked, $skipped skipped, $violations violation(s)"
if ($Fix) { $summary += ", $fixedFiles file(s) rewritten" }
Write-Output $summary
if ($violations -gt 0) { exit 1 }
exit 0
