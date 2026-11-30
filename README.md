# Dash's Plugins

Custom Dalamud plugin repository maintained by 420Dasher.

Active stable plugins:
- SpotifyTrackHonorific
- RetainerUndercut
- QuickSynthSpam
- AethernetAssist
- DashsMarketBoardFork

Stable releases use the main branch. Development releases use Dalamud's native testing-version option.

## SpotifyTrackHonorific

Show your currently playing Spotify track as an Honorific title in Final Fantasy XIV.

## Requirements

- Final Fantasy XIV with Dalamud
- Honorific installed
- A Spotify account
- Your own Spotify Developer app Client ID

## 1. Add the custom plugin repository

In FFXIV, open:

`/xlsettings` → **Experimental** → **Custom Plugin Repositories**

Add this repository URL:

`https://raw.githubusercontent.com/420Dasher/Dashs-Plugins/main/pluginmaster.json`

Save the settings, then open:

`/xlplugins`

Find **SpotifyTrackHonorific** and install it.

## 2. Create a Spotify Developer app

Open the Spotify Developer Dashboard and create an app.

For the app's Redirect URI, add exactly:

`http://127.0.0.1:5000/callback`

Save the app settings and copy the app's **Client ID**.

SpotifyTrackHonorific does **not** require your Client Secret.

## 3. Connect SpotifyTrackHonorific

In FFXIV, open:

`/sth`

Paste your Spotify **Client ID** into the setup field and press **Connect Spotify**.

Your browser will open Spotify's authorization page. Approve the connection, then return to FFXIV.

Once connected, SpotifyTrackHonorific will begin displaying your current Spotify track through Honorific.

## 4. Customize your title

Open `/sth` again to configure:

- normal Spotify tracks and Spotify local files
- title templates
- rotating `{cycle:...}` formats
- cached Honorific-title reuse with `{honorific}`, including inside cycle stages
- quick saved-profile switching from the Home tab
- saved-profile rename, duplicate, update, and reorder controls
- bracket cleanup and smart 32-character fitting
- title color and glow
- optional Honorific supporter gradients and animations
- optional automatic title hiding during combat
- pause behavior and advanced options

Example format:

`♪ {artist} - {track}`

Example rotating format:

`» {cycle:10|vibing to music|{track}|{artist}} «`

## Useful commands

- `/sth` — open settings
- `/sth status` — show Spotify/plugin status
- `/sth now` — show the current detected track
- `/sth retry` — retry Spotify after a recoverable error
- `/sth clear` — clear the currently applied title
- `/sth help` — show available commands

## Contributors

### AI-Assisted Development

These plugins are developed and maintained by 420Dasher with AI-assisted development support from OpenAI.

- **ChatGPT** — Original development partner, contributing to plugin concepts, architecture, implementation, debugging, refactoring, testing assistance, documentation, and the creation of the DashDev development and publication toolkit.
- **Codex** — Ongoing development partner, contributing to local source development, code analysis, debugging, compilation, validation, and release preparation.

420Dasher reviews AI-assisted contributions and retains control of all development decisions, in-game testing, and release approvals.
