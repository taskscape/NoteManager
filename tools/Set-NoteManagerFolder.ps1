[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A[A-Za-z0-9._-]{1,32}\z')]
    [string] $PipeName,

    [Parameter(Mandatory)]
    [ValidateScript({ Test-Path -LiteralPath $_ -PathType Container })]
    [string] $Path,

    [ValidateRange(100, 30000)]
    [int] $TimeoutMilliseconds = 5000
)

$ErrorActionPreference = 'Stop'
$resolvedPath = (Resolve-Path -LiteralPath $Path).Path
$client = [System.IO.Pipes.NamedPipeClientStream]::new(
    '.',
    $PipeName,
    [System.IO.Pipes.PipeDirection]::InOut,
    [System.IO.Pipes.PipeOptions]::Asynchronous)

try {
    $deadline = [DateTimeOffset]::UtcNow.AddMilliseconds($TimeoutMilliseconds).ToUnixTimeMilliseconds()
    $client.Connect($TimeoutMilliseconds)
    $remaining = $deadline - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    if ($remaining -le 0) {
        throw 'Timed out before sending the folder change to NoteManager.'
    }

    $reader = [System.IO.StreamReader]::new($client, [System.Text.Encoding]::UTF8, $true, 1024, $true)
    $timeout = [System.Threading.CancellationTokenSource]::new([int]$remaining)
    try {
        $command = [System.Text.Encoding]::UTF8.GetBytes("folder-before|$deadline|$resolvedPath`n")
        $write = $client.WriteAsync($command, 0, $command.Length, $timeout.Token)
        if (!$write.Wait([Math]::Max(0, $deadline - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()))) {
            throw 'Timed out sending the folder change.'
        }

        $reply = $reader.ReadLineAsync()
        if (!$reply.Wait([Math]::Max(0, $deadline - [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()))) {
            throw 'Timed out waiting for the folder change.'
        }

        $response = $reply.GetAwaiter().GetResult()
    }
    catch {
        throw "NoteManager did not confirm the folder change. Its outcome is unknown. $($_.Exception.Message)"
    }
    finally {
        $reader.Dispose()
        $timeout.Dispose()
    }

    if ($response -like 'ERROR|*') {
        throw "NoteManager did not open the folder. $(($response -split '\|', 3)[-1])"
    }
    if ($response -ne 'OK') {
        throw 'NoteManager did not confirm the folder change. Its outcome is unknown.'
    }
}
finally {
    $client.Dispose()
}

Write-Output "NoteManager opened folder: $resolvedPath"
