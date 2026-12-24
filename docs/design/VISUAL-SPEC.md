# Visual Specification — macOS-27-style Preview look on Windows 11

The owner supplied reference screenshots of the macOS app. **The shell must replicate this look.** Open the
images before touching XAML:

| File | Shows |
|---|---|
| [reference/macos-light-thumbnails-sidebar-menu.png](reference/macos-light-thumbnails-sidebar-menu.png) | Light theme, Thumbnails sidebar, sidebar-mode dropdown open, title + "Page 1 of 29", full capsule toolbar, white page on canvas |
| [reference/macos-dark-toc-view-menu.png](reference/macos-dark-toc-view-menu.png) | Dark theme, Table of Contents sidebar with accent-selected row, the full **View** menu with shortcuts, PDF in Dark Appearance (M2), dark capsules |
| [reference/macos-markup-signature-sheet.png](reference/macos-markup-signature-sheet.png) | Markup toolbar row open, Markup button as solid accent circle, "1 page — Edited" subtitle, signature sheet (Signature Vault is **M3**) |

Measurements below are in effective pixels (DIPs) at 100 % scale, derived from the screenshots. Where macOS and
Windows conventions collide, the **Windows adaptations** section decides.

## 1. Window anatomy (single unified toolbar row)

```
┌──────────────┬──────────────────────────────────────────────────────────────────────────────┐
│ [▥ ⌄] pill   │ filename.pdf          (−)(⊙)(+)  (✎ ⌄)  (▣ ↻ ▤)  (Ⓐ)  (ⓘ ⇪)  (🔍 Search      )  ─ □ ✕ │ ← 52 DIP title/toolbar row
│              │ Page 1 of 29                                                                  │
│  sidebar     ├──────────────────────────────────────────────────────────────────────────────┤
│  (flush,     │                  [optional Markup toolbar row, 44 DIP, centred capsule]      │
│  full height,│                                                                              │
│  includes    │                         canvas (pages with soft shadow)                      │
│  title row)  │                                                                              │
│          (+) │                                                                              │
└──────────────┴──────────────────────────────────────────────────────────────────────────────┘
```

- `ExtendsContentIntoTitleBar = true`; the whole top row is the custom title bar. Drag regions are every pixel
  of that row not covered by an interactive control (use `InputNonClientPointerSource` / `SetTitleBar` with
  passthrough regions for the capsules, title proxy and search).
- **The sidebar runs the full window height, including the title row** (as on macOS, where the window controls
  sit on the sidebar). The sidebar-mode pill lives at the top-right of the sidebar column, vertically centred in
  the 52 DIP row.
- Document title block starts 16 DIP right of the sidebar edge: filename **13 px Semibold**, subtitle
  **11 px Regular, secondary text colour** directly below ("Page 1 of 29", "1 page — Edited", "Edited").
  Clicking the title opens the Document Title proxy popover (rename / tags / move / lock).
- Toolbar capsules are **right-aligned**, 10 DIP apart, ending 12 DIP before the caption buttons. Order, left to
  right, exactly as in the light screenshot:
  1. **Zoom capsule**: Zoom Out (magnifier −) · Zoom to Fit / Actual Size (magnifier) · Zoom In (magnifier +).
  2. **Highlight capsule**: highlighter pen · chevron-down (colour/style menu: 5 colours, Underline, Strikethrough).
  3. **Primary action capsule**: Remove Background (image-with-subject glyph; **disabled, tooltip "Milestone 3"**) ·
     Rotate (square with curved arrow; Rotate Left, flips to Rotate Right glyph while **Alt** is held) ·
     Form Filling (text-field-with-cursor glyph, toggle).
  4. **Markup**: a standalone **circle** (pen-tip-in-circle glyph). When the Markup toolbar is open it becomes a
     **solid accent-colour circle with a white glyph** (third screenshot).
  5. **Info/Share capsule**: Inspector (ⓘ) · Share (box with up arrow).
  6. **Search pill**: magnifier + chevron ("search options") + placeholder "Search", **~250 DIP wide**; below a
     window-width breakpoint (~900 DIP) it collapses to a 32 DIP circle with only the magnifier and expands back
     to the pill (overlaying the title) when clicked.
- Capsule geometry: height **32 DIP**, `CornerRadius` = 16, buttons 34 × 32 with 18 DIP glyphs, no visible
  dividers between buttons inside a capsule. Hover = 6 % foreground tint in a rounded rect inset 3 DIP;
  pressed = 10 %; toggled-on = accent fill (Markup) or 12 % tint (others).

## 2. Materials & colours

Follow the system theme (light/dark); both are first-class.

