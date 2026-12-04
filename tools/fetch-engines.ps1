# Builds the engines folder: Python with spotDL, scdl and yt-dlp, plus ffmpeg,
# fpcalc and deno. Every download is checked against a pinned hash.
# -FFmpeg: a folder from tools/build-ffmpeg.sh (what releases ship). Without it, the
# larger stock build is used, which is fine for local work.
param([Parameter(Mandatory)][string]$Out, [string]$FFmpeg)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$work = Join-Path ([IO.Path]::GetTempPath()) "crate-engines-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $work, "$Out/bin" | Out-Null

function Get-Zip($name, $url, $sha) {
    $zip = "$work/$name.zip"
    Invoke-WebRequest $url -OutFile $zip -MaximumRetryCount 4 -RetryIntervalSec 5
    $got = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($got -ne $sha) { throw "${name}: expected $sha, got $got" }
    Expand-Archive $zip "$work/$name"
    "$work/$name"
}
function Copy-Exe($folder, $exe) {
    $f = Get-ChildItem $folder -Recurse -Filter $exe | Select-Object -First 1
    if (-not $f) { throw "$exe not found" }
    Copy-Item $f.FullName "$Out/bin/$exe"
}
function Invoke-Checked { & $args[0] @($args | Select-Object -Skip 1); if ($LASTEXITCODE) { throw "$($args[0]) failed ($LASTEXITCODE)" } }

$py = Get-Zip 'python' 'https://api.nuget.org/v3-flatcontainer/python/3.14.10/python.3.14.10.nupkg' 'f54ba67c9951c3d773ea47d2bb095150c037c399f0423a968bcda22809241784'
Copy-Item "$py/tools" "$Out/python" -Recurse
if ($FFmpeg) {
    Copy-Item "$FFmpeg/*.exe", "$FFmpeg/*.dll" "$Out/bin"
} else {
    $ff = Get-Zip 'ffmpeg' 'https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip' 'b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd'
    Copy-Exe $ff 'ffmpeg.exe'
    Copy-Exe $ff 'ffprobe.exe'
}
$ch = Get-Zip 'fpcalc' 'https://github.com/acoustid/chromaprint/releases/download/v1.6.2/chromaprint-fpcalc-1.6.2-windows-x86_64.zip' 'b74369726676670af3ab0eadff45f960cf969fdf4a87a971ba37eaf8d530e874'
Copy-Exe $ch 'fpcalc.exe'
$de = Get-Zip 'deno' 'https://github.com/denoland/deno/releases/download/v2.9.8/deno-x86_64-pc-windows-msvc.zip' 'cba84b26e0df5ae7f74fc66b86a95b866872a86292ebd84fa1e959927edd93bf'
Copy-Exe $de 'deno.exe'

$python = "$Out/python/python.exe"
# --no-deps: the lock file lists everything, so nothing unpinned slips in.
Invoke-Checked $python -I -m pip install --no-deps --no-warn-script-location --disable-pip-version-check -r "$PSScriptRoot/requirements.lock"
# Lets Update Engines add newer packages without touching the installed app.
'import sys, os; p=os.environ.get("CRATE_ENGINES"); p and os.path.isdir(p) and sys.path.insert(0,p)' | Set-Content "$Out/python/Lib/site-packages/crate_engines.pth" -Encoding ascii

# Never used by Crate: pip's own installer copy (pip itself stays for Update Engines),
# and Pillow's AVIF plugin, which Pillow skips cleanly when it's missing.
Remove-Item "$Out/python/Lib/ensurepip" -Recurse -Force
Get-ChildItem "$Out/python/Lib/site-packages/PIL" -Filter '_avif*.pyd' | Remove-Item -Force

Invoke-Checked $python -I -c 'import spotdl, scdl, yt_dlp, mutagen, curl_cffi, ytmusicapi, yt_dlp_ejs, PIL.Image'
Invoke-Checked $python -I -m yt_dlp --version
Invoke-Checked "$Out/bin/ffmpeg.exe" -hide_banner -version
Invoke-Checked "$Out/bin/fpcalc.exe" -version
Invoke-Checked "$Out/bin/deno.exe" --version
Remove-Item $work -Recurse -Force
