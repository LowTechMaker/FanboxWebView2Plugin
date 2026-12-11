# Fanbox 交接與驗證

先讀 [AGENTS](AGENTS.md) 與 [ARCHITECTURE](ARCHITECTURE.md)。

## 目前狀態：ADR-005 M2-4（SDK 2.0.0／Core 1.0.0）

本插件已從 SDK 1.x + source-only PluginCommon 遷到 SDK `2.0.0` + Core `1.0.0`。入口 `FanboxPlugin` 實作 `IPlugin`，註冊 `IArtworkSource` 與 `IAuthorSource`（provider ID 不變：`fanbox`）。WebView 生命週期、profile、設定儲存都改由主程式與 Core 負責；逐項對照見 [ARCHITECTURE 搬移對照表](ARCHITECTURE.md#1x--20-搬移對照)。

- 已刪除：`FanboxWebViewHost.cs`、`IFanboxWebViewHost.cs`、`FanboxWebViewShutdown.cs`、`FanboxPluginOperationDrain.cs`、`PluginSettings.cs`（只存在工作樹刪除，未 commit）。
- 新增：`FanboxSettings.cs`（`SettingDefinition` 與 legacy 匯入）、測試 `FakePluginContext.cs`、`FanboxPluginLifecycleTests.cs`、`FanboxSettingsImportTests.cs`。
- 仍需要的舊資料：`webview2-settings.json` 只讀取一次（`ImportLegacy` 只在主程式尚無 `host-settings.json` 時呼叫），`webview2-metadata-cache.json`、`fanbox-authors.txt` 格式不變，browser profile 由主程式自 `fanbox-webview2-profile` 搬入 `Profiles\pixiv-account`。

### 本次驗證（如實記錄）

- 首次遷移後 `dotnet test` 先失敗：`FanboxNavigatorTests`／`FanboxRequestPacingTests` 還引用已刪除的 `IFanboxWebViewHost` 與 `SceneGallery.PluginCommon`，`ArchitectureTests` 也還鎖 1.x 型別與 SDK 1.0.0.0；修正後測試數 118、0 failed、0 skipped。
- 架構測試 `BrowserRuntime_DoesNotKnowTheHostContextOrProviderServices` 一度失敗：`FanboxWebView2Client` 實作 `IFanboxMetadataClient`，被層規則誤判為 provider service 依賴；改以 `NamesExcept` 允許該介面，因為 client 本身就是 application 使用的實作。
- 完整 gate 與 PluginLoadProbe 的實際輸出見本節末（執行後補記）。離線 tests 不呼叫真實 Fanbox，也不讀寫 cookie。

### 主程式端需要確認

- Core `WebViewPage`／`WebViewShutdown` 在主程式 `PluginCore.Tests` 沒有測試；shutdown 順序目前由本 repo 的 [FanboxHostShutdownTests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxHostShutdownTests.cs) 以公開行為覆蓋。`WebViewPage` 的 internal shutdown-injection ctor 不對外，因此「dispatcher 拒絕清理」等 1.x 測試無法在插件 repo 重建。
- profile lease 由 plugin 取得後持有到 plugin 關閉（不是每個 fetch 取得／釋放）；主程式 `LeaseCount` 目前沒有 UI 使用，若未來要顯示「profile 使用中」需確認語意。
- `legacyStorageNames: ["Fanbox"]` 與 id `fanbox` 在 Windows 上不分大小寫相同，`PluginService.PrepareStorage` 因此不搬移（正確結果是不搬移、不刪除）；保留此 manifest 值是為了在大小寫敏感平台與文件上明確記錄舊名稱。
- 舊 profile 資料夾搬移到 `Profiles\pixiv-account` 發生在第一次 `AcquireAsync`；若使用者舊 WebView2 process 仍鎖住 `fanbox-webview2-profile`，主程式會 fallback 使用 legacy 資料夾，需要人工確認搬移失敗時的 log 與後續行為。

## 從哪裡改

| 需求 | 修改位置 | 必跑測試 |
| --- | --- | --- |
| 新檔名/URL/作者 ID 格式 | FilenameRules、PostKey、AuthorSettings | 原 filename/key/settings tests |
| 網頁或 API schema 變化 | PageParser、ApiModels | parser fixtures；不能把 schema error 加進不存在快取 |
| fetch、preview/save、同時請求 | ArtworkService | 服務 shared cancellation、promotion/reload、shutdown tests |
| 作者提示與清單 | CreatorResolution / CreatorCatalog | prompt 三次、cancel、成功追加與合併順序 tests |
| API 重試或候選順序 | ApiClient | API tests；需要改變既有 policy 時另列行為修正 |
| navigation/challenge/script | Navigator / ApiProbe（`IWebViewPage` port） | wiring tests、`FanboxHostShutdownTests` 及 Windows smoke |
| 設定宣告或 legacy 匯入 | FanboxSettings | `FanboxSettingsImportTests`、`FanboxPluginLifecycleTests` |
| 設定／action 註冊、capability 註冊 | FanboxPlugin（adapter） | `FanboxPluginLifecycleTests`、`ArchitectureTests` 公開契約 |
| browser lifecycle | Core `WebViewPage`（主程式 repo）＋ `FanboxWebView2Client` 的 lease 釋放 | `FanboxWebView2ClientLifecycleTests`、`FanboxHostShutdownTests`、`FanboxPluginOperationDrainTests` + smoke |
| common primitive | 主程式 repo 的 `SceneGallery.PluginCore` 套件 | 先驗證全部插件、exact version、fresh isolated restore，再更新插件版本 |

新類別先選責任群組，再更新 [ArchitectureTests](SceneGallery.Plugin.FanboxWebView2.Tests/ArchitectureTests.cs) inventory。規則檢查實際 IL 依賴，包含 static/async；有 selfcheck 證明檢查器會抓到違規，不能用放寬規則掩蓋不合理依賴。

## 可重跑閘門

Windows、.NET 10、PowerShell 7，GitHub package source 需帳號可讀套件的憑證（環境變數，禁止寫入 tracked config）。

```powershell
rtk pwsh -NoProfile -File ./eng/Verify-Plugin.ps1
```

此命令以 Release 執行所有 tests（包括 architecture），檢查 SDK 2.0.0／Core 1.0.0 為 compile-only、禁止其他 `SceneGallery.*` 套件、禁止 sibling ProjectReference/外部 linked source、禁止 shipping output 混入 SDK/Core/Common/WebView2/test DLL，並驗證 `plugin.json` 的 id、entryType、requires、`legacyStorageNames`、browser profile slot 與三份文件的本地連結。固定 `DeployPluginToApp=false`。Build 與 Release workflows 都呼叫同一閘門，Release 在通過之前不能打包。

套件尚未從遠端發佈時，使用主程式已打包的 `artifacts/local-feed` 和 explicit validation config；正式 NuGet.config 不增 fallback：

```powershell
rtk pwsh -NoProfile -File ./eng/Verify-Plugin.ps1 -NuGetConfig ../KoikatsuSceneGallery/eng/PackageValidation/NuGet.config -ArtifactsPath ../validation/plugin-platform-20261125/fanbox -PackagesPath ../validation/plugin-platform-20261125/fanbox/packages
```

首次驗證須使用空的 isolated package cache；後續相同目錄可作日常增量檢查。驗證 build 不部署到主程式（`DeployPluginToApp=false`）；載入驗證另用主程式 `eng/PluginLoadProbe` 對該輸出執行。

## 行為修正與證據（1.x 歷史，2026-09-22 ～ 2026-09-27）

- 基線 69 tests 通過；原始 dirty Navigator pacing、plugin shutdown cancellation、drain tests 都被保留為重構起點。
- 原 Release gate 通過 101 tests；2026-09-26 新增關閉回歸測試後，隔離 gate 通過 102 tests、0 failed、0 skipped；package metadata、shipping output 與文件連結檢查全部通過。驗證輸出位於 workspace `validation/plugin-refactor-20260922/fanbox-build`，不部署到主程式。
- 後續稽核發現缺少 Fanbox 公開契約基線，新增反射測試鎖定 assembly 名稱、SDK runtime identity、capabilities／方法、provider ID、三個設定鍵與 metadata。SDK 1.3.0、既有已驗證的隔離套件 cache 與全新 `validation/plugin-refactor-20260926/fanbox-audit` 輸出重跑，**103/103 通過**，含 package/shipping/document checks，TRX 位於該目錄 `test-results`。第一次空 cache 還原因 nuget.org TLS 錯誤失敗；重跑的 NU1900 表示遠端套件弱點資料未取得，不能當作線上安全稽核通過。
- 最終全工作區 gate 再以新隔離輸出通過 **103/103**，證據在主程式 `artifacts/plugin-workspace/d2ba7560c24246ecb11a173b2518d9f3/FanboxWebView2Plugin`；型別 inventory 也涵蓋根與子命名空間，避免新類別繞過分層檢查。
- Preview promotion regression 先失敗：`Missing persisted alias: requested:999`。修正為 pending raw PostEntry → counted producer 內 SetPost；同一測試驗證 actual post 123、三個 aliases、重載與只 fetch 一次。
- Host deadline regression 先失敗：零 remaining budget 仍卡在原固定 shutdown wait，測試拋 TimeoutException。新增 session cleanup seam 後，改為同一 DisposalDeadline，deadline 後保留真實 cleanup Task，persistence 等其 terminal。
- 2026-09-26 native smoke 暴露關閉仍各耗約 20 秒；新增 `Dispose_RepeatedCall_DoesNotWaitWithFreshBudget`，修正前先以 TimeoutException 失敗。現在僅首次 `Dispose` 執行同步等待，dispatcher 完成通知使用 `RunContinuationsAsynchronously`，不讓初始化的 caller continuation 在 dispatcher 內同步執行並等待自己的 teardown。
- 使用最終全工作區 gate 的正式 Fanbox Release DLL、最新宿主 x64 runtime 依賴與兩個獨立暫存 profile 跑真實 WebView2 初始化／關閉兩輪：兩次 cleanup 分別 0.046／0.023 秒，重複關閉不再重新等待，關閉後初始化被拒絕；無導覽或登入。前後 log 位於 workspace `validation/plugin-refactor-20260922/fanbox-native-smoke/runtime-artifacts-verified/native-smoke.log` 與 `runtime-artifacts-final-workspace/native-smoke.log`。
- 初始化 lifetime regression 先失敗：重複 Initialize 替換擁有的資源、Dispose 後 Initialize 仍先寫設定檔。現在以同一 owner lock 拒絕重複/關閉後初始化；需重試初始化時建立新 plugin instance。
- 執行中腳本區塊比較：原 `FanboxApiClient.cs:245–314` 搬到 [FanboxApiProbe](FanboxApiProbe.cs) 的 `FetchApiAsync/ObserveAbandonedScript`（13–82 行），以正規化換行後的字串相等比較確認逐句相同。核心 `AsTask/WaitAsync/OnlyOnFaulted` 未改寫。
- parser 模組未改演算法，原斷言保留。例外 retry policy 未改；caller 取消不影響其他 waiter。

## 必须明列的限制

離線 tests 覆蓋 service/API/navigation 接線、parser、cache、設定匯入與 teardown callback 順序；不呼叫真實 Fanbox、不建立 profile、不開 WebView。2.0 遷移後**尚未重做**真實 WebView2 初始化／關閉 smoke（Core `WebViewPage` 取代 1.x host），仍須人工跑：runtime 缺少、登入/profile 保留與 `fanbox-webview2-profile` 搬移、challenge 成功/取消/timeout、age gate、idle 一分鐘後重啟、匯入/提示中停用插件、晚到 script failure，以及真實 init-versus-dispose/dispatcher 拒絕清理。

停止同步等待不是銷毀完成。初始化/native close 若不返回，safe cleanup 與 persistence 可能繼續延後；不可為了「十秒內結束」跨執行緒 Close/DestroyWindow 或把未完成 Task 標成完成。需要絕對 process deadline 的需求應另提設計，不能在本插件內假裝完成。

2026-09-26 依使用者決定採用當時未提交的 SDK 套件 1.3.0 作為 1.x 驗證基線；該紀錄保留作歷史。2026-11-25 的 M2-4 遷移改用 SDK 2.0.0／Core 1.0.0，不含 commit、push 或 release，也沒有改使用者 browser profile。

## 發布準備（2026-09-27，1.x 歷史）

使用者已授權提交、推送與插件新版發布。遠端 `master` 與本地基線 `df99d7c` 一致，現有最新 Release 為 `0.0.4`；下一版採 `v0.0.5` tag。Release workflow 接受 `v*`，會將 tag 轉為 DLL 版本 `0.0.5` 與資產名稱 `SceneGallery.Plugin.Fanbox-0.0.5.dll`。以 `-Version 0.0.5`、明確 local-feed config、隔離輸出重跑 [驗證入口](eng/Verify-Plugin.ps1)：103/103 通過，package/正式輸出/文件檢查通過；結果保存在 workspace `validation/release-20260927/fanbox-build-serial`。此輪沙箱需將 process APPDATA 指向隔離目錄並停用 Roslyn shared compilation，避免使用者 NuGet.Config 權限及並行編譯檔案存取錯誤。

遠端已先發佈 SDK 1.3.0、Common/Secrets 0.2.0，再推送本插件提交 `8c08ee671def976a38cf6cf75e00e38b36e25913`。正式 GitHub Packages 還原與驗證的 [Build CI](https://github.com/LowTechMaker/FanboxWebView2Plugin/actions/runs/36270008443) 成功；其後 `v0.0.5` annotated tag 指向該提交，[Release CI](https://github.com/LowTechMaker/FanboxWebView2Plugin/actions/runs/36270133018) 再次驗證、打包與建立 [GitHub Release](https://github.com/LowTechMaker/FanboxWebView2Plugin/releases/tag/v0.0.5)，均成功。發布的 `SceneGallery.Plugin.Fanbox-0.0.5.dll` 為 162816 bytes，GitHub asset SHA256 為 `6c5d71f3c3fc101660cf838251560b4a18ec9054b5ebbe200f7f9b5531bd62cf`。

以公開宿主 v0.4.0 Release ZIP 中實際 SDK DLL 對候選插件作獨立載入 smoke：15 個 SDK 型別及 14 個成員引用均可解析，能建立 `IPlugin` 實例，回報 Name=`Fanbox`、Version=`0.0.5`。此檢查沒有執行 WebView 導覽或登入；上列人工驗證仍未完成。此文件的結果補記提交位於發版 tag 之後，tag 保持指向已通過 Release CI 的程式提交。`.claude/` 為工作樹中的無關目錄，不納入提交或發布。
