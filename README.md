# Neox Streaming

A streaming platform for your own videos, written in C# for .NET 10. It has a live TV channel whose
programme the admin sets up, and a video library (VOD) beside it. The videos sit in OneDrive as chunks.
The server fetches a chunk only when a viewer needs it, and only while somebody is logged in.

Nothing is ever compressed again. A chunk holds the video and the sound exactly as they were in the
source file, so what a viewer sees is the original quality.

## What is in here

| Folder | What it is |
| --- | --- |
| `src/Neox.Server` | The website: player, video library, TV channel with its guide, admin pages, stream links |
| `src/Neox.Chunker` | Window app that cuts videos into chunks and uploads them to OneDrive |
| `src/Neox.Chunker.Cli` | The same as a command, `neox-chunk` |
| `src/Neox.Chunker.Core` | The cutting and uploading that both chunker apps share |
| `src/Neox.Shared` | The manifest of a title and the OneDrive client, used by server and chunker |
| `tools/softdec` | Builds the video decoder that the player runs for DVD and VC-1 video |
| `tools/filler` | Makes the still picture that a stream link shows while nothing is planned |
| `tests` | The automated tests |

How the parts work together:

1. The chunker cuts a video file into chunks of about six seconds and writes a `manifest.json` beside them.
   It uploads that folder to OneDrive.
2. The admin lets the server look for new titles. The server reads only the manifests.
3. A viewer plays a title or the TV channel. The browser asks the server for one chunk after the other,
   the server fetches each from OneDrive, and the player joins them without a break.

## Ready-to-run builds

`tools/package.sh` makes four packages in `dist/`. They bring .NET along, so the computer that runs them
needs no .NET. The script makes the packages for both systems wherever it runs.

| Package | What is in it |
| --- | --- |
| `neox-server-win-x64.zip`, `neox-server-linux-x64.tar.gz` | The server, and a start script that holds its settings |
| `neox-chunker-win-x64.zip`, `neox-chunker-linux-x64.tar.gz` | The window app `Neox.Chunker` and the command `neox-chunk` |

Each package has a `START-HERE.txt` with the few steps it needs. The server still needs PostgreSQL, and
the chunker still needs ffmpeg. The programs are not signed, so Windows asks before it runs one for the
first time: choose **More info**, then **Run anyway**.

On GitHub, the **Packages** workflow makes the four packages for every pull request and every change of
`main`, and then uses them on a Windows and on a Linux machine the way `START-HERE.txt` says: it starts
the server and logs in, cuts a video, and opens the window app. The packages of a run can be downloaded
from the run's page, under Artifacts. The check itself is `packaging/try-packages.ps1`, which also runs
by hand with PowerShell 7.

## What you need

- .NET 10 SDK, to build it or to run it from the source. The ready-to-run builds need no .NET.
- PostgreSQL. It was built and tested with version 16.
- ffmpeg and ffprobe for the chunker, on the PATH or beside the chunker program. It was built with
  ffmpeg 6.1, and its tests pass with ffmpeg 8.0 and 9.1 as well. The server does not need ffmpeg.
- A Microsoft account with OneDrive, and a free app registration with Microsoft (below).
  To try things out without OneDrive, the server can also read the chunks from a folder of its own.

## Set up the server

### 1. Database

```sh
sudo -u postgres psql -c "create role neox login password 'choose-a-password'" -c "create database neox owner neox"
```

The server creates its tables itself when it starts, and updates them after an upgrade.

### 2. Start it

```sh
cd src/Neox.Server
export ConnectionStrings__Neox="Host=localhost;Database=neox;Username=neox;Password=choose-a-password"
export Admin__Password="the-first-admin-password"
export ASPNETCORE_URLS="http://0.0.0.0:5080"
dotnet run -c Release
```

On Windows set the same three values with `$env:Name = "value"` in PowerShell before `dotnet run`.

To start it from Visual Studio, give it the database setting in one of these two places:

- Run `setx ConnectionStrings__Neox "Host=localhost;Database=neox;Username=neox;Password=choose-a-password"`
  once in a terminal, and start Visual Studio again. Windows keeps the value for your account.
- Or add `;Password=choose-a-password` to the line `"Neox"` under `"ConnectionStrings"` in
  `src/Neox.Server/appsettings.json`. That file is part of the repository, so take care not to commit
  your password.

