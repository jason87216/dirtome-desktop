# FolderAtlas（檔案與資料夾備註工具）

[![CI](https://github.com/jason87216/folderatlas/actions/workflows/ci.yml/badge.svg)](https://github.com/jason87216/folderatlas/actions/workflows/ci.yml)

> **專屬資料夾集中管理的檔案與資料夾備註軟體**：幫你在 Windows（未來延伸 Android）上整理亂七八糟的資料夾與檔案——寫下完全獨立的個人備註、下標籤、快速搜尋；同時載入獨立知識庫自動翻譯常見軟體資料夾，看不懂的檔案或資料夾按需交給 AI 補全，並附帶安全回收筒整理。

## 雙專案分工與聯動（各自獨立 Git 版本庫）

- **檔案備註軟體（本專案，`folderatlas`）**：主角是**檔案與資料夾備註、標籤、搜尋與瀏覽體驗**，採 **C# / .NET 8 (LTS) + WPF + SQLite**，授權 **MIT**。
- **獨立資料夾知識庫（[folderatlas-rules](https://github.com/jason87216/folderatlas-rules)）**：獨立開放的常見資料夾百科資料庫（**CC BY 4.0**）＋ 驗證／打包工具（**MIT**），編譯成 `.json.gz` 供本軟體或其他相容工具讀取。
  - 唯一跨專案介面契約：[CONTRACT.md](https://github.com/jason87216/folderatlas-rules/blob/main/CONTRACT.md)
  - 跨語言共用測試案例集：[windows-v1-cases.json](https://github.com/jason87216/folderatlas-rules/blob/main/tests/fixtures/windows-v1-cases.json)
  - **跨倉 CI 聯動**：每次 push／PR 會自動同步檢出 `folderatlas-rules` 編譯最新規則包，並在 Windows 上執行全部跨語言契約測試；發佈 Release 時自動將最新規則包打包至輸出目錄 `rules/`。

## 目前階段

- **Stage 0（已完成）**：產品定位、架構與防過度設計邊界定案（詳見 [PLAN.md](PLAN.md)）。
- **Stage 1（已於 [folderatlas-rules](https://github.com/jason87216/folderatlas-rules) 完成）**：113 條原創 Windows 資料夾規則＋唯讀驗證工具與跨語言契約測試集。
- **Stage 2（已完成 v0.1 唯讀備註＋程式設定＋雙軌 AI 說明）**：
  - `FolderAtlas.Core`：完整 C# 規則引擎（通過全部跨語言契約測試）、SQLite `user.db`（`items`、`user_notes` 與物理隔離之 `ai_records`）、Windows Credential Manager 金鑰保存、去識別化雙軌 AI（免金鑰複製貼回＋OpenAI 相容 BYOK＋本機 Ollama）。
  - `FolderAtlas.App`：WPF 淺色 Fluent 介面、個人區／軟體區分區瀏覽、右側說明優先面板（L1–L3 白話說明＋AI 說明＋個人備註／標籤）、跨目錄全文搜尋、失聯備註重綁與程式設定視窗。

## 本機開發與測試

將 [folderatlas-rules](https://github.com/jason87216/folderatlas-rules) 置於相鄰目錄（`../folderatlas-rules`）並先編譯規則包，即可執行完整建置、測試與啟動：

```powershell
dotnet build FolderAtlas.sln -c Release
dotnet test FolderAtlas.sln -c Release --no-build
dotnet run --project src/FolderAtlas.App/FolderAtlas.App.csproj
```

## 命令列工具與 AI Agent 整合（`FolderAtlas.Cli`）

`folderatlas` 讓腳本與 AI Agent 查詢資料夾用途、個人備註與標籤，並存回 AI 說明。它與桌面版共用同一份資料庫與安全機制，沒有刪除或搬移檔案的指令。

```powershell
dotnet build src/FolderAtlas.Cli -c Release
Set-Alias folderatlas "$PWD\src\FolderAtlas.Cli\bin\Release\net8.0\folderatlas.exe"

folderatlas hotspots --pretty                       # 常用資料夾、規則包狀態、標籤統計
folderatlas inspect "$HOME\Downloads" --limit 20    # 資料夾本身與第一層；--self 只看本身
folderatlas search "報價" --tag 工作                # 搜尋備註與標籤；--missing 列出失聯備註
folderatlas note set "D:\demo" --text "測試專案" --tags "工作,暫存"
folderatlas ai-record save "D:\demo" --text "這是……" --provider "Codex"
folderatlas prompt "D:\demo" | ollama run qwen2.5:7b   # 去識別化提問
```

- 預設輸出單行 UTF-8 JSON，沒有值的欄位會省略；加 `--pretty` 可縮排。完整說明見 `folderatlas --help`。
- 個人備註（`note`）與 AI 說明（`ai-record`）分開存放，互不覆蓋。
- `--db`、`--rules` 可指定其他資料庫與規則包。Release 版不會自動尋找相鄰的 `folderatlas-rules`，請用 `--rules`，或把規則包放到 `%LOCALAPPDATA%\FolderAtlas\rules\`。
- .NET 若裝在使用者目錄，請先設定 `DOTNET_ROOT`，或改用 `dotnet <路徑>\folderatlas.dll`。
- PowerShell 5.1 用管線傳中文前，先執行 `$OutputEncoding = [Text.UTF8Encoding]::new($false)`。

AI Agent 可直接載入 [skills/folderatlas/SKILL.md](skills/folderatlas/SKILL.md)，例如把整個資料夾複製到 Claude Code 的 `~/.claude/skills/`。

## 目錄結構

```text
folderatlas/
├── PLAN.md                      # 完整產品定位、備註核心規格、安全紅線與防膨脹邊界
├── AGENTS.md                    # 本專案開發與安全規則
├── CLAUDE.md                    # 引用 AGENTS.md
├── FolderAtlas.sln              # .NET 8 解決方案
├── .github/workflows/           # 跨倉契約 CI 與 Windows 打包發佈工作流程
├── skills/folderatlas/SKILL.md  # 給 AI Agent 載入的 CLI 使用技能
├── src/
│   ├── FolderAtlas.Core/        # 規則引擎、SQLite 備註與 AI 紀錄、設定與憑證管理
│   ├── FolderAtlas.Cli/         # 命令列工具（folderatlas），供腳本與 AI Agent 使用
│   └── FolderAtlas.App/         # WPF 桌面介面、ViewModels 與白話繁中文案資源
└── tests/
    └── FolderAtlas.Core.Tests/  # 跨語言契約測試、SQLite 隔離、AI 隱私與 CLI 測試
```
