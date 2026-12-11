# Fanbox 架構契約

本插件以單一 `SceneGallery.Plugin.Fanbox.dll` 加 SDK build targets 產生的 `plugin.json`，在主程式 ADR-005 平台上提供 `fanbox` provider。保留既有 public 入口 `FanboxPlugin` 與 namespace，明確的 internal 型別群組分層；[架構測試](SceneGallery.Plugin.FanboxWebView2.Tests/ArchitectureTests.cs) 檢查根命名空間及子命名空間每個 top-level 型別都有歸屬、普通／static／async 方法依賴受約束，並鎖定 assembly、SDK 2.0／Core 1.0 identity、capabilities、公開方法與 provider ID。

## 平台組成

ADR-005 把原本每個插件複製一份的基礎設施拆成兩層：

| 套件 | 版本 | 角色 | 本插件使用 |
| --- | --- | --- | --- |
| `SceneGallery.PluginSdk` | 2.0.0 | 契約與 manifest 產生器，compile only | `IPlugin`、`IPluginContext`、`IPluginSettings`、`IUserInteraction`、`IBrowserProfiles`、`IArtworkSource`、`IAuthorSource`、`SceneGalleryPlugin*` MSBuild 屬性 |
| `SceneGallery.PluginCore` | 1.0.0 | runtime 基礎型別，由 app 單一載入，插件 compile only | `PluginOperationDrain`、`DisposalDeadline`、`RateLimiter`、`AtomicFileWriter`、`DebouncedDiskPersistence`、`LegacyPluginSettingsReader`、`WebViewPage`／`IWebViewPage`、`WebViewShutdown` |

兩者都由主程式提供 runtime；`Microsoft.Web.WebView2` 只用 CsWinRT projection 編譯，runtime/native 由主程式提供（與 Core 相同設定，否則會拿到不相容的 COM interop `Core.dll`）。SDK build target 依 `SceneGalleryPlugin*` 屬性產生 `plugin.json`（schema 1：id/name/version/assembly/entryType/requires/browserProfiles/legacyStorageNames/description/update）。

## 責任與依賴

| 層 | 主要型別 | 可做的事／邊界 |
| --- | --- | --- |
| SDK adapter / composition | `FanboxPlugin`, `FanboxFilenameRules`, `FanboxSettings` | 接 SDK 2.0：`InitializeAsync` 宣告設定／actions／capabilities、組成服務、延遲取得 profile lease；不放 fetch/retry/cache 流程 |
| Application | `FanboxArtworkService`, `FanboxCreatorResolution`, `FanboxArtworkMapper`, `IFanboxMetadataClient` | shared producer、preview promotion、SDK mapping、作者輸入重試；無 browser/HTTP/檔案 API，無 `IPluginContext` |
| Storage | `FanboxMetadataCache`, `FanboxCreatorCatalog` | provider schema、三鍵快取、作者檔合併及保存；無 SDK/browser/application 依賴 |
| Domain | `FanboxApiModels`/data records、`FanboxPageParser`/snapshot/result、`FanboxPostKey`, `FanboxAuthorSettings` | 純解析；可用 `WebUtility.HtmlDecode`，不可用 HTTP、檔案、SDK、Core、UI |
| Browser policy | `FanboxApiClient`, `IFanboxNavigator`, `FanboxNavigationResult` | 候選作者順序、API retry/challenge 判斷；透過 callback 計數生命週期與 API probe，不依賴 native browser 類別 |
| Browser runtime | `FanboxWebView2Client`, `FanboxNavigator`, `FanboxApiProbe` | 組合 Core `WebViewPage`（`IWebViewPage` port）、navigation/pacing、腳本；持有 `IBrowserProfileLease`，browser 真正關閉後才釋放 |
| Lifecycle | Core `PluginOperationDrain`／`WebViewPage` | 由 `FanboxPlugin` 組合：admission、共用期限、延後 persistence 由 drain；page dispatcher／idle close／最終 teardown 由 `WebViewPage` |

主要資料流：SDK → ArtworkService → IFanboxMetadataClient → ApiClient → IFanboxNavigator → `IWebViewPage` → Core `WebViewPage`。解析結果回到 service，再交給 provider cache 與 SDK mapper。CreatorResolution 接窄的輸入 callback（`context.User.RequestTextAsync`），不持有 context；Navigator challenge 接 `Func<CancellationToken, Task<bool>>`，不回頭持有 ApiClient，避免循環。

## 1.x → 2.0 搬移對照

