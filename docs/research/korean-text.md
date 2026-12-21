# Showing Korean (Hangul) text in Space Engineers 1

Research note, 2026-12-20. Game build checked: **1.211.019** (decompiled with the `se-dev-game-code` skill).
No project files were changed and the game was not touched.

Code references are `file:line` under the decompiled tree `~/.se-dev/game-code/Decompiled/`, unless they
start with a repo path such as `Shared/` or `mod/`.

## TL;DR: what to build

1. **Ship a Korean bitmap font as a mod font, with a new name** (for example `MMusicKR`), either in the
   MMusicSpeaker world mod or in a small companion font mod added to the same world. Vanilla needs no
   plugin for this. Every player downloads the font with the world, as they already do for the audio.
   The same font name works on **LCD sprite text, LCD text mode, chat messages the plugin sends, HUD
   notifications and the new screen-space HUD text API**. For lyrics it is ideal: a new line is just a new
   string, with no per-song assets.
2. **Draw the lyrics LCD from MMusicSpeaker on each client** (a text surface script or a client-side
   `DrawFrame`), with text sprites in `MMusicKR`. The plugin sends the lyric lines and timestamps over the
   existing secure mod channel. The mod already knows the playback position.
3. Keep **romanization** only as a fallback for logs and the server console, plus a "romaji" display option.
4. Optional, later: **generated textures** (`MyAPIGateway.GeneratedTextures`, new in 1.211) for effects a
   bitmap font can't do: per-syllable karaoke colour wipes with soft edges, other scripts, emoji.
5. For the user's own game UI (player chat, terminal, GUI), install Arstraea's existing **Korean
   Localization Plugin** from PluginHub. MMusic doesn't need to do this itself.

Ranked table (best first, for the lyrics LCD):

| # | Approach | LCD | Chat | HUD | Mod-only? | Who needs it | Work | Fits synced lyrics |
|---|----------|-----|------|-----|-----------|--------------|------|--------------------|
| 1 | Mod font, new font id (`MMusicKR`) | ✅ | ✅ messages MMusic sends | ✅ notifications + `MyScreenSpaceText` | ✅ | everyone in the world, which already happens through the world mod | medium: about 1 day to build the font, then trivial | excellent |
| 2 | Mod-generated textures (`IMyGeneratedTextures`) with the mod's own glyph blitter | ✅ | ❌ | ✅ via `MyScreenSpaceSprite` | ✅ | everyone in the world | high: you write a text renderer | very good, with the best effects |
| 3 | Plugin font injection (stock fonts get Hangul) | ✅ | ✅ all chat | ✅ all HUD/GUI | ❌ needs a client plugin | only the viewer who has the plugin | already exists (Arstraea) | fine, but only for that viewer |
| 4 | Mod that overrides vanilla font definitions (`White`, `Blue`, `Debug`…) | ✅ | ✅ all chat | ✅ all | ✅ | everyone in the world | medium, but risky | fine, but heavy and conflicts with other mods |
| 5 | Pre-rendered glyph or line textures as LCD sprites | ⚠️ | ❌ | ⚠️ | ✅ | everyone | high, and wasteful | poor |
| 6 | Revised Romanization | ✅ | ✅ | ✅ | ✅ | nobody | low | works, but it isn't Korean |

---

## 1. Mod font with a new font id (recommended)

### How the game loads mod fonts

- Font definitions are ordinary definitions (`<Fonts><Font>` in any `.sbc`, type `FontDefinition`). Mods
  load them in the definition "compat phase": `Sandbox.Game/Sandbox/Definitions/MyDefinitionManager.cs:4618`.
- **Only the legacy `<Path>` tag becomes mod-relative.** `MyObjectBuilder_FontDefinition.Path` carries
  `[ModdableContentFile("xml")]` (`VRage.Game/VRage/Game/MyObjectBuilder_FontDefinition.cs:352`), so
  `UpdateModableContent` rewrites it to the mod folder (`MyDefinitionManager.cs:8857`, `:8970`). The
  newer `<Resources><Resource Path=…>` has no such attribute
  (`VRage.Game/VRage/Game/MyObjectBuilder_FontData.cs:143`) and always resolves against the game's
  `Content` folder (`VRage.Render/VRageRender/MyFont.cs:114-116`). Build Info's own `Fonts.sbc` comment says
  the same: *"only tag that works for mod paths"* (Workshop 514062285, `Data/Fonts.sbc`).
