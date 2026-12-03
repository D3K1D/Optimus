<#
.SYNOPSIS
  Captures parse fixtures for the command classifier's tests: runs the parse emitter (src/Engine/Commands/ParseEmitter.cs,
  ParseEmitter.Script) on each command text and saves the JSON it emits. Parse only: the texts are never executed.

.DESCRIPTION
  Run from Windows PowerShell 5.1:

    powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools\commands\Capture-AstFixtures.ps1

  Input: tests/OptimizationTool.Tests/Commands/Fixtures/ast-texts.txt, one command text per line (a newline inside a
  text is written <NL>). Output: ast-fixtures.json next to it, one {"text","ast"} object per line. The test suite reads
  the output and never starts PowerShell.
#>
param(
  [string]$Texts = (Join-Path $PSScriptRoot '..\..\tests\OptimizationTool.Tests\Commands\Fixtures\ast-texts.txt'),
  [string]$Out = (Join-Path $PSScriptRoot '..\..\tests\OptimizationTool.Tests\Commands\Fixtures\ast-fixtures.json')
)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 5) { throw 'Run this from Windows PowerShell 5.1 (powershell.exe).' }

# The emitter exactly as the C# constant holds it (the raw string's lines, minus its 8-space indent).
$cs = [IO.File]::ReadAllLines((Join-Path $PSScriptRoot '..\..\src\Engine\Commands\ParseEmitter.cs'))
$start = [Array]::FindIndex($cs, [Predicate[string]] { param($l) $l -match 'const string Script = """\s*$' })
if ($start -lt 0) { throw 'ParseEmitter.Script not found.' }
$lines = New-Object System.Collections.Generic.List[string]
for ($i = $start + 1; $i -lt $cs.Length; $i++) {
  if ($cs[$i] -match '^\s*""";\s*$') { break }
  $lines.Add($(if ($cs[$i].Length -ge 8) { $cs[$i].Substring(8) } else { $cs[$i].TrimStart() }))
}
. ([scriptblock]::Create(($lines -join "`n")))

function Q($s) {
  $e = [regex]::Replace([string]$s, '[^\x20\x21\x23-\x5B\x5D-\x7E]', { param($m) '\u{0:x4}' -f [int][char]$m.Value })
  return '"' + $e + '"'
}

$items = New-Object System.Collections.Generic.List[string]
foreach ($line in [IO.File]::ReadAllLines($Texts, [Text.Encoding]::UTF8)) {
  if ($line.Length -eq 0) { continue }
  $text = $line.Replace('<NL>', "`n")
  try { $ast = ConvertTo-OptimusAst -Text $text } catch { $ast = '{"error":' + (Q $_.Exception.Message) + '}' }
  $items.Add('{"text":' + (Q $text) + ',"ast":' + $ast + '}')
}
[IO.File]::WriteAllText($Out, "[`n" + ($items -join ",`n") + "`n]`n", (New-Object System.Text.UTF8Encoding $false))
Write-Host "Wrote $($items.Count) fixtures to $Out"
