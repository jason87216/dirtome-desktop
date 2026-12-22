# FolderAtlas 專案開發規則

本專案為個人公開開源的**檔案與資料夾備註工具**（獨立 Git 版本庫，不屬公司內部專案）。

## 產品定位紅線
- **主角是「檔案／資料夾備註、標籤與搜尋整理工具」，不是系統清理軟體。**
- 介面與開發優先序以「順手瀏覽、寫備註、下標籤、搜尋既有備註」為主；讀取獨立規則資料庫 [folderatlas-rules](../folderatlas-rules/)、AI 補全與安全移至回收筒是輔助體驗。
- 所有規則包解析與安全燈號推導，必須嚴格遵守 [CONTRACT.md](../folderatlas-rules/CONTRACT.md) 並通過 [windows-v1-cases.json](../folderatlas-rules/tests/fixtures/windows-v1-cases.json)。

## 基本原則
- 使用繁體中文回報，預設介面文案採用一般使用者一眼就懂的白話，技術細節預設收折。
- 優先使用簡單、可靠、容易維護的方案；嚴格遵守 [PLAN.md](PLAN.md) 第 5 節防膨脹邊界，不提前建立未驗證需求的框架。
- 修改前先檢查本專案內的 `git status`（確認在 `projects/folderatlas/` 內，不誤動相鄰 `folderatlas-rules` 或上層工作區版本庫）；僅在使用者要求時提交或推送。
- 所有測試與驗證結論必須附上實際執行指令與關鍵輸出，未測試的假設明確標示。

## 安全與隱私底線
- **零憑證與個資入庫**：禁止提交真實使用者本機路徑、API Key、或本機資料庫（`*.db`）。
- **個人備註與用途說明物理隔離**：規則更新與 AI 回答絕不得覆寫或混入 `user_notes`。
- **不污染目標目錄**：所有備註、快取與日誌一律集中存於專屬本地資料夾，不往使用者瀏覽的目錄寫入隱藏檔或 `desktop.ini`。
- **瀏覽與刪除安全底線**：
  - 不自動重型遞迴掃描、不穿透 Symlink／Junction、不開檔觸發 OneDrive 僅限線上檔下載（`FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS`）。
  - AI 永遠不得觸發或預選刪除，也不得調降風險或給綠燈；刪除僅限進資源回收筒（無法回收一律中止），極短系統根清單硬性封鎖。