- When `<Path>` is set, it wins over the language-specific resources
  (`VRage.Game/VRage/Game/Definitions/MyFontDefinition.cs:86` and `:95`, used by
  `Sandbox.Graphics/Sandbox/Graphics/MyGuiManager.cs:345-352`).
- The client registers fonts with the renderer at world load (`Sandbox.Game/Sandbox/Game/World/MySession.cs:1451`
  → `MyGuiManager.InitFonts`, `MyGuiManager.cs:324`; render side `MyRenderProxy.CreateFont`,
  `VRage.Render/VRageRender/MyRenderProxy.cs:560`). Glyph pages load in the background
  (`VRage.Render11/VRageRender/MyRender11.cs:617`).

### Font file format (what to generate)

The XNA-style bitmap font XML that vanilla uses (`Content/Fonts/white/FontDataPA.xml`):

```xml
<font xmlns="http://xna.microsoft.com/bitmapfont" name="MMusicKR" base="30" height="37" face="…" size="23">
<bitmaps><bitmap id="0" name="MMusicKR-0.dds" size="1024x1024" /> …</bitmaps>
<glyphs><glyph ch="가" code="ac00" bm="0" origin="0,0" size="38x45" aw="30" lsb="-4" /> …</glyphs>
<kernpairs/>
</font>
```

Parser: `MyFont.cs:380-520`. Limits it imposes: glyph `size` and `aw` are **bytes** (≤255 px), `lsb`/`ho` are
signed bytes, the char key is `ch[0]` (BMP only, which covers all Hangul), and the page id is a ushort.
Pages are relative to the XML's folder. Vanilla pages are 1024×1024 DXT5 (1 MB each). The game's Chinese
font fits 6,763 glyphs at about 38×37 on 10 pages (`white/FontDataCH.xml` + `BellFontData-*.dds`).

Size estimate at the same cell size (about 700 glyphs per page):

| Coverage | Glyphs | Pages | Download |
|----------|--------|-------|----------|
| KS X 1001 common syllables + ASCII + punctuation | ~2,450 | 4 | ~4 MB |
| All 11,172 modern syllables + compatibility jamo + ASCII | ~11,400 | 17 | ~17 MB |

KS X 1001's 2,350 syllables cover nearly all real-world lyrics. Add a `□` glyph: when a character is missing,
the game draws `□` if the font has one (`MyFont.cs:125`, `:234-246`), so a rare syllable shows as a box,
not as a gap.

Build pipeline (offline, once): a Python script with Pillow/FreeType renders an OFL-licensed Korean font
(Noto Sans KR or NanumBarunGothic) into pages, and writes the XML with metrics matched to vanilla
(`base="30" height="37"`, so LCD `FontSize` behaves like the stock fonts). `texconv` then converts the pages
to DDS. Render the Latin/digits/punctuation from the same font, because a new font id has **no fallback**
to the vanilla font for characters it lacks. Mixed lines like "Now playing: 사랑해 (feat. X)" need both.

Sketch of the definition (one white font, plus a blue-tinted one for chat to match the current look):

```xml
<Font>
  <Id><TypeId>FontDefinition</TypeId><SubtypeId>MMusicKR</SubtypeId></Id>
  <Public>true</Public>                 <!-- shows in the LCD font combo box -->
  <Path>Fonts\MMusicKR\FontData.xml</Path>
</Font>
<Font>
  <Id><TypeId>FontDefinition</TypeId><SubtypeId>MMusicKR_Blue</SubtypeId></Id>
  <Public>false</Public>
  <ColorMask><X>220</X><Y>244</Y><Z>252</Z></ColorMask>   <!-- same tint as vanilla "Blue" -->
  <Path>Fonts\MMusicKR\FontData.xml</Path>
</Font>
```

Both share one set of glyph pages: the renderer caches fonts by file path (`MyRender11.cs:615`).

