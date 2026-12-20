# AlbumArtWidget — 工作列專輯封面小工具

在 Windows 工作列上顯示正在播放的音樂。平常只有一張專輯封面，換歌時才短暫展開歌名，不佔位置也不打擾。

> **English:** A tiny Windows taskbar widget that shows the album art of whatever is playing — Jellyfin, Finamp, Spotify, YouTube in a browser, anything that reports to Windows media controls. It briefly expands to show the title when a track starts or changes, and on hover. Progress is drawn as a ring around the cover. Windows 10 1809+ / Windows 11, .NET 10.

## 功能

- **平常只顯示專輯封面**，大小跟一個工作列圖示差不多
- 封面右下角：播放時是跳動的三條柱，暫停時是暫停符號
- 封面外圈：播放進度，從正上方順時針前進
- **第一次播放、換歌時**短暫展開，顯示歌名、歌手和上一首／播放／下一首；歌名短就展開得短，太長的會捲動
- **滑鼠移上去**也會展開；點封面播放／暫停；點進度條跳轉
- **嵌在工作列裡**：按 Windows 鍵、開搜尋時照常顯示
- 暫停一段時間後自動隱藏；全螢幕遊戲、影片時自動隱藏
- 跟著 Windows 深色／淺色主題，支援高 DPI
- 支援所有會回報給 Windows 媒體控制（SMTC）的播放器

## 系統需求

- Windows 10 1809 以上，或 Windows 11（x64 或 ARM64）
- .NET 10 Desktop Runtime：

  ```
  winget install Microsoft.DotNet.DesktopRuntime.10
  ```

## 下載與安裝

1. 到 [Releases](../../releases) 下載 `AlbumArtWidget-win-x64.exe`（ARM 電腦請下載 `win-arm64`）。
2. 放到任何資料夾，直接執行。
3. 想要開機自動啟動：在封面上按右鍵 →「開機時自動啟動」。

第一次執行時 Windows 可能跳出 SmartScreen 警告（因為程式沒有數位簽章），按「其他資訊」→「仍要執行」即可。

## 使用方式

| 動作 | 結果 |
|---|---|
| 播放中 | 只顯示專輯封面，右下角有跳動的三條柱，外圈是播放進度 |
| 暫停 | 右下角改成暫停符號；暫停超過設定時間（預設 3 分鐘）就隱藏 |
| 暫停後隱藏、再按播放 | 重新出現，並短暫展開 |
| 第一次播放、換歌 | 展開幾秒（預設 4 秒）顯示歌名、歌手 |
| 滑鼠移到封面上 | 展開；移開後收回 |
| 點封面 | 播放／暫停 |
| 展開後的按鈕 | 上一首、播放／暫停、下一首 |
| 點展開後底部的進度條 | 跳到該位置（播放器有支援才有效） |
| 按住 Ctrl 拖曳 | 沿著工作列移動位置，會自動記住 |
| 右鍵 | 設定選單 |
| 全螢幕遊戲或影片 | 自動隱藏 |
| 音樂停止 | 幾秒後自動隱藏 |

### 右鍵選單

- **顯示哪個播放器**：預設「自動」會優先顯示正在播放的那個，也可以固定只顯示某個播放器
- **換歌時展開幾秒**：2 到 10 秒
- **暫停多久後隱藏**：立即、30 秒、1／3／5／10 分鐘，或不隱藏
- **封面外圈顯示播放進度**
- **自動定位（系統匣左側）**：拖曳過位置後，用這個恢復自動定位
- **嵌入工作列**（預設開啟）：關掉的話改成浮在工作列上方，開始功能表打開時會被蓋住
- **開機時自動啟動**
- **結束**

## 設定與紀錄

| 檔案 | 位置 |
|---|---|
| 設定 | `%APPDATA%\AlbumArtWidget\settings.json`（刪掉就回到預設值） |
| 紀錄 | `%APPDATA%\AlbumArtWidget\widget.log` |

打開方式：按 Win + R，貼上 `%APPDATA%\AlbumArtWidget`，按 Enter。

