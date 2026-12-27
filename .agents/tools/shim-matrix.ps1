<#
.SYNOPSIS
Run a behavior matrix against the fork's `shim.exe` (and `shimgen.exe`) in a throwaway directory.

.DESCRIPTION
Copies the shim binary into a scratch directory, writes `.shim` configs, and runs each case
with an exact command line and a controlled environment (inherited SHIM_* variables are
cleared unless a case sets them). Each case compares the observed behavior with the
*desired* behavior from `docs/shim-strategy.mkd`:

  PASS    desired behavior observed
  FAIL    desired behavior not observed (regression or new bug)
  KNOWN   documented, not-yet-fixed issue still present (see the finding number)
  FIXED?  a KNOWN issue now behaves as desired -- update `docs/shim-strategy.mkd`
  SKIP    case not applicable here (e.g. 32-bit OS, missing shimgen.exe)

Inputs:
  -ShimExe <path>     shim under test (default: supporting\shimexe\shim.exe)
  -ShimGenExe <path>  shimgen under test (default: supporting\shimexe\shimgen.exe)
  -WorkDir <path>     parent for the scratch directory (default: $env:TEMP; created if missing);
                      a new, uniquely named subdirectory is always created inside it, and only
                      that subdirectory is ever written to or removed
  -Keep               keep the scratch subdirectory afterwards

Outputs: one line per case plus a summary. Exit code: number of FAIL results (0 = no regressions).
Permissions: writes/removes only its own new subdirectory of -WorkDir; runs the shim against %SystemRoot%\System32\cmd.exe.

.EXAMPLE
.agents\tools\shim-matrix.ps1
.EXAMPLE
.agents\tools\shim-matrix.ps1 -ShimExe supporting\shims\rivy\shim.exe -Keep
#>
param(
    [string] $ShimExe,
    [string] $ShimGenExe,
    [string] $WorkDir,
    [switch] $Keep
)

$repoRoot = Split-Path -Path (Split-Path -Path (Split-Path -Path $MyInvocation.MyCommand.Path -Parent) -Parent) -Parent
if (-not $ShimExe) { $ShimExe = Join-Path -Path $repoRoot -ChildPath 'supporting\shimexe\shim.exe' }
if (-not $ShimGenExe) { $ShimGenExe = Join-Path -Path $repoRoot -ChildPath 'supporting\shimexe\shimgen.exe' }
if (-not (Test-Path -LiteralPath $ShimExe -PathType Leaf)) { throw "shim-matrix: shim not found: $ShimExe" }
$ShimExe = (Resolve-Path -LiteralPath $ShimExe).Path