### Where the font can be used

| Target | How | Evidence |
|--------|-----|----------|
| LCD sprite text (TSS, PB or mod `DrawFrame`) | `MySprite.CreateText(text, "MMusicKR", …)` | font looked up by subtype: `Sandbox.Game/Sandbox/Game/Components/MyRenderComponentScreenAreas.cs:213-215` |
| LCD text mode | player picks it in the terminal font list | list = every `Public` font definition: `Sandbox.Game/Sandbox/Game/Entities/Blocks/MyTextPanelComponent.cs:1149-1160`; `IMyTextSurface.GetFonts` lists all: `:2348` |
| Chat sent by the MMusic plugin | pass the font to `SendChatMessage` | `Sandbox.Game/Sandbox/Game/MyVisualScriptLogicProvider.cs:6280` (font is part of `ScriptedChatMsg`), shown with that font: `Sandbox.Game/Sandbox/Game/Gui/MyHudChat.cs:216`, `Sandbox.Game/Sandbox/Game/GUI_UPPER/HudViewers/MyHudControlChat.cs:142-145` |
| HUD notifications | `MyAPIGateway.Utilities.ShowNotification(msg, ms, "MMusicKR")` in the mod, or `MyVisualScriptLogicProvider.ShowNotification(msg, ms, font, playerId)` from the server | `Sandbox.Game/Sandbox/ModAPI/MyAPIUtilities.cs:87`, `MyVisualScriptLogicProvider.cs:6241` |
| Free HUD text (new in 1.211) | `Sandbox.ModAPI.MyScreenSpaceText.Draw("MMusicKR", …)` every frame from a session component's `Draw()`; docs say *"any font declared in Fonts.sbc works, including ones added by mods"* | `Sandbox.Game/Sandbox/ModAPI/MyScreenSpaceText.cs:17-21`, `:36` |

Mod whitelist: `Sandbox.ModAPI.*` and `VRage.Game.ModAPI.*` are allowed by namespace
(`SpaceEngineers.Game/SpaceEngineers/Game/MySpaceGameDefaultIlChecker.cs:135`, `typeof(MyAPIGateway)`,
`typeof(IMyCubeBlock)`; also the `se-dev-mod` whitelist dump lines 242-246). That covers
`MyScreenSpaceText`, `MyScreenSpaceSprite` and `IMyGeneratedTextures`.

What it does **not** fix: text the game draws in its own fonts, for example a player typing Korean in chat
(that uses `White`: `MyHudControlChat.cs:79`), block names and GPS names. That takes approach 3 or 4.

### Chat change in MMusic

Today: `Shared/Commands.cs:364` sends with font `"Blue"`. Switch to `"MMusicKR_Blue"` when the text has
Hangul (or always). A client **without** the font doesn't crash: the renderer falls back to the debug font
(`MyRender11.cs:634-641`). But measuring returns zero size (`MyFontDefinition.cs:161-168`), so wrapping and
layout would be wrong. Every player has the world mod, so this only matters in a world that forgot to add
the mod, and that world has no audio either.

### Lyrics LCD on top of it

- The data path already exists: the plugin and mod talk over a secure channel
  (`mod/MMusicSpeaker/Data/Scripts/MMusicSpeaker/MusicClient.cs:1310`). Send the song's LRC (line
  timestamps) once per track. The mod picks the line from its own playback clock, so no per-line network
  traffic is needed.
- Draw it **on each client**. A text surface script (`IMyTextSurfaceScript`, whitelisted) runs locally on
  every client (`MyTextPanelComponent.cs:1590-1596`, where the script runs and is rendered locally). Its
  fastest rate is every 10 frames, about 6 Hz (`ScriptUpdate.Update10`, `MyTextPanelComponent.cs:1706-1716`).
  That's fine for line-level sync, within about 170 ms. For tighter word timing, call `DrawFrame()` from the
  mod's session component. On a client this only fills the local render layers
  (`MyTextPanelComponent.cs:1956-1969`). Only the server queues sprites for sync, so a client draw costs no
  bandwidth. Don't draw it on the server. Server-drawn sprites are synced and capped at 9,504 bytes
  (`MyTextPanelComponent.cs:494`), and it isn't needed.
