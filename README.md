# FolderAtlas（檔案與資料夾備註工具）

> **專屬資料夾集中管理的檔案與資料夾備註軟體**：幫你在 Windows（未來延伸 Android）上整理亂七八糟的資料夾與檔案——寫下完全獨立的個人備註、下標籤、快速搜尋；同時載入獨立知識庫自動翻譯常見軟體資料夾，看不懂的按需交給 AI 補全，並附帶安全回收筒整理。

## 雙專案分工（各自獨立 Git 版本庫）

- **檔案備註軟體（本專案，`folderatlas`）**：主角是**檔案與資料夾備註、標籤、搜尋與瀏覽體驗**，規劃 **C# / .NET 8 (LTS) + WPF + SQLite**，授權 **MIT**。
- **獨立資料夾知識庫（[folderatlas-rules](../folderatlas-rules/)）**：獨立開放的常見資料夾百科資料庫（**CC BY 4.0**）＋ 驗證／打包工具（**MIT**），編譯成 `.json.gz` 供本軟體或其他相容工具讀取。
  - 唯一跨專案介面契約：[CONTRACT.md](../folderatlas-rules/CONTRACT.md)
  - 跨語言共用測試案例集：[windows-v1-cases.json](../folderatlas-rules/tests/fixtures/windows-v1-cases.json)

## 目前階段

- **Stage 0（已完成）**：產品定位、架構與防過度設計邊界定案（詳見 [PLAN.md](PLAN.md)）。
- **Stage 1（已於 `folderatlas-rules` 完成單機驗證）**：85 條原創 Windows 資料夾規則＋唯讀驗證腳本通過全部單元測試與本機實測，並已產出跨語言 `.json.gz` 規則包與測試契約。
- **Stage 2（待啟動）**：安裝 `.NET 8 SDK`，於本專案建立 C# / WPF **v0.1 唯讀備註工具**（熱區瀏覽＋資料夾／單檔個人備註、標籤與搜尋＋載入規則包自動翻譯已知目錄）。

## 規劃目錄結構（Stage 2 啟動時建立）

```text
folderatlas/
├── PLAN.md          # 完整產品定位、備註核心規格、安全紅線與防膨脹邊界
├── AGENTS.md        # 本專案開發與安全規則
├── CLAUDE.md        # 引用 AGENTS.md
└── src/             # （Stage 2）FolderAtlas.Core（備註模型＋規則載入）與 FolderAtlas.App（WPF）
```
