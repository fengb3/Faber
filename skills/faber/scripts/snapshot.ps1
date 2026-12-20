[CmdletBinding()]
param(
    [Parameter(Mandatory, Position=0)][string]$PrinterName,
    [Parameter(Mandatory, Position=1)][string]$OutputPath,
    [Parameter(Position=2)][string]$Camera
)
$ErrorActionPreference = 'Stop'
$node = (Get-Command node -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
# Pass a single ASCII argument even on Windows PowerShell 5.1.
$values = @($PrinterName, $OutputPath)
if ($PSBoundParameters.ContainsKey('Camera')) { $values += $Camera }
$json = ConvertTo-Json -InputObject $values -Compress
$encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
& $node (Join-Path $PSScriptRoot 'snapshot.mjs') --encoded $encoded
exit $LASTEXITCODE
