# Jellyfin.Plugin.Clipper

AI slop for creating clips in jellyfin.

## Target Environment
- **Jellyfin Server:** `12.4.0` (`.NET 10.0` / `net10.0`)

---

## Features

### YouTube-Style Clipping UX

---

## Security & Authentication Model

- **100% Jellyfin-native `[Authorize]` on all clip endpoints:**
  - Only static UI assets (`/Clipper/assets/clipper.js` and `/Clipper/assets/clipper.css`, embedded inside the DLL) are `[AllowAnonymous]`.

---

## Installation

1. Ensure **File Transformation** (`IAmParadox27`) is installed and enabled on your Jellyfin server.
2. In Jellyfin Dashboard → **Plugins** → **Repositories** → **Add**:
   - **Repository Name:** `Clipper`
   - **Repository URL:** `https://raw.githubusercontent.com/ryxxxx/jellyfin-clipper-plugin/main/manifest.json`
3. Open **Catalog**, install **Clipper**, and restart Jellyfin.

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
