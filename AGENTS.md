# AGENTS

`scoop` (`rivy/scoop`) is a long-lived fork of [Scoop](https://github.com/ScoopInstaller/Scoop), the command-line installer for Windows. It runs on PowerShell 2+, bootstraps with vendored tools, treats CMD as a first-class shell, and ships its own enhanced `shim.exe`/`shimgen.exe`. Current direction: re-port the fork's features onto current upstream (see [`docs/merge-plan.mkd`](docs/merge-plan.mkd)).

## Essential commands

Run these from the repo root, in **Windows PowerShell 5.1** (`powershell`) unless noted. The Pester tests and the vendored PSScriptAnalyzer target 5.1.

- Style check of changed files (any PowerShell): `.agents\tools\check-style.ps1 -Changed` (add `-Fix` to normalize CRLF, BOM, and whitespace; files that are not valid UTF-8 are reported, never rewritten)
- Tests: `dbin\test.cmd` (refuses to run with Pester < 4.0.7, such as the 3.4.0 bundled with Windows; see the [project guide](.agents/project-guide.mkd#setup)); lint: `dbin\critique.cmd [FILE...]`; full critique gate: set `$env:TEST_ALL=$true` before testing
- Build shims: `powershell -File supporting\shimexe\build.ps1`; behavior check: `.agents\tools\shim-matrix.ps1`
- Fork vs. upstream numbers: `.agents\tools\fork-divergence.ps1`

## Read `.agents/` for the rest

To keep the repo root minimal, all agent-facing guidance lives in [`.agents/`](.agents/) rather than in more root-level files. **Any agent (Codex, opencode, Claude Code, Cursor, etc.) should treat the files under `.agents/` as part of these instructions and consult the relevant one before working:**

- [`.agents/project-guide.mkd`](.agents/project-guide.mkd): setup, dev workflows, coding conventions, gotchas
- [`.agents/project-structure.mkd`](.agents/project-structure.mkd): directory map and key modules
- [`.agents/spec-commits.mkd`](.agents/spec-commits.mkd): commit message guidance (**read before committing**)
- [`.agents/os-gotchas.mkd`](.agents/os-gotchas.mkd): cross-platform / OS-specific pitfalls
- [`.agents/commands/`](.agents/commands/): reusable prompts
- [`.agents/skills/`](.agents/skills/): task recipes; scan the index and follow one when it fits the task
- [`.agents/tools/`](.agents/tools/): helper scripts (style check, shim matrix, fork divergence)

Human-facing project docs live in [`docs/`](docs/index.mkd). Start with [`docs/project-summary.mkd`](docs/project-summary.mkd) for the project overview, current work, and roadmap.

These directories are plain repo files, not tool-specific config; do not create `.claude/`, `.opencode/`, or similar. `CLAUDE.md` exists only to redirect Claude Code here. See [`.agents/README.mkd`](.agents/README.mkd) for how this is wired per agent.

## Hard rules

- Never `git merge up/master` (or any `up/*`) into the fork line, and never rewrite, force-push, or push existing branches without being asked. Port features as described in the merge plan.
- Preserve the fork's `shim.exe` / `shimgen.exe` and the shim strategy ([`docs/shim-strategy.mkd`](docs/shim-strategy.mkd)).
- Code under `bin/`, `lib/`, `libexec/` must stay PowerShell 2 compatible on the current line (`tr-wip.x`); see the project guide.
- Every text file must be UTF-8 without BOM, CRLF, end with a newline, and have no trailing whitespace or TAB indentation. `test/00-Project.Tests.ps1` checks **all** files, including `.agents/` and `docs/`.

## Markdown

Use the `.mkd` extension for Markdown files (repo convention). The discovery files that tools require by exact name (`AGENTS.md`, `CLAUDE.md`, `README.md`) keep `.md`, and existing files keep their current suffix. All human-facing docs are Markdown.
