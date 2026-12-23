# FolderAtlas WPF 綁定

`MainWindow` 在 Loaded 時載入本機服務，指定 `DataContext = MainViewModel` 並呼叫 `InitializeAsync()`。修改外觀時保留關閉前的 `OnClosing` 儲存處理、Ctrl+S、清單 Enter 和雙擊事件。編輯區及搜尋欄需要 `UpdateSourceTrigger=PropertyChanged`，避免切換時遺漏最後一次輸入。

## 主視窗

| 綁定 | 用法 |
| --- | --- |
| `Hotspots`、`Breadcrumbs` | 每項有 `Title`、`Path` 和無參數的 `Command`。自選資料夾捷徑的路徑為空。 |
| `CurrentView`、`CurrentPath`、`Zone` | 視圖為 `Folder`、`AllNotes`、`MissingNotes`、`Search`。搜尋時保留原目錄，清除篩選可回去。只在 Folder 顯示路徑列。個人區為 `PersonalClutter`，系統區為 `SystemSoftware`。 |
| `Entries`、`SelectedEntry` | 清單的 ItemsSource 和雙向 SelectedItem。單選。 |
| `SearchText`、`SelectedTag`、`HasFilters` | 搜尋欄雙向，其餘唯讀。輸入後等候 180 毫秒再搜尋各目錄的備註，失聯視圖只搜尋失聯項目。 |
| `TagFilters` | 每項有 `Tag`、`Count`、`IsSelected`、`Command`，再按同一標籤會取消。 |
| `IsBusy`、`ErrorMessage` | 載入進度與錯誤提示。 |
| `PickFolderCommand`、`ShowAllNotesCommand`、`ShowMissingNotesCommand` | 選資料夾、全部備註、失聯備註。 |
| `EnterCommand`、`UpCommand`、`RefreshCommand`、`ClearFiltersCommand` | 進入選取資料夾、上一層、重整、重設篩選。Enter 只綁清單，保留編輯區換行。 |
| `OpenInExplorerCommand`、`RebindCommand`、`SaveCommand` | 開啟位置或選取檔案、重綁失聯項目、立即儲存。衝突時保留雙方資料。 |

## 清單列 AtlasEntryViewModel

- `DisplayName`、`Path`、`ItemId`、`ItemType`、`Zone`、`IsFolder`、`CanEnter`、`IsMissing`、`IsReparsePoint`、`IsCloudPlaceholder`。尚無備註時 ItemId 為空。
- `NoteText`、`Tags`、`HasNote` 反映目前草稿。`Snapshot.Note` 保留最近儲存結果。
- `RuleName`、`Purpose`、`SafetyLight`、`ReasonCode`、`ParentHint`、`ProbeHit` 為唯讀。檔案固定為 White 與 FILE_NO_RULE。顏色名稱為 Red、White、Yellow、Green。
- 清單列可依 Zone 調整備註可見性。系統區可收折編輯區，仍可手動展開。

## 右側 InspectorViewModel

將面板的 DataContext 綁至 `Inspector`。在標籤或來源的 DataTemplate 內，以 RelativeSource 從面板取得命令，CommandParameter 傳目前的字串。

| 綁定 | 用法 |
| --- | --- |
| `Entry`、`HasSelection`、`CanEdit` | Entry 為選取列。編輯區 IsEnabled 綁 CanEdit。 |
| `NoteText`、`NewTag` | 雙向編輯。備註與標籤變更會在 600 毫秒後自動儲存。 |
| `Tags`、`CommonTags` | 目前標籤、常用標籤，都是字串清單。 |
| `AddTagCommand`、`RemoveTagCommand`、`ToggleTagCommand` | 新增可省略參數以使用 NewTag，移除及切換需傳入標籤。 |
| `SaveCommand`、`HasPendingChanges`、`SaveStatus` | 立即存檔、未寫入狀態與儲存提示。失敗時草稿仍在，可重試。 |
| L1 摘要 | `RuleName`、`Purpose`、`SafetyLight`。無規則時可顯示 `ProbeHit.DisplayName`、`ProbeHit.Publisher`、`ParentHint`。 |
| L2 詳情 | `IfDeleted`、`Advice`、`Sources`。將網址字串傳給 `OpenSourceCommand`，只開啟目前規則中的 HTTPS 來源。 |
| L3 技術依據 | 預設收折。`RuleId`、`ReasonCode`、`RequiredBy`、`UserData`、`Recovery`、`InheritedFrom`、`Conflicts`、`ProbeHit.Kind`。完整判定見 `Entry.Snapshot.Evaluation`。 |

