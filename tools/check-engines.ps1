# Runs every kind of ffmpeg, ffprobe and fpcalc job Crate and its engines do, against
# the engines folder, so a smaller ffmpeg build can't quietly lose something.
param([Parameter(Mandatory)][string]$Engines)
$ErrorActionPreference = 'Stop'
$bin = "$Engines/bin"
$ff = "$bin/ffmpeg.exe"; $fp = "$bin/ffprobe.exe"; $py = "$Engines/python/python.exe"
$t = Join-Path ([IO.Path]::GetTempPath()) "crate-check-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $t | Out-Null
function Run { & $args[0] @($args | Select-Object -Skip 1) 2>&1 | Out-String -OutVariable o | Out-Null; if ($LASTEXITCODE) { throw "$($args -join ' ') failed:`n$o" }; $o }
function Codec($f) { (Run $fp -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 $f).Trim() }
function Check($name, $want) { $got = Codec "$t/$name"; if ($got -ne $want) { throw "$name is $got, expected $want" }; Run $ff -nostdin -v error -xerror -i "$t/$name" -map 0:a:0 -f null - | Out-Null; "ok  $name ($got)" }

$tone = @('-f', 'lavfi', '-i', 'sine=frequency=440:duration=8:sample_rate=44100', '-ac', '2')
# Every format a source can hand Crate: MP3 (SoundCloud), AAC (YouTube, Spotify), Opus and
# Vorbis (YouTube, SoundCloud), and lossless originals.
Run $ff -v error -y @tone '-b:a' 128k "$t/a.mp3" | Out-Null;                     Check a.mp3 mp3
Run $ff -v error -y @tone '-c:a' aac '-b:a' 256k "$t/a.m4a" | Out-Null;            Check a.m4a aac
Run $ff -v error -y @tone '-c:a' opus -strict -2 '-b:a' 128k "$t/a.opus" | Out-Null; Check a.opus opus
Run $ff -v error -y @tone '-c:a' opus -strict -2 -f webm "$t/a.webm" | Out-Null;  Check a.webm opus
Run $ff -v error -y @tone '-c:a' vorbis -strict -2 "$t/a.ogg" | Out-Null;        Check a.ogg vorbis
Run $ff -v error -y @tone "$t/a.flac" | Out-Null;                              Check a.flac flac
Run $ff -v error -y @tone '-c:a' alac "$t/b.m4a" | Out-Null;                     Check b.m4a alac
Run $ff -v error -y @tone "$t/a.wav" | Out-Null;                               Check a.wav pcm_s16le
# Crate's Opus fallback: AIFF, and the M4A path.
Run $ff -nostdin -hide_banner -loglevel error -y -i "$t/a.webm" -map 0:a:0 -map_metadata -1 '-c:a' pcm_s16be "$t/c.aiff" | Out-Null; Check c.aiff pcm_s16be
Run $ff -nostdin -hide_banner -loglevel error -y -i "$t/a.opus" -map 0:a:0 -map_metadata -1 '-c:a' aac '-b:a' 256k "$t/c.m4a" | Out-Null; Check c.m4a aac
# What spotDL and yt-dlp do to a download: copy into M4A, fix up the container.
Run $ff -v error -y -i "$t/a.m4a" -map 0:a '-c:a' copy -f mp4 "$t/d.m4a" | Out-Null; Check d.m4a aac
Run $ff -v error -y -i "$t/a.webm" -vn '-c:a' aac "$t/e.m4a" | Out-Null;           Check e.m4a aac
# Artwork: PNG and JPEG in, scaled with lanczos to a JPEG, embedded and read back out.
Run $ff -v error -y -f lavfi -i 'testsrc=size=600x600:duration=1' '-frames:v' 1 "$t/art.png" | Out-Null
Run $ff -v error -y -i "$t/art.png" "$t/art.jpg" | Out-Null
foreach ($src in 'art.png', 'art.jpg') {
    $j = (Run $fp -v error -select_streams v:0 -show_entries 'stream=width,height' -of json "$t/$src") -join "`n"
    if (($j | ConvertFrom-Json).streams[0].width -ne 600) { throw "ffprobe read $src wrong: $j" }
    Run $ff -nostdin -loglevel error -y -i "$t/$src" '-frames:v' 1 -vf 'scale=1000:1000:flags=lanczos' -pix_fmt yuvj420p '-q:v' 2 "$t/cover.jpg" | Out-Null
}
Run $ff -v error -y -i "$t/a.m4a" -i "$t/cover.jpg" -map 0 -map 1 -c copy '-disposition:v' attached_pic "$t/f.m4a" | Out-Null
Run $ff -nostdin -loglevel error -y -i "$t/f.m4a" -an '-frames:v' 1 "$t/out.jpg" | Out-Null
if (-not (Test-Path "$t/out.jpg")) { throw 'artwork did not come back out' }
"ok  artwork"
# Streams: SoundCloud and YouTube hand ffmpeg HLS playlists over HTTPS.
$p = Run $ff -hide_banner -protocols
foreach ($x in 'https', 'tls', 'hls', 'crypto') { if ($p -notmatch "\b$x\b") { throw "ffmpeg lacks the $x protocol" } }
$d = Run $ff -hide_banner -demuxers
foreach ($x in 'hls', 'mpegts', 'mov,mp4', 'matroska,webm', 'ogg', 'mp3', 'flac', 'aiff', 'wav', 'webp_pipe') { if ($d -notmatch [regex]::Escape($x)) { throw "ffmpeg lacks the $x demuxer" } }
# spotDL hands ffmpeg the stream URL itself, so HTTPS must really connect. A web page is
# not audio: "Invalid data" means TLS worked; anything else means it didn't.
$o = & $fp -v error 'https://raw.githubusercontent.com/mcrisner/crate-windows/main/README.md' 2>&1 | Out-String
if ($o -notmatch 'Invalid data') { throw "ffprobe could not fetch over HTTPS:`n$o" }
"ok  streaming protocols and demuxers, HTTPS works"
# Fingerprints.
$fpc = (Run "$bin/fpcalc.exe" -json "$t/a.flac") -join "`n"
if (($fpc | ConvertFrom-Json).fingerprint.Length -lt 20) { throw 'fpcalc gave no fingerprint' }
"ok  fpcalc"
# yt-dlp and spotDL find and accept this ffmpeg.
$ytcode = "from yt_dlp import YoutubeDL; from yt_dlp.postprocessor.ffmpeg import FFmpegPostProcessor as P; p=P(YoutubeDL({'ffmpeg_location': r'$bin'})); assert p.available and p.probe_available, (p.basename, p.probe_basename); print('yt-dlp sees ffmpeg', p._versions)"
Run $py -I -c $ytcode
$sdcode = "import spotdl.utils.ffmpeg as f; assert f.is_ffmpeg_installed(r'$ff'); print('spotDL ffmpeg', f.get_ffmpeg_version(r'$ff'))"
Run $py -I -c $sdcode
Remove-Item $t -Recurse -Force
"All engine checks passed"