The variable wins over the file. The file comes without a password, so a server that gets neither stops
with "could not open its database", and the lines under that say what PostgreSQL answered, which setting
was in use and where it comes from.

Then open the address in a browser and log in as `admin`. With `Admin__Password` set, that is the password.
Without it the server makes one up on its first start and writes it once into its log, which is the window
it runs in: `Created the first user. Log in as "admin" with the password … and change it.` Until somebody
has logged in, the login page says where to look, too.

| Setting | What it does |
| --- | --- |
| `ConnectionStrings__Neox` | The PostgreSQL database |
| `Admin__Password` | Password of the first user, `admin`. It is only used while there is no user yet. Without it the server makes one up and writes it into its log once. |
| `DataFolder` | Where the server keeps chunks for a while, the channel logo and its keys. Default: `data` beside the program |
| `ASPNETCORE_URLS` | The address the server listens on |

To install it somewhere, use the ready-to-run package, or `dotnet publish src/Neox.Server -c Release -o /opt/neox`
and start `dotnet /opt/neox/Neox.Server.dll`. A published server keeps its settings, its pages and its data
folder beside the program, wherever it is started from.

On the very first start the server's log shows one failed database command that reads from
`__EFMigrationsHistory`. It is harmless: the server looks for a table that it then creates. The warning
that a key "may be persisted to storage in unencrypted form" is expected too. Those keys are in the data
folder and protect the logins and the stored OneDrive sign-in, so keep that folder private and keep it
when you move the server.

### 3. Register an app with Microsoft

OneDrive only talks to apps that Microsoft knows. Registering one is free and takes a few minutes.
You need it once, and the server and the chunker use the same one.

