# FolderAtlas 產品與架構方案（PLAN.md）

> 狀態：雙專案已拆庫（`folderatlas` 檔案備註軟體 ＋ `folderatlas-rules` 獨立資料夾知識庫），準備進入 **Stage 2：v0.1 Windows 桌面備註工具開發**。

---

## 1. 核心定位：主角是「檔案與資料夾備註工具」，不是系統清理軟體

FolderAtlas 要解決的痛點是：**面對電腦（未來延伸 Android）裡亂七八糟的資料夾與檔案，忘記裡面放什麼、也看不懂一堆英文資料夾是哪個軟體建的**。

### 四大產品支柱（依優先序）
1. **專屬資料夾集中備註（核心主角）**：
   - 所有個人備註、標籤、AI 解釋快取與操作紀錄，統一存放在本地專屬資料夾（`%LOCALAPPDATA%\FolderAtlas\` 的 SQLite），**絕不在目標資料夾內塞 `desktop.ini` 或隱藏備註檔**（不污染 Git 專案、系統目錄或雲端同步夾）。
   - 支援**資料夾與單一檔案**的個人備註、快捷膠囊標籤與**跨目錄全文搜尋備註／標籤**。
   - **「個人備註（使用者寫的）」與「用途說明（知識庫／AI 提供的）」永遠是兩個獨立欄位**，知識庫更新或 AI 覆核絕不覆寫個人備註。
   - **分區差異化減摩擦**：個人凌亂區（下載／桌面／文件）預設展開「用途＋備註」雙欄與快捷膠囊標籤；系統軟體區（如 `AppData`）備註收折成小鉛筆圖示，不干擾閱讀。
2. **載入獨立知識庫，免手寫秒懂常見資料夾（省力助手）**：
   - 讀取獨立專案 [folderatlas-rules](https://github.com/jason87216/folderatlas-rules) 編譯出的 `.json.gz` 規則包（介面契約見 [CONTRACT.md](https://github.com/jason87216/folderatlas-rules/blob/main/CONTRACT.md)），離線即時顯示一般人看得懂的白話說明（L1 摘要：誰的／幹嘛的／安全燈號；點開 L2 詳情；摺疊 L3 技術依據）。
   - 固定知識庫只標註到**資料夾層級**；規則庫沒收錄的軟體夾，先用輕量 `LocalProbe`（Windows Uninstall 登錄檔／簽章公司名）補上歸屬線索。
3. **未知資料夾與單一檔案按需問 AI（補全助手）**：
   - 規則庫不認識的怪資料夾，或使用者想搞懂的**單一檔案**，按需點擊「問 AI」。
   - 免金鑰雙軌：未設 API Key 者提供「先預覽編輯 → 一鍵複製去識別化 Prompt」貼給免費網頁 AI（貼回結果隔離存於 AI 紀錄表，不混入個人備註）；v0.2 再補 BYOK（存 Windows Credential Manager）與本機 Ollama 直連。
   - 預設僅傳去識別化結構，不讀檔案內容；細讀模式預設關閉、逐次授權。
4. **附帶安全整理與防誤刪底線（安全護欄）**：
   - 工具核心是看懂與備註，但允許使用者順手將確定不要的項目移至資源回收筒；**安全燈號由程式依規則庫 3 欄客觀事實推導，AI 永遠不能觸發／預選刪除，也不能調降風險或給綠燈**。
   - 有寫過「個人備註」的項目，在刪除確認框裡**置頂高亮顯示個人備註**，防忘記留存原因。

---

## 2. 不可退讓的安全紅線（瀏覽與刪除）

1. **輕量不卡頓**：首頁提供凌亂熱區捷徑（下載、桌面、文件、`AppData`、使用者目錄與自選目錄），點入只列第一層、不自動重型遞迴掃描；容量按需計算、切目錄即中止。
2. **不穿透連結、不喚醒雲端**：掃描一律跳過 `ReparsePoint`（Symlink／Junction）；遇 OneDrive 僅限線上屬性（`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`）絕不開檔觸發下載；偵測到雲端同步目錄於刪除框置頂警示會同步影響其他裝置。
3. **極短系統根硬封鎖**：磁碟根目錄、`Windows`、使用者設定檔根、`Program Files` 根等極短清單寫死在主程式，**硬性封鎖刪除鍵**（只給開啟位置）。
4. **其餘紅燈與程式本體警告放行**：不可批次刪除；程式本體預設按鈕改「開啟解除安裝」；確認框置頂個人備註、停用 Enter 預設觸發、不強制手打亂碼夾名。
5. **只進資源回收筒，禁靜默永久刪除**：採 Win32 `IFileOperation`（`FOFX_RECYCLEONDELETE | FOF_WANTNUKEWARNING`）；無法進回收筒（網路碟、隨身碟、停用回收筒、超容量上限）一律**直接中止**；不自動提權；刪除前後寫入本地操作日誌（先寫 `started` 提交交易再執行）。
6. **搬移功能延後**：延至 v0.3+，且未來僅開放個人資料區，禁止搬動 `AppData`。

---

## 3. 技術選型與雙專案分工

- **本專案（`folderatlas`，Windows 桌面備註軟體）**：`C# / .NET 8 (LTS) + WPF + SQLite`（MIT）
  - 選擇理由：單一語言、零 npm 依賴鏈與 WebView XSS 風險、原生 Win32／COM（Known Folders、`IFileOperation`、Credential Manager、登錄檔）最成熟、刪除保護邏輯易於人工審核。
  - 核心規則比對與備註資料邏輯放獨立純 `.NET` 類別庫（`FolderAtlas.Core`），必須通過 [windows-v1-cases.json](https://github.com/jason87216/folderatlas-rules/blob/main/tests/fixtures/windows-v1-cases.json) 全數跨語言契約測試；未來做 Android 時共用規則包與測試集。
- **獨立規則庫專案（`folderatlas-rules`）**：原創規則 **CC BY 4.0**、驗證／編譯工具 **MIT**，不匯入具授權爭議之外部庫（`Winapp2.ini` / `ludusavi-manifest` / `SD Maid SE`）。
- **規則庫 48 組事實推導真值表與 Fail-Closed 契約**：統一以 [CONTRACT.md](https://github.com/jason87216/folderatlas-rules/blob/main/CONTRACT.md) 為唯一正式規格（3 欄事實 `required_by`、`user_data`、`recovery` → 28 🔴、15 ⚪、4 🟡、1 🟢；同層裁決 `🔴＞⚪＞🟡＞🟢`；僅 🔴 規則可設 `applies_to: subtree`；`(none, false, impossible)` 定案為 🟡）。

---

## 4. 分階段開發節奏（以「備註工具可用性」為軸）

1. **Stage 1（已完成於 `folderatlas-rules`）**：85 條原創白話規則＋唯讀驗證腳本通過單機驗證（核心三區純規則 60.0%、加上 LocalProbe 67.5%、錯誤綠燈 = 0、個人區誤判 = 0），並已產出 `dist/rules.windows.zh-TW.v1.json.gz` 與跨語言測試集。
2. **Stage 2（v0.1 內部唯讀備註版 — 本專案首個目標）**：
   - `FolderAtlas.Core`：實作規則包載入器、48 組真值表、匹配器並通過 `windows-v1-cases.json` 全部 71 條測試；實作精簡 SQLite 備註層（`items` / `user_notes`）。
   - `FolderAtlas.App`（WPF）：首頁熱區捷徑、第一層瀏覽、**資料夾與單檔個人備註編輯、快捷膠囊標籤、全文搜尋備註**、L1–L3 白話翻譯卡片、LocalProbe 歸屬線索、一鍵於檔案總管開啟。
3. **Stage 3（首個公開版）**：
   - 一鍵複製去識別化 Prompt 問免費網頁 AI（與安全貼回至獨立 `ai_records`）
   - 單軌道 `v1` 規則包自動更新（GitHub Releases ＋ 單公鑰 Ed25519 `.sig` 驗簽）
   - 單筆移至資源回收筒（含完整紅線與 `operation_logs`）＋ 整合實測無法回收即中止情境
4. **Stage 4（v0.2）**：BYOK（Windows Credential Manager）與本機 Ollama 直連、AI 覆核既有規則說明、失聯備註進階重綁。
5. **Stage 5（v0.3+）**：個人資料區安全搬移、Windows 右鍵說明卡（v1.5）、延伸 Android 版。

---

## 5. 防膨脹與瘦身決議（刻意延後／砍除項目）

為避免個人開源專案在核心備註體驗打磨前陷入過度設計，以下項目**刻意延後，未經實測需求前不得提前實作**：

| 原討論項目 | 瘦身決議 | 理由 |
| :--- | :--- | :--- |
| 多軌道 `manifest`＋jsDelivr 多重備援＋雙公鑰輪換＋無鎖熱切換 | 首個公開版採**單軌道 `v1`＋GitHub Releases＋單公鑰 `.sig`＋下載後重載生效** | 單人維護初期零必要，過早引入只增維運成本 |
| `OpenFileById` 原子存檔分岔＋128-bit ID＋Layer 2 結構指紋＋`parent_file_id` | v0.1／首個公開版先採**路徑優先＋資料夾選配 NTFS FileId＋「失聯備註」清單手動重綁** | 跨軟體原子存檔行為複雜，待真有改名痛點再補 |
| 一次建 6 張 SQLite 表（含 `rule_drafts`、`ack_rule_hash`、AI 覆核狀態機） | v0.1 只建**備註核心表**（`items`、`user_notes`）；公開版加 `ai_records`、`operation_logs`；`rule_drafts` 與 AI 覆核延至 v0.2 | SQLite migration 成本極低，不為未實作功能提前建表 |
| `semantic_rev` 手動版號＋RFC 8785 專用函式庫 | 改用標準排序 JSON 雜湊（由 `folderatlas-rules` 編譯期提供 `content_hash`） | 零額外依賴，避免作者漏改版號 |
| 150 個零散 `i18n` 小檔 ＋ Folder Wiki | 規則庫維持按類別分檔 YAML；待公開收社群 PR 時再拆 `i18n/` 與產出 Folder Wiki | 降低早期規則維護摩擦 |
