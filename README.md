# Destiny Manager

> **🤖 Made with AI.** This app was designed and written with the help of AI: Anthropic's Claude, working in
> Claude Code, guided and tested by a human. Please review the code before you trust it with your account,
> and report anything that looks wrong.

**Destiny Manager** is a free Windows app for **new and returning Destiny 2 players**. It looks at what's
popular with players this season, compares it with the gear you already own, and sets your character up for
you: weapons, armor, subclass, aspects, fragments and mods. It also tells you what to keep, what to
dismantle, what to infuse, and where to get what you're missing.

No research needed. It's for people coming back after years away who don't know the current meta.

---

## Features

| | |
|---|---|
| **Start here** | One button: picks the best build you can play right now and equips it. PvE or PvP. |
| **Best of my gear** | Re-picks and equips the strongest loadout from everything you own, any time you click it. Low-level meta or god-roll gear is included, with infusion tips. |
| **Recommended builds** | This season's most popular builds (from builders.gg), ranked by how much of each you already own. |
| **Subclass setup** | Aspects and fragments chosen from what popular builds use, limited to the fragment slots your aspects give, with armor picked to make up for fragment stat penalties. |
| **Import any build** | Paste a `dim.gg` link (or a builders.gg page) and the app plans everything needed to equip it. |
| **Loadout editor** | Build your own loadout from gear you own: subclass, abilities, every gear slot and armor mod. |
| **Inventory** | DIM-style view of every character and your vault. Drag and drop to move or equip. |
| **Rolls** | Every weapon graded against the community god-roll list: ★ keep, ↑ use as infusion fuel, ✕ dismantle. |
| **Plain-English explanations** | Every pick says *why*, e.g. "Aspects: Feed the Void (7 of 8 popular builds)". |

Meta information is **pulled live** from regularly updated sources, so it doesn't go stale after a balance
patch. Nothing about what's "good" is hard-coded in the app.

## Use it in your browser