1. Open the [Microsoft Entra admin center](https://entra.microsoft.com) and go to
   **Entra ID**, **App registrations**, **New registration**.
2. Give it a name. Under **Supported account types** choose
   **Any Entra ID Tenant + Personal Microsoft accounts**, which fits every kind of account. Select **Register**.
3. Copy the **Application (client) ID** from the overview page. That is the client id that the server and the chunker ask for.
4. Under **Manage**, **Authentication**, set **Allow public client flows** to **Yes** and save.
   (It is under "Advanced settings". Both apps sign in with a code that you enter on a Microsoft page, and that needs this switch.)

No redirect address, no secret and no API permission has to be added. When you sign in, the server asks
for permission to read your files (`Files.Read`) and the chunker for permission to read and write them
(`Files.ReadWrite`).

The server and the chunker also ask for the **account type**. It has to fit what the app is registered for,
because Microsoft has a sign-in address for each:

| Supported account types of the app | Account type in the server and the chunker |
| --- | --- |
| Any Entra ID Tenant + Personal Microsoft accounts | Any Microsoft account |
| Personal accounts only | Personal accounts only |
| Any Entra ID Tenant | Work or school accounts only |
| My organization only | My organization only, with the **Directory (tenant) ID** from the overview page |

An app for "My organization only" that signs in with another account type gets the answer `AADSTS50059`
from Microsoft, "No tenant-identifying information found".

If Microsoft says that apps can no longer be created outside a directory, your Microsoft account has no
directory yet. Creating a free Azure account gives it one.

These steps follow Microsoft's pages
[Register an application](https://learn.microsoft.com/entra/identity-platform/quickstart-register-app) and
[Desktop app that calls web APIs: App registration](https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-overview)
as they were in December 2026. Microsoft renames things there from time to time.

### 4. Connect the storage

Log in as `admin` and open **Admin**, **Storage**.

- Enter the client id, choose the account type that fits the app registration, and name the OneDrive folder that holds
  the titles (default `Neox`). Save, then **Connect OneDrive**: the page shows a code and a Microsoft
  address. Open it, enter the code and sign in with the account that holds the videos.
- Or choose **A folder on this server** and name a folder that the chunker wrote into.

The same page sets how much space chunks may take on the server (default 20 GB), how long they stay for
viewers with quick jumps (default 6 hours), how many chunks are fetched ahead, and how long the download
log is kept (default 90 days).

### 5. Add videos, then set up the channel

- **Admin**, **Library**, **Look for new titles** finds what the chunker uploaded. Titles can be renamed,
  hidden from the video library, or removed.
- **Admin**, **Channel**: the channel's name, the time zone of the programme, and the logo
  (PNG, WebP, GIF or JPEG, with corner and opacity). Each viewer can switch the logo off for themselves.
  The page also shows the card that the channel shows [between two programmes](#between-two-programmes).
- **Admin**, **TV programme**: add slots. A slot is on certain days of the week, or on one date.
  - A **series slot** has its own time and continues with the next episode at every showing.
  - A **slot for one title** shows a film.
  - A **repeat slot** shows again what another slot showed last, for example a morning repeat of the
    evening episode.

  A programme that is still running when the next slot starts is cut off there. The **Guide** shows the
  result for the next seven days.
- **Admin**, **Users**: add viewers and admins, set passwords, log somebody out, and set after how many
  hours without activity a login ends (default 24).
- **Admin**, **Download log** lists every chunk that was fetched: when, for whom, which title and file,
  how large, how long it took, and why. Tries that were refused are listed too.

## Cut and upload videos

Both chunker apps do the same thing.

```sh
dotnet run --project src/Neox.Chunker                     # the window app
dotnet run --project src/Neox.Chunker.Cli -- --help       # the command
```

In the window app, add or drop video files, check the titles that it read from the file names, choose
the folder for the chunks, and press **Start**. With **Upload to OneDrive** ticked it asks you once to
sign in with a code, and uploads every title after cutting it.

```sh
neox-chunk "My Show S01E02.mkv" "My Film (2019).mkv" --out chunks
neox-chunk "My Film (2019).mkv" --out chunks --upload --client-id 00000000-0000-0000-0000-000000000000
```

The chunker signs in with the same client id and the same account type as the server. The window app
has both under **OneDrive**. The command takes the account type as `--tenant`: `common` for any Microsoft
account, which it uses when nothing is given, `consumers` for personal accounts, `organizations` for work
or school accounts, or the Directory (tenant) ID of an app for "My organization only". It remembers both.

The ready-to-run chunker package holds both programs for a computer without .NET, for Windows and for
Linux. For another system, `dotnet publish src/Neox.Chunker -c Release -r osx-arm64 --self-contained -o chunker`
makes the window app by hand. That was not tried.

What the chunker does with a file:

- **Video** is copied, never compressed again. Chunks start at key frames, so they run six seconds or a
  little longer. The length can be changed.
- **Every sound track** is copied as it is. Beside every track that is not AAC already (AC-3, DTS,
  TrueHD, FLAC and others) it adds an AAC copy, for the browsers and TVs that can't play the original.
  That copy is the only thing the chunker ever encodes, and it can be switched off.
- **Every subtitle** is kept as it was. Text subtitles also get a WebVTT version for the browser.
  Picture subtitles, the kind that DVDs and Blu-rays carry, stay as they are and the player draws them.
- The **title, series, season and episode** are read from the file name: `My Show S01E02.mkv`,
  `My.Show.1x02.mkv`, `My Film (2019).mkv`. All of it can be changed before cutting.
- A poster picture is taken from the video.

Each title becomes one folder: `manifest.json`, `poster.jpg`, `v/` with the video chunks, `a0/`, `a1/`
with the sound tracks (`a0c/` is the AAC copy of `a0`), and the subtitle files. On upload the manifest
goes last, so the server never sees a title that is only half there.

Rip discs into Matroska files first, for example with MakeMKV. A `.vob` file taken straight from a DVD
works for picture and sound, but it does not carry the colours of the subtitles, and ffmpeg often does
not find subtitles in it at all.

## Watching in the browser

The player shows the full running time of a title, lets the viewer jump anywhere, and offers every
sound track and subtitle of the source file.

- **Video that browsers decode** (H.264 everywhere, HEVC and AV1 where the device can) plays through the
  browser's own decoder.
- **DVD video (MPEG-2), MPEG-1 and VC-1** are decoded by the player itself, with FFmpeg's decoders
  compiled to WebAssembly. That works in any current browser, but it uses the processor: on one core of
  a 2.1 GHz Xeon the decoder did about 940 pictures a second for DVD video and about 230 for full HD
  MPEG-2 at 20 Mbit/s. HD VC-1 is heavier and was not measured. When a device can't keep up, the player
  leaves out pictures that no other picture needs. Interlaced video is shown with its two fields blended.
- **Sound**: the player offers each track in a form the browser can play, the original where it can and
  otherwise the AAC copy.
- **Subtitles**: text subtitles, and the picture subtitles of DVDs (VobSub) and Blu-rays (PGS).
  Other picture subtitles, such as those of TV recordings, are kept in the title's folder but not shown.
- **Quick jumps** is a switch for each viewer. With it the server keeps the chunks near the viewer's
  position, and those already watched, for some hours, so jumping back and forth is fast. Without it a
  chunk is deleted from the server two minutes after its last use.

The TV page plays what the guide says is on, at the position it is at right now.

### Between two programmes

When a programme ends before the next one starts, the channel fills the time by saying what comes next:
up to three programmes with their start times, in the time zone of the programme. A programme of a
later day has its day in front, and one that is more than six days away its date.

- The player on the TV page writes the list over the picture, under **Coming up next**.
- A stream link gets a card with the same list: a still picture with silence that lasts exactly until
  the next programme starts. It also has the channel's name and, for viewers who left the logo on, the
  logo in its corner. The server draws the card and makes it into video itself. It needs no ffmpeg for
  that, and the programmes are sent as they are.
- While nothing is planned at all, both say that nothing is on.

Nothing has to be set up for this. **Admin**, **Channel** shows the card as it is at that moment. The
card is written in the DejaVu Sans font, which has Latin, Greek and Cyrillic letters. For other writing,
such as Chinese or Japanese, the server takes a font of its computer, and where that has none, the
card shows small boxes in place of those letters.

## Stream links for TVs and other players

A viewer can make a personal stream link under **Settings**. It plays the TV channel in an IPTV app on
a smart TV, in VLC, Kodi and similar players. The TV or player decodes the video itself, so DVD and VC-1
video cost the server and the browser nothing there.

| Address | For |
| --- | --- |
| `/stream/<key>/channels.m3u` | IPTV apps: the channel with its logo and the address of its guide |
| `/stream/<key>/tv.m3u8` | VLC, Kodi and most players |
| `/stream/<key>/tv.ts` | A plain, endless stream, for players that take nothing else |
| `/stream/<key>/guide.xml` | The programme guide in XMLTV form, which the first address points to |

- A player that opens the link starts at what is on at that moment, as the TV page does.
- The link only plays while its user is logged in on the website. Logging out switches it off at once,
  on every browser of that user. The channel list and the guide stay readable with the key.
- While no player reads the stream, the server downloads nothing for it. It stops about a minute after
  the last request.
- Watching through the link counts as activity, so the login does not end under a running stream.
- The viewer or an admin can make a new link, which ends the old one, or remove it. An admin can switch
  stream links off for everybody under **Admin**, **Users**.
- What is fetched for a link is in the download log under the user's name, marked as a stream link.
- Between programmes the link shows the card with the programmes that come next, so players don't give
  up. See [Between two programmes](#between-two-programmes). A changed programme reaches a running
  stream, and that card, after about half a minute.
- The link carries the picture and up to six sound tracks. Subtitles are on the website only.

The sound setting of the link decides what the player gets:

| Setting | Sound |
| --- | --- |
| Original sound, but the AAC copy in place of DTS | The default. Works on most TVs |
| Always the original sound | For VLC, Kodi and other players that decode everything |
| AAC wherever there is a copy | For players that only decode AAC |

Sound that a stream of this kind can't carry (TrueHD, FLAC, Opus and others) is always replaced by its
AAC copy. Video in AV1 or VP9 is not carried: during such a programme the link shows the card with the
programmes that come after it.

About Samsung TVs from 2018: Samsung's
[2018 TV Video Specifications](https://developer.samsung.com/tv/develop/specifications/media-specifications/2018-tv-video-specifications)
list MPEG-2, VC-1, H.264 and HEVC video and AC-3, Dolby Digital Plus and AAC sound, and say that DTS is
not supported. That is why the default sound setting swaps DTS for the AAC copy.

## When the server downloads

- A chunk is fetched from OneDrive only for a viewer who is logged in and active: the site is open in a
  browser, or a player reads that user's stream link. About two and a half minutes after the last sign
  of life, or at once after a logout, nothing is fetched for that user any more.
- When nobody is active, the server asks OneDrive for nothing at all, not even for the library search.
- Every download is written to the log, and so is every try that was refused.
- The server is not a second store of the videos. Chunks stay two minutes after their last use, or for
  the hours set for quick jumps, within the space set on the storage page.

## Putting it on the internet

Run the server behind a reverse proxy that adds HTTPS, such as Caddy or nginx.

- Let the server listen on the local address only (`ASPNETCORE_URLS=http://127.0.0.1:5080`) and set
  `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`. The server then believes the proxy about the visitor's
  address and about HTTPS. Only set it when the server can't be reached around the proxy, because it
  believes anybody who sends those headers. The limit of ten password tries a minute counts by address,
  so it needs this to tell visitors apart.
- The proxy has to pass the `Host` header on, so that the stream links on the settings page show the
  public address.
- For the plain stream (`tv.ts`) switch off response buffering in the proxy and allow long responses.

For a Microsoft national cloud, `OneDrive__Authority` and `OneDrive__GraphUrl` replace the sign-in and
Graph addresses.

## Development

```sh
dotnet build Neox.slnx
dotnet test                                                              # 184 tests, 38 more need a database
NEOX_TEST_DB="Host=localhost;Username=neox;Password=..." dotnet test     # all 222
node --test tests/js/*.test.mjs                                          # 8 tests of the subtitle pictures
```

- `NEOX_TEST_DB` names a PostgreSQL server and a role that may create databases. Each test class makes
  its own database and drops it afterwards.
- Tests that need ffmpeg are skipped where it is not installed. The subtitle tests need Node 20 or later.
- On GitHub, the **Tests** workflow runs all of them on a Linux and on a Windows machine, for every pull
  request and every change of `main`.
- OneDrive is tested against a stand-in that was built from Microsoft's documentation and runs inside the tests.
- The window app is built with Avalonia, which sends build statistics unless `AVALONIA_TELEMETRY_OPTOUT=1` is set.
- `dotnet tool restore`, then `dotnet ef migrations add <Name> --project src/Neox.Server` adds a database change.
- `tools/softdec/build.sh` builds `softdec.wasm` again. It needs Emscripten and downloads the FFmpeg source.
- `tools/filler/make.sh [picture.png]` makes the still picture again that stream links show while nothing is planned,
  from your own picture if you give one. The card between two programmes takes its length and its silence from that clip.

## What was checked, and what was not

Checked with the automated tests and by hand:

- The automated tests pass on Linux and on Windows, with ffmpeg 6.1, 8.0 and 9.1.
- The chunks hold the source's compressed pictures and sound byte for byte, for H.264, MPEG-2 and several
  sound formats. The player's own decoder gives the same pictures as ffmpeg, bit for bit, for MPEG-2 and VC-1.
- Titles and the TV channel play in headless Chromium without a gap between chunks, with jumps, sound
  tracks, text subtitles and picture subtitles. The picture subtitles are drawn the same as ffmpeg draws them.
- A stream link played a whole run of ten programmes in VLC, and every picture and sound frame of that
  run decoded without an error.
- The card between two programmes: ffmpeg and OpenH264, two decoders that share no code, show the video
  that the server makes from a card exactly as the card was drawn, in every picture. On a running
  server, stream links were recorded through several changes between cards and programmes: in ffmpeg
  every picture of a card was the same, each card named the right programmes, and no picture at a change
  was faulty. VLC played the same links and showed the cards, with the logo and without it. Headless
  Chromium showed the list on the TV page.
- Logging out stops the stream link and all downloads, nothing is downloaded while nobody is logged in,
  and every download is in the log.
- OneDrive sign-in, download and upload, including expired sign-ins, errors and interrupted uploads,
  against the stand-in. That includes an app for one organization, which the stand-in refuses at the
  other sign-in addresses with Microsoft's `AADSTS50059`.
- The ready-to-run packages, on a Linux and on a Windows machine of GitHub (Windows Server 2025 with
  ffmpeg 9.1): the server started from its start script on an empty database, the first user logged in
  and the pages opened, the command cut a video, and the window app opened its window.

Not checked, because it was not possible here:

- **A real Samsung TV**, or any other TV. The stream link was only played in VLC and read by ffmpeg.
  That goes for the card between two programmes as well: it is H.264 video of the simplest kind, which
  every H.264 decoder has to handle, but no TV has shown it yet.
- **The card on Windows, by a person.** The tests draw cards there and the check of the packages sees
  that the packaged server draws one, but nobody has looked at a card that Windows drew. Letters that
  the card's font lacks were only tried on a Linux machine that has no font for them.
- **Microsoft's real services.** Sign-in, OneDrive download and upload ran only against the stand-in.
- **Real discs.** Every test video was made with ffmpeg. ffmpeg can't make VC-1 video, so VC-1 was tested
  with a small clip that was put together by hand around a real VC-1 picture. Subtitles of real DVDs and
  Blu-rays were not tried, and neither were DVDs whose pictures are stored as two separate fields.
- **Browsers other than Chromium**, and phones.
- **HD VC-1 speed** in the player, and long runs with many viewers at once.
- The OneDrive sign-in and upload **inside the window app**. The same code ran through the tests, and the
  window app cut videos on a test screen.
- **The window app on Windows, by a person.** The check on GitHub only sees that it opens its window.
  Nobody has looked at it there or cut a video with it. The command, which shares the cutting, did cut
  one on Windows.

## If something does not work

- **The server stops right after its start with "could not open its database"**: the lines under that say
  why. `No password has been provided` means that the setting in use has no password, which is how
  `appsettings.json` comes. The server was then started without the variables of
  [Start it](#2-start-it), or the program of a ready-to-run package without its start script.
- **Connect OneDrive, or the chunker's sign-in, answers with a number that starts with `AADSTS`**: that is
  Microsoft's answer. For the ones that a new app registration usually gets, the server and the chunker put
  what to change in front of it. `AADSTS50059` and `AADSTS50194` mean that the app is registered for
  "My organization only": choose that account type and enter the Directory (tenant) ID.
  `AADSTS7000218` means that **Allow public client flows** is not set to Yes. `AADSTS700016` means that
  the client id is wrong, or that the account type does not fit the app registration.
- **Nobody knows the password of `admin`**: it is in the log of the very first start. Another admin can
  give `admin` a new one on the Users page. Without one, stop the server, run `delete from "Users";` in its
  database and start it again: it then makes the first user anew and writes a new password. That removes
  all users and nothing else.
- **A title shows "This browser can't play … video"**: the browser has no decoder for it. HEVC, for
  example, only plays where the device supports it. The stream link is the way around it on a TV.
- **Between programmes a stream link says that nothing is on, although programmes are planned**: the
  server could not draw the card. It says so once in its window, with the reason, and **Admin**,
  **Channel** says it too. The usual reason is that `libSkiaSharp`, which lies beside the program in a
  ready-to-run package, is missing or was made for another system. The programmes play all the same.
- **The library search finds nothing**: it only works while you are logged in, and it skips folders
  without a `manifest.json`, which is what a running upload looks like.
- **Downloads fail with 401 while the library search still works**: look at Microsoft's service status
  before anything else. On 12 and 13 November 2026 an outage at Microsoft did exactly that to OneDrive.
- **OneDrive is disconnected after a long time without viewers**: Microsoft can end a sign-in that was
  not used for months. Connect again on the storage page.

## Software from others

- [hls.js](https://github.com/video-dev/hls.js) 1.7.5, Apache License 2.0, in `src/Neox.Server/wwwroot/lib/hls`.
- `softdec.wasm` holds the MPEG-1, MPEG-2 and VC-1 decoders of [FFmpeg](https://ffmpeg.org) 8.0.1, under the
  GNU Lesser General Public License 2.1 or later. Its notice and the licence are in
  `src/Neox.Server/wwwroot/lib/softdec`, and `tools/softdec/build.sh` builds it again from the source.
- The chunker runs the ffmpeg that is installed on the computer. It does not contain it.
- The card between two programmes is drawn with [SkiaSharp](https://github.com/mono/SkiaSharp) 3.119.4, MIT License,
  which holds Google's Skia graphics library, and it is written in the
  [DejaVu Sans](https://dejavu-fonts.github.io) fonts 2.37, which lie in `src/Neox.Server/Streaming/Card`
  with their licence. A published server has these licences in its folder `licenses`.
- NuGet packages: Entity Framework Core and Npgsql for the database, Avalonia for the window app, xunit for the tests.
