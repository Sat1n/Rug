# Use the fixture's real helper without loading UIAutomation or starting WinUI.
$ErrorActionPreference='Stop'
$tokens=$null
$errors=$null
$ast = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'McpWinUi.ps1'), [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw ($errors | Out-String) }
$helper = $ast.Find({param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Wait-For'
}, $true)
& ([scriptblock]::Create($helper.Extent.Text + [Environment]::NewLine + @'
$script:polls=0
function Resolve-Control([string]$value) {
    Wait-For 'delayed test button' {
        if ($value -ne 'StopInstanceButton') { throw 'Polling overwrote the caller target' }
        $script:polls++
        if ($script:polls -eq 2) { $value }
    } 2
}
if ((Resolve-Control 'StopInstanceButton') -ne 'StopInstanceButton' -or $script:polls -ne 2) {
    throw 'Delayed readiness did not preserve the target'
}
'@))
Write-Output 'PASS: delayed UI readiness preserves the caller target'
