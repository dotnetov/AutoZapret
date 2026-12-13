$mediaHost = 'media.discordapp.net'
$stickerId = '781323157239103548'
$flowsealAddresses = @('162.159.138.232', '162.159.137.232', '162.159.128.233', '162.159.135.232')

function Test-MediaRoute([string]$Address, [string]$Format = 'png') {
    $probeArgs = @(
        '--disable', '--silent', '--noproxy', '*', '--http1.1',
        '--connect-timeout', '5', '--max-time', '10', '--output', 'NUL',
        '--write-out', '%{http_code}|%{size_download}|%{content_type}|%{remote_ip}|%{time_connect}|%{time_appconnect}|%{time_starttransfer}|%{time_total}'
    )
    if ($Address) {
        $probeArgs += @('--resolve', "${mediaHost}:443:${Address}")
    }

    $rawResult = & curl.exe @probeArgs "https://$mediaHost/stickers/$stickerId.$Format"
    $curlCode = $LASTEXITCODE
    $fields = ([string]$rawResult) -split '\|'
    $expectedSize = if ($Format -eq 'png') { 196128 } else { 3664 }
    $successful = $curlCode -eq 0 -and $fields[0] -eq '200' -and
        $fields[1] -eq [string]$expectedSize -and $fields[2] -eq "image/$Format"

    [pscustomobject]@{
        Route = if ($Address) { $Address } else { "System DNS ($Format)" }
        Address = $fields[3]
        Http = $fields[0]
        Bytes = $fields[1]
        TCP = $fields[4]
        TLS = $fields[5]
        FirstByte = $fields[6]
        Total = $fields[7]
        Curl = $curlCode
        OK = $successful
    }
}

$mediaResults = @(
    Test-MediaRoute
    Test-MediaRoute -Format 'webp'
    foreach ($candidateAddress in $flowsealAddresses) {
        Test-MediaRoute -Address $candidateAddress
    }
)
$mediaResults | Format-Table -AutoSize

$workingAddress = $mediaResults | Where-Object { $_.OK -and $_.Route -in $flowsealAddresses } | Select-Object -First 1
if ($mediaResults[0].OK) {
    'Default route works.'
}
elseif ($workingAddress) {
    "Suggested hosts entry: $($workingAddress.Route) $mediaHost"
}
else {
    'No tested route loaded the complete PNG.'
}