用途、事實、登錄檔線索均可能為空。個人備註編輯框只綁定 `Inspector.NoteText`，不將用途或建議作為預填值。

## 呈現用輔助屬性

- `MainViewModel`：`PersonalHotspots`、`SoftwareHotspots` 是 `Hotspots` 的分組（不含選擇資料夾）；`ClearTagCommand` 只取消標籤篩選。`HotspotItemViewModel.Key` 用來挑圖示。
- `AtlasEntryViewModel`：`NotePreview` 為備註第一個非空白行；`HasLight` 表示資料夾有紅黃綠燈。
- `InspectorViewModel`：`IsNoteExpanded`、`IsDetailExpanded` 在切換項目時依分區重設，可由畫面改變；`HasSaveError` 控制錯誤提示與重試；`HasDetails` 表示有 L2 內容。

## 畫面結構

- 文案在 `Resources/Strings.zh-TW.xaml`，色彩與控制項樣式在 `Themes/Theme.xaml`。兩者合併成同一個資源字典，鍵不可重名：建置不會報錯，執行時才會出錯。
- 新增 ReasonCode 時，在文案檔補上 `Reason.<代碼>`；找不到時顯示 `Reason.Unknown`。
- 快捷鍵集中在 `MainWindow.xaml.cs` 的 `HandleShortcut`（Ctrl+S 仍在 XAML）。右側面板在 `Views/InspectorPanel.xaml`，由上到下是標題、失聯提醒、用途說明（含 AI 說明與提問面板）、我的備註。設定視窗在 `Views/SettingsWindow.xaml`。
- 中間欄由上到下是搜尋、路徑列（含釘選按鈕）、排序與隱藏項目（`DisplayBar`，只在 Folder 顯示）、清單。中間欄不到 600 寬時，釘選按鈕只留圖釘；隱藏筆數提示放不下時會省略後半段。
- 清單列的時間與大小共用 `Theme.xaml` 的 `EntryFacts`，隱藏標記共用 `HiddenMark`。

## 主視窗與設定視窗接線

- 主畫面設定按鈕綁定 `MainViewModel.OpenSettingsCommand`。它會觸發 `event EventHandler? SettingsRequested`，不會自行建立視窗。
- 在 `MainWindow.xaml.cs` 建好 model 後訂閱事件。每次開啟時呼叫 `model.CreateSettingsViewModel()` 取得新的 DataContext。`MainWindow.xaml.cs` 的 `ModelChanged` 已接好，快捷鍵為 Ctrl+,。

```csharp
model.SettingsRequested += (_, _) =>
{
    var dialog = new SettingsWindow { Owner = this, DataContext = model.CreateSettingsViewModel() };
    dialog.ShowDialog();
};
```

- 設定頁已接好 `ApplyUpdatedSettings(AppSettings settings, RuleBundleLoadResult? reloadedRules)`。儲存會更新 AI 模式，傳入規則包也會刷新目前清單，保留搜尋條件和可用的選取項目。視窗不需要再次觸發重載。
- 以下命令都不需要 CommandParameter。非同步命令實作 ICommand，也可在程式碼中等候 `ExecuteAsync()`。若要儲存後關窗，請等候完成並確認 `HasUnsavedChanges` 已清除。

## 清單與右側的 AI 說明

`AtlasEntryViewModel` 新增唯讀的 `AiRecord`（可空）、`HasAiRecord` 及 `AiSummaryLine`（第一個非空白行，無紀錄為 null）。清單和右側共用同一份紀錄。AI 說明不參與備註搜尋、標籤計數或燈號判定。

