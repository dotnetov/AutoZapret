$ErrorActionPreference = 'Stop'

function Read-PipeBytes($Pipe, [int]$Length, $Cancel) {
    $buffer = [byte[]]::new($Length)
    $offset = 0
    while ($offset -lt $Length) {
        $read = $Pipe.ReadAsync($buffer, $offset, $Length - $offset, $Cancel).GetAwaiter().GetResult()
        if ($read -eq 0) { throw 'AutoZapret closed the connection.' }
        $offset += $read
    }
    return ,$buffer
}

function Get-AutoZapretResult([string]$Command, $Payload) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'AutoZapret.Control.v1',
        [IO.Pipes.PipeDirection]::InOut, [IO.Pipes.PipeOptions]::Asynchronous)
    $timeout = [Threading.CancellationTokenSource]::new(5000)
    try {
        $pipe.Connect(3000)
        $request = [Text.Encoding]::UTF8.GetBytes((@{
            protocolVersion = 5
            kind = 'Request'
            command = $Command
            correlationId = [guid]::NewGuid().ToString('N')
            payload = $Payload
        } | ConvertTo-Json -Compress))
        $pipe.Write([BitConverter]::GetBytes($request.Length), 0, 4)
        $pipe.Write($request, 0, $request.Length)
        $pipe.Flush()
        $header = Read-PipeBytes $pipe 4 $timeout.Token
        $length = [BitConverter]::ToInt32($header, 0)
        if ($length -lt 1 -or $length -gt 32MB) { throw 'Invalid reply length.' }
        $body = Read-PipeBytes $pipe $length $timeout.Token
        $reply = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
        if (!$reply.success) { throw $reply.errorMessage }
        return $reply.payload
    }
    finally {
        $pipe.Dispose()
        $timeout.Dispose()
    }
}

function Format-ErrorText([string]$Text) {
    $safeText = $Text -replace '(?i)https?://\S+', '[URL]' -replace '(?i)([a-z]:\\Users\\)[^\\\s]+', '$1[user]'
    $safeText = ($safeText -replace '\s+', ' ').Trim()
    return $safeText.Substring(0, [Math]::Min(240, $safeText.Length))
}

try {
    $runs = @(Get-AutoZapretResult 'benchmark.recent' @{ count = 5 })
    $run = $runs | Where-Object {
        !$_.wasCancelled -and
        ($_.request.serviceIds -contains 'discord-media' -or
            @($_.results.services | Where-Object serviceId -eq 'discord-media').Count -gt 0)
    } | Select-Object -First 1
    if (!$run) { throw 'No completed Discord image test among the last five runs.' }

    $startUtc = if ($run.startedAt -is [DateTime]) {
        $run.startedAt.ToUniversalTime()
    } else {
        [DateTimeOffset]::Parse([string]$run.startedAt, [Globalization.CultureInfo]::InvariantCulture).UtcDateTime
    }
    "Started (UTC): $($startUtc.ToString('yyyy-MM-dd HH:mm:ss'))"
    try {
        $packages = @(Get-AutoZapretResult 'engines.list' $null | ForEach-Object { "$($_.provider) $($_.version)" })
        "Packages: $($packages -join ', ')"
    }
    catch {
        "Package list unavailable."
    }
    foreach ($result in $run.results) {
        "$($result.strategyName) [$($result.engine)]"
        if ($result.error) {
            "  Config error: $(Format-ErrorText $result.error)"
            continue
        }

        $media = $result.services | Where-Object serviceId -eq 'discord-media' | Select-Object -First 1
        foreach ($target in @(
            @{ Id = 'cdn-image'; Host = 'cdn.discordapp.com' },
            @{ Id = 'media-image'; Host = 'media.discordapp.net' }
        )) {
            $probes = @($media.probes | Where-Object probeId -eq $target.Id)
            $successes = @($probes | Where-Object status -eq 'Success').Count
            $failures = @($probes | Where-Object status -ne 'Success' | ForEach-Object {
                if ($_.httpStatusCode) { "HTTP $($_.httpStatusCode)" }
                elseif ($_.detail) { Format-ErrorText $_.detail }
                else { $_.status }
            } | Select-Object -Unique)
            "  $($target.Host): $successes/$($probes.Count) $($failures -join ', ')"
        }
    }
}
catch {
    "Report unavailable: $(Format-ErrorText $_.Exception.Message)"
}