Open **[granthoffmandev.github.io/destinymanager](https://granthoffmandev.github.io/destinymanager/)** and click **Sign in with Bungie**.
Nothing to download. It's the same app as the Windows version, running in your browser. Your sign-in and settings
stay in that browser only.

On the website, paste a dim.gg link or a builders.gg build page to import a build. Other sites only work in the
desktop app, because browsers block websites from reading other sites.

## Download and run (no install)

1. Download `DestinyManagerPublic.zip` from the **[Releases](../../releases)** page and unzip it anywhere.
2. Double-click `DestinyManager.exe`, click **Sign in with Bungie**, and start on the **Start here** tab.

No keys or setup needed: the app has a built-in Bungie registration. You sign in with your own account, and the
app only sees and changes your own characters and vault. Sign-ins last about an hour; when one runs out, the
Bungie window pops up again and usually closes by itself or needs one click.

Needs Windows 10 or 11 (64-bit). Nothing else to install: .NET is built into the exe. The sign-in window
uses Microsoft Edge WebView2, which comes with Windows; if it's missing, use **Sign in with my browser instead**.

> Bungie only lets apps change gear while you're in **orbit or a social space** (like the Tower), not during an activity.

## Bungie app setup (optional, for developers)

The app ships with a **Public** Bungie registration built in (`AppConfig.BuiltInApiKey`). A Public client has
no secret, and its API key is meant to be shipped inside apps, so it's safe to keep in this repo.
DIM works the same way.

If you'd rather use your own registration, for example a Confidential one so sign-ins last for months instead of an hour:

1. Go to **[bungie.net/en/Application](https://www.bungie.net/en/Application)** and click **Create New App**.
2. Fill in:
   - **OAuth Client Type:** Confidential
   - **Redirect URL:** `https://localhost:55555/auth/callback`
   - **Scope:** tick **Read your Destiny 2 information (Vault, Inventory, and Vendors)** and **Move or equip Destiny gear and other items**
   - **Origin Header:** `https://localhost:55555`
3. Save, then copy `.env.example` to `.env` (next to `DestinyManager.exe`, or in the project folder when building) and fill in:
   ```
   BUNGIE_API_KEY=your API key
   BUNGIE_CLIENT_ID=your OAuth client_id
   BUNGIE_CLIENT_SECRET=your OAuth client_secret
   ```

**Never commit or share your `.env`.** It's in `.gitignore` for that reason.

## Build from source

Requirements: Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
git clone <this repo>
cd destiny-manager
dotnet run --project src/DestinyManager.App
```

### Make the portable package

```
powershell -ExecutionPolicy Bypass -File .\package.ps1
```

This creates `Release\DestinyManager\` and `Release\DestinyManager.zip`. Each contains one self-contained
`DestinyManager.exe` plus a `portable.txt` marker, so settings and saved builds are kept in a `Data` folder
next to the exe and travel with it. Add `-IncludeMyData` to copy your own saved builds into the package.
It also creates `Release\DestinyManagerPublic.zip`: the app with no `.env` and none of your data, so it uses
the built-in Public registration. That's the one to upload as a GitHub Release. Never publish your own `.env`.

## Where the data comes from

| Data | Source | How often |
|---|---|---|
| Your characters, vault and inventory | [Bungie.net API](https://github.com/Bungie-net/api) | Live, on every refresh |
| Item, perk, mod and subclass details, plus where gear drops | Bungie's game data (manifest) | Every launch, and after each game patch |
| God rolls (PvE and PvP) | The community **voltron** wishlist by 48klocs, [dim-wish-list-sources](https://github.com/48klocs/dim-wish-list-sources) (the same default list DIM uses) | Daily |
| Popular builds and meta weapons | [builders.gg](https://builders.gg) popular builds for the current season | Every 12 hours |
| PvP builds | Bungie's own post-game reports: hundreds of this week's Trials, Competitive, Iron Banner and Crucible matches. The strongest players' public loadouts are grouped by class, subclass and exotic armor | Every 6 hours |
| Build links | [DIM](https://destinyitemmanager.com) loadout shares (`dim.gg`) | When you import |

Thanks to the people behind these projects. This app would be much weaker without them.

## Privacy

- Your Bungie sign-in is stored **only on your PC**, encrypted with Windows (DPAPI) so only your Windows account can read it.
- The app talks to Bungie, GitHub (wishlist), builders.gg and dim.gg. Nothing is sent anywhere else, and there's no tracking.

## Project layout

```
src/DestinyManager.Core     Bungie API client, game data cache, build import, roll grading,
                            optimizer, recommendations, armor-stat planning
src/DestinyManager.UI       The app's screens and view models (Avalonia), shared by desktop and web
src/DestinyManager.App      The Windows desktop app (window + WebView2 sign-in)
src/DestinyManager.Login    Bungie sign-in window (WebView2)
src/DestinyManager.Web      The website (Avalonia in WebAssembly), published to GitHub Pages
tools/DestinyManager.DataMirror  Run by the GitHub Action: copies popular builds + slimmed item data for the website
tools/serve.cs              Local test server for the website (dotnet run tools/serve.cs -- <publish>/wwwroot)
tests/DestinyManager.Smoke  Command-line checks against live data (no sign-in needed for most)
tests/DestinyManager.UiShots Renders every tab to PNG files for visual review
package.ps1                 Builds the portable package
.github/workflows/pages.yml Builds and publishes the website; refreshes its data every 6 hours
```

### Build the website locally

Needs the WebAssembly tools: `dotnet workload install wasm-tools` (needs admin; or install a user-local .NET SDK
with `dotnet-install.ps1` and add the workload there). Then:

```
dotnet run --project tools/DestinyManager.DataMirror -- src/DestinyManager.Web/wwwroot/data
dotnet publish src/DestinyManager.Web -c Release -o publish
dotnet run tools/serve.cs -- publish/wwwroot
```

Open http://localhost:5199/destinymanager/. Bungie sign-in only works on the real site, because the website's
Bungie registration only accepts its github.io address.

## Known limits

- Bungie doesn't let apps **dismantle or infuse**. The app tells you exactly what to do, and you do those in game.
- Bungie often doesn't report which aspects and fragments you've unlocked. If a pick isn't unlocked, that step fails with a clear message and everything else still gets set up.
- PvP builds use what strong players have equipped when the data is collected, which may differ slightly from what they used in the match. Weapon kills come straight from the match reports.
- Windows only for now.

## Disclaimer

Destiny Manager is a fan-made project. It is **not affiliated with or endorsed by Bungie**. Destiny, Destiny 2
and related names and images are trademarks of Bungie, Inc. Use at your own risk.

## License

[MIT](LICENSE). Free to use, change and share, with credit.
