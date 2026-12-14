# Jellyfin.Plugin.Clipper

A clean, native, and security-hardened **Jellyfin plugin** delivering a **classic YouTube-style MP4 & GIF clipping workflow** directly inside Jellyfin's web video player.

## Target Environment
- **Jellyfin Server:** `12.4.0` (`.NET 10.0` / `net10.0`)
- **FFmpeg:** Uses Jellyfin's bundled FFmpeg resolved strictly via `IMediaEncoder.EncoderPath` (`/usr/lib/jellyfin-ffmpeg/ffmpeg`)
- **Frontend Injection:** Hooks automatically into **File Transformation (`IAmParadox27`)** via `AssemblyLoadContext.All` reflection (`Jellyfin.Plugin.FileTransformation.PluginInterface.RegisterTransformation`) — no manual `index.html` edits or extra injector plugin needed.
- **Coexistence:** All CSS classes/IDs are namespaced (`cs-*`) and drawer events stop propagation to avoid shortcut or style collisions with Jellyfin core and **Jellyfin Enhanced**.

---

## Features

### Classic YouTube-Style Clipping UX
- **Native OSD Trigger:** Adds a crisp scissors button directly into `.videoOsdBottom .buttons`, plus `Shift+C` to toggle and `Esc` to close.
- **Compact Floating Right-Side Drawer:** Opens smoothly over the video player without leaving playback and isolates keyboard/pointer events from player hotkeys.
- **Automatic Live Looping:** Defaults to a 15s clip around the current timestamp (`[T - 10s, T + 5s]`, clamped to duration) and automatically loops the selected segment inside Jellyfin's main player until closed.
- **Zoomed 60-Second Dual-Handle Scrubber (Mouse + Touch):**
  - `◀ -15s` / `+15s ▶` window shift controls and a live synced playhead.
  - Drag **Start** handle → seeks player to `Start` (debounced ~120ms for HLS).
  - Drag **End** handle → seeks player to `max(Start, End - 1.5s)` so you hear/see the exact cutoff.
  - Drag **selection highlight** → slides the fixed-length clip smoothly left or right.
  - Clickable Start/End timecode inputs + `±0.25s` micro-nudge buttons.
- **Direct Play + HLS (`blob:`) Sync:** Passively observes `/Sessions/Playing/Progress` payloads + `<video>` time delta (with `.osdPositionText` fallback) to keep exact movie timestamps and default subtitle/audio tracks aligned across Direct Play and transcoded HLS streams.
- **Clean Export Bar:**
  - **Format:** `MP4` (`libx264` + stereo AAC + `faststart`) or `GIF` (2-pass Lanczos palette, Bayer dithering, silent loop)
  - **Quality:** `480p` | `720p` | `1080p` (`1080p` disabled for GIF)
  - **Subtitles:** Auto-selects the currently active Jellyfin subtitle track (or `Off`), supporting embedded/external text subtitles (SRT/ASS/VTT) and image subtitles (PGS/VobSub)
  - **Optional Auto-Crop:** Guarded `cropdetect` probe removes letterbox/pillarbox black bars (ignores dark/fade frames; only crops if ≥8px removed)
  - **Inline Stage Progress & Secure Preview:** Live progress stages → authenticated `Blob` preview (`URL.createObjectURL`) & one-click download (`Movie_Title_01-23-45.mp4` / `.gif`).

---

## Security & Authentication Model

- **Zero external services, extra ports, or reverse-proxy rules** — runs entirely inside Jellyfin's server process, HTTPS & BaseUrl reverse-proxy safe.
- **100% Jellyfin-native `[Authorize]` on all clip endpoints:**
  - `GET /Clipper/Items/{itemId}/Info`
  - `POST /Clipper/Clips`
  - `GET /Clipper/Clips/{clipId}/Status`
  - `GET /Clipper/Clips/{clipId}/Download`
  - `DELETE /Clipper/Clips/{clipId}`
  - Only static UI assets (`/Clipper/assets/clipper.js` and `/Clipper/assets/clipper.css`, embedded inside the DLL) are `[AllowAnonymous]`.
- **No unauthenticated public download or share URLs:** The web UI fetches clips using Jellyfin's authenticated `Authorization: MediaBrowser ...` token into a local browser `Blob` URL and revokes it immediately on close.
- **Strict Identity, Library & Ownership Enforcement:**
  - User identity is derived strictly from Jellyfin's authenticated `ClaimsPrincipal` + `IUserManager` (never client-supplied user IDs).
  - Media access is verified via `ILibraryManager` + `item.IsVisible(user)` + `item.IsVisibleStandalone(user)`.
  - Strict `clip.OwnerUserId == currentUserId` ownership check returns `403 Forbidden` on status poll, download, and delete by any other user.
- **Safe Process Execution & DoS Guardrails:**
  - Video and external subtitle file paths are resolved strictly from Jellyfin's internal `MediaSourceInfo` (clients never supply filesystem paths).
  - FFmpeg is executed strictly via `ProcessStartInfo.ArgumentList` (`UseShellExecute = false`, zero shell interpolation).
  - Server-enforced duration caps (default: MP4 ≤ 60s, GIF ≤ 15s), global `SemaphoreSlim(2)` concurrency cap, per-user cap (`1` active render at a time, `429 Too Many Requests`), and 120s FFmpeg timeout.
  - Temporary clips are written to `IApplicationPaths.CachePath/clipper/` using server-generated GUID filenames with automatic TTL (30 min) and LRU cache MB quota eviction.

---

## Installation

### Option 1: Jellyfin Plugin Repository (Recommended)
1. Ensure **File Transformation** (`IAmParadox27`) is installed and enabled on your Jellyfin server.
2. In Jellyfin Dashboard → **Plugins** → **Repositories** → **Add**:
   - **Repository Name:** `Clipper`
   - **Repository URL:** `https://raw.githubusercontent.com/<your-owner>/<your-repo>/main/manifest.json`
3. Open **Catalog**, install **Clipper**, and restart Jellyfin.

### Option 2: Local Build & Manual Drop-In
Build locally (uses local `.NET 10` SDK or automatically falls back to `mcr.microsoft.com/dotnet/sdk:10.0` via Docker):

```bash
chmod +x ./build.sh
./build.sh
```

Or force a Docker build:

```bash
./build.sh --docker
```

Copy the generated `dist/Clipper_<version>/` folder (`Jellyfin.Plugin.Clipper.dll` + `meta.json`) into your Jellyfin server's `plugins/` directory (e.g., `/config/data/plugins/Clipper/` on LinuxServer.io containers) and restart Jellyfin.

---

## Admin Configuration
Navigate to **Dashboard → Plugins → Clipper** to configure:
- **Max MP4 clip duration** (default `60s`, range `5–300s`)
- **Max GIF duration** (default `15s`, range `2–60s`)
- **Max global concurrent renders** (default `2`, range `1–8`)
- **FFmpeg timeout** (default `120s`, range `30–600s`)
- **Enable "Crop black bars" auto-crop option** (default enabled)
- **Cache retention TTL** (default `30 min`, range `5–1440 min`)
- **Max temporary cache size** (default `1024 MB`, range `64–16384 MB`)

---

## Development & Testing

```bash
# Build solution
dotnet build Jellyfin.Plugin.Clipper.sln

# Run all unit + FFmpeg tests
dotnet test Jellyfin.Plugin.Clipper.sln

# Validate frontend JS syntax
node --check Jellyfin.Plugin.Clipper/Web/clipper.js
```