右側沿用 `Inspector` 作為 DataContext。將模型回覆以純文字呈現，避免解析可執行的連結或命令。每個項目只保存最新一份 AI 說明。儲存新答案會取代舊答案。

| InspectorViewModel 綁定 | 用法 |
| --- | --- |
| `AiRecord`、`HasAiRecord`、`AiResponseText` | 可空紀錄、是否顯示說明、全文。與 NoteText 完全分開。 |
| `AiSourceMode`、`AiProviderLabel`、`AiModelName`、`AiUpdatedAt` | 紀錄來源字串為 ManualPaste、OpenAiCompatible 或 Ollama。另有服務名稱、模型、可空 DateTimeOffset（UTC）。手動貼回時模型為空。 |
| `CanAskAi`、`CurrentAiMode`、`IsDirectAiMode`、`CanAskAiDirect` | 有選取且未鎖定即可提問。當前模式為 AiConnectionMode，兩種直連模式顯示送出按鈕，有非空提問且閒置才能送出。 |
| `IsAiPanelOpen`、`IsAiBusy` | 唯讀，控制預覽面板與進度。忙碌時停用兩個草稿輸入框，仍可關閉。 |
| `AiPromptDraft`、`AiPasteDraft` | 雙向多行文字，UpdateSourceTrigger=PropertyChanged。分別是可編輯提問與手動貼回的答案。 |
| `AiErrorMessage`、`AiStatusMessage` | 可空字串。錯誤和成功提示也要能在面板收起時顯示。 |
| `PrepareAiPromptCommand`、`CloseAiPanelCommand` | 產生預覽並展開面板。關閉或換項目會取消等待中的請求並清空草稿。 |
| `CopyAiPromptCommand`、`SaveManualAiResponseCommand` | 複製目前提問、儲存手動答案並清空貼回欄。 |
| `AskAiDirectCommand`、`DeleteAiRecordCommand` | 明確按下才會送出目前提問並保存回覆。移除命令只清除本機 AI 紀錄。 |

預覽時請提醒使用者檢查檔名、路徑與最多 15 筆第一層名稱是否含私人資訊。預設不讀檔案內容，也不加入個人備註或標籤。直連會把編輯後的提問交給設定的服務。

## SettingsViewModel

| 綁定 | 用法 |
| --- | --- |
| `AiMode` | 雙向列舉 FolderAtlas.Core.Settings.AiConnectionMode，值為 ManualPrompt（預設）、OpenAiCompatible、Ollama。XAML 命名空間使用 clr-namespace:FolderAtlas.Core.Settings;assembly=FolderAtlas.Core。 |
| `OpenAiBaseUrl`、`OpenAiModel`、`OllamaBaseUrl`、`OllamaModel` | 雙向字串。服務網址填到基底路徑即可。Ollama 模型可用可編輯的 ComboBox，Text 雙向綁定。更換 `AvailableOllamaModels` 時 ComboBox 會清空文字，屬性內已負責還原模型名稱。 |
| `ApiKeyInput`、`HasSavedApiKey`、`ClearApiKeyCommand` | 使用 PasswordBox，在 PasswordChanged 將新輸入交給 ApiKeyInput。已保存的金鑰不回填。當屬性清空時也要清空 PasswordBox。HasSavedApiKey 為唯讀布林，清除命令立即刪除 Windows 認證。改用其他服務網址時須重新輸入或清除舊金鑰。 |
| `AvailableOllamaModels`、`TestConnectionCommand` | 唯讀字串清單供 ItemsSource。測試使用當前草稿，手動模式停用，不會儲存金鑰。 |
| `IsTestingConnection`、`ConnectionTestMessage`、`ConnectionTestSucceeded` | 進度、可空提示及成功布林。提示為空時隱藏結果。 |
| `RulesLoaded`、`RulesCount`、`RulesRevision`、`RulesSourcePath`、`RulesErrorMessage` | 唯讀載入狀態、筆數、可空整數版號、實際來源及警告或錯誤。即使載入成功也可能有備援提示。 |
| `CustomRulesFilePath`、`PickCustomRulesCommand`、`ResetCustomRulesCommand` | 雙向可空路徑、選擇 .json.gz、重設為預設來源。變更路徑後儲存會自動載入。 |
| `ReloadRulesCommand` | 立即讀取目前選擇的來源並刷新清單，設定檔仍由儲存命令寫入。 |
| `DataDirectoryPath`、`DatabasePath`、`OpenDataFolderCommand` | 唯讀資料夾和資料庫完整路徑，按鈕開啟資料夾。 |
| `ShowHiddenFiles`、`DefaultSortField`、`DefaultSortDescending`、`SortDownloadsByModifiedDesc` | 雙向瀏覽與顯示偏好。`DefaultSortField` 為列舉 `FolderAtlas.Core.Settings.EntrySortField`（`Name`、`Modified`、`Size`、`Type`）。 |
| `SaveCommand`、`StatusMessage`、`HasUnsavedChanges`、`CanEdit` | 儲存設定與新金鑰、可空操作提示、是否有變更及是否可編輯。輸入區 IsEnabled 綁 CanEdit，保存與測試期間停用。 |

