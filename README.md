# Crate for Windows

Paste Spotify, SoundCloud or Apple Music links. Crate downloads the best audio it can find, tags it, skips what you already have, and hands playlists to rekordbox. Windows 10 (2004) or 11, 64-bit.

## Install

1. Download `CrateForWindows-win-Setup.exe` from the latest [release](../../releases/latest).
2. Open it. If Windows says it protected your PC, click **More info**, then **Run anyway**. This appears because Crate isn't signed with a paid certificate.
3. Crate opens when it's done. Everything it needs is included. If Windows asks to install a Microsoft Visual C++ runtime, say yes.

Updates arrive by themselves. Click **Restart to update** when the banner appears, or just close Crate and it updates then.

Music goes to `Music\library` in your user folder. Change it in Settings.

## YouTube Music cookies (better quality)

Without cookies most Spotify and Apple Music tracks come out at 128 kbps. With a YouTube Music Premium account you can get 256.

1. In your browser, sign in to <https://music.youtube.com>.
2. Use a cookies.txt export extension to save the cookies for that site as a `.txt` file in Netscape format.
3. In Crate, open **Settings**, and next to **YouTube Music cookies** click **Choose…** and pick the file.

Anyone with that file can use your account, so keep it private. Export it again if quality drops back to 128.

## rekordbox

Click **rekordbox** on the Queue page for the steps. Crate only writes an XML file that you import. It never touches rekordbox's own database.

## If something goes wrong

- A link fails: open **Needs attention** and try **Retry**, or pick another source. **Update Engines** there fixes many download errors.
- Crate says files are missing: your antivirus may have removed them. Reinstall.
- Uninstall from Windows Settings › Apps. Your music stays.