| 1.x | 2.0 | 等價性 |
| --- | --- | --- |
| `IPlugin`（Name/Version/capabilities/metadata 常數）、`Initialize(IPluginHost)`、`Dispose()` | `IPlugin.InitializeAsync(IPluginContext, CancellationToken)`、`IAsyncDisposable.DisposeAsync()`；名稱／版本／描述改由 `plugin.json` 提供 | 入口仍是 `FanboxPlugin`，public 型別仍只有它；重複 Initialize 仍丟 `InvalidOperationException`，Dispose 後 Initialize／Fetch 仍丟 `ObjectDisposedException` 且先於任何寫檔 |
| `IArtworkSource`（`ProviderId`、`DestinationFolderName`、`UsesRatingFolders`、`TryParse*`、`GetArtworkUrl`、`FetchArtworkInfoAsync`） | `IArtworkSource`（`ProviderId`、`Destination`、`CanRefresh`、`TryParse*`、`GetArtworkUrl`、`FetchAsync(id, options, ct)`） | ProviderId 仍 `fanbox`；parsing／URL 規則未改；`UsesRatingFolders` 原本就固定 false → `ImportDestination(..., false)`；fetch 與 refresh 在 1.x 已是同一路徑（`BypassCache` 被忽略）→ `CanRefresh=false`；1.x 無法分辨 404 與失敗，所有 null 一律 `Failed`，永不回報 `Gone` |
| `IFolderAuthorProvider`（`TryParseFolderName`、`GetProfileUrl`、`GetAuthorInfoAsync`） | `IAuthorSource`（同名 `TryParseFolderName`、`GetProfileUrl`、`GetAuthorAsync(key, forceRefresh, ct)`） | 方法語意不變；`forceRefresh` 在 1.x 已被忽略，維持忽略 |
| `IPluginSettingsProvider` + `PluginSettings`（`webview2-settings.json`） | `SettingDefinition` + `IPluginSettings.Define/ImportLegacy`；`FanboxSettings` 保留鍵名與 legacy 讀取 | 可見設定仍只有 `destinationFolderName`（`SettingKind.Text`，預設 `Fanbox`）；`authorUrls` 不是可見設定，仍由 `FanboxSettings.ReadLegacyAuthorUrls` 一次讀入 creator catalog；舊檔案只讀不寫，主程式在首次初始化且尚無 `host-settings.json` 時匯入 |
| 設定頁按鈕「open author list」「clear cache」（`IUserInteraction`、plugin UI callback） | `PluginAction("openAuthorList")` + `context.User.OpenAsync(path)`；`PluginAction("clearCache")` | `FanboxCreatorCatalog.Open(Action<string>)` 改為 `PrepareListFile()` 回傳路徑，開檔交給 host；清 cache 仍走 counted producer |
| `FanboxWebViewHost`／`IFanboxWebViewHost`（自建 WebView2、dispatcher、challenge window） | Core `WebViewPage` + `IWebViewPage` port；`FanboxNavigator`／`FanboxApiProbe` 改吃 `IWebViewPage` | `RunOnWebViewThread`、`EnsureInitializedAsync`、`CreateWebResourceGetRequest`、`ShowChallengeWindowAsync`／`HideChallengeWindowAsync`、`UnwrapScriptResult` 逐項由 Core 提供；log 仍記 "Fanbox WebView2 initialized."（display name 仍 `Fanbox`），視窗標題仍 `Fanbox - Complete login or challenge` |
| `FanboxWebViewShutdown`（關 dispatcher、DestroyWindow、shutdown queue） | Core `WebViewShutdown`／`WebViewPage.BeginDispose(DisposalDeadline)`（含 `DisposeDrainTimeout` 10 秒） | dispatcher 拒絕時仍回報失敗、不在 caller 執行緒關窗；完成通知仍 `RunContinuationsAsynchronously`；idle 一分鐘關閉、下次初始化等舊 session 由 Core 負責 |
| `FanboxPluginOperationDrain`（provider 包裝 Common drain） | 直接組合 Core `PluginOperationDrain`；`FanboxArtworkService` 接同一實例 | 順序不變：停止 admission → 取消 shutdown CTS → 關 WebView → 釋放 profile lease → dispose cache；期限後保留真實 completion、不清假完成 |
| 插件在 `%LOCALAPPDATA%\...\Fanbox\fanbox-webview2-profile` 自管 browser profile | host `BrowserProfileService` 的 `Profiles\pixiv-account`；manifest slot `account`（`defaultProfile=pixiv-account`、`allowSeparate=true`、`legacyFolder=fanbox-webview2-profile`） | 首次 AcquireAsync 時由主程式搬移 legacy 資料夾；搬不動時該次 session 改用 legacy 資料夾（主程式行為，見 HANDOFF 待確認項） |
| `%LOCALAPPDATA%\...\Fanbox` 資料夾 | 同路徑（id `fanbox`，manifest `legacyStorageNames: ["Fanbox"]`） | Windows 路徑比較不分大小寫，主程式 `PrepareStorage` 判定 `Fanbox` 與 `fanbox` 相同，不會搬移也不會刪除任何資料 |

## 必須維持的行為

