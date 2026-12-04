# Not at parity with the Mac app

## Not tested yet
- The whole app was written on a Mac without a Windows compiler. The first GitHub Actions run is the first compile and the first test run.
- The screens have never been seen. Spacing, icons, light and dark, dragging links in, and keyboard shortcuts need a look on a real PC.
- Installing, updating and delta updates can only be tested from the second release on.

## Left out
- `crate-cli`, the command-line tool.
- The Mac's one-time repairs for old playlists and file names (strip dates, dedupe by name, playlist repair). A new Windows library has nothing to repair.
- The setup screen that installs tools. Windows bundles them; a dialog appears if any are missing.
- The inspector's width can't be dragged (fixed at 360).
- High-contrast themes aren't specially handled.

## Same as the Mac, but worth knowing
- Pasted SoundCloud set links don't work ("SoundCloud sets are coming in Phase 2."). Sets found through Search do.
- YouTube and Bandcamp links can't be queued ("arrive in a later phase").

## Windows differences on purpose
- Finder, Trash, Keychain and Command became Explorer, Recycle Bin, Credential Manager and Ctrl.
- SF Symbols became Segoe Fluent icons with the same meaning.
- Small captions are 11 px instead of 10 so they stay readable.
- Clear History is in the File menu; the sidebar uses Mica.
- Settings has an Updates section, and the app can require an update before downloading.
- Characters Windows doesn't allow in file names are replaced.
- A few unusual Unicode letters may compare differently when matching titles.
- The Mac's file and playlist history isn't imported.

## Known risk
- The spec asked for .NET 8. Microsoft stopped supporting it on November 10, 2026. It still works because it's bundled, but gets no more security fixes.
