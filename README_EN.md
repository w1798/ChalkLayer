# ChalkLayer 1.0.5

[繁體中文](README.md)

A transparent writing layer for teaching on a large touchscreen: write over
any e-book / slides / PDF, then switch to Operate mode to flip pages and tap
links. The ink layer hides in Operate mode unless "Keep ink in operate mode"
is checked in the panel.

- Portable: unzip and run `ChalkLayer.exe`
- No network, no account, no uploads; ink stays on your computer
- For Windows 10/11 PCs connected to a large touchscreen
- UI language: Chinese by default; switch to English in
  More ▸ "🌐 Language: English" (switches back the same way;
  the choice is saved in `ChalkLayer.json` next to the exe,
  or in AppData if that folder is not writable)

## Download

Get the latest release from [Releases](../../releases). Two files:

- `ChalkLayer-<version>-win-x64-framework-dependent.zip`: small build,
  a single `ChalkLayer.exe`. Minimum requirement is the .NET 8 Desktop
  Runtime — not only .NET 8: roll-forward is enabled, so .NET 9/10/11
  also work.
- `ChalkLayer-<version>-win-x64-self-contained.zip`: portable build with
  .NET 8 included; unzip and run the single `ChalkLayer.exe`.
  Choose this if .NET is not installed. First launch takes a few seconds
  to unpack; later launches are faster.

## If Windows 11 Smart App Control blocks it

This program has no code-signing certificate, so Smart App Control may
block it. First confirm you downloaded it from this project's GitHub
Releases, then try in order:

1. Unblock the file: right-click `ChalkLayer.exe` → Properties → check
   "Unblock" at the bottom of the General tab if present, then run again.
   (This helps with SmartScreen, not always with Smart App Control.)
2. Turn off Smart App Control: Settings → Privacy & security →
   Windows Security → App & browser control → Smart App Control settings
   → Off, then run again. **Warning: once turned off, Smart App Control
   cannot be turned back on** without reinstalling or resetting Windows.
   Ask an administrator first on school or shared computers.

## Quick start

1. Open your e-book software at the page you will teach.
2. Run `ChalkLayer.exe`. The panel opens at the right edge, vertically
   centred, already in Writing mode with the pen. Drag it to move it, or
   collapse it to a circle.
3. Opening the panel means Writing mode: a red frame appears and you can
   write over the e-book with mouse, finger, or stylus.
4. To flip the e-book, tap the green Operate button: the toolbar collapses
   to a circle, the ink hides, and touch passes through to the e-book.
   You cannot write in Operate mode — that is by design. Tap back to
   Writing and your ink returns.
5. After flipping, tap the circle to reopen the panel and press Next so
   the ink page follows.

## Tools

- Pen / fountain pen / highlighter; 12 colors; width presets with sliders
  (S 1–5, M 6–12, L 13–30); solid / dashed / dotted lines
- Erasers: Precise (erase what you touch), Block (erase inside a box),
  Tap erase (tap a stroke to remove it and same-color strokes touching it)
- Lasso: select, move, scale, rotate, copy/paste across pages
- Shapes: line, rectangle, square, triangle, ellipse, circle,
  circle+center, angle (5° snapping), arrows, tables, and a paint bucket
  that fills shape-tool shapes
- Pages (layers): previous/next, page overview thumbnails
- Blackboard mode with 5 background colors (dark green by default)
- Export (main panel): PNG with background. Import (main panel): PNG/JPG
  picture as the page background (not editable; ink goes on top;
  saved with the ink file; remove via More ▸ Remove background)
- More ▸ Export ink layer / Import ink layer: save and reopen ink data
  (`.ink.json`, editable after import)

## Shortcuts

Esc, Ctrl+Z/Y/C/V/D/A, Delete, L, E, P, B, PageUp/PageDown;
global Ctrl+Alt+W/P/Q.

## Known limits

- Primary monitor only; ink pages are synced with the e-book manually
- Unsigned executable: Defender / Smart App Control may warn (see above)

## Development

- C# / .NET 8 WPF. Source: Program.cs, ToolbarWindow.cs, InkCanvas.cs,
  Models.cs, Native.cs, Lang.cs.
- Clean-room implementation; no third-party code or assets.
- UI strings live inline as `Lang.T("中文", "English")` so both languages
  are updated together.

## Version history

### 1.0.5

- Export PNG (including screen capture) and Export ink layer
  (`.ink.json`) no longer open a save dialog: the first export asks for
  a folder (default Desktop "ChalkLayer Exports"), the choice is saved
  in `ChalkLayer.json` and never asked again; PNG and JSON share one
  folder. Choosing elsewhere removes the pre-created empty default folder.
- A toast at the bottom confirms export and disappears after 2.5 seconds;
  only failures open a warning. Import dialogs start in the export folder.
- More gains Help (in-app, bilingual, with shortcut descriptions and a
  link to the web program collection) and Reset export folder (clears
  only the `exportDir` setting; folder and files untouched).
- The export toast shows the actual export folder name.
- Fixed taps occasionally needing a second press: long-press reordering
  now requires actual movement, so a slow tap that does not move still
  triggers (mode, More, etc.).
- Fixed buttons sometimes staying light blue over their colors: all
  buttons now use a plain template with no hover overlay.
- Select all now switches the cursor to the lasso icon.

### 1.0.4

- While the ink layer is hidden, picking a pen / colour / shape / width /
  dash, Select all, Clear, Remove background, toggling Blackboard or
  changing board colour shows it again; More closes after Hide/Blackboard.
- Submenus drag by their title bar; each remembers its own position in
  `ChalkLayer.json`, with "Reset panel positions" in More. Submenu widths
  fit their content.
- Each tool has its own mouse cursor (pen / fountain / highlighter /
  eraser / lasso / shapes / bucket), tips pointing top-left; move/resize
  cursors over a lasso selection.
- Selection panel simplified to Cancel / Delete / Duplicate, vertical.

### 1.0.3

- Bilingual UI: switch between Chinese and English in More;
  the choice is saved in `ChalkLayer.json` next to the exe
  (AppData if that folder is not writable) and reused on next launch.
- Reorder by long-press dragging: main panel, More, Shapes and Colors;
  orders are saved in `ChalkLayer.json`. "Reset panel order" in More
  asks for confirmation and resets all of them. The mode key icon is
  now a cursor arrow.
- The highlighter can draw shapes: pick the highlighter, then a shape
  tool (line, rectangle, etc.) for translucent thick-line shapes.
- All three pens (pen / fountain pen / highlighter) support solid,
  dashed and dotted lines, including highlighter shapes.
- Names unified as "ink layer": Export / Import ink layer,
  Hide ink layer, Keep ink layer in operate mode.
- Fixed the ink layer occasionally covering the panel so its buttons
  could not be tapped: starting a stroke brings the panel back on top.
- Main panel and shape menu reordered; the shape key's default icon
  is now a hand-drawn wave line.