| Token | Light | Dark |
|---|---|---|
| Canvas backdrop (default, user-configurable) | `#ECECEC` | `#1E1E1E` |
| Page shadow | 0 1 4 `#40000000` + 0 0 1 `#33000000` | 0 1 6 `#80000000` |
| Sidebar background | Mica/Acrylic, tinted toward `#F3F3F5` (fallback solid `#F3F3F5`) | tinted toward `#1F1F21` (fallback `#1F1F21`) |
| Sidebar/canvas separator | 1 px `#14000000` | 1 px `#1FFFFFFF` |
| Capsule fill (M1 fallback for Liquid Glass) | `#E6FFFFFF` + 1 px border `#0F000000` + shadow 0 1 3 `#1F000000` | `#CC2C2C2E` + 1 px border `#14FFFFFF` + shadow 0 1 3 `#59000000` |
| Glyph / primary text | `#1D1D1F` | `#F5F5F7` |
| Secondary text | `#86868B` | `#98989D` |
| Accent | Windows system accent (`SystemAccentColor`), which defaults to blue similar to the references | same |
| Menu/flyout surface | Acrylic, `CornerRadius` 10 | Acrylic, `CornerRadius` 10 |

- The capsule surface is an `IGlassSurfaceHost` seam: Milestone 1 uses the fallback brushes above. Milestone 2
  replaces them with the D3D12 refraction pass. With transparency off, high contrast or energy saver, use solid
  Fluent brushes.
- Typography: **Segoe UI Variable** throughout (Windows counterpart of SF Pro). Sizes: title 13 Semibold,
  subtitle 11, sidebar rows 13, menu items 13, thumbnail numbers 11, page labels 11.

## 3. Sidebar

- Default width **240 DIP**, user-resizable 160–400 by dragging the separator (persisted). Flush with the window's
  left edge, top and bottom: no inset card, no rounded corners, no shadow.
- **Sidebar-mode pill** (top of sidebar, right-aligned, 8 DIP from the separator): a 28 DIP capsule holding the
  sidebar glyph (rectangle with left panel) and a small chevron. Clicking it opens the **sidebar menu** exactly as in
  the light screenshot: `Hide Sidebar`, `Thumbnails`, `Table of Contents`, `Highlights and Notes`, `Bookmarks`,
  `Contact Sheet`, separator, `Continuous Scroll`, `Single Page`, `Two Pages`. Checkmarks show the current mode and
  layout (`RadioMenuFlyoutItem`s in two groups). Layout items are only enabled for PDFs.
- **Thumbnails**: centred vertical list, thumbnail width = sidebar width − 64, 16 DIP vertical spacing. Each page is
  white with the page shadow. **Selected**: accent-colour rounded frame (`CornerRadius` 8, 4 DIP padding around the
  thumbnail), and the page number sits **inside the bottom of the frame as white text on the accent colour**.
  **Unselected**: no frame; page number centred below in secondary text, 11 px. Multi-selection shows every selected
  frame. Images and GIF/TIFF frames use the same component.
- **Table of Contents** (dark screenshot): rows 28 DIP tall, 10 DIP horizontal inset, disclosure chevron `›` (10 DIP)
  then the title in 13 px, trimmed with an ellipsis. **Selected row**: accent fill, `CornerRadius` 6, white text and
  chevron. Expanding rotates the chevron 90°. The row for the current page is selected automatically while scrolling.
- **Highlights and Notes**: cards with colour badge, excerpt (2 lines), author and page.
- **Bookmarks**: list with a bookmark glyph. **Contact Sheet**: responsive `GridView` of larger thumbnails that fills
  the sidebar (the sidebar widens to ~45 % of the window in this mode).
- Bottom-left of the sidebar: a 20 DIP circular **"+" button**, 12 DIP from the left and bottom edges. In TOC mode it
  adds an outline item; in Bookmarks mode it adds a bookmark; in Thumbnails mode it inserts a page.

## 4. Canvas

- Backdrop colour from preferences (defaults in §2). Pages are centred, 16 DIP gap between pages in Continuous Scroll,
  16 DIP top margin **below the toolbar row**. Content scrolls *under* the toolbar row (the row is translucent), and
  the top scroll-edge separation becomes stronger once the scroll offset is > 0 (M1: fade in a 1 px separator plus a
  subtle gradient; M2 adds the glass effect).
