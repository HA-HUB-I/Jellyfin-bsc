# Jellyfin Bulsatcom File Generator Plugin

This plugin for Jellyfin periodically generates an M3U playlist and an XMLTV EPG file from the Bulsatcom IPTV service.

> [!IMPORTANT]
> ### ⚖️ Disclaimer / Отказ от отговорност
> **EN:** This project is an independent, community-driven open-source plugin and is **not affiliated with, endorsed by, sponsored by, or associated with Bulsatcom EAD (Булсатком)** in any way. This plugin **does not provide, broadcast, host, retransmit, or resell any media streams, IPTV services, or television content**. It is merely a helper utility that allows existing, paying Bulsatcom subscribers to generate local playlist and EPG files for their own personal, legal use with their own valid account credentials.
>
> **BG:** Този проект е независима open-source разработка с отворен код и **няма никаква връзка, одобрение, спонсорство или обвързаност с „Булсатком“ ЕАД**. Добавката **НЕ предоставя, НЕ излъчва, НЕ хоства, НЕ препредава и НЕ продава телевизионни потоци, IPTV абонаменти или съдържание**. Тя представлява единствено софтуерен инструмент за съществуващи абонати на Булсатком, който им позволява да генерират локални файлове с плейлисти и програмно ръководство за лична, законна употреба чрез собствените им потребителски данни за достъп.

## Features

- **M3U playlist + XMLTV guide** generated from your Bulsatcom account, ready for Jellyfin Live TV.
- **Accurate "now / next"**: Bulsatcom's own current and next programme is cached locally (hourly snapshot) and used as the authority. The external multi-day guide only fills the later hours and is corrected where it disagrees (different show or shifted start times).
- **A picture for every programme**: a real poster when one is found (Jellyfin metadata providers such as TMDb, then TVmaze, then Wikipedia), otherwise a generated card with a large channel logo and the programme title.
- **Channel logos** for all 266 channels (TV and radio) served from the plugin.
- **Bulsatcom TV page** (web / phone): all channels with now / next, progress bar, search, genre filter and the 24 h schedule of a channel.
- **Seamless 24/7 playback**: HLS proxy that rotates the Bulsatcom token every 50 minutes.
- **Safe file handling**: atomic writes, change detection, guide refresh only when something changed.
- Season / episode and long descriptions from Bulsatcom are added when available, PG18 channels are tagged, genres are mapped to Jellyfin's Movies / Series / Sports / News / Kids filters.

## Screenshots

**Jellyfin for Android TV / Fire TV - Live TV "On now".** Posters where they were found (here *Викингът* and *Дивергенти*), a channel card otherwise:

<p align="center">
  <img src="screenshot/tv-home.jpg" width="48%" alt="Jellyfin for Android TV: Live TV on now" />
  &nbsp;
  <img src="screenshot/tv-focus.jpg" width="48%" alt="Jellyfin for Android TV: focused card" />
</p>

**Programmes without a poster get a card** with the channel logo, so you always see which channel it is, and the programme title below:

<p align="center">
  <img src="screenshot/poster-cards.png" alt="Generated poster cards for programmes without a real poster" />
</p>

**Bulsatcom TV page** (Dashboard → Plugins → Bulsatcom Channel → *Open Bulsatcom TV*): now / next for every channel, with search and genre filter. *(Preview rendered from live plugin data.)*

<p align="center">
  <img src="screenshot/web-tv-page.png" alt="Bulsatcom TV page with now and next" />
</p>

**Jellyfin web / mobile app:**

<p align="center">
  <img src="screenshot/Channel.jpg" width="31%" alt="Live TV Channels" />
  &nbsp;
  <img src="screenshot/EPG.jpg" width="31%" alt="Electronic Program Guide" />
  &nbsp;
  <img src="screenshot/Program.jpg" width="31%" alt="Live TV Programs" />
</p>

## How it works

