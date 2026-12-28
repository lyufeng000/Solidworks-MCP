#Requires -Version 7.0
# Read-only sample of one size per family. The harness tries catalog choices.
# No models are constructed. A resolved plan is not proof of valid geometry.
param(
    [Parameter(Mandatory)][string] $OutputCsv,
    [string] $Server = (Join-Path $PSScriptRoot '../artifacts/server/SolidworksMcp.dll'),
    [string] $Revision = '34.5.2'
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $OutputCsv) { throw 'OutputCsv must be a fresh file.' }
$dll = (Resolve-Path -LiteralPath $Server).Path
$type = [Reflection.Assembly]::LoadFrom($dll).GetType('SolidworksMcp.ToolboxCatalog', $true)
$access = [Reflection.BindingFlags]'Instance,Public,NonPublic'
$catalog = [Activator]::CreateInstance($type,$access,$null,@($Revision),$null)
function Invoke-ToolboxRead([string] $Method, [object[]] $Values) {
    $type.GetMethod($Method, $access).Invoke($catalog, $Values)
}

function Test-ToolboxFamily($Family) {
    $choices = @()
    $detail = ''
    $ok = $false
    $plan = $size = $length = $null
    try {
        $sizes = (Invoke-ToolboxRead Options @($Family,$null)).sizes
        if (!$sizes.Count) { throw 'No sizes returned.' }
        $size = if ('M8' -in $sizes) { 'M8' } elseif ('8' -in $sizes) { '8' } else { $sizes[0] }
        $opts = Invoke-ToolboxRead Options @($Family,$size)
        $ok = $true
        $metric = $opts.lengthOptionsMm
        if ($metric.Count) { $length = if (25.0 -in $metric) { 25.0 } else { [double]$metric[0] } }
        foreach ($item in $opts.controls) {
            if ($item.name -in @("rowKey","Series","Train") -and $item.values.Count -gt 1) {
                $choices += $item.name + '=' + $item.values[0]
            }
        }
        for ($attempt = 0; $attempt -lt 16; $attempt++) {
            try {
                $plan = Invoke-ToolboxRead Resolve @($Family,$size,$length,'Simplified',[string[]]$choices)
                break
            } catch {
                $errorInfo = $_.Exception.GetBaseException().Data
                $key = $errorInfo["choice"]
                $values = $errorInfo["candidates"]
                if (!$key -or !$values.Count) { throw }
                if ($key -eq 'lengthMm') {
                    $newLength = [double]$values[0]
                    if ($newLength -eq $length) { throw }
                    $length = $newLength
                } else {
                    $choice = $key + '=' + $values[0]
                    if ($choice -in $choices) { throw }
                    $choices += $choice
                }
            }
        }
        if (!$plan) { throw 'Selection budget exhausted.' }
    } catch {
        $detail = $_.Exception.GetBaseException().Message
    }
    [pscustomobject]@{
        item = $Family.Id
        standard = $Family.Standard
        category = $Family.Category
        title = $Family.Title
        options = $ok
        size = $size
        lengthMm = $length
        choices = $choices -join ' | '
        selected = ($null -ne $plan)
        error = $detail
    }
}

try {
    $offset = 0
    $report = do {
        $page = Invoke-ToolboxRead Search @($null,$null,$offset,250)
        foreach ($family in $page.items) { Test-ToolboxFamily $family }
        $offset += $page.items.Count
    } while ($offset -lt $page.total -and $page.items.Count)
    if ($report.Count -ne $page.total -or ($report | ForEach-Object { $_.item } | Sort-Object -Unique).Count -ne $page.total) {
        throw "Toolbox catalogue count drift or duplicate keys detected ($($report.Count) of $($page.total))."
    }
    $report | Export-Csv -LiteralPath $OutputCsv -NoClobber -NoTypeInformation -Encoding utf8BOM
    $report | Group-Object options,selected | Format-Table Count,Name
} finally {
    $catalog.Dispose()
}
