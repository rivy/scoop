<#
.SYNOPSIS
Report how the fork has diverged from upstream (numbers used by `docs/fork-status.mkd`).

.DESCRIPTION
Read-only git queries. Prints, as Markdown-ready text:
  * merge-base of the fork ref and the upstream ref;
  * fork-only / upstream-only commit counts, and tip commits;
  * a trial merge via `git merge-tree --write-tree` (no working-tree changes; needs git >= 2.38),
    with the number of conflicted files (and their names with -ListConflicts);
  * for each remote branch of the fork remote: last commit date, commits ahead of/behind the
    fork ref, and commits with no patch-equivalent in the fork ref (`git cherry`).

Inputs:
  -Fork <rev>          fork side (default: HEAD)
  -Upstream <rev>      upstream side (default: up/master)
  -ForkRemote <name>   remote whose branches are listed (default: wan; '' to skip)
  -Fetch               run `git fetch --all --prune` first (network; updates remote-tracking refs)
  -ListConflicts       also list the conflicted file names from the trial merge

Outputs: text on stdout. Exit code: 0, or 1 if a ref can't be resolved or a git command fails
(the report stops there; a failed query is never reported as a zero).
Permissions: read-only, except -Fetch (updates remote-tracking refs only).

.EXAMPLE
.agents\tools\fork-divergence.ps1
.EXAMPLE
.agents\tools\fork-divergence.ps1 -Upstream up/develop -ListConflicts
#>
param(
    [string] $Fork = 'HEAD',
    [string] $Upstream = 'up/master',
    [string] $ForkRemote = 'wan',
    [switch] $Fetch,
    [switch] $ListConflicts
)

function Invoke-Git {
    # repo convention: call git with an argument array (`& 'git' @(...)`)
    # throws unless git's exit code is in $Allow (git's own message goes to stderr)
    param([string[]] $Argument, [int[]] $Allow = @(0))
    $output = & 'git' @Argument
    if ($Allow -notcontains $LASTEXITCODE) { throw "git $($Argument -join ' ') failed (exit $LASTEXITCODE)" }
    $output
}

function Get-CommitLine {
    param([string] $Rev)
    Invoke-Git -Argument @('log', '-1', '--format=%h %ad %s', '--date=short', $Rev)
}

trap { Write-Output "fork-divergence: $($_.Exception.Message)"; exit 1 }

if ($Fetch) {
    Write-Output 'fetching all remotes ...'
    $null = Invoke-Git -Argument @('fetch', '--all', '--prune')
}

foreach ($rev in @($Fork, $Upstream)) {
    $null = Invoke-Git -Argument @('rev-parse', '--verify', '--quiet', "$rev^{commit}") -Allow @(0, 1)
    if ($LASTEXITCODE -ne 0) { Write-Output "fork-divergence: cannot resolve '$rev'"; exit 1 }
}

$generated = Get-Date -Format 'yyyy-MM-dd'
Write-Output "## Divergence ($Fork vs $Upstream; generated $generated)"
Write-Output ''

$mergeBase = Invoke-Git -Argument @('merge-base', $Fork, $Upstream)
$counts = (Invoke-Git -Argument @('rev-list', '--left-right', '--count', "$Fork...$Upstream")) -split '\s+'

Write-Output '| Measure | Value |'
Write-Output '| --- | --- |'
Write-Output "| merge-base | ``$(Get-CommitLine -Rev $mergeBase)`` |"
Write-Output "| fork-only commits (``$Upstream..$Fork``) | $($counts[0]) |"
Write-Output "| upstream-only commits (``$Fork..$Upstream``) | $($counts[1]) |"
Write-Output "| fork tip | ``$(Get-CommitLine -Rev $Fork)`` |"
Write-Output "| upstream tip | ``$(Get-CommitLine -Rev $Upstream)`` |"

$gitVersion = [string](Invoke-Git -Argument @('--version'))
$canMergeTree = $false
if ($gitVersion -match '(\d+)\.(\d+)') {
    $canMergeTree = (([int]$matches[1] -gt 2) -or (([int]$matches[1] -eq 2) -and ([int]$matches[2] -ge 38)))
}
$conflicts = @()
if ($canMergeTree) {
    $mergeOutput = @(Invoke-Git -Argument @('merge-tree', '--write-tree', '--name-only', '--no-messages', $Fork, $Upstream) -Allow @(0, 1))
    if ($LASTEXITCODE -eq 1) {
        $conflicts = @($mergeOutput | Select-Object -Skip 1 | Where-Object { $_ })
    }
    Write-Output "| trial merge (``git merge-tree``) | $($conflicts.Count) conflicted file(s) |"
} else {
    Write-Output "| trial merge | skipped (needs git >= 2.38; have '$gitVersion') |"
}

if ($ListConflicts -and $conflicts.Count -gt 0) {
    Write-Output ''
    Write-Output '### Conflicted files'
    Write-Output ''
    foreach ($file in $conflicts) { Write-Output "* ``$file``" }
}

if ($ForkRemote) {
    $refs = @(Invoke-Git -Argument @('for-each-ref', '--format=%(refname:short)', "refs/remotes/$ForkRemote"))
    $branches = @($refs | Where-Object { $_ -and ($_ -ne "$ForkRemote/HEAD") -and ($_ -ne $ForkRemote) })
    if ($branches.Count -gt 0) {
        Write-Output ''
        Write-Output "### ``$ForkRemote`` branches vs ``$Fork``"
        Write-Output ''
        Write-Output '| Branch | Last commit | Behind fork (fork-only) | Ahead of fork (branch-only) | Unique (no patch-equivalent) |'
        Write-Output '| --- | --- | --- | --- | --- |'
        foreach ($branch in $branches) {
            $date = Invoke-Git -Argument @('log', '-1', '--format=%ad', '--date=short', $branch)
            $lr = (Invoke-Git -Argument @('rev-list', '--left-right', '--count', "$Fork...$branch")) -split '\s+'
            $unique = @(Invoke-Git -Argument @('cherry', $Fork, $branch) | Where-Object { $_ -like '+*' }).Count
            Write-Output "| ``$branch`` | $date | $($lr[0]) | $($lr[1]) | $unique |"
        }
    }
}
exit 0