The plugin runs scheduled tasks inside Jellyfin. It logs into the Bulsatcom API, fetches the channel list and what is on air, and writes `bulsat1.m3u` and `bulsat1.xml` (names configurable) to the plugin's data directory.

**Where the guide data comes from**

| Source | What it gives | Used for |
|---|---|---|
| Bulsatcom `/live` | the programme on air now, for every channel | cached, authoritative |
| Bulsatcom `/epg/short` (`nownext`) | current and next programme, season / episode | cached, authoritative |
| External XMLTV (default `epgshare01`) | several days of schedule | later hours, corrected by the Bulsatcom data |
| TMDb / TVmaze / Wikipedia | posters | programme pictures |

Bulsatcom no longer exposes a full-day schedule through its API (`1day` / `1week` are refused), which is why an external guide is still needed for the later hours.

**Scheduled tasks** (Dashboard → Scheduled Tasks → Live TV):

| Task | Default | What it does |
|---|---|---|
| Generate Bulsatcom Files | every 12 h, and after each snapshot that changed something | writes the M3U and XMLTV, merges the sources, adds posters, refreshes the guide if anything changed |
| Snapshot Bulsatcom now/next | every hour | caches what Bulsatcom reports for every channel |
| Find Bulsatcom EPG posters | every 30 min | searches posters for upcoming titles (1 request / second, continues until the backlog is done) |

## Installation

### Option 1: From Jellyfin Plugin Repository (Recommended)

1. Open Jellyfin Admin Dashboard
2. Go to **Plugins → Repositories → Add Repository**
3. Enter:
   - **Repository Name:** `Bulsatcom Plugin`
   - **Repository URL:** `https://raw.githubusercontent.com/HA-HUB-I/Jellyfin-bsc/master/manifest.json`
4. Save and go to **Plugins → Catalog**
5. Find "Bulsatcom File Generator" and install it
6. Restart Jellyfin
7. Configure your username and password in plugin settings

### Option 2: Manual Installation

