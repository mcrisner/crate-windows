# Crate for Windows

A crate-digging tool for DJs. Search Apple Music, Spotify and SoundCloud or paste links to download the best available audio, auto-tagged into one library folder. Skips duplicates, upgrades low-bitrate files, and exports playlists to rekordbox. 

## Install

1. Download `CrateForWindows-win-Setup.exe` from the latest [release](../../releases/latest).
2. Open it. If Windows says it protected your PC, click **More info**, then **Run anyway**.
3. Crate opens when it's done. If Windows asks to install a Microsoft Visual C++ runtime, say yes.

Updates arrive automatically. Click **Restart to update** when the banner appears, or just close Crate and it will update.

Music goes to `Music\library` in your user folder by default. Change it in Settings.

## YouTube Music cookies (better quality)

Without cookies, most Spotify and Apple Music tracks come out at 128 kbps. With a YouTube Music Premium account you can get 256 kbps.

1. In your browser, sign in to <https://music.youtube.com>.
2. Use a cookies.txt export browser extension to save the cookies for that site as a `.txt` file in Netscape format.
3. In Crate, open **Settings**, and next to **YouTube Music cookies** click **Choose…** and select the file.
 
Anyone with that file can use your account, so keep it private. Export it again if quality drops back to 128 kbps.

## rekordbox

Click **rekordbox** on the Queue page for instructions. Crate only writes an XML file that you import, so it never touches rekordbox's own database.
