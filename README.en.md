# SideDeck

English · [Русский](README.md)

Turn an old Android phone into a side panel for your gaming PC: clock, music player with synced lyrics,
temperatures and FPS, touchpad, a grid of your own buttons and a second screen. Connects over **USB** (adb)
or **Wi-Fi**. The interface is available in English and Russian.

| Part | What it is |
|---|---|
| `pc/` | Windows tray app (.NET 10): server, sensors, FPS, media, input, second screen |
| `android/` | Phone app (Kotlin + Jetpack Compose), Android 7+ |
| `installer/` | Windows installer (Inno Setup) and license texts |
| `docker/` | Debug APK build in Docker without Android Studio |
| `docs/design.md` | Protocol and internals (in Russian) |

## Modes on the phone

- **Clock** — time and date over your PC wallpaper, your own picture or a gradient.
- **Media** — whatever plays on the PC: cover art, vinyl, a live background in the cover's colours, Windows volume.
  Page two shows synced lyrics (Spotify-style); without lyrics it shows tempo (BPM) and an audio analyzer:
  stereo spectrum, spectrogram, LUFS loudness, levels and balance.
- **Sensors** — CPU and GPU temperature, load, clock and power, VRAM usage and temperature, RAM usage and
  DIMM temperature. While a game is running, an FPS block appears on top: 1% and 0.1% lows, frame time and its graph.
- **Buttons** — action tiles: Windows apps, links, key combos, media keys.
- **Touchpad** — cursor, click, right click (hold), scroll strip.
- **Second screen** — a virtual PC monitor on the phone: drag Discord or a browser there and use it with your
  fingers (real Windows multi-touch: scroll, pinch); ⌨ types on the PC with the phone keyboard.

Settings: language (English / Русский), rotation, background and its blur, cover and lyrics lookup.
The language is chosen on the phone; the PC app (tray, dialogs, messages) follows it.

## Install

### Quick: installer

1. Download `SideDeck-<version>-Setup.exe` from [Releases](../../releases) and run it. It asks for administrator
   rights and, per checkbox, installs: the virtual display driver (for Second screen), the PawnIO sensor driver
   (CPU and RAM temperature), autostart with Windows as administrator, and a firewall rule for Wi-Fi.
2. On the phone enable Developer options → USB debugging, plug in the cable and allow debugging for this PC.
   SideDeck installs the app on the phone and opens it by itself.
3. Without a cable: install `SideDeck-<version>.apk` from Releases manually. The phone finds the PC on the same
   network; on first connection enter the 6-digit code from the SideDeck tray menu ("Pairing code (Wi-Fi)").

The installer is not code-signed, so Windows SmartScreen will warn you ("More info" → "Run anyway").
File checksums are in the release's `SHA256SUMS.txt`.

**Administrator rights** are needed for the FPS counter (Windows ETW events) and CPU/RAM temperatures.
Everything else works without them; FPS is then taken from MSI Afterburner / RivaTuner if they are running.

### From source

See the Russian README for the exact commands — they are the same on any system:
`dotnet publish pc/SideDeck.Pc …` for the PC part, `gradlew :app:assembleDebug` in `android/` for the phone,
or the Docker build in `docker/`. Gradle does not like non-ASCII characters in the project path.

Open a specific mode and language directly (handy for shortcuts and adb testing):
`adb shell am start -n com.sidedeck.app/.MainActivity --es mode sensors --es lang en`
(`mode`: `home`, `clock`, `media`, `sensors`, `tiles`, `touchpad`, `screen`, `settings`).

## Privacy: what goes to the internet

SideDeck sends no telemetry or analytics. Only the PC app goes online, and only for features you can switch
off in the phone settings:

- **Cover lookup** — track title and artist go to Yandex Music search (`api.music.yandex.net`, no login) and the
  Apple iTunes Search API; covers are downloaded from their servers. `"coverLookup": false` in config.json.
- **Lyrics and track info** — title and artist go to LRCLIB (`lrclib.net`), Apple iTunes and Deezer (year, genre,
  album). If you connect **Yandex Music** in the tray, also to Yandex Music on behalf of your account, using a
  token you obtain and paste yourself; SideDeck stores it only on this PC, encrypted for your Windows account
  (DPAPI). The Yandex Music API is unofficial. `"lyricsLookup": false` in config.json.

Found covers and lyrics are cached in `%APPDATA%\SideDeck` and shown only on your phone.

## Security

- Only a paired phone can send commands (256-bit token). The token never travels over the network: the PC sends
  a random challenge and the phone answers with HMAC-SHA256 of it.
- Wi-Fi pairing uses a one-time code; after 5 wrong attempts the code changes and input is locked for 30 s.
- Over USB (127.0.0.1) pairing needs no code. Browser connections (with an `Origin` header) are rejected,
  so a web page cannot pretend to be the phone.
- Running as administrator, SideDeck never starts a foreign `adb.exe` and does not follow links in its settings folder.
- Wi-Fi is meant for a trusted local network. For USB only, set `"allowWifi": false` in `config.json`.

Tested on AMD Radeon RX 9070 XT, Samsung Galaxy M21 and Poco X3 Pro. The second-screen encoder has not been
tested live on NVIDIA or Intel.

## License

SideDeck source code is under the [MIT](LICENSE) license. Fonts, libraries, drivers and tools keep their own
licenses — see [third-party components](THIRD_PARTY_NOTICES.md) (in Russian).