# always work in a brand-new subdirectory, so cleanup can never remove anything pre-existing
if (-not $WorkDir) { $WorkDir = [System.IO.Path]::GetTempPath() }
if (-not (Test-Path -LiteralPath $WorkDir -PathType Container)) { $null = New-Item -ItemType Directory -Path $WorkDir -ErrorAction Stop }
$parentDir = (Resolve-Path -LiteralPath $WorkDir -ErrorAction Stop).ProviderPath
$scratchDir = Join-Path -Path $parentDir -ChildPath ('shim-matrix.' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratchDir -ErrorAction Stop  # no -Force: fail if it exists

$cmdExe = Join-Path -Path $env:SystemRoot -ChildPath 'System32\cmd.exe'
$utf8NoBom = New-Object -TypeName System.Text.UTF8Encoding -ArgumentList $false
$results = New-Object -TypeName System.Collections.ArrayList

function Initialize-ShimFixture {
    # copy the shim as <Name>.exe and write the older-style <Name>.shim (unless $Config is $null); returns the exe path
    # * so most cases also cover backward compatibility; case 9b covers the primary <Name>.exe.shim-config
    # NOTE: $Config is untyped on purpose; a [string] parameter would turn $null into ''
    param([string] $Name, $Config)
    $exe = Join-Path -Path $scratchDir -ChildPath "$Name.exe"
    Copy-Item -LiteralPath $ShimExe -Destination $exe -Force
    if ($null -ne $Config) {
        [System.IO.File]::WriteAllText((Join-Path -Path $scratchDir -ChildPath "$Name.shim"), $Config, $utf8NoBom)
    }
    $exe
}

function Invoke-ShimProcess {
    # run with an exact argument string; SHIM_* cleared, then $Environment applied
    param([string] $FilePath, [string] $Arguments, [hashtable] $Environment)
    $psi = New-Object -TypeName System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $psi.WorkingDirectory = $scratchDir
    $inherited = @($psi.EnvironmentVariables.Keys | Where-Object { $_ -like 'SHIM_*' })
    foreach ($name in $inherited) { $psi.EnvironmentVariables.Remove($name) }
    if ($Environment) { foreach ($key in $Environment.Keys) { $psi.EnvironmentVariables[$key] = [string]$Environment[$key] } }
    $process = [System.Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEnd()
    $stderr = $process.StandardError.ReadToEnd()
    $process.WaitForExit()
    New-Object -TypeName psobject -Property @{ ExitCode = $process.ExitCode; StdOut = $stdout; StdErr = $stderr }
}

function Add-Result {
    # record a case; $Known names the documented finding that explains a failure, if any
    param([string] $Case, [bool] $Ok, [string] $Detail, [string] $Known)
    $status = 'PASS'
    if ($Known) { if ($Ok) { $status = 'FIXED?' } else { $status = 'KNOWN' } }
    elseif (-not $Ok) { $status = 'FAIL' }
    if ($Known) { $Detail = "$Detail [$Known]" }
    $null = $results.Add((New-Object -TypeName psobject -Property @{ Status = $status; Case = $Case; Detail = $Detail }))
}

function Add-Skip {
    param([string] $Case, [string] $Detail)
    $null = $results.Add((New-Object -TypeName psobject -Property @{ Status = 'SKIP'; Case = $Case; Detail = $Detail }))
}

function Get-OneLine {
    # collapse whitespace and truncate, for one-line result details
    param([string] $Text, [int] $Max = 160)
    $line = (($Text -replace '\s+', ' ').Trim())
    if ($line.Length -gt $Max) { $line = $line.Substring(0, $Max) + '...' }
    $line
}

# 1. unquoted absolute path (fork format) + exit code pass-through
$exe = Initialize-ShimFixture -Name 'abs' -Config "path = $cmdExe`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '/c exit 7'
Add-Result -Case 'unquoted absolute path; exit code passes through' -Ok ($r.ExitCode -eq 7) -Detail "exit=$($r.ExitCode)"

# 2. quoted absolute path (upstream format)
$exe = Initialize-ShimFixture -Name 'quoted' -Config "path = `"$cmdExe`"`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '/c exit 7'
Add-Result -Case 'quoted absolute path (upstream .shim format)' -Ok ($r.ExitCode -eq 7) -Detail (Get-OneLine -Text "exit=$($r.ExitCode) $($r.StdErr)" -Max 120) -Known 'shim-strategy finding 1'

# 3. relative path, resolved against the shim's own directory
if ([System.IO.Path]::GetPathRoot($scratchDir) -ieq [System.IO.Path]::GetPathRoot($cmdExe)) {
    $fromUri = New-Object -TypeName System.Uri -ArgumentList ($scratchDir.TrimEnd('\') + '\')
    $toUri = New-Object -TypeName System.Uri -ArgumentList $cmdExe
    $relativePath = [System.Uri]::UnescapeDataString($fromUri.MakeRelativeUri($toUri).ToString()) -replace '/', '\'
    $exe = Initialize-ShimFixture -Name 'rel' -Config "path = $relativePath`r`n"
    $r = Invoke-ShimProcess -FilePath $exe -Arguments '/c exit 3'
    Add-Result -Case "relative path ($relativePath)" -Ok ($r.ExitCode -eq 3) -Detail "exit=$($r.ExitCode)"
} else {
    Add-Skip -Case 'relative path' -Detail 'scratch dir and %SystemRoot% are on different drives'
}

# 4. fixed args come first; caller's argument text passes through verbatim
$exe = Initialize-ShimFixture -Name 'args' -Config "path = $cmdExe`r`nargs = /d`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '/c echo "a  b" c\'
$out = $r.StdOut.Trim()
Add-Result -Case 'args prefix + verbatim pass-through' -Ok ($out -eq '"a  b" c\') -Detail "stdout=[$out]"

# 5. --shimgen-* flags are consumed, not passed to the target
$exe = Initialize-ShimFixture -Name 'flags' -Config "path = $cmdExe`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '--shimgen-log /c echo hi'
$ok = ($r.StdOut -match 'shim: target command') -and ($r.StdOut -match '(?m)^hi\s*$') -and ($r.StdOut -notmatch 'target command.*--shimgen')
Add-Result -Case '--shimgen-log logs and is stripped' -Ok $ok -Detail (Get-OneLine -Text $r.StdOut)

$r = Invoke-ShimProcess -FilePath $exe -Arguments '--SHIMGEN-NOOP /c exit 9'
Add-Result -Case '--shimgen-noop (case-insensitive) does not run target' -Ok (($r.ExitCode -eq 0) -and ($r.StdOut -match 'shim: target command')) -Detail "exit=$($r.ExitCode)"

$r = Invoke-ShimProcess -FilePath $exe -Arguments '--shimgen-help'
$ok = ($r.ExitCode -eq 0) -and ($r.StdOut -match '(?m)^Usage: flags ') -and ($r.StdOut -match ('(?m)^  path = ' + [regex]::Escape($cmdExe) + '\s*$'))
Add-Result -Case '--shimgen-help shows usage and the actual config' -Ok $ok -Detail "exit=$($r.ExitCode)"

# 5b. `--shim-*` spellings, and `--shimgen-dry-run` (same as noop) listing the SHIM_* variables the target gets
$r = Invoke-ShimProcess -FilePath $exe -Arguments '--shim-dry-run /c exit 9'
$ok = ($r.ExitCode -eq 0) -and ($r.StdOut -match 'shim: target command') -and ($r.StdOut -match ('SHIM_\* variable\s+: SHIM_TARGET=' + [regex]::Escape($cmdExe))) -and ($r.StdOut -match 'SHIM_\* variable\s+: SHIM_DEPTH_flags_[0-9A-F]{8}=1')
Add-Result -Case '--shim-dry-run does not run target; lists SHIM_* variables' -Ok $ok -Detail (Get-OneLine -Text "exit=$($r.ExitCode) $($r.StdOut)")

$r = Invoke-ShimProcess -FilePath $exe -Arguments '--shim-help'
Add-Result -Case '--shim-help (short spelling)' -Ok (($r.ExitCode -eq 0) -and ($r.StdOut -match '(?m)^Usage: flags ')) -Detail "exit=$($r.ExitCode)"

# 6. SHIM_* set for the target in a clean environment
$exe = Initialize-ShimFixture -Name 'env' -Config "path = $cmdExe`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '/c set SHIM_'
$ok = ($r.StdOut -match [regex]::Escape("SHIM_TARGET=$cmdExe")) -and ($r.StdOut -match 'SHIM_ARGS=/c set SHIM_') -and ($r.StdOut -match 'SHIM_ARG0=')
Add-Result -Case 'SHIM_TARGET/SHIM_ARG0/SHIM_ARGS set (clean env)' -Ok $ok -Detail (Get-OneLine -Text $r.StdOut)

# 7. foreign SHIM_TARGET inherited from an ancestor should not leak to an unrelated target
$r = Invoke-ShimProcess -FilePath $exe -Arguments '/c set SHIM_' -Environment @{ SHIM_TARGET = 'C:\ancestor\other.exe'; SHIM_ARGS = 'ancestor-args' }
$ok = ($r.StdOut -match [regex]::Escape("SHIM_TARGET=$cmdExe"))
Add-Result -Case 'stale ancestor SHIM_TARGET replaced' -Ok $ok -Detail (Get-OneLine -Text $r.StdOut) -Known 'shim-strategy finding 4 (by design today)'

# 8. System32 target rewritten to Sysnative (what upstream does for i386-header shims)
if ([System.Environment]::Is64BitOperatingSystem) {
    $sysnative = Join-Path -Path $env:SystemRoot -ChildPath 'Sysnative\cmd.exe'
    $exe = Initialize-ShimFixture -Name 'sysnative' -Config "path = $sysnative`r`n"
    $r = Invoke-ShimProcess -FilePath $exe -Arguments '/c exit 4'
    Add-Result -Case 'Sysnative path (upstream x86 rewrite)' -Ok ($r.ExitCode -eq 4) -Detail "exit=$($r.ExitCode)" -Known 'shim-strategy finding 2'
} else {
    Add-Skip -Case 'Sysnative path' -Detail '32-bit OS'
}

# 9. missing config
$exe = Initialize-ShimFixture -Name 'noconfig' -Config $null
$r = Invoke-ShimProcess -FilePath $exe -Arguments ''
Add-Result -Case 'missing config file reports error, exit 1' -Ok (($r.ExitCode -eq 1) -and ($r.StdErr -match "Couldn't find noconfig\.exe\.shim-config \(or noconfig\.shim\)")) -Detail "exit=$($r.ExitCode)"

# 9b. `NAME.exe.shim-config` is the primary config file; it wins over the older `NAME.shim` (which the other cases use)
$exe = Initialize-ShimFixture -Name 'cfgnew' -Config $null
[System.IO.File]::WriteAllText("$exe.shim-config", "path = $cmdExe`r`nargs = /d /c exit 12`r`n", $utf8NoBom)
$r = Invoke-ShimProcess -FilePath $exe -Arguments ''
Add-Result -Case 'NAME.exe.shim-config config file' -Ok ($r.ExitCode -eq 12) -Detail "exit=$($r.ExitCode)"
[System.IO.File]::WriteAllText((Join-Path -Path $scratchDir -ChildPath 'cfgnew.shim'), "path = $cmdExe`r`nargs = /d /c exit 13`r`n", $utf8NoBom)
$r = Invoke-ShimProcess -FilePath $exe -Arguments ''
Add-Result -Case 'NAME.exe.shim-config wins over NAME.shim' -Ok ($r.ExitCode -eq 12) -Detail "exit=$($r.ExitCode)"

# 9b. config present but without a `path` line
$exe = Initialize-ShimFixture -Name 'nopath' -Config "args = /c exit 8`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments ''
Add-Result -Case '.shim without path reports error, exit 1' -Ok (($r.ExitCode -eq 1) -and ($r.StdErr -match 'no `path`') -and ($r.StdErr -notmatch 'Unhandled Exception')) -Detail (Get-OneLine -Text "exit=$($r.ExitCode) $($r.StdErr)" -Max 120)

# 9c. help still works without a config, and says so
$exe = Initialize-ShimFixture -Name 'nohelpconfig' -Config $null
$r = Invoke-ShimProcess -FilePath $exe -Arguments '--shimgen-help'
Add-Result -Case '--shimgen-help without a config' -Ok (($r.ExitCode -eq 0) -and ($r.StdOut -match 'Configuration: none found')) -Detail "exit=$($r.ExitCode)"

# 10. `env.NAME` config keys set (with %VAR% expansion) and clear variables for the target
$exe = Initialize-ShimFixture -Name 'env' -Config "path = $cmdExe`r`nargs = /d /c echo [%MTX_A%][%MTX_B%][%MTX_C%]`r`nenv.MTX_A = one`r`nenv.MTX_B = %MTX_A%-two`r`nenv.MTX_C =`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '' -Environment @{ MTX_C = 'preset' }
Add-Result -Case 'env.NAME sets (with expansion) and clears' -Ok ($r.StdOut -match '\[one\]\[one-two\]\[%MTX_C%\]') -Detail (Get-OneLine -Text $r.StdOut)

# 11. per-shim recursion guard stops a shim that resolves back to itself
$exe = Initialize-ShimFixture -Name 'selfloop' -Config "path = selfloop.exe`r`n"
$r = Invoke-ShimProcess -FilePath $exe -Arguments '' -Environment @{ SHIM_MAX_DEPTH = '3' }
Add-Result -Case 'recursion guard stops a self-loop (SHIM_MAX_DEPTH=3)' -Ok (($r.ExitCode -eq 1) -and ($r.StdErr -match 'recursion limit exceeded.*depth 4 > max 3')) -Detail (Get-OneLine -Text "exit=$($r.ExitCode) $($r.StdErr)" -Max 120)

# 12. shimgen: --sidecar mode, and --embed (config resource overrides any sidecar)
if (Test-Path -LiteralPath $ShimGenExe -PathType Leaf) {
    $genOut = Join-Path -Path $scratchDir -ChildPath 'gen.exe'
    $null = & $ShimGenExe --sidecar --output $genOut --path $cmdExe --args '/d'
    $r = Invoke-ShimProcess -FilePath $genOut -Arguments '/c exit 5'
    $sidecar = "$genOut.shim-config"
    Add-Result -Case 'shimgen sidecar shim' -Ok (($r.ExitCode -eq 5) -and (Test-Path -LiteralPath $sidecar)) -Detail "exit=$($r.ExitCode)"

    $embOut = Join-Path -Path $scratchDir -ChildPath 'emb.exe'
    $null = & $ShimGenExe --output $embOut --path $cmdExe --embed
    [System.IO.File]::WriteAllText((Join-Path -Path $scratchDir -ChildPath 'emb.shim'), "path = C:\does-not-exist.exe`r`n", $utf8NoBom)
    $r = Invoke-ShimProcess -FilePath $embOut -Arguments '/c exit 6'
    Add-Result -Case 'shimgen --embed (resource overrides sidecar)' -Ok ($r.ExitCode -eq 6) -Detail "exit=$($r.ExitCode)"

    # 13. shimgen TARGET [SHIM_NAME]: SHIM_NAME without an extension gets TARGET's; a directory gets TARGET's base name
    # * the config is embedded by default (no sidecar is written)
    $null = & $ShimGenExe $cmdExe (Join-Path -Path $scratchDir -ChildPath 'pos')
    $posExe = Join-Path -Path $scratchDir -ChildPath 'pos.exe'
    $r = Invoke-ShimProcess -FilePath $posExe -Arguments '/c exit 9'
    Add-Result -Case 'shimgen TARGET SHIM_NAME (extension from TARGET; embedded by default)' -Ok (($r.ExitCode -eq 9) -and -not (Test-Path -LiteralPath "$posExe.shim-config")) -Detail "exit=$($r.ExitCode)"

    $genDir = Join-Path -Path $scratchDir -ChildPath 'gendir'
    $null = New-Item -ItemType Directory -Path $genDir
    $null = & $ShimGenExe $cmdExe $genDir
    $dirExe = Join-Path -Path $genDir -ChildPath 'cmd.exe'
    Add-Result -Case 'shimgen TARGET DIRECTORY (TARGET base name)' -Ok (Test-Path -LiteralPath $dirExe -PathType Leaf) -Detail "exists=$(Test-Path -LiteralPath $dirExe)"

    # 14. shimgen keeps the template's file description by default; `--description-from-target` uses TARGET's
    $template = (Get-Item -LiteralPath $ShimExe).VersionInfo.FileDescription
    $actual = (Get-Item -LiteralPath $posExe).VersionInfo.FileDescription
    Add-Result -Case 'shimgen keeps the template file description' -Ok ($actual -eq $template) -Detail "description=$actual"

    $null = & $ShimGenExe --description-from-target $cmdExe (Join-Path -Path $scratchDir -ChildPath 'desc')
    $wanted = (Get-Item -LiteralPath $cmdExe).VersionInfo.FileDescription + ' (via SHIM [see `--shimgen-help`])'
    $actual = (Get-Item -LiteralPath (Join-Path -Path $scratchDir -ChildPath 'desc.exe')).VersionInfo.FileDescription
    Add-Result -Case 'shimgen --description-from-target' -Ok ($actual -eq $wanted) -Detail "description=$actual"

    # 15. shimgen records `generator = shimgen <version>` in the config; a --sidecar shim stays a byte-for-byte template copy
    $sidecarText = [System.IO.File]::ReadAllText($sidecar)
    $sameBytes = (Get-FileHash -LiteralPath $genOut).Hash -eq (Get-FileHash -LiteralPath $ShimExe).Hash
    Add-Result -Case 'shimgen --sidecar: generator line, unchanged shim program' -Ok (($sidecarText -match '(?m)^generator = shimgen \d') -and $sameBytes) -Detail "same-bytes=$sameBytes"

    # 16. `shimgen --show` identifies shims without running them (exit 0), and rejects other programs (exit 1)
    $show = @(& $ShimGenExe --show $posExe)
    $showExit = $LASTEXITCODE
    $showText = $show -join "`n"
    Add-Result -Case 'shimgen --show (embedded shim)' -Ok (($showExit -eq 0) -and ($showText -match 'made by\s+: shimgen \d') -and ($showText -match 'template\s+: shim\.exe \S+ \(modified; embedded config\)') -and ($showText -match 'config\s+: embedded') -and ($showText -match ('target\s+: ' + [regex]::Escape($cmdExe)))) -Detail "exit=$showExit"

    $show = @(& $ShimGenExe --show $genOut)
    $showExit = $LASTEXITCODE
    $showText = $show -join "`n"
    Add-Result -Case 'shimgen --show (sidecar shim, unmodified)' -Ok (($showExit -eq 0) -and ($showText -match 'template\s+: shim\.exe \S+\s*(\r?\n|$)') -and ($showText -match ('config\s+: ' + [regex]::Escape($sidecar)))) -Detail "exit=$showExit"

    $null = & $ShimGenExe --show $cmdExe 2>&1
    $showExit = $LASTEXITCODE
    Add-Result -Case 'shimgen --show (not a shim, exit 1)' -Ok ($showExit -eq 1) -Detail "exit=$showExit"

    $showText = (@(& $ShimGenExe --show $sidecar 2>&1) | ForEach-Object { "$_" }) -join "`n"
    $showExit = $LASTEXITCODE
    Add-Result -Case 'shimgen --show (config file points to its shim)' -Ok (($showExit -eq 1) -and ($showText -match 'a shim config file; for its shim') -and ($showText -match [regex]::Escape($genOut)) -and ($showText -notmatch 'has a config file')) -Detail "exit=$showExit"
} else {
    Add-Skip -Case 'shimgen cases' -Detail "not found: $ShimGenExe"
}

foreach ($result in $results) { Write-Output ('{0,-7} {1} :: {2}' -f $result.Status, $result.Case, $result.Detail) }
$failCount = @($results | Where-Object { $_.Status -eq 'FAIL' }).Count
$summary = ($results | Group-Object -Property Status | ForEach-Object { "$($_.Name)=$($_.Count)" }) -join ' '
Write-Output "shim-matrix: $summary (shim: $ShimExe; scratch: $scratchDir)"

if (-not $Keep) { Remove-Item -LiteralPath $scratchDir -Recurse -Force -ErrorAction SilentlyContinue }
exit $failCount
