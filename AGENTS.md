# Fanbox 插件協作規則

開始修改前依序閱讀 [架構契約](ARCHITECTURE.md)、[交接與驗證](HANDOFF.md)。本 repo 可獨立理解、建置；workspace 中若存在主程式，也閱讀其 `docs/plugin-conventions.md`，本地文件已列出本插件需要的契約。

- 預設繁體中文。先查 graft graph；圖缺少新類別時再搜尋精確名稱。保留既有與未提交變更。
- public SDK 入口只保留 `FanboxPlugin`；新行為放在對應服務，禁止把流程重新堆回入口或新增萬用 BasePlugin。
- 新 top-level 型別必須加入 `ArchitectureTests` 的明確責任群組；禁止關掉、刪除或縮小既有測試來通過架構閘門。
- application 只依賴 metadata/navigation 語意介面或窄 callback；不可持有 SDK host 或直接操作 WebView2。UI/COM 的 thread affinity 屬於 browser 層。
- shared producer 不使用 caller cancellation token；shutdown token 才能取消 producer。修改 cache、作者提示與重試都要計入 producer 壽命。
- cache 三鍵寫入、parser 優先序、節奏、取消與 disposal completion 是契約；行為修正先寫會失敗的測試，與單純搬移分開記錄。
- 不擅自改 ProviderId、assembly name、設定鍵、資料檔名/schema、browser profile 或 release asset 形式。確需更動時先取得明確需求，附遷移方案及決策記錄。
- 依賴只用精確版套件。SDK 套件固定 1.3.0（AssemblyVersion 仍為 1.0.0.0）、只編譯不複製 runtime；Common 只編入 internal source。禁止 sibling ProjectReference、外部 linked source、手動複製 SDK/Common DLL。
- 完成前執行 `rtk pwsh -NoProfile -File ./eng/Verify-Plugin.ps1`；本機套件尚未發佈時使用 HANDOFF 的 explicit local-feed 命令。不可讓普通測試自動部署到主程式。
- 涉及 native browser 搬移須保留關鍵區塊逐句比較證據，並如實標出未做的 Windows smoke；離線測試不能冒充真實登入驗證。
- 文件與測試跟行為一起更新；架構例外應新增決策記錄說明原因、影響、替代方案，不默默放寬規則。不要自行 commit、push 或 release。
