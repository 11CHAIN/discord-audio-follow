# Discord Audio Follow

[English](README.md) · **繁體中文**

> 非官方工具，與 Discord Inc. 沒有任何關係。

![示意動畫：在 Windows 選擇喇叭後，Discord 通話也跟著改由喇叭播放](docs/images/demo.gif)

讓 Discord 的**聲音輸出**永遠跟隨 Windows 目前的預設播放裝置（例如「喇叭 (Realtek(R) Audio)」↔「耳機 (Realtek(R) Audio)」）。
這是常駐系統匣的小工具，執行時不需要系統管理員權限，也不需要安裝 .NET SDK（使用 Windows 內建的 .NET Framework 4.8）。

## 運作原理

1. 用 Windows Core Audio 的 `IMMNotificationClient` 監聽「預設播放裝置變更」與「裝置狀態變更」。切換靠事件觸發，不做高頻輪詢。
2. 收到事件後立即同步，0.4 秒後再做一次完整的收尾檢查。目標是 Windows 預設播放裝置。以 **Multimedia 角色**為準，也就是「設定 > 系統 > 音效 > 輸出」選的那個裝置；Console 角色通常會跟著一起變。
3. 對每個**有使用音訊**的 Discord 程序（Discord、PTB、Canary），把 Console／Multimedia／Communications 三種角色的「應用程式輸出裝置」設為該裝置。
   這和 Windows「音量混音程式 > 應用程式輸出裝置」是同一套機制（`IAudioPolicyConfigFactory`，EarTrumpet 也使用它）。
   程式**只寫播放（eRender）**，沒有任何程式路徑可以改到麥克風。
4. **實際驗證**：列舉每個播放裝置上的音訊工作階段，確認 Discord「播放中」的串流真的在目標裝置上，並讀取音量表 peak。
   - 綠色：已驗證，Discord 實際在目標裝置播放。
   - 藍色：已設定，但 Discord 目前沒有聲音可以驗證；一有聲音就會自動驗證。
   - 橘色：Discord 仍在其他裝置播放，重試 2 次後仍然失敗。此時**不會**宣稱成功。
5. 每 3 秒做一次低頻檢查，偵測 Discord 重新啟動或新增程序。Discord 一建立新的音訊工作階段也會立即觸發同步。

> 使用前提：Discord「使用者設定 > 語音與視訊 > 輸出裝置」需維持 **Default（預設）**。
> 如果在 Discord 裡指定了某個裝置，Discord 會固定使用那個裝置；本程式會偵測到並顯示橘色警告，但不會去改 Discord 的設定。

## 安裝

需要 Windows 11（或 build 21390 以上）。到 [Releases](../../releases) 下載 `DiscordAudioFollow-v1.1.zip`，解壓縮後在該資料夾執行下方的安裝指令。執行檔沒有數位簽章，Windows 可能會跳出警告。

想自己編譯的話，先執行：
```
powershell -ExecutionPolicy Bypass -File build.ps1
```
再安裝：

```
powershell -ExecutionPolicy Bypass -File install.ps1 -Start
```
這個指令會把程式複製到 `%LOCALAPPDATA%\Programs\DiscordAudioFollow`，並建立開始功能表捷徑。它不會修改開機啟動設定，也不需要系統管理員權限。
如果只想試用，也可以直接執行 `dist\DiscordAudioFollow.exe`。不過如果所在資料夾允許其他帳號寫入（例如直接建在 `C:\` 底下的資料夾），「開機時自動啟動」會被拒絕。
- 「開機時自動啟動」尚未經過實際重開機測試。如果沒有自動啟動，請從開始功能表手動開啟。

## 使用方式

1. 從開始功能表執行「Discord Audio Follow」，系統匣會出現一個喇叭圖示。
2. 對圖示按右鍵：
   - 第一到三行：Windows 預設裝置、Discord 目前狀態、細節（Discord 程序數／有音訊的程序數）
   - **立即重新同步**
   - **開啟記錄檔**（`%LOCALAPPDATA%\DiscordAudioFollow\DiscordAudioFollow.log`；主檔無法寫入時改用 `DiscordAudioFollow.alt.log`。每次切換都會記一行「切換計時」）
   - **開機時自動啟動**（預設不勾選；只有你點選才會寫入）
   - **結束**：結束時會把 Discord 的輸出設定還原成程式介入前的值，通常是「跟隨系統預設」
3. 左鍵點圖示可以顯示目前狀態。

## 開機自動啟動

- 開啟：右鍵選單勾選「開機時自動啟動」。會寫入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\DiscordAudioFollow`，只影響目前使用者。
  寫入前會先檢查執行檔所在資料夾。如果其他帳號也能寫入那個資料夾，就會拒絕開啟，避免別人替換執行檔後在你登入時被執行。
