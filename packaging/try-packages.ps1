#!/usr/bin/env pwsh
# Uses the ready-to-run packages of this system the way their START-HERE.txt says: starts the server
# with its start script and logs in, cuts a video with the command, and opens the window app.
# Before that it starts the server without the start script, which has to end with a plain message.
#
#   pwsh packaging/try-packages.ps1 <folder with the packages> -DatabasePassword <password>
#
# Needs PowerShell 7, PostgreSQL with the role and the database of the guide, and ffmpeg.
# On Linux the window app also needs a screen, which xvfb-run gives, and xdotool.
param(
    [Parameter(Mandatory)][string] $Packages,
    [Parameter(Mandatory)][string] $DatabasePassword
)

$ErrorActionPreference = 'Stop'
$system = $IsWindows ? 'win-x64' : 'linux-x64'
$exe = $IsWindows ? '.exe' : ''
$work = Join-Path ([IO.Path]::GetTempPath()) "neox-try-$PID"
$started = [Collections.Generic.List[Diagnostics.Process]]::new()

# What went wrong, and the last lines of a log.
function Read-End([string] $file) {
    if (-not (Test-Path $file)) { return '' }
    $lines = @(Get-Content $file)
    $why = @($lines | Select-String 'Unhandled exception|Exception:' | Select-Object -First 3 | ForEach-Object Line)
    ($why + @($lines | Select-Object -Last 12)) -join "`n"
}

function Assert-Equal([string] $what, $actual, $expected) {
    if ("$actual" -cne "$expected") { throw "$what is '$actual' instead of '$expected'." }
}

function Stop-Started {
    foreach ($process in $started) {
        try { $process.Kill($true); $process.WaitForExit(10000) | Out-Null } catch { }
    }
    $started.Clear()
}

# Starts the server from another folder, as a shortcut would do it. What it writes goes into a file.
function Start-Server([string] $file, [string] $log) {
    $start = @{
        WorkingDirectory = [IO.Path]::GetTempPath()
        RedirectStandardInput = $nothing
        RedirectStandardOutput = $log
        RedirectStandardError = "$log.errors"
        PassThru = $true
    }
    $process = $file.EndsWith('.bat') `
        ? (Start-Process cmd.exe -ArgumentList '/c', "`"$file`"" @start) `
        : (Start-Process $file @start)
    $null = $process.Handle # Without this, Windows forgets the exit code of a program that has ended.
    $started.Add($process)
    $process
}

# Waits until the server takes requests. False means that it has ended instead.
function Wait-Server([Diagnostics.Process] $process, [string] $log) {
    $deadline = (Get-Date).AddSeconds(120)
    while (-not (Select-String -Path $log -Pattern 'Now listening' -Quiet -ErrorAction Ignore)) {
        if ($process.HasExited) { return $false }
        if ((Get-Date) -gt $deadline) { throw "The server neither started nor ended.`n$(Read-End $log)`n$(Read-End "$log.errors")" }
        Start-Sleep -Milliseconds 500
    }
    $true
}

