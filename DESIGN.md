# Crate for Windows: design spec

Read from the Swift views on 2026-12-03 (Mac commit `db4973e`). Paths are under `Sources/Crate/` in the Mac repo.
1 Mac point = 1 DIP. "Win:" marks a Windows adaptation. "Implicit" marks a value SwiftUI or macOS supplies rather than the source.

## Foundations

### Type (SwiftUI text styles; sizes are macOS's, implicit)
| Style | Mac | Windows (Segoe UI Variable Text) |
|---|---|---|
| title2 semibold | 17 | 17 SemiBold |
| title3 | 15 | 15 |
| headline | 13 bold | 13 SemiBold |
| body / body medium | 13 | 13 / Medium |
| callout | 12 | 12 |
| caption / caption2 | 10 | 11 (Win: Segoe at 10 is below Windows' legible minimum) |
Digits that change use tabular figures (`.monospacedDigit()`): pills, counts, durations, dates, quality.

### Color
| Token | Value | Source |
|---|---|---|
| Accent | the Mac app sets none, so it's macOS's default blue: #0088FF light, #0091FF dark | `build-app.sh` (no accent asset) |
| Spotify | #1CBA54 (0.11, 0.73, 0.33) | `UI/Design.swift` |
| SoundCloud | #FF6B00 (1.0, 0.42, 0.0) | `UI/Design.swift` |
| Apple Music | #FA425C (0.98, 0.26, 0.36) | `UI/Design.swift` |
| YouTube | #E61A1A (0.9, 0.1, 0.1) | `UI/Design.swift` |
| Bandcamp | #1C99B0 (0.11, 0.6, 0.69) | `UI/Design.swift` |
| Green / orange / red | macOS system colors: #34C759/#30D158, #FF8D28/#FF9230, #FF383C/#FF4245 | implicit |
| Secondary, tertiary text | WinUI `TextFillColorSecondaryBrush`, `TextFillColorTertiaryBrush` | implicit |
Stage tint: ready green; needs attention and needs choice orange; already in library, cancelled, queued secondary; all active stages accent (`UI/Design.swift`).

### Shared parts (`UI/Design.swift` unless noted)
- **Pill**: capsule, padding 8 × 3, icon-to-text gap 4, caption medium, text in the tint, background tint at 13%. Never wraps.
- **Panel** (`glassPanel`): corner 18 on the paste box, search field and Upgrades header; inner padding 14, outer padding 16. Win: card fill and 1 px card stroke over Mica.
- **FilterBar**: capsules, gap 6, padding 14 × 6, callout medium; on = accent with white text, off = quaternary fill. Row padding: 16 sides, 4 bottom.
- **ListHeading**: headline, secondary, 8 above (0 when first), 2 below, no separator, not selectable.
- **TopMessage** (`UI/SearchScreen.swift`): symbol 30 in a fixed 40-high box, title3 semibold secondary, callout secondary text (max width 360), gap 8, 16 sides, 56 from the top. Tops never float mid-window.
- **ArtworkThumb** (`UI/QueueScreen.swift`): corner 6, quaternary fill with a music note while empty. Circle for SoundCloud and Spotify artists.
- **SpotifyMark** (`UI/SpotifyMark.swift`): 32 flat circle with three cut-out waves, same path data.

### Windows frame
- Mica backdrop, title bar extended into content, light/dark follows the system.
- Window minimum 760 × 520 (`CrateApp.swift`). Win: default 1080 × 720.
- Sidebar 200 wide (Mac min 180, ideal 200, max 300), left, never collapsing to a hamburger (`UI/RootView.swift`).
- Content column minimum 520 × 320 (`UI/RootView.swift`).
- Win: title-bar menu **File › Clear History…** (disabled when empty) replaces the Mac menu bar (`CrateApp.swift`). Settings is the NavigationView settings item (Mac: Cmd-comma window); Ctrl+comma opens it.

### Icons (SF Symbol → Segoe Fluent glyph)
magnifyingglass → Search E721 · tray.and.arrow.down → Download E896 · arrow.up.circle → Upload-style up arrow E74A · exclamationmark.triangle → Warning E7BA · clock → History E81C / Recent E823 · folder → E8B7 · music.note.list → MusicInfo E90B · link → E71B · doc.on.clipboard → Paste E77F · xmark → E711 · xmark.circle.fill → E711 · checkmark(.circle) → E73E · pause.circle → E769 · circle.dotted → progress ring / E9F5 · cloud.fill → E753 · music.note → E8D6 · play.rectangle.fill → E768 · waveform → E9E9 · arrow.down.circle → E896 · person.crop.circle.fill → Contact E77B · ellipsis.circle → More E712 · arrow.right → E72A · hourglass → E916 · square.stack → E8FD · arrow.triangle.2.circlepath → Sync E895 · doc.on.doc → Copy E8C8 · questionmark → E897 · wifi.exclamationmark → E783.

## Sidebar (`UI/RootView.swift`)
Order: Search, Queue, Needs attention, Upgrades, History. Needs attention shows only when something is in it; when it empties while open, the app goes to Queue. Badges: Queue = unfinished items, Needs attention = its count, Upgrades = waiting upgrades; none on Search and History.
Footer, padding 12: folder icon, library folder name (callout medium), index and fingerprint status (caption secondary, at most 2 lines). Click reveals the folder. Help: "Reveal the library folder in Explorer". No logs anywhere in a sidebar or inspector.
Opens on **Search**.

## Search (`UI/SearchScreen.swift`)
- Field in a panel: icon title3 secondary, text title3, gap 10, spinner always reserving its space, clear button when not empty (help "Clear search"). Focused on opening and after Clear. Placeholder: "Songs, artists, albums"; SoundCloud: "Tracks, sets, artists on SoundCloud".
- Source picker, centered in the title row: **Apple Music, Spotify, SoundCloud**. Saved at once; the highlight moves first and the search follows 160 ms later. Old results stay, dimmed to 45% and not clickable, until the new source answers. No animation.
- Typing waits 450 ms (Apple) or 350 ms (others) and needs 2 characters; Enter searches now. 40 cached searches, 10 minutes each. Spotify/SoundCloud sessions are opened when the screen appears.
- Title row right: "Download N Selected" when anything is ticked.
- Filter row whenever there are results: All, Songs (n), Artists (n), Albums (n); SoundCloud says Tracks and Sets. Kinds without results are left out. Headings always show, in the order Songs, Albums, Artists.
- Track row: checkbox, artwork 36 (or number, 24 wide right-aligned, on albums), title body medium, "artist · album" callout secondary, match pill ("In library" green check / "Possible match" orange question mark), duration, download button. Gap 12, vertical padding 2, line gap 2. Download help: "Download" / "Already in your library; Crate will skip it" / "Same name as a file you have, but the length differs or is unknown. Crate will ask."
- Collection and artist rows: artwork 42, gap 12, vertical padding 3, line gap 2. The second line is left out when empty so a lone name stays centered.
- Empty: "Search <source>" / "Find a song, album, or artist."; "Searching…"; "No results"; "Search failed" + the error.
- Detail page: artwork 120, title2 semibold (2 lines), subtitle title3 secondary, "year · N tracks" callout; gap 16, padding 16, actions 6 below: **Download Album** (or **Download All**), **Download N Selected**, **Select** menu (All, Not in Library, None). "Couldn't load tracks".
- Artist page: albums newest first; "No albums found"; "Couldn't load albums"; "Partial list: Spotify returned X of Y releases." in orange.

## Queue (`UI/QueueScreen.swift`)
- Notice bar when paused by a service: hourglass, callout, **Resume Now**; orange 12%, padding 16 × 8.
- Paste box panel: link icon, one-line title3 editor growing to 5 lines, **Paste** (when the clipboard has a link and the box is empty), **Add to Queue** / **Add N to Queue** (accent; Ctrl+Enter). Enter checks the links, Shift+Enter adds a line. Placeholder: "Paste or drop Spotify, SoundCloud, or Apple Music links"; with cards: "Add another link". Below: "Press Enter to check this link/these links" or the last notice. Drop target: 2 px accent border.
- Link cards: artwork 36, title body medium, callout secondary, source pill, 18-wide state (spinner, green check, red mark), remove button; padding 8, corner 10, gap 6, list at most 190 high.
- "N completed" callout + **Clear Completed** (help: "Remove finished tracks from this page. Files and rekordbox playlists aren't affected."), padding 16 × 8.
- Row: artwork 42, gap 12, vertical padding 5; title body medium, "artist · message" callout, orange caption flags. **Source and quality pills in a 120-wide left-aligned column, stage in a 160-wide left-aligned column**, so pills line up. Quality pill orange under 120 kbps. Progress bar 110 wide while downloading or reading a list.
- Kept despite a failed check: the Ready pill turns orange with a warning icon; help "Kept despite a check: …".
- Stages: Queued, Resolving, Checking library, Downloading, Tagging, Verifying, Ready, Already in library, Needs your choice, Needs attention, Cancelled; Paused.
- Choice buttons (small): Skip / **Download**; Discard / **Keep**; Keep Mine / **Add Copy**; "N sources to pick from".
- Batch header: kind icon in the source's color, title headline, "Source kind · N tracks", pill "In rekordbox Inbox"; pills "N downloaded", "N already in library", "N in progress", "N need attention"; "X of N"; progress bar. Vertical padding 6. Singles get a "Tracks" heading when batches are shown.
- Context menu: Pause/Resume, Cancel, Retry, Reveal in Explorer, Copy Diagnostics, separator, Remove from Queue.
- Inspector (selection opens it), 360 wide (300 to 520): artwork 72, title headline, subtitle, album caption; "Already in your library", "Better version available" and "Find another source" groups; **Copy Diagnostics**, **Reveal in Explorer**. No log.
- Title row: Paste Link (when the clipboard has one), Library, rekordbox.
- Empty: "Nothing queued" / "Paste Spotify, SoundCloud, or Apple Music links above."

## Needs attention (`UI/OtherScreens.swift`)
Rows: artwork 44, title headline, subtitle, message caption (2 lines), "Step N of 6" caption, "N sources" pill, ⋯ menu (Retry, Search YouTube for Sources, separator, Search Bandcamp, Search Beatport). Vertical padding 4. Title row: **Update Engines** / "Updating…", **Copy as Text**. Empty: "All clear" / "Tracks Crate couldn't finish show up here."

## Upgrades (`UI/UpgradesScreen.swift`)
- Header panel, status left (min 240), controls right; wraps when narrow. Idle: notice or totals ("12 found · 2 waiting · 9 replaced · 1 skipped") and only **Last scan <date>**. Scanning: "Scanned X of N · totals", current track or the slow-down note, progress bar. Replacing: "Replacing X of N…".
- Controls, gap 12: **Replace All (N)** / Stop Replacing, Auto-replace switch, split button **Scan Library** or **Resume Scan** with Rescan Everything; **Stop Scan** while scanning.
- Filter row: All, Waiting, Replaced, Skipped; **Clear** at its right end when there are finished rows.
- Row (vertical padding 4, small controls): title, artist, message (red when failed), note (orange); current pill, arrow, SoundCloud pill; Listen, **Replace…**, ⋯ (Reveal Current File, Redownload… when failed, Ignore); spinner; "Replaced" green pill. Context menu: Reveal New File, Open Recycle Bin, or Reveal Current File.
- Dialogs keep the Mac wording, with Recycle Bin for Trash. Redownload sheet 480 wide, gap 14, padding 20, starts on the match already found (the higher-quality one); Replace opens it when lengths or audio differ.
- Empty: "No upgrades listed" (or "Scanning…") / "Crate looks for the same recording in higher quality."; filter empty: "Nothing here".

## History (`UI/OtherScreens.swift`, `UI/HistoryTable.swift`)
Columns: Title 240 (min 110), Artist 200 (90), Source 95 (60), Quality 95 (60), Result 120 (70), Date 150 (110). Row height 24, alternating rows, multi-select, click a header to sort (Date starts descending, the rest ascending), sort remembered. Sorting reloads rows without animation and keeps the selection. Dates "Nov 30, 7:11 PM", with the year only for earlier years. Double-click reveals the selection. Context menu: Reveal in Explorer, Copy Source Link(s). Search box "Search history". Empty: "No history yet" / "Finished and skipped tracks are listed here."; "No matches". Clear: "Clear history?" / "Clear N Entries".

## Settings (`UI/OtherScreens.swift`)
Grouped form, 520 wide. Library: Library folder, Duplicate length tolerance (0.5 to 10 s). Downloads: YouTube Music cookies ("None (expect 128 kbps)", Choose…, Clear), Look for higher-quality sources, Opus fallback format, Simultaneous downloads (1 to 6), Pause between Upgrades scans (0.5 to 10 s). Spotify developer app (Client ID, Client secret, Save). Cross-platform lookup (song.link API key). Win: secrets go to Credential Manager. New for Windows: Updates (current version, **Check for updates**).

## rekordbox guide (`UI/RekordboxGuide.swift`)
600 wide, padding 24, gap 18; groups "One-time setup", "After each album or playlist", "Single tracks"; numbered 18-wide accent circles; path in monospace with Reveal in Explorer; Reveal Library Folder, **Done**.

## Setup (`UI/OtherScreens.swift`)
Win: tools are bundled, so there's nothing to install. If a bundled tool is missing, a dialog names it and says to reinstall.

## Updates (new)
Non-blocking bar above the content: "Update available" + **Restart to update**. Below the minimum version: "This version of Crate is too old to download. Update to continue."; queueing is kept, downloading waits.

## Keyboard
Ctrl+F focus search · Ctrl+1…5 screens · Ctrl+comma Settings (Win additions standing in for macOS's defaults) · Enter / Shift+Enter / Ctrl+Enter in the paste box · Esc closes dialogs · Enter = default button.