- 關閉：再點一次取消勾選。
- 第一次執行時程式**不會**自動修改開機啟動設定。

## 解除安裝

1. 建議先從系統匣選單按「結束」，程式會自動還原 Discord 的輸出設定。
2. 執行：
   ```
   powershell -ExecutionPolicy Bypass -File uninstall.ps1
   ```
   腳本會依序做這幾件事：
   - 結束程式
   - 清除 Discord 的輸出覆寫（需要 Discord 正在執行）
   - 移除開機啟動
   - 刪除安裝資料夾與開始功能表捷徑

   加上 `-DeleteLogs` 會一併刪除記錄檔與狀態檔。

如果 Discord 沒在執行而無法清除，到「設定 > 系統 > 音效 > 音量混音程式」按「重設」即可，所有應用程式的裝置都會恢復成預設。

### 手動清除指令

```
dist\DiscordAudioFollow.exe --reset
```
必須先結束常駐程式，而且 Discord 要正在執行。
注意：這會清除 Discord **所有**輸出覆寫，也包括你自己在音量混音程式為 Discord 手動指定的裝置。

## 建置

```
powershell -ExecutionPolicy Bypass -File build.ps1
```
會產生 `dist\DiscordAudioFollow.exe`，以及 `dist\dev\` 底下的開發用工具（Probe／Tests／TestTone）。

## 開發與診斷工具（不屬於交付物）

| 指令 | 用途 |
|---|---|
| `dist\dev\Probe.exe status` | 唯讀：裝置、預設裝置、Discord 程序與覆寫、Discord 工作階段 |
| `dist\dev\Probe.exe watch 10` | 唯讀：每秒列出 Discord 播放中的串流在哪個裝置 |
| `dist\dev\Probe.exe latency 120` | 唯讀：手動切換 Windows 輸出時，量測「通知 → 真實 Discord 串流移到新裝置」的毫秒數 |
| `dist\dev\Bench.exe tone 40` ／ `BenchBaseline.exe` | 切換延遲量測，`BenchBaseline.exe` 需要另外準備舊版原始碼（`tools\build-bench.ps1` 建置） |
| `dist\dev\Probe.exe selftest` | 只修改 Probe 自己的覆寫，驗證未公開 API 的 vtable |
| `dist\dev\Probe.exe route <裝置ID或default> --i-know` | 實驗用：直接設定 Discord 的輸出覆寫，不會還原。一般使用不需要 |
| `dist\dev\Tests.exe all` | 單元測試＋整合測試（用 -70 dBFS 測試音代替 Discord，不改 Windows 預設，也不動 Discord） |

## 限制

- `IAudioPolicyConfigFactory` 是 Windows 的**未公開介面**，Windows 更新後可能改變。程式啟動時會先做自我檢查，任一項不通過就停用所有寫入，系統匣顯示紅色錯誤：
  - Windows build 至少 21390
  - vtable 函式指標彼此不同
  - 只對本程式自己做「寫入→讀回→清除」往返測試
- 覆寫是由 Windows **依執行檔路徑保存**的。如果程式被強制終止，或結束時 Discord 沒在執行，Discord 會停在最後一次設定的裝置。原始值記在 `%LOCALAPPDATA%\DiscordAudioFollow\originals.tsv`，下次啟動、正常結束時會正確還原。也可以在音量混音程式按「重設」。
- 只會處理目前登入工作階段中的 Discord 程序，而且執行檔要位於 `%LOCALAPPDATA%` 或 Program Files 底下，避免誤改同名的其他程式。
- 程式以 **Multimedia 角色**（Windows 設定中的「輸出」）作為目標。如果只單獨變更「預設通訊裝置」，Discord 不會跟著改。
- Discord 更新後執行檔路徑會改變（`app-x.y.z`），覆寫會變成新的一筆；程式偵測到新程序時會自動重新套用。
- 只有在 Discord 收到通知後**自行重開串流**時，聲音才會實際移動。實測 Discord 1.0.9267 會這樣做，切換時間約 1 秒。如果未來版本不再這樣，程式會回報橘色「不符」，不會假裝成功。