try {
    New-Item -ItemType Directory $work | Out-Null
    foreach ($name in "neox-server-$system", "neox-chunker-$system") {
        $file = $name + ($IsWindows ? '.zip' : '.tar.gz')
        $package = Get-ChildItem $Packages -Recurse -File -Filter $file | Select-Object -First 1
        if (-not $package) { throw "$file is not in $Packages." }
        if ($IsWindows) {
            Expand-Archive $package.FullName $work
        } else {
            tar -xzf $package.FullName -C $work
            if ($LASTEXITCODE) { throw "$file could not be unpacked." }
        }
    }

    # ---- The server ---------------------------------------------------------------------------
    $server = Join-Path $work "neox-server-$system"
    $script = Join-Path $server ($IsWindows ? 'start-server.bat' : 'start-server.sh')
    $nothing = (New-Item (Join-Path $work 'nothing')).FullName

    # Started on its own, the program has no password for the database. It has to end by itself and say
    # what is missing and where to put it. Where PostgreSQL asks local users for no password, it starts.
    $alone = Join-Path $work 'server-alone.log'
    $kept = $env:ConnectionStrings__Neox, $env:PGPASSWORD
    $env:ConnectionStrings__Neox = $env:PGPASSWORD = $null
    try {
        $process = Start-Server (Join-Path $server "Neox.Server$exe") $alone
    } finally {
        $env:ConnectionStrings__Neox, $env:PGPASSWORD = $kept
    }
    if (Wait-Server $process $alone) {
        Stop-Started
        'This PostgreSQL lets the user in without a password, so the server started without its start script as well.'
    } else {
        $process.WaitForExit()
        $said = Get-Content $alone -Raw
        $expected = 'The server could not open its database, so it stops.', 'The setting has no password.',
            'appsettings.json', "$(Split-Path $script -Leaf) in the folder of the program"
        foreach ($part in $expected) {
            if (-not "$said".Contains($part)) {
                throw "Started without its start script, the server did not say '$part'.`n$(Read-End $alone)`n$(Read-End "$alone.errors")"
            }
        }
        Assert-Equal 'The exit code of the server that has no database password' $process.ExitCode 1
        $started.Clear()
        'Started without its start script, the server ended and said that the database password is missing and where to put it.'
    }

    $settings = Get-Content $script -Raw
    if (-not $settings.Contains('choose-a-password')) { throw 'The start script has no place for the database password.' }
    Set-Content $script $settings.Replace('choose-a-password', $DatabasePassword) -NoNewline

    $log = Join-Path $work 'server.log'
    $process = Start-Server $script $log
    if (-not (Wait-Server $process $log)) { throw "The server did not start.`n$(Read-End $log)`n$(Read-End "$log.errors")" }
    if (-not (Test-Path (Join-Path $server 'data'))) { throw 'The server did not make its data folder beside the program.' }
    $firstStart = (Get-Content $log -Raw) -match 'with the password (\S+) and change it'
    if (-not $firstStart -and (Get-Content $alone -Raw) -notmatch 'with the password (\S+) and change it') {
        throw "The server did not show the password of the first user.`n$(Read-End $log)"
    }
    $adminPassword = $Matches[1]

    $address = 'http://127.0.0.1:5080'
    $login = Invoke-WebRequest "$address/login" -SessionVariable session
    $hint = 'Created the first user'
    if ($firstStart -and -not $login.Content.Contains($hint)) { throw 'The login page does not say where the password of the first user is.' }
    if ($login.Content -notmatch 'name="__RequestVerificationToken" type="hidden" value="([^"]+)"') { throw 'The login page has no form.' }
    $form = @{ __RequestVerificationToken = $Matches[1]; name = 'admin'; password = $adminPassword }
    $front = Invoke-WebRequest "$address/login" -Method Post -Body $form -WebSession $session
    if ($front.Content -notmatch 'href="/admin"') { throw 'Logging in as admin with the password that the server showed did not work.' }
    if ((Invoke-WebRequest "$address/login").Content.Contains($hint)) { throw 'The login page still tells about the first password after the first login.' }
    $pages = '/', '/tv', '/guide', '/settings', '/admin', '/admin/storage', '/admin/library', '/admin/channel',
        '/admin/schedule', '/admin/users', '/admin/downloads',
        '/css/site.css', '/js/player.js', '/lib/hls/hls.min.js', '/lib/softdec/softdec.wasm'
    foreach ($page in $pages) {
        $response = Invoke-WebRequest "$address$page" -WebSession $session -SkipHttpErrorCheck
        if ($response.StatusCode -ne 200) { throw "$page gave $($response.StatusCode).`n$(Read-End $log)" }
    }
    # The card that stream links show between two programmes. The server draws it with a library that lies beside the program.
    $channel = (Invoke-WebRequest "$address/admin/channel" -WebSession $session).Content
    if ($channel -notmatch 'src="data:image/png;base64,([A-Za-z0-9+/=]+)"') {
        throw "The server did not draw the card that says which programmes come next.`n$(Read-End $log)"
    }
    $card = [Convert]::FromBase64String($Matches[1])
    Assert-Equal 'The start of the card picture on the channel page' ([BitConverter]::ToString($card[0..7])) '89-50-4E-47-0D-0A-1A-0A'
    if ($card.Length -lt 10000) { throw "The card picture on the channel page has only $($card.Length) bytes." }
    foreach ($licence in 'DejaVu-fonts.txt', 'SkiaSharp.txt', 'SkiaSharp-third-party.txt') {
        if (-not (Test-Path (Join-Path $server "licenses/$licence"))) { throw "The server package lacks licenses/$licence." }
    }
    Stop-Started
    "The server started from its package, the first user logged in, $($pages.Count) pages and files opened, and it drew the card that says what comes next."

    # ---- The command --------------------------------------------------------------------------
    # The names have letters that Windows gets wrong when a program reads them in the wrong code page.
    $chunker = Join-Path $work "neox-chunker-$system"
    $video = Join-Path $work 'Árvíztűrő tükörfúrógép (2020).mkv'
    $subtitles = Join-Path $work 'subtitles.srt'
    Set-Content $subtitles "1`n00:00:01,000 --> 00:00:03,000`nÁrvíztűrő tükörfúrógép`n"
    $make = '-v', 'error', '-f', 'lavfi', '-i', 'testsrc2=size=640x360:rate=25:duration=20',
        '-f', 'lavfi', '-i', 'sine=frequency=440:sample_rate=48000:duration=20', '-i', $subtitles,
        '-map', '0:v', '-map', '1:a', '-map', '2:s',
        '-c:v', 'libx264', '-preset', 'veryfast', '-g', '50', '-pix_fmt', 'yuv420p', '-c:a', 'ac3', '-b:a', '192k', '-c:s', 'srt',
        '-metadata:s:a:0', 'language=hun', '-metadata:s:a:0', 'title=Rendezői kommentár', '-metadata:s:s:0', 'language=hun', $video
    ffmpeg @make
    if ($LASTEXITCODE) { throw 'ffmpeg could not make the test video.' }

    $chunks = Join-Path $work 'chunks'
    $said = & (Join-Path $chunker "neox-chunk$exe") $video --out $chunks 2>&1 | Out-String
    if ($LASTEXITCODE) { throw "neox-chunk failed.`n$said" }
    $folder = (Get-ChildItem $chunks -Directory | Select-Object -First 1).FullName
    $manifest = Get-Content (Join-Path $folder 'manifest.json') -Raw | ConvertFrom-Json
    Assert-Equal 'The title' $manifest.title 'Árvíztűrő tükörfúrógép'
    Assert-Equal 'The year' $manifest.year 2020
    Assert-Equal 'The length' $manifest.duration 20
    Assert-Equal 'The video' $manifest.video.codecName 'h264'
    Assert-Equal 'The sound' ($manifest.audio.codecName -join ', ') 'ac3, aac'
    Assert-Equal 'The name of the sound' ($manifest.audio.label -join ', ') 'Rendezői kommentár, Rendezői kommentár'
    Assert-Equal 'The subtitles' ($manifest.subtitles.label -join ', ') 'Hungarian'
    $files = @($manifest.video.segments) + @($manifest.audio.segments)
    foreach ($file in $files) {
        Assert-Equal "The size of $($file.file)" (Get-Item (Join-Path $folder $file.file)).Length $file.size
    }
    foreach ($file in $manifest.video.initFile, $manifest.poster, $manifest.subtitles.webVttFile) {
        if (-not (Test-Path (Join-Path $folder $file))) { throw "$file is missing." }
    }
    "The command cut the test video into $($manifest.video.segments.Count) video chunks, with both sound tracks and the subtitles."

    # ---- The window app -----------------------------------------------------------------------
    $app = Start-Process (Join-Path $chunker "Neox.Chunker$exe") -PassThru
    $started.Add($app)
    $null = $app.Handle # Without it the exit code can't be read later.
    $deadline = (Get-Date).AddSeconds(90)
    do {
        Start-Sleep -Seconds 1
        if ($app.HasExited) { throw "The window app closed by itself, with exit code $($app.ExitCode)." }
        if ($IsWindows) {
            $app.Refresh()
            $open = $app.MainWindowTitle -eq 'Neox Chunker'
        } else {
            xdotool search --name '^Neox Chunker$' *> $null
            $open = $LASTEXITCODE -eq 0
        }
    } until ($open -or (Get-Date) -gt $deadline)
    if (-not $open) { throw 'The window app is running but did not open its window.' }
    Start-Sleep -Seconds 3
    if ($app.HasExited) { throw "The window app closed by itself, with exit code $($app.ExitCode)." }
    'The window app opened its window and stayed open.'
}
catch {
    # GitHub shows a line of this form as an error on the run's page.
    $message = "$_".Replace('%', '%25').Replace("`r", '').Replace("`n", '%0A')
    "::error title=The $system packages::$message"
    exit 1
}
finally {
    Stop-Started
    Remove-Item $work -Recurse -Force -ErrorAction Ignore
}
