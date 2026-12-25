# Music Player Native（原生試用版）

WPF (.NET 8) 原生版 Music Player 試用版，與現有 Tauri 版分開安裝、互不覆蓋。

- 只讀現有音樂庫 `%APPDATA%\Music Player\library.db`，不用重新加歌，不寫入歌曲資料夾。
- 包含：歌曲清單（虛擬化）、搜尋、雙擊播放、播放/暫停/上一首/下一首、進度條、音量、CUE 分曲邊界。
- 未包含：歌詞、封面、播放清單、隨機/循環、EQ、Discord、設定、三個介面版本、自動更新。
- 播放經 NAudio + Media Foundation（FLAC/MP3/M4A/WAV 等）。

下載：GitHub Releases 的 prerelease「Music Player Native 原生試用版 beta1.0」內的 Setup.exe。