1. Download the compatible package from [Releases](https://github.com/HA-HUB-I/Jellyfin-bsc/releases):
   - **For Jellyfin 12.0+ (.NET 10):** Download `plugin_net10.0.zip`
   - **For Jellyfin 10.11.x (.NET 9):** Download `plugin_net9.0.zip`
2. Extract to your Jellyfin plugins directory
3. Restart Jellyfin
4. Configure your username and password in plugin settings

## Configuration

Open **Dashboard → Plugins → Bulsatcom Channel**:

| Setting | Default | Meaning |
|---|---|---|
| Username / Password | - | your Bulsatcom account |
| M3U / EPG file name | `bulsat.m3u` / `bulsat.xml` | names of the generated files |
| External EPG source URL | epgshare01 BG | multi-day XMLTV (or `.xml.gz`); leave empty to use only Bulsatcom now / next |
| Enable automatic file generation | on | the scheduled generation |
| Smart guide refresh | on | refresh the Jellyfin guide only when the EPG changed |
| File update interval | 12 h | how often the files are regenerated |
| Channel stream cache | 4 h | how long stream sources are kept without calling the API |
| HLS proxy | on | seamless 24/7 streams (token rotation at minute 50) |
| Add a poster to every programme | on | real posters + generated cards |
| Poster lookup time per run | 8 min | time budget of one poster search run |
| Poster card cache limit | 150 MB | oldest generated cards are removed above this size |
| Pause poster search while someone is watching | off | the search is light, normally leave it off |

The same page shows the **status** (last EPG, found posters, card cache size) and buttons to *snapshot now/next*, *regenerate the EPG*, *search posters*, *clear poster cards* and *forget found posters*.

## Usage

1. Run the "Generate Bulsatcom Files" scheduled task manually or wait for automatic execution
2. Check Jellyfin logs to find the path to generated files:
   - `bulsat.m3u` - Channel playlist
   - `bulsat.xml` - EPG data
3. Configure your Live TV settings:
   - **M3U Tuner:** Point to the generated `.m3u` file path
   - **XMLTV EPG:** Point to the generated `.xml` file path

## HTTP endpoints

| Endpoint | Access | Returns |
|---|---|---|
| `/Plugins/Bulsatcom/Stream/{channelId}` | open | HLS playlist (or redirect) for a channel |
| `/Plugins/Bulsatcom/Logos/{epg_name}.png` | open | channel logo |
| `/Plugins/Bulsatcom/Poster?c={epg_name}&t={title}` | open | generated poster card |
| `/Plugins/Bulsatcom/NowNext` | signed-in user | now and next for every channel (JSON) |
| `/Plugins/Bulsatcom/Schedule?channel={epg_name}&hours=24` | signed-in user | schedule of one channel (JSON) |
| `/Plugins/Bulsatcom/Status`, `POST /Plugins/Bulsatcom/Actions/{name}` | administrator | numbers and maintenance actions of the settings page |

> The Bulsatcom TV page is a Jellyfin web page, so it works in the browser and in the Jellyfin mobile app. The native **Android TV / Fire TV** app does not show plugin pages; there the posters appear in the normal Live TV guide and "On now" row.

## Какво е ново във v1.3 / What's new in v1.3

- Bulsatcom now/next се кешира локално и е водещ източник; външната програма се коригира при разминаване (друго предаване или изместено начало).
- Постер за всяко предаване: реален (TMDb, TVmaze, Wikipedia) или карта с голямо лого на канала и заглавие.
- Страница „Bulsatcom TV“ със сега / следва, търсене, жанрове и програма на канала.
- Нови настройки и бутони за поддръжка на страницата на плъгина.
- Season / episode и пълно описание, когато Bulsatcom ги дава.

## 🚀 Best Practices for Stable Live TV Streaming / Препоръки за стабилно гледане

To ensure continuous, stutter-free 24/7 Live TV playback without freezing, buffering, or dropped sessions, follow the step-by-step menu navigation below:

---

### 🇬🇧 English: Recommended Live TV Settings (Step-by-Step UI Guide)

#### Step 1: Open Tuner Settings
1. Open the Jellyfin Web UI or Client and click the **Menu icon (☰)** in the top-left corner (or your User Avatar in the top-right).
2. Select **Dashboard**.
3. In the left navigation sidebar under the **Live TV** category, click **Live TV**.
4. In the main view, stay on or switch to the **Tuner Devices** tab.
5. Click on your Bulsatcom M3U Tuner card (e.g. `bulsat.m3u` or `bulsat1.m3u`) or click the **3-dot menu (⋮) → Edit**.

#### Step 2: Configure Stability Options
* ❌ **Read at native framerate** → **UNCHECK / DISABLE** *(Crucial)*
  * **Why:** Bulsatcom CDN serves a rolling sliding window of only ~6 video segments (24 seconds total). Enabling this option forces the `-re` flag onto FFmpeg, which artificially throttles segment reading to exactly 1.0x real-time speed. Over 1–2 hours of playback, small clock drifts (0.2–0.3%) accumulate a 20–30 second lag behind the live broadcast. Once FFmpeg falls behind the 24-second window, older segments expire on the CDN, causing `skipping X segments ahead, expired from playlists` and perpetual video stuttering/freezing. Disabling this option allows FFmpeg to download segments immediately as published, eliminating all lag and ensuring smooth playback indefinitely.
* ✅ **Allow stream sharing** → **CHECK / ENABLE**
  * **Why:** When multiple TVs or devices in your home tune in to the same channel simultaneously, Jellyfin will share a single incoming stream from Bulsatcom instead of opening separate connections, conserving your account's concurrent stream limit.
* ⚙️ **Auto-loop live streams** → Can remain **Unchecked** (The built-in HLS Proxy handles session continuity automatically).

#### Step 3: Save Changes
* Scroll to the bottom of the page and click **Save**.

#### Step 4: Built-in 60-Minute Token Rotation (HLS Proxy)
* Bulsatcom CDN streaming tokens expire after 60 minutes.
* This plugin features an automatic, transparent **HLS Playlist Proxy** (`EnableHlsProxy = true` in **Dashboard → Plugins → Bulsatcom File Generator**). The proxy automatically requests and transitions to fresh tokens at minute 50 in the background, keeping Live TV running 24/7 without player disconnects.

#### Step 5: Safe & Periodic EPG Scheduling (Electronic Program Guide)
To keep your TV guide accurate and up-to-date without risking corrupted or empty listings:
1. Go to **Dashboard → Scheduled Tasks**.
2. Under the **Live TV** category, locate **Generate Bulsatcom Files**.
3. Click the **+ / Edit Trigger** button to configure the schedule:
   * **Recommended Schedule:** Add a **Daily Trigger** set to **04:00 AM** (or an **Interval Trigger** every **12 hours**).
   * **Why:** Running early in the morning ensures fresh multi-day guide data without consuming network bandwidth or database I/O during peak viewing hours.
4. **Atomic & Safe File Generation:**
   * The plugin writes `bulsat.xml` and `bulsat.m3u` using atomic file replacement (`.tmp` write followed by an atomic filesystem move). Jellyfin and external players will **never** read a truncated, half-written, or locked file.
   * **Smart Change Detection:** If the EPG and channel data are identical to the previous run, the plugin skips writing to disk and suppresses unnecessary guide reloads, protecting active streams and preventing client guide resets.
   * **Automatic Ingestion:** When changes are detected, the plugin automatically purges Jellyfin's internal XMLTV cache and triggers the core **Refresh Guide** task for immediate ingestion.

#### Step 6: Prevent Transcode Cache Disk Bloat (Automatic Segment Deletion)
During continuous Live TV playback, Jellyfin remuxes incoming HLS streams into temporary `.ts` segments.
1. Go to **Dashboard → Playback** (under the **Server** category).
2. Switch to the **Transcoding** tab.
3. Locate **Enable segment deletion** (`EnableSegmentDeletion`):
   * ✅ **Check / Enable** this option *(Crucial for disk safety)*.
   * Set **Segment Keep Seconds** (`SegmentKeepSeconds`) to `300` (5 minutes).
   * **Why:** If disabled, Jellyfin puts FFmpeg in `event` mode, keeping **every single 3-second TS segment on disk indefinitely**. Over 2 hours of streaming, this accumulates **2,500+ files (~7.5 GB)**, rapidly filling up the server partition to 100%, which triggers SQLite crashes (`SQLite Error 13: database or disk is full`) and abruptly kills active playback. Enabling segment deletion confines the active buffer to ~50–80 MB regardless of how many hours or days you stream continuously.
4. Scroll down and click **Save**.

#### Step 7: Android TV Client Recommendation (ExoPlayer vs. LibVLC)
On Android TV or Fire TV sticks running the **Jellyfin Android TV** app:
1. Open the app on your TV, click the **Settings icon (⚙️)** in the top menu.
2. Select **Playback** → **Video player type**:
   * Change from **ExoPlayer** (default) to **LibVLC**.
   * **Why:** ExoPlayer maintains a minimal buffer (~2–3 seconds). Live TV CDN edge nodes (Nimble Streamer) occasionally reset TCP connections (`Error reading HTTP response: End of file`). When a segment takes 1 second longer to download, ExoPlayer instantly runs out of buffer and stutters/micro-freezes. **LibVLC** maintains a larger, more resilient network cache that smoothly absorbs CDN jitter and network hiccups without any playback stuttering.
3. Ensure **Live TV Quality** is set to **Maximum / Auto** to avoid unnecessary video transcoding.

---

### 🇧🇬 Български: Препоръчителни настройки за Live TV (Меню насоки стъпка по стъпка)

#### Стъпка 1: Отваряне на настройките на тунера
1. Отворете Jellyfin и кликнете върху **Главното меню (☰)** горе вляво (или вашия потребителски профил горе вдясно).
2. Изберете **Контролен панел (Dashboard)**.
3. В лявото навигационно меню, под категория **Телевизия на живо (Live TV)**, кликнете на **Телевизия на живо**.
4. В горната част изберете раздела **Тунер устройства (Tuner Devices)**.
5. Кликнете върху вашия M3U тунер на Булсатком (напр. `bulsat.m3u` или `bulsat1.m3u`) или изберете **Редактиране**.

#### Стъпка 2: Задаване на настройките за стабилност
* ❌ **„Четене с естествена честота на кадрите“ (`Read at native framerate`)** → **МАХНЕТЕ ОТМЕТКАТА / ИЗКЛЮЧЕТЕ** *(Критично важно)*
  * **Защо:** CDN сървърите на Булсатком пазят буфер от само ~6 видео сегмента (общо 24 секунди). Опцията добавя параметър `-re` към FFmpeg, който изкуствено ограничава скоростта на четене до 1.0x. След 1–2 часа гледане, минимално забавяне от 0.3% натрупва 20–30 секунди изоставане спрямо живия ефир. Когато това изоставане превиши 24-те секунди буфер на Булсатком, старите сегменти вече са изтрити от CDN-а, FFmpeg започва да прескача парчета (`skipping expired segments`) и картината забива за по няколко секунди. Изключването на тази отметка позволява на FFmpeg да сваля новите парчета моментално, без никакво изоставане.
* ✅ **„Разрешаване на споделяне на потока“ (`Allow stream sharing`)** → **СЛОЖЕТЕ ОТМЕТКА / ВКЛЮЧЕТЕ**
  * **Защо:** Когато няколко телевизора или устройства в дома ви гледат един и същи канал, Jellyfin споделя един входящ поток от Булсатком, вместо да отваря отделни връзки. Така пестите лимита от едновременни устройства на вашия абонаментен план.

#### Стъпка 3: Запазване
* Превъртете до дъното на страницата и кликнете върху **Запази (Save)**.

#### Стъпка 4: Вградено автоматично обновяване на 60-минутните токени (HLS Proxy)
* Стрийминг сесиите на Булсатком изтичат на всеки 60 минути.
* Плъгинът разполага с вградено прозрачно **HLS прокси** (`EnableHlsProxy = true` в **Контролен панел → Добавки → Bulsatcom File Generator**), което на 50-тата минута подновява токена във фонов режим, така че плейърът на телевизора никога да не прекъсва или затваря.

#### Стъпка 5: Безопасно и периодично обновяване на ТВ програмата (EPG)
За да имате винаги актуален ТВ справочник без риск от счупване или празни канали:
1. Отидете в **Контролен панел → Планирани задачи (Scheduled Tasks)**.
2. В категория **Телевизия на живо (Live TV)**, намерете задачата **Генериране на файлове за Bulsatcom (Generate Bulsatcom Files)**.
3. Кликнете върху бутона за тригер (+ / Редактиране):
   * **Препоръчителен график:** Задайте **Дневен тригер (Daily)** в **04:00 ч. сутринта** (или **Интервален тригер** на всеки **12 часа**).
   * **Защо:** Обновяването в ранните часове на нощта гарантира актуална програма за следващите дни, без да товари мрежата и базата данни, докато гледате телевизия.
4. **Атомарно и безопасно записване на файловете:**
   * Плъгинът записва `bulsat.xml` и `bulsat.m3u` чрез атомарна файлова операция (първо записва във временен `.tmp` файл и го преименува мигновено). По този начин Jellyfin и външните плейъри **никога** няма да прочетат наполовина записан, празен или заключен файл.
   * **Интелигентно откриване на промени:** Ако данните в EPG и каналите не са променени, плъгинът не презаписва файловете и спестява излишен рестарт на ТВ справочника на клиентите.
   * **Автоматично презареждане:** При налични нови данни, плъгинът автоматично изчиства кеша на Jellyfin (`xmltv`) и стартира основната задача **Обновяване на справочника (Refresh Guide)**.

#### Стъпка 6: Предотвратяване на препълване на диска (Изтриване на транскод сегменти)
При продължително гледане на телевизия, Jellyfin ремуксира входящия HLS поток във временни `.ts` сегменти.
1. Отидете в **Контролен панел → Възпроизвеждане (Playback)** (под категория **Сървър**).
2. Изберете раздел **Транскодиране (Transcoding)**.
3. Намерете опцията **„Разрешаване на изтриването на сегменти“ (`Enable segment deletion`)**:
   * ✅ **СЛОЖЕТЕ ОТМЕТКА / ВКЛЮЧЕТЕ** *(Критично важно за диска)*.
   * Задайте **„Време за пазене на сегментите в секунди“ (`Segment keep seconds`)** на `300` (5 минути).
   * **Защо:** Ако тази отметка е изключена, FFmpeg работи в режим `event` и пази **всеки 3-секунден видео сегмент на диска завинаги**. След само 2 часа непрекъснато гледане се натрупват **над 2 500 файла (~7.5 GB)**, което препълва системния дял на 100%, блокира базата данни (`SQLite Error 13: database or disk is full`) и води до аварийно прекъсване на картината. Включването на опцията ограничава дисковия буфер до ~50–80 MB, независимо колко денонощия работи телевизорът.
4. Превъртете до дъното и кликнете **Запази (Save)**.

#### Стъпка 7: Настройка на приложението за Android TV (ExoPlayer срещу LibVLC)
На устройства с **Jellyfin Android TV** (напр. телевизори и стикове с Google TV, Android TV, Fire TV):
1. Отворете приложението на телевизора и влезте в **Настройки (⚙️)**.
2. Изберете **Възпроизвеждане (Playback)** → **Тип видео плейър (Video player type)**:
   * Превключете от **ExoPlayer** (по подразбиране) на **LibVLC**.
   * **Защо:** ExoPlayer поддържа минимален авансов буфер (~2–3 секунди). При стрийминг на живо CDN сървърите на Булсатком понякога рестартират TCP сокета (`Error reading HTTP response: End of file`). Когато някое 4-секундно парче се забави със секунда, ExoPlayer изчерпва буфера си и картината замръзва/насича. **LibVLC** поддържа по-голям мрежов кеш, който безпроблемно поглъща тези микро-забавяния от CDN-а без никакво прекъсване на екрана.
3. Уверете се, че **Качество на поточно предаване на живо (Live TV Quality)** е зададено на **Максимум / Автоматично**, за да не се прекодира видеото излишно.

---

## Uninstalling / Disabling

### To Disable the Plugin:
1. Go to **Dashboard → Plugins**
2. Find "Bulsatcom File Generator"
3. Toggle the switch to **Disable**
4. Restart Jellyfin

### To Completely Remove:
1. Go to **Dashboard → Plugins**
2. Find "Bulsatcom File Generator"
3. Click the **Delete** button (trash icon)
4. Restart Jellyfin
5. **Important:** Manually delete the plugin data folder if needed:
   - Linux: `/var/lib/jellyfin/plugins/Jellyfin.Plugin.BulsatcomChannel/`
   - Windows: `%AppData%\Jellyfin\plugins\Jellyfin.Plugin.BulsatcomChannel\`
   - Docker: `/config/plugins/Jellyfin.Plugin.BulsatcomChannel/`

## Troubleshooting

### Plugin shows version 0.0.0.0
This was a bug in earlier versions. Update to **v1.1.2** or later. The version is now correctly embedded in the DLL.

### Thumbnail image not showing
The plugin thumbnail should display automatically in the catalog. If not:
1. Clear your browser cache
2. Check that the repository URL is correct
3. Wait a few minutes for GitHub CDN to update

### Playback Error after M3U refresh
**How it works:** Bulsatcom tokens/URLs expire after a period, and when the plugin generates new files, Jellyfin needs to reload them.

If you see errors like:
```
[ERR] Error processing request. URL "POST" "/Items/.../PlaybackInfo"
```

**Solutions:**
1. ✅ **Set automatic refresh interval** in Live TV settings (Dashboard → Live TV → Tuner Devices → M3U Tuner → Refresh Interval)
2. **Manual refresh:** Dashboard → Scheduled Tasks → Refresh Guide (Run Now)
3. Check plugin logs after scheduled task runs - you'll see a message reminding you to refresh

**Note:** Jellyfin automatically refreshes the guide based on your configured interval. The plugin logs will notify you when new files are generated.

### Files not generating
1. Check your Bulsatcom credentials in plugin settings
2. Run the scheduled task manually from **Dashboard → Scheduled Tasks**
3. Check Jellyfin logs for errors

### Stream terminates after 1–2 hours ("SQLite Error 13: database or disk is full")
* **Symptoms:** Live TV abruptly stops playing after extended continuous streaming (around 2 hours). Server log reports `SQLite Error 13: 'database or disk is full'` during `UPDATE "UserData"` and FFmpeg reports `failed to rename file ... .m3u8.tmp to ... No such file or directory`.
* **Root Cause:** In **Dashboard → Playback → Transcoding**, the **Enable segment deletion** option was unchecked (`false`). FFmpeg ran in `event` mode, keeping thousands of `.ts` segments on disk (>7.5 GB) until the server disk reached 100% full.
* **Solution:** Enable segment deletion under **Dashboard → Playback → Transcoding** (`EnableSegmentDeletion = true`) and set **Segment Keep Seconds** to `300` (5 minutes). See [Step 6](#step-6-prevent-transcode-cache-disk-bloat-automatic-segment-deletion) above for full instructions.

### Stream stutters or micro-freezes on Android TV / Fire TV ("Error reading HTTP response: End of file")
* **Symptoms:** Live TV playback stutters, pauses, or shows a buffering spinner every few minutes. Server FFmpeg log shows `Error reading HTTP response: End of file` and speed temporarily dropping below `1.0x` (e.g. `0.988x`).
* **Root Cause:** Bulsatcom's CDN edge servers (Nimble Streamer) periodically reset HTTP TCP sockets mid-segment. The default **ExoPlayer** engine in Jellyfin Android TV has a minimal live buffer (~2–3 seconds), which instantly starves during the 1-second CDN reconnect.
* **Solution:** In the **Jellyfin Android TV** app settings, change **Settings (⚙️) → Playback → Video player type** from **ExoPlayer** to **LibVLC**. LibVLC maintains a larger network cache that absorbs upstream CDN jitter seamlessly. See [Step 7](#step-7-android-tv-client-recommendation-exoplayer-vs-libvlc) above.

## Development

### MD5 Checksum Generation

The MD5 checksum in `manifest.json` is **automatically generated** by GitHub Actions:

- ✅ **Development builds:** Every push to `main` updates the manifest with new checksum
- ✅ **Release builds:** Creating a tag (v1.0.0) triggers full release with updated manifest
- ✅ **Manual builds:** Can be triggered via GitHub Actions interface

### Building Locally
 
```bash
# Restore dependencies
dotnet restore

# Build the plugin for both .NET 10 (Jellyfin 12) and .NET 9 (Jellyfin 10.11)
dotnet build --configuration Release

# The compiled DLLs will be located in:
# - Jellyfin 12: bin/Release/net10.0/Jellyfin.Plugin.BulsatcomChannel.dll
# - Jellyfin 10.11: bin/Release/net9.0/Jellyfin.Plugin.BulsatcomChannel.dll
```

## Contributing

Contributions are welcome! Please read our [Contributing Guidelines](CONTRIBUTING.md) before submitting pull requests, opening issues, or suggesting improvements.

## License

This project is open source and available under the [MIT License](LICENSE). See the [LICENSE](LICENSE) file for the full license text.