## 疑難排解

- **完全沒出現**：先播放音樂，再按 Win + A，看快速設定裡有沒有媒體卡片。沒有的話，代表播放器沒有把播放資訊交給 Windows，這個小工具也讀不到。
- **顯示成別的播放器**（例如瀏覽器）：右鍵 →「顯示哪個播放器」選你要的。
- **位置不對、蓋到圖示**：按住 Ctrl 拖曳到想要的位置。Windows 11 的系統匣位置不一定抓得準，手動拖一次就好。
- **嵌入後看不到、位置怪怪的**：右鍵把「嵌入工作列」關掉，改用浮動模式。
- **在某個畫面突然消失**：`widget.log` 最後幾行會寫是哪個視窗造成的，開 issue 時請附上。
- **沒有封面**：有些播放器不提供封面，或晚一點才送出，這時會顯示音符圖示。
- 目前只支援**主螢幕**的工作列。

## 自行建置

1. 安裝 .NET 10 SDK：

   ```
   winget install Microsoft.DotNet.SDK.10
   ```

2. 按兩下 `build.bat`，或執行：

   ```
   dotnet publish src/AlbumArtWidget.csproj -c Release -o publish
   ```

   ARM64：加上 `-r win-arm64`。

3. 產出的程式在 `publish\AlbumArtWidget.exe`。

也可以用支援 .NET 10 的 Visual Studio（例如 Visual Studio 2026）開啟 `AlbumArtWidget.sln`。

### 自動建置與發布

`.github/workflows/build.yml` 會在每次推送時於 Windows 上建置 x64 和 ARM64 版本，結果放在該次執行的 Artifacts。推送版本標籤時會自動建立 Release 並附上 exe：

```
git tag v1.3.1
git push origin v1.3.1
```

## 運作方式

給想改程式的人：

- **播放資訊**：讀取 Windows 的 `GlobalSystemMediaTransportControlsSessionManager`（SMTC），跟音量鍵浮窗、快速設定的媒體卡片是同一份資料。
- **嵌入工作列**：Windows 11 打開開始功能表或搜尋時，會把工作列提升到比一般「最上層」視窗更高的層級。所以小工具是一個建立在工作列（`Shell_TrayWnd`）底下的透明 WPF 子視窗（`HwndSource` + `UsesPerPixelTransparency`），跟著工作列一起顯示。直立工作列或建立失敗時，改用浮動的最上層視窗。
- **展開不閃爍**：透明視窗往左變大時會先閃一格舊畫面，所以視窗大小固定在展開需要的寬度，用視窗區域（`SetWindowRgn`）限定收合時只有封面能點。程式會用 `WindowFromPoint` 驗證空白處的點擊真的傳到工作列，不行就改回跟著面板調整視窗大小。
- **不拖累工作列**：子視窗跟工作列共用輸入佇列，所以跟播放器溝通都在背景執行緒進行，播放器卡住也不會讓工作列卡住。
- **全螢幕偵測**：前景視窗蓋滿工作列所在的螢幕時隱藏，但會排除開始功能表、搜尋這類系統畫面。

### 專案結構

| 檔案 | 內容 |
|---|---|
| `src/WidgetWindow.cs` | 小工具本體：視窗（嵌入／浮動）、版面、展開與收合、定位、右鍵選單 |
| `src/MediaWatcher.cs` | 讀取 Windows 媒體工作階段：歌名、封面、播放狀態、進度 |
| `src/TaskbarInfo.cs` | 工作列與系統匣的位置、DPI、自動隱藏狀態 |
| `src/NativeMethods.cs` | Win32 API 宣告 |
| `src/WidgetSettings.cs` | 設定檔、開機自動啟動 |
| `src/Program.cs` | 程式進入點（只允許同時執行一個）、紀錄檔 |

## 致謝

靈感來自 [now-playing-taskbar-widget](https://github.com/mechanicwb2-hub/now-playing-taskbar-widget)。

## 授權

[GNU v3](LICENSE)
