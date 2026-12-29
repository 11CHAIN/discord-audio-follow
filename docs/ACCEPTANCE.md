# 人工驗收步驟（需要戴耳機聽聲音）

這幾項需要真正切換 Windows 預設播放裝置，並由人耳確認，自動化測試無法取代：

- 切換時觸發的 `IMMNotificationClient` 事件
- Discord 在最小化或背景時的行為
- 真實 Discord 重新啟動後是否同步
- 實際拔除耳機時的處理

## 事前準備

1. Discord「使用者設定 > 語音與視訊 > 輸出裝置」設為 **Default**。
2. 執行 Discord Audio Follow，系統匣出現喇叭圖示。
3. （選用）另開一個 PowerShell 視窗，即時看 Discord 的聲音在哪個裝置：
   ```
   dist\dev\Probe.exe watch 300
   ```

## 驗收項目（每項打勾或記錄結果）

| # | 步驟 | 預期結果 |
|---|---|---|
| 1 | 進入有人說話的語音頻道（或播放 Discord 的聲音）。在 Windows「設定 > 系統 > 音效 > 輸出」改成「喇叭」 | 約 1～2 秒內，聲音從喇叭出來。系統匣圖示轉綠，右鍵顯示「已驗證輸出在 喇叭」 |
| 2 | 再改回「耳機」 | 約 1～2 秒內，聲音回到耳機 |
| 3 | 重複步驟 1～2 共 5 次 | 每次都跟上，沒有卡在某個裝置 |
| 4 | 把 Discord 最小化，或縮到系統匣，再切換 | 同上 |
| 5 | 用工作列音量圖示的快速切換來換裝置 | 同上 |
| 6 | 完全結束 Discord（在系統匣按「Quit Discord」），先把 Windows 輸出改到另一個裝置，再開啟 Discord 並進入語音 | Discord 的聲音在目前的預設裝置上 |
| 7 | 拔掉耳機（或在聲音設定中停用耳機） | 程式不當機，Discord 不會被靜音。Windows 自動換成喇叭後，Discord 也跟過去 |
| 8 | 插回耳機並設為預設 | Discord 回到耳機 |
| 9 | 檢查 Discord 設定：輸入裝置、輸入音量、輸出音量、靜音狀態 | 與測試前完全相同 |
| 10 | 從系統匣按「結束」 | 結束後 Discord 回到「跟隨系統預設」，`Probe.exe status` 的覆寫欄位顯示「跟隨系統預設」 |

## 切換速度實測（v1.1，選用，約 3 分鐘）

1. 確認系統匣中正在執行的是新版。在 `%LOCALAPPDATA%\DiscordAudioFollow\DiscordAudioFollow.log`（或 `DiscordAudioFollow.alt.log`）會看到「切換計時」記錄。
2. 讓 Discord 有持續的聲音，例如在語音頻道裡有人說話。
3. 開一個 PowerShell 視窗，執行唯讀量測工具（不會修改任何設定）：
   ```
   dist\dev\Probe.exe latency 120
   ```
4. 在 120 秒內，用工作列音量面板在耳機和喇叭之間來回切換約 20 次，每次間隔 3 秒以上。其中一半次數請把 Discord 最小化。
5. 工具結束時會印出「次數、未確認、中位數、P95、最大」。數字代表 **Windows 送出通知到真實 Discord 的串流移到新裝置的時間**。
6. 記錄檔裡的「切換計時」行可以看到程式內部的「通知→開始同步」和「開始→寫入完成」兩段耗時。

## 若出現橘色警告

橘色表示「Discord 仍在 X 播放」。可能的原因：

- Discord 的輸出裝置不是 Default。
- 這版 Discord 不會自行重新開啟串流。

請把 `%LOCALAPPDATA%\DiscordAudioFollow\DiscordAudioFollow.log` 最後 50 行，以及 `Probe.exe status` 的輸出提供給開發者。
