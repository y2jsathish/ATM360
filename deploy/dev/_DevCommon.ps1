Set-StrictMode -Version Latest
$script:Repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:Local = Join-Path $PSScriptRoot '.local'

function Render-Template([string]$TemplatePath, [hashtable]$Values) {
    $t = Get-Content -LiteralPath $TemplatePath -Raw
    foreach ($k in $Values.Keys) {
        $v = ([string]$Values[$k]).Replace('\', '\\').Replace('"', '\"')   # values go inside JSON strings
        $t = $t.Replace("{{$k}}", $v)
    }
    if ($t -match '\{\{\w+\}\}') { throw "Unfilled placeholder in $TemplatePath : $($Matches[0])" }
    $null = $t | ConvertFrom-Json    # must be valid JSON
    $t
}

function New-RandomSecret([int]$Bytes = 24) {
    $b = New-Object byte[] $Bytes; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    [Convert]::ToBase64String($b).Replace('+', 'a').Replace('/', 'b').Replace('=', 'c')
}