- Karaoke highlight without textures: draw the line in the base colour, then draw the same line in the
  highlight colour inside a `CLIP_RECT` sprite whose width follows the sung position
  (`MyRenderComponentScreenAreas.cs:218-229`, `SpriteScissorPush`). Two text sprites and one clip rect per
  line.
- LCD textures are 512 px by default (`MyTextPanelComponent.cs:492`), so a 23-px font at scale 1 to 2
  reads well.

**Verdict:** mod-only, everyone sees it, one-time asset work, no per-song work. This is the recommended base.

---

## 2. Runtime-generated textures (new mod API in 1.211)

Build 1.211 gives **mods** writable textures:

- `MyAPIGateway.GeneratedTextures` (`Sandbox.Common/Sandbox/ModAPI/MyAPIGateway.cs:129`, set in
  `Sandbox.Game/Sandbox/ModAPI/MyModAPIHelper.cs:403`). Interface: `VRage.Game/VRage/Game/ModAPI/IMyGeneratedTextures.cs:8`.
  `Create(nameHint, size, format)` (`:34`); `IMyGeneratedTexture.BeginUpdate()/EndUpdate(pixels)`
  (`VRage.Game/VRage/Game/ModAPI/IMyGeneratedTexture.cs:57`, `:64`) takes RGBA8 premultiplied, top-down.
- Limits: each side ≤ **1024** px, **256 MB** per session across all mods, `IsSupported` false on a dedicated
  server (`Sandbox.Game/Sandbox/Game/SessionComponents/MySessionComponentGeneratedTextures.cs:147-149`,
  `:167-193`). Names are unique per creation (`:216-231`), so each client makes its own. It's a local
  resource, not synced.
- An LCD `TEXTURE` sprite whose `Data` is the generated name is drawn directly
  (`MyRenderComponentScreenAreas.cs:174-180`). HUD: `MyScreenSpaceSprite.Draw/DrawPixels` accepts a generated
  texture name, and `DrawPixels` takes a **source rectangle** (`Sandbox.Game/Sandbox/ModAPI/MyScreenSpaceSprite.cs:46`, `:69`).

The catch for Korean: **a mod can't rasterize a TrueType font.** `System.Drawing`, FreeType and file access
outside the mod's own folder aren't whitelisted. The mod would have to ship its own glyph bitmaps (read
with `MyAPIGateway.Utilities.ReadBinaryFileInModLocation`, `VRage.Game/VRage/Game/ModAPI/IMyUtilities.cs:273`)
and blit them into the buffer: effectively writing a text renderer in mod C#. Hangul can also be composed
from jamo (DOS-era 8×4×4 "johab" bitmap fonts), which makes the data tiny, but those look crude. The
plugin could rasterize with GDI/Skia on the server and send pixels. A 1024×96 line is 384 KB raw, or a few KB
as 1-bit RLE. That works, but it puts glyph rendering in the network path for no gain over approach 1.

The plugin side has no advantage either. A client plugin can call `MyRenderProxy.CreateGeneratedTexture /
UpdateGeneratedTexture` (`VRage.Render/VRageRender/MyRenderProxy.cs:703`, `:741`) directly and could render with
GDI. But that needs a client plugin on every viewer, and the vanilla-client promise is the point of MMusic.

**Verdict:** works with the mod alone. Use it as an add-on for visual effects (soft karaoke wipes, glow,
scrolling with sub-pixel motion) once approach 1 exists. Its glyph source can be the same atlas pages that
approach 1 ships. It isn't worth it as the main way to get Korean onto an LCD.

---

## 3. Plugin font injection (existing: Arstraea's Korean Localization Plugin)