## 瀏覽顯示調整與側邊欄釘選（MainViewModel / AtlasEntryViewModel）

- **排序（僅在 `CurrentView == Folder` 套用，資料夾永遠排在檔案前）**：
  - `SortField`（`EntrySortField` 雙向）、`SortDescending`（`bool` 雙向）。
  - `SetSortFieldCommand`：傳入 `EntrySortField` 或字串（`Name` / `Modified` / `Size` / `Type`）；點擊目前欄位切換升降冪，點擊新欄位切換欄位（`Modified`/`Size` 預設降冪、`Name`/`Type` 預設升冪）。
  - `ToggleSortDirectionCommand`：切換升冪／降冪。
  - 進入「下載」目錄且 `SortDownloadsByModifiedDesc` 為 true 時，自動預設依「修改時間（最新在上）」排序。
- **隱藏項目開關**：
  - `ShowHiddenFiles`（雙向，切換會立即寫入 `settings.json` 並即時更新清單）、`ToggleHiddenFilesCommand`。
  - `HiddenItemCount`（唯讀整數）：目前資料夾被隱藏的項目數（開啟顯示隱藏檔或非資料夾視圖時為 0）。
- **項目時間與大小（`AtlasEntryViewModel`）**：
  - `LastModifiedUtc`（`DateTimeOffset?`，轉本地時間顯示）、`FileSizeBytes`（`long?`，**僅單一檔案有值，資料夾恆為 null**，絕不自動遞迴計算資料夾大小）、`IsHidden`（`bool`）、`FileExtension`（`string`）。
- **常用資料夾釘選（存於 `settings.json`）**：
  - `PinnedHotspots`（`IReadOnlyList<HotspotItemViewModel>`）：每項提供 `Title`、`Path`、`Command`（導覽）與 `RemoveCommand`（從側邊欄移除，不動資料夾與備註）。
  - `CanPinCurrentFolder`（唯讀布林，內建熱區為 false）、`IsCurrentFolderPinned`（唯讀布林）、`TogglePinCurrentFolderCommand`（釘選／取消釘選目前資料夾）、`AddPinnedFolderCommand`（選擇資料夾並釘選＋進入）、`UnpinFolderCommand`（傳入路徑字串移除釘選）。
- **手動輸入／貼上路徑導覽**：
  - `NavigateInputCommand`（參數為字串）與 `Task<bool> NavigateInputAsync(string? rawInput)`：支援直接貼上資料夾路徑、檔案總管「複製為路徑」帶雙引號的路徑、`%LOCALAPPDATA%` 等環境變數，以及**貼上單一檔案路徑時自動開上層資料夾並選取該檔案**（若為隱藏檔會自動開啟顯示隱藏項目）。回傳 `true` 表示導覽成功，`false` 時已填入白話中文 `ErrorMessage`。
