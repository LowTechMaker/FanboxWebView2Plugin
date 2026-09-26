# Fanbox 架構契約

本插件以單一 `SceneGallery.Plugin.Fanbox.dll` 提供 SDK 能力。保留既有 public 入口與 namespace，使用明確的 internal 型別群組分層；[架構測試](SceneGallery.Plugin.FanboxWebView2.Tests/ArchitectureTests.cs) 檢查根命名空間及子命名空間每個 top-level 型別都有歸屬、普通／static／async 方法依賴受約束，並鎖定 assembly、SDK identity、capabilities、公開方法、provider ID、設定鍵與 metadata。

## 責任與依賴

| 層 | 主要型別 | 可做的事／邊界 |
| --- | --- | --- |
| SDK adapter / composition | `FanboxPlugin`, `FanboxFilenameRules` | 接 SDK、設定 UI、建立依賴；不放 fetch/retry/cache 流程 |
| Application | `FanboxArtworkService`, `FanboxCreatorResolution`, `FanboxArtworkMapper`, `IFanboxMetadataClient` | shared producer、preview promotion、SDK mapping、作者輸入重試；無 browser/HTTP/檔案 API，無 `IPluginHost` |
| Storage | `FanboxMetadataCache`, `FanboxCreatorCatalog`, `PluginSettings` | provider schema、三鍵快取、作者檔合併及保存；無 SDK/browser/application 依賴 |
| Domain | `FanboxApiModels`/data records、`FanboxPageParser`/snapshot/result、`FanboxPostKey`, `FanboxAuthorSettings` | 純解析；可用 `WebUtility.HtmlDecode`，不可用 HTTP、檔案、SDK、UI |
| Browser policy | `FanboxApiClient`, `IFanboxNavigator`, `FanboxNavigationResult` | 候選作者順序、API retry/challenge 判斷；透過 callback 計數生命週期與 API probe，不依賴 native browser 類別 |
| Browser runtime | `FanboxWebView2Client`, `FanboxNavigator`, `IFanboxWebViewHost`, `FanboxApiProbe`, `FanboxWebViewHost`, `FanboxWebViewShutdown` | 組合 browser、navigation/pacing、腳本、dedicated dispatcher、session teardown |
| Lifecycle | `FanboxPluginOperationDrain` | provider 包裝；Common `PluginOperationDrain`/`DisposalDeadline` 管 admission、共用期限、延後 persistence |

主要資料流：SDK → ArtworkService → IFanboxMetadataClient → ApiClient → IFanboxNavigator → WebViewHost。解析結果回到 service，再交給 provider cache 與 SDK mapper。CreatorResolution 接窄的輸入 callback，不持有 host；Navigator challenge 接 `Func<CancellationToken, Task<bool>>`，不回頭持有 ApiClient，避免循環。

## 必須維持的行為

| 契約 | 實作與驗證 |
| --- | --- |
| 相同 requested ID + save mode 共用一次 fetch；caller 只取消自己的等待，plugin shutdown 才取消 producer | [ArtworkService](FanboxArtworkService.cs)、[服務測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxArtworkServiceTests.cs) |
| preview 保存完整 PostEntry；save promotion 不重新 fetch，保存 requested key、actual creator/post、裸 actual post ID 三個 aliases | 同上及 [cache 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxMetadataCachePersistenceTests.cs) |
| 作者清單先 legacy settings 後檔案，忽略大小寫去重；輸入最多三次，成功才追加；輸入 post URL 可更換 post ID | [Catalog](FanboxCreatorCatalog.cs)、[Resolution 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxCreatorResolutionTests.cs) |
| 既有 parser hydration/meta 優先序、JavaScript 空白字串 truthiness、rating/tags 保持 | [Parser 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxPageParserTests.cs) |
| API operation 為 2 秒 + 最多 3 秒 jitter；outbound navigation 為 1 秒 + 最多 1 秒 jitter；interactive challenge bypass navigation limiter | [Navigator](FanboxNavigator.cs)、[wiring 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxNavigatorTests.cs)、原 pacing tests |
| retry 延遲 5/20 秒；`retryOnFailure=false` 只關閉 no-data retry，既有 exception retry 仍保留 | [API 測試](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxApiClientTests.cs)；這是相容行為，未順便修正 |
| challenge probe 接 caller + 5 分鐘 timeout linked token，成功代表 API 可用；caller cancellation 傳遞、finally 隱藏視窗 | Navigator tests + Windows smoke |
| executing script 無原生 cancellation；只取消 WaitAsync 等待，晚到 fault 要觀察 | [ApiProbe](FanboxApiProbe.cs)，見 HANDOFF 原始碼比較證據 |
| 外層先關 admission、取消、使用一次 monotonic 10 秒 budget；host actual cleanup terminal 且最後 producer 結束才 dispose cache | [Host shutdown tests](SceneGallery.Plugin.FanboxWebView2.Tests/FanboxHostShutdownTests.cs)、既有 drain tests、Common tests |

## 資源所有權

Plugin 擁有 shutdown CTS、cache、browser client；service producer 包含 fetch、提示、重試、promotion 與 cache mutation。Host operation count 包含 browser API workflow。producer lifetime 與單一 browser operation 不是同一件事。

Host 使用 `_initLock` 序列化初始化、idle teardown、最終 teardown。dispatcher 作業的完成通知必須以 `RunContinuationsAsynchronously` 發送，避免 caller continuation 在 browser dispatcher 上同步等待 teardown。關閉時捕獲 session 資源，queued callback 只操作該 session；controller Close 與 DestroyWindow 只在原 dispatcher 執行，之後才 shutdown queue。首次 `Dispose` 可以用完一次等待期限；重複 `Dispose` 只能共用 cleanup completion，不可重啟同步等待。dispatcher 拒絕清理時回報失敗，禁止跨執行緒 fallback。idle 一分鐘後釋放 browser，下次初始化等待舊 session cleanup。

期限耗盡表示停止同步等待，並非 cleanup 已完成。Common `Completion` 在實際 cleanup terminal（成功或失敗）、最後 producer、persistence 全部結束後才完成。failure 會被觀察及記錄。COM 呼叫、callback、鎖競爭及同步磁碟寫入無可強制終止 API，因此不宣稱整個 `Dispose()` 有絕對 10 秒上限。

## 儲存與套件相容

ProviderId=`fanbox`、assembly=`SceneGallery.Plugin.Fanbox`、設定鍵 `destinationFolderName/openAuthorList/clearCache` 不變。資料仍是 `webview2-settings.json`、`webview2-metadata-cache.json`、`fanbox-authors.txt` 與 `fanbox-webview2-profile`；不需 migration。Browser cookies 由 WebView2 profile 管理，插件不另行讀寫 cookie。

快取邏輯、key comparer 及 schema 留在 provider。Common 只做 debounce/generation/atomic write/backoff/disposal；寫失敗保持 dirty，5 秒起退避至 5 分鐘，成功重設。沒有新增 negative cache；暫時失敗或 schema drift 不可被視為確定不存在。

`SceneGallery.PluginSdk` 固定 `1.3.0`、AssemblyVersion `1.0.0.0`、compile only；`SceneGallery.PluginCommon` 固定 `0.2.0`、source only/internal。主程式是 SDK 唯一 runtime 來源。NuGet mapping 將 `SceneGallery.*` 指向 GitHub；不可把本機 feed 放進正式 [NuGet.config](NuGet.config)。