- PluginHub entry: `Arstraea.KoreanPatch.xml`, "Korean Localization Plugin" by Arstraea, repo
  [Arstraea/Korean-Localization-Plugin](https://github.com/Arstraea/Korean-Localization-Plugin) (commit
  `81d8bab`, v1.1.0.3). Depends on the Workshop
  [Korean Localization Pack 1843839106](https://steamcommunity.com/sharedfiles/filedetails/?id=1843839106)
  (about 8,000 subscribers, 101 MB, title mentions 1.211).
- How it works: at startup it merges the pack's Hangul glyphs (pages `koKR-1..22.dds`) into copies of the
  stock `FontDataPA.xml` files in a cache under `Storage/Arstraea.KoreanPatch/`
  (`Source/Fonts/FontInstaller.cs`, `FontMerge.cs`). A Harmony postfix on
  `MyFontDefinition.get_CompatibilityPath` then points the stock fonts (and Build Info / TextHudAPI fonts) at
  the merged files (`Source/Fonts/FontModCompatibility.cs:59`, `:76-110`). That hook point is the same
  `CompatibilityPath` read in `MyFontDefinition.cs:86/95`. It also adds Korean to the language list and fixes
  IME input.
- Result: chat (including players' own messages), HUD, GUI and LCDs show Hangul, **only for the player
  running the plugin**. Windows only, per its manifest.
- License: the plugin code is source-available under restrictive terms (no modification or reuse without
  permission). Don't copy code from it. Its font bitmaps are derived from NAVER's NanumBarunGothic and stay
  under **SIL OFL 1.1** (its `CREDITS.md`).
- Other PluginHub items: "Chinese Anywhere" (`lolimoddings/ChineseAnywhere`) does the same for Chinese and
  Japanese using the game's own CJK fonts. Those fonts have no Hangul, so it doesn't help here.

**Verdict:** the right answer for "my own UI shows Korean". Recommend that Korean-speaking players install
it. MMusic shouldn't duplicate it, and it doesn't help other players.

---

## 4. Mod that overrides the vanilla font definitions

A mod can redefine `White`, `Blue`, `Debug`, `Red` and the others, with `<Path>` pointing at a merged
Latin+Hangul font. Definitions loaded later override earlier ones, so every text the game draws in those
fonts gets Hangul, for **every player in the world, with no plugin**.

Real examples:
- [Korean Font (Hide Platform Icons Included) 3413495763](https://steamcommunity.com/sharedfiles/filedetails/?id=3413495763)
  by Arstraea: "overwrites the game's font definitions" so everyone on a server sees Korean. 141.8 MB, about
  1,100 subscribers.
- [Korean Font for TextHudAPI 2409196107](https://steamcommunity.com/sharedfiles/filedetails/?id=2409196107):
  Hangul for Build Info and the LCD `Debug` font. 34 MB, about 4,300 subscribers.
- [Chinese Font Compatibility Fix 3815044063](https://steamcommunity.com/sharedfiles/filedetails/?id=3815044063):
  same technique for Chinese.

(The Steam pages fetched for this research showed a "removed / incompatible" banner, which may be a page
quirk, not their real status. Check in the Workshop before relying on any of them.)

Downsides:
- `<Path>` beats the language variants (`MyFontDefinition.cs:86`), so players with the game set to Chinese
  or Japanese lose their CJK glyphs unless the merged font includes them too. That's part of why 3413495763
  weighs 141 MB.
- It conflicts with any other mod that overrides the same fonts. Load order decides, and Arstraea warns
  that "Hide Platform Icons" loaded after it reverts the font. Platform-icon glyphs (private-use chars) must
  be kept in the merged font.
- All UI text uses the new pages, and you have to merge every vanilla variant (`white`, `white_shadow`,
  `monospace`).

**Verdict:** the only mod-only way to fix player-typed Korean chat. Not needed for MMusic's own text,
which approach 1 covers with a fraction of the size and risk. If the user wants it, add 3413495763 to the
world instead of building one.

---

## 5. Pre-rendered glyph or line images as LCD sprites

- LCD texture sprites (`LCDTextureDefinition`) are drawn **whole**: `DrawSpriteAtlas(…, Vector2.Zero,
  Vector2.One, …)` (`MyRenderComponentScreenAreas.cs:198`), with no source rect. A glyph atlas needs a
  `CLIP_RECT` plus an offset oversized sprite per glyph, or one texture definition per syllable (2,350 to
  11,172 definitions).
- Per-line pre-rendered images can't cover arbitrary songs.
- Locally drawn sprites have no hard per-frame cap (only server-synced frames are capped at 9,504 bytes,
  `MyTextPanelComponent.cs:494`). Still, 2 sprites per glyph, with the atlas re-sampled for each, is
  strictly worse than the font path, which draws the same atlas pages with proper metrics.
- On the HUD, `MyScreenSpaceSprite.DrawPixels` does accept a source rect (`MyScreenSpaceSprite.cs:69`), so
  a sprite-sheet renderer is possible there. But `MyScreenSpaceText` with a mod font does the same thing
  for free.

**Verdict:** rejected. Approach 1 is this idea done right.

---

## 6. Fallback: Revised Romanization

Algorithmic and cheap: for a syllable `s` in U+AC00–U+D7A3, `i = s − 0xAC00`; initial `i / 588`, medial
`(i % 588) / 28`, final `i % 28`; then map with the RR tables (initials g kk n d tt r m b pp s ss – j jj ch k
t p h; finals k/n/t/l/m/p/ng in coda position). Works everywhere with vanilla fonts.

What it loses:
- It isn't Korean. Korean speakers read it slowly, and many find it ugly.
- Pronunciation rules: plain RR transliterates per syllable, but real RR applies sound changes across
  syllable boundaries (liaison 음악 → eumak, nasalization 합니다 → hamnida, ㄹ-assimilation 신라 → Silla).
  Getting those right takes extra rules, and it's still not perfect.
- It's ambiguous (eo/eu, ae/e) and doesn't round-trip back to Hangul.
- Mixed Hanja and other scripts are untouched.

**Use for:** server console and logs, a "romanized" toggle on the lyrics LCD for non-Korean players,
and the plugin's chat text when it targets a world without the font mod.

---

## Suggested next steps

1. Write `tools/make-kr-font.py`: render KS X 1001 plus ASCII from Noto Sans KR or NanumBarunGothic (OFL;
   ship the license text) into 1024² pages, write `FontData.xml` with vanilla metrics, then `texconv -f DXT5`.
2. Add `Data/Fonts.sbc` and `Fonts/MMusicKR/*` to MMusicSpeaker, or to a separate "MMusic Fonts" Workshop
   item, so code updates don't re-download about 4 MB of pages each time.
3. Switch `Shared/Commands.cs:364` to `MMusicKR_Blue`, and check in game that the chat history screen keeps
   the font too (not verified: `ChatHistory.EnqueueMessageScripted` stores it, `MyHudChat.cs:219`).
4. Build the lyrics TSS: LRC over the secure channel, line pick from the mod's audio clock, karaoke clip
   wipe.
5. Later, if wanted: a generated-texture renderer for effects.

## Sources

- Decompiled game 1.211.019 (references above).
- Workshop: [1843839106](https://steamcommunity.com/sharedfiles/filedetails/?id=1843839106),
  [3413495763](https://steamcommunity.com/sharedfiles/filedetails/?id=3413495763),
  [2409196107](https://steamcommunity.com/sharedfiles/filedetails/?id=2409196107),
  [2940288034](https://steamcommunity.com/sharedfiles/filedetails/?id=2940288034) (RichHudMaster font, not opened),
  [3815044063](https://steamcommunity.com/sharedfiles/filedetails/?id=3815044063),
  Build Info [514062285](https://steamcommunity.com/sharedfiles/filedetails/?id=514062285) (local copy, `Data/Fonts.sbc`).
- PluginHub: [StarCpt/PluginHub](https://github.com/StarCpt/PluginHub) `Plugins/Arstraea.KoreanPatch.xml`,
  `Plugins/ChineseAnywhere.xml`, `Plugins/Mods/koKR*.xml`;
  [Arstraea/Korean-Localization-Plugin](https://github.com/Arstraea/Korean-Localization-Plugin).
- Local mod corpus: `/games/SteamLibrary/steamapps/workshop/content/244850` (264 items). Only Build Info
  (514062285) and a stealth-block mod (3162641465) define fonts, and neither has Hangul. SKO Nanobot
  (3099489876) ships Korean UI strings but no font.