- Images are centred with no page shadow; transparent regions show the backdrop colour.
- Dark Appearance for PDF (the dark screenshot's page rendering) is **Milestone 2**: its menu item is present and disabled.

## 5. Menus (Windows adaptation of the macOS menu bar)

Windows has no global menu bar, so the macOS menus live in a classic in-window **menu bar that is hidden by
default**. It appears in a 32 DIP row above the toolbar row when **Alt is pressed and released alone** (standard
Windows behaviour; Alt held *together with* a click or another key does **not** toggle it, because Alt is also the
Rotate-flip and extended-format modifier). It is also reachable from a `⋯` overflow button placed at the left of
the search pill. Menus: **File, Edit, View, Go, Tools, Window, Help**.

The **View** menu reproduces the dark screenshot with Ctrl in place of ⌘ and Alt in place of ⌥:
`Show Tab Bar`, `Show All Tabs` · `Hide Sidebar` Ctrl+Alt+1, `Thumbnails` Ctrl+Alt+2, `Table of Contents` Ctrl+Alt+3,
`Highlights and Notes` Ctrl+Alt+4, `Bookmarks` Ctrl+Alt+5, `Contact Sheet` Ctrl+Alt+6 · `Continuous Scroll` Ctrl+1,
`Single Page` Ctrl+2, `Two Pages` Ctrl+3 · `Soft Proof with Profile ›`, `Show Document Background` Ctrl+Alt+B,
`Use Dark Appearance for PDF` (M2, disabled) · `Actual Size` Ctrl+0, `Zoom to Fit` Ctrl+9, `Zoom In` Ctrl+Plus,
`Zoom Out` Ctrl+Minus, `Zoom to Selection` Ctrl+* · `Show Markup Toolbar` Ctrl+Shift+A, `Hide Toolbar` Ctrl+Alt+T,
`Customize Toolbar…` · `Slideshow` Ctrl+Shift+F, `Enter Full Screen` F11.

Shortcut text is right-aligned in secondary colour (`KeyboardAcceleratorTextOverride`), checkmarks on the left,
`CornerRadius` 10 acrylic surface, 24 DIP item height, separators exactly where the screenshot has them.

## 6. Tabs

As on macOS, **no tab bar is shown while a window has a single tab**. With two or more tabs (or View → Show Tab Bar)
a 32 DIP `TabView` strip appears directly **below** the toolbar row, spanning the canvas column. The tabs have equal
width, a centred title, and a close button on hover.

## 7. Markup toolbar (third screenshot)

When Markup is toggled, a 44 DIP row slides down under the toolbar row (150 ms ease-out) containing one centred
capsule of tool buttons. Left to right: Text Selection, Rectangular Selection, Redaction, Sketch, Draw, Shapes ⌄,
Text Box, Highlight Mask, Loupe, Note, Sign ⌄ (**M3, disabled**), then a thin divider, then Stroke colour,
Fill colour, Line style, Text style (Aa) and Rotate/Crop for images. The active tool gets a 12 % tint pill. The canvas
content shifts down rather than being covered.

## 8. Sheets and dialogs

Use macOS-style **sheets**: a `ContentDialog` restyled to slide from under the toolbar at the top centre of the window
(not the screen centre), `CornerRadius` 12, acrylic surface, 20 DIP padding, buttons bottom-right (secondary
`Cancel`, accent primary `Done`/`OK`). Use them for Adjust Size, Export, Go to Page, the password prompt, the Alpha
guardrail prompt and (M3) the signature capture sheet, whose layout the third screenshot defines: segmented control
at the top, large capture area with a "Click Here to Begin" button, a hint line, a Description dropdown, and
`Clear` on the left with `Cancel`/`Done` on the right.

## 9. Windows adaptations (deliberate differences)

- **Caption buttons**: native Windows minimise/maximise/close at the top-right, not macOS traffic lights.
- **Icons**: macOS SF Symbols are licensed by Apple and must not be copied. Use **Segoe Fluent Icons** where an
  equivalent exists (zoom in/out, search, info, share, rotate, highlight, sidebar, more), and draw our own
  `PathIcon` geometry for the rest (markup pen-in-circle, form-fill field, remove-background subject). The goal is
  the same visual weight (1.5 px strokes, 18 DIP), not pixel copies.
- **No Apple branding** anywhere (no Apple logo, names or system fonts).
- **App logo** (owner, 2026-12-23, dark version 2026-12-24): the originals are `Logo/Preview_Logo_Light.png` and `Preview_Logo_Dark.png`.
  `tools/PreviewClone.LogoGen` makes every icon from them: `AppIcon.ico` and `AppIconDark.ico` (16 to 256 px), `AppLogo.png` and
  `AppLogoDark.png`, and the pictures of the installer package. The dark icons up to 96 px have a fine light edge, because the dark
  logo can hardly be seen on a dark taskbar without one (owner's choice). The welcome screen, the About box and the title bars show
  the logo of the App's theme; the taskbar and Alt+Tab show the one of Windows' own mode. The `.exe` has the light logo.
- **Appearance** (owner, 2026-12-24): Settings › General › Appearance is Same as Windows, Light or Dark, and changes every open window at
  once. Colours set from code follow through `ThemeResources.FollowTheme` / `WithBrush`; never set a theme brush only once.
- **Shortcuts**: ⌘ maps to Ctrl, ⌥ maps to Alt, ⇧ stays Shift. Full screen is F11.

## 10. Acceptance (screenshot comparison)

The integration and fix steps capture `artifacts/screenshots/*.png` in **both** light and dark theme and compare them
side by side with the reference images. Check:

1. A single unified 52 DIP top row, with the sidebar running the full window height.
2. The capsule order and shapes from §1, right-aligned, with the search pill at the right.
3. The title block with filename plus secondary subtitle.
4. Thumbnails with the accent selection frame and the number inside it, and the TOC with an accent-filled
   selected row.
5. A page with a soft shadow on the grey canvas.
6. The sidebar menu and the View menu with checkmarks and right-aligned shortcuts.
7. No tab strip while only one tab is open.