| 契約 | 實作與驗證 |
| --- | --- |
| 相同 requested ID + save mode 共用一次 fetch；caller 只取消自己的等待，plugin shutdown／`context.Stopping` 才取消 producer | [ArtworkService](FanboxArtworkService.cs)、[服務測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxArtworkServiceTests.cs) |
| preview 保存完整 PostEntry；save promotion 不重新 fetch，保存 requested key、actual creator/post、裸 actual post ID 三個 aliases | 同上及 [cache 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxMetadataCachePersistenceTests.cs) |
| 作者清單先 legacy settings 後檔案，忽略大小寫去重；輸入最多三次，成功才追加；輸入 post URL 可更換 post ID | [Catalog](FanboxCreatorCatalog.cs)、[Resolution 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxCreatorResolutionTests.cs) |
| 既有 parser hydration/meta 優先序、JavaScript 空白字串 truthiness、rating/tags 保持 | [Parser 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxPageParserTests.cs) |
| API operation 為 2 秒 + 最多 3 秒 jitter；outbound navigation 為 1 秒 + 最多 1 秒 jitter；interactive challenge bypass navigation limiter | [Navigator](FanboxNavigator.cs)、[wiring 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxNavigatorTests.cs)、[pacing tests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxRequestPacingTests.cs) |
| retry 延遲 5/20 秒；`retryOnFailure=false` 只關閉 no-data retry，既有 exception retry 仍保留 | [API 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxApiClientTests.cs)；這是相容行為，未順便修正 |
| challenge probe 接 caller + 5 分鐘 timeout linked token，成功代表 API 可用；caller cancellation 傳遞、finally 隱藏視窗 | Navigator tests + Windows smoke |
| executing script 無原生 cancellation；只取消 WaitAsync 等待，晚到 fault 要觀察 | [ApiProbe](FanboxApiProbe.cs) |
| 外層先關 admission、取消、使用一次 monotonic 10 秒 budget；browser 真正關閉（`WebViewShutdown`）後才釋放 profile lease，最後一個 producer 結束才 dispose cache | [Host shutdown tests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxHostShutdownTests.cs)、[drain tests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxPluginOperationDrainTests.cs)、[lifecycle tests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxWebView2ClientLifecycleTests.cs) |
| WebView2 runtime 不存在時不建立 client、也不建立 profile；只記一次 log，fetch 回報 `Failed` | [PluginLifecycleTests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxPluginLifecycleTests.cs)、`FanboxPlugin.GetClientAsync` |

## 資源所有權

Plugin 擁有 shutdown CTS、cache、browser client 與它取得的 profile lease；service producer 包含 fetch、提示、重試、promotion 與 cache mutation。Host operation count 包含 browser API workflow。producer lifetime 與單一 browser operation 不是同一件事。

Core `WebViewPage` 擁有 WebView2 控制項、dispatcher 與 session teardown：`_initLock` 序列化初始化、idle teardown、最終 teardown（此段程式碼在主程式 repo，插件不重複實作）。`FanboxWebView2Client.BeginDispose` 先讓 page 關閉，再以 `Interlocked` 只釋放一次 lease；host 因此可安全搬移或刪除 profile。期限耗盡只表示停止同步等待，不是 cleanup 已完成；Core `Completion` 在實際 cleanup terminal（成功或失敗）、最後 producer、persistence 全部結束後才完成。COM 呼叫、callback、鎖競爭及同步磁碟寫入無可強制終止 API，因此不宣稱整段關閉有絕對 10 秒上限。

## 儲存、設定與套件相容

ProviderId=`fanbox`、assembly=`SceneGallery.Plugin.Fanbox`、設定鍵 `destinationFolderName` 不變；另外兩個舊「設定」`openAuthorList`／`clearCache` 現在是 `PluginAction` 的 key，不再是設定值。資料仍是 `webview2-metadata-cache.json`、`fanbox-authors.txt` 與只讀的 legacy `webview2-settings.json`。browser cookies 由主程式 profile 管理，插件不讀寫 cookie。

快取邏輯、key comparer 及 schema 留在 provider。Core 只做 debounce/generation/atomic write/backoff/disposal 與 legacy settings 讀取；寫失敗保持 dirty，5 秒起退避至 5 分鐘，成功重設。沒有新增 negative cache；暫時失敗或 schema drift 不可被視為確定不存在。

SDK `2.0.0`（AssemblyVersion `2.0.0.0`）與 Core `1.0.0`（AssemblyVersion `1.0.0.0`）皆 compile only；`Microsoft.Web.WebView2` `1.0.4370.26` 排除 runtime/native。主程式是 SDK、Core 與 WebView2 runtime 唯一來源。NuGet mapping 將 `SceneGallery.*` 指向 GitHub；本機 feed 只進 [NuGet.config](NuGet.config) 之外的 validation 命令，不可放進正式 [NuGet.config](NuGet.config)。
