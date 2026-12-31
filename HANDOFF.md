# 圖層筆 ChalkLayer 交接說明（給接手的 Muse）

版本：4.3（2026-12-27）。原名大屏書寫 BigScreenInk，3.1 改名粉筆層、
3.3 定名圖層筆 ChalkLayer（不限觸屏，電腦滑鼠也能用）。
Clean-room 自製，不複製 ReCon／Pointofix 程式碼或素材。

## 使用者與環境

- 老師，Windows 電腦接大觸屏上課（觸屏內建 Android，只顯示電腦畫面、
  觸控點控電腦），大多用電子書軟體。Pointofix 接大觸屏會當掉而做此程式。
- 電腦**沒裝 .NET**：只能用免安裝 self-contained 資料夾版；
  framework-dependent 小檔版打不開，不要只給那個。
- 用繁體中文、訊息短而直接；一批一批給規格、附截圖回報，期待逐項改、
  列變更、快速交付。被糾正直接承認原因，不要辯護或怪操作。
- 同意規則：「沒我的同意，請不要新增，刪除等動作」。
  未經同意不上 GitHub、不發布分享（問過，答「先不用，只是問問」）。

## 交付方式（重要）

- 更新只給單一 `ChalkLayer.dll`，使用者關程式後覆蓋資料夾內同名檔。
  不要每次給整包 zip（約 67 MB），除非完整改名或他要求。
- dll 未數位簽章，每換一顆 Defender 可能跳警告；先講明，
  給最小放行做法（解除封鎖／排除程式資料夾）。
- 在 Linux VM 交叉編譯，無法實測 Windows 觸控；使用者是驗收者。
  交付時明說未實測，請他只試該版改的一兩項，面板左上角顯示版本（⠿4.3）。

## 建置指令

```
# 一般更新 dll（非 ReadyToRun，放入 self-contained 資料夾可載入）
dotnet build -c Release -r win-x64 --self-contained false
# 取 bin/Release/net8.0-windows/win-x64/ChalkLayer.dll

# 完整資料夾版（免安裝，約 67 MB zip）
dotnet publish -c Release -r win-x64 --self-contained true \
  -p:PublishReadyToRun=true -o publish/ChalkLayer
# 刪 ChalkLayer.pdb，附 README.md 後 zip
```

注意：publish 產物不要累積在 /tmp（512 MB tmpfs 曾塞滿導致 dll 變 0 bytes）。
.NET 8 已於 2026-11-10 終止支援，升級 target 前先確認 VM SDK 與使用者環境。

## 原始碼

- `Program.cs` Controller、模式、頁面、黑板、對話框、快捷鍵、匯出
- `ToolbarWindow.cs` 圓圈、窄工具列、子選單、拖移、全域熱鍵、圖層快照總覽
- `InkCanvas.cs` 書寫平滑、鋼筆、橡皮擦三種、圈選變換、角度工具、匯出 PNG
- `Models.cs` StrokeData（Dash/DashPhase/Widths/Rows/Cols/Text）、PageData；
  ShapeKind enum 只往後加值以保 `.ink.json` 相容
- `Native.cs` click-through、WS_EX_NOACTIVATE、全域熱鍵、BitBlt 螢幕快照
- `ChalkLayer.csproj`、`app.manifest`、`README.md`（含每版變更，交付前同步更新）

每次交付同步：csproj Version、Program/Toolbar 版本字串（⠿X.Y、更多標題）、
README 標題與該版段落。

## 目前行為規格（4.3）

- 執行程式面板打開直接書寫＋畫筆；打開面板即進書寫；按模式鍵（🖱）切操作
  收圓圈、書寫層消失（除非勾「操作時保留書寫層」，預設不勾）。
- 面板 78px 兩欄（使用者嫌寬，不要加寬）：模式全寬；筆/鋼筆、螢光/橡皮擦、
  圈選/圖形、顏色/粗細、頁碼、上/下頁、圖層、復原/重做、匯出/匯入（json）、
  更多、收合。預設右上角，拖移後本次固定，重開回右上角，不記憶位置。
- 粗細按鈕顯示「細2/實」式兩行；子選單細[2 3 4]中[6 8 10]粗[13 16 20]＋實/虛/點。
- 橡皮擦：預設精準擦（只擦碰到部分、切分筆跡）；區塊擦只擦框內；
  點擦同色相連一起擦。點橡皮擦立即啟用上次種類。橡皮擦狀態選顏色/粗細/線型
  自動切回上次的筆/鋼筆/螢光筆；選圖形切到該圖形。
- 圖形：直線、矩形、正方形、正三角形、橢圓、正圓、正圓+圓心、角度
  （兩段拖曳、每 5 度吸附、弧線+度數）、箭頭/雙箭頭（頭固定長 46 不依筆寬）、
  表格（橫欄×直列）。圖形圖示用 WPF Shapes 繪製（字體 glyph 大小不一致）。
- 筆跡頁（使用者稱圖層）：下頁在最後頁開新頁、1/1 上頁灰色；圖層總覽用
  螢幕快照縮圖（離開頁時拍、開總覽重拍、僅記憶體），點選跳頁。
- 圈選：碰到即選、拖移/拉角縮放/⟳旋轉、複製貼上跨頁、全可復原（每頁 50）。
- 黑板 5 底色每頁記憶；匯出 PNG 只有筆跡（黑板帶底色）與含目前畫面兩種
  （後者在「更多」，工具列短暫隱藏不入鏡）。
- 匯出（1.0.5 測試中）：PNG 與 .ink.json 同一資料夾、不跳存檔視窗；第一次
  匯出詢問（預設桌面「圖層筆匯出專區」），選擇存 `ChalkLayer.json` 的
  `exportDir`、之後不再問；選別處時預建的空預設資料夾自動刪除。完成提示
  2.5 秒自動消失、失敗才跳警告；匯入視窗預設從匯出資料夾開始。
  「重置面板順序」一併清除 `exportDir`（只清設定，資料夾與檔案不動）。
  完成提示顯示實際匯出資料夾名（1.0.5t7）。
- 1.0.5t8：長按拖曳調順序（450ms）只有真的移動才吞點擊，慢點按不移動
  照常觸發（主面板與副面板選單皆然），修偶爾要按兩次。
- 1.0.5t9：色盤鍵改 plain ControlTemplate 無 hover 淺藍覆蓋，永遠顯示
  選的顏色（觸控後 promoted mouse 停在鍵上會一直 hover）。
- 快捷鍵：Esc、Ctrl+Z/Y/C/V/D/A、Delete、L、E、P、B、PageUp/Down；
  全域 Ctrl+Alt+W 切模式、Ctrl+Alt+P 開面板、Ctrl+Alt+Q 結束。
- 只支援主螢幕；筆跡頁手動與電子書同步。

## 踩過的坑（勿重犯）

- 透明層 alpha=0 點擊穿透寫不出來；書寫模式 alpha=1 近透明＋全範圍命中，
  操作模式才 WS_EX_TRANSPARENT。
- 書寫層 WS_EX_NOACTIVATE 且書寫模式非 topmost、工具列 topmost，
  否則圓圈點不到；切書寫時書寫層主動抬到電子書之上，否則畫不出來。
- 圈選/拖曳/區塊擦沒有目前筆跡，Move guard 必須放行 _drag/_blockErasing。
- 拖移用螢幕座標；圓圈用 Border＋滑鼠觸控直接處理 tap/drag，不用 Button Click。
- 橡皮擦切分 segment 必須 Freehand；沒碰到的筆跡原樣保留（角度弧線/標籤）；
  DensePoints 不連續子路徑用 NaN 分隔，Segment 要含終點（否則尾端縮短）。
- 虛線/點線擦除保留相位（StrokeData.DashPhase）：每子路徑（角度邊、表格線、
  三角形邊）各自從 0 算，NaN 處重置；切分段落直線繪製不平滑，長度才對齊。
- 單點筆跡（TextLabel 度數標籤、圓心）在繪製各處防 pts.Count<2；
  圓心切分後維持原大小。
- 角度狀態機處理 capture-lost 重複 EndStroke 與 mouse-down guard。
- 清除本頁不要切操作模式（會跳離圖層/收面板）；對話框 owner 為工具列即可。
- UniformGrid 在 ScrollViewer 內壓縮列高；MakeButton 預設 Height=38，
  放圖片的按鈕要覆寫高度。

## 待驗證（使用者尚未明確回報）

- 含目前畫面匯出 PNG 是否完整；鋼筆手感；快速寫字/小字平順與延遲；
  平滑強/弱/關；手掌多指誤觸；Windows 縮放 125/150/200% 偏移；
  黑板五底色；圈選拖移縮放手感；電子書全螢幕/視窗位置。
- 已確認：圖層快照總覽、角度可畫、資料夾版啟動速度可接受。

## 後續想法（未同意優先序，勿自行開工）

文字標籤（打字）、放大鏡、凍結畫面、Joy-Con 遙控、手掌當板擦、
PPT 自動偵測頁碼、GitHub 上架、.NET 升級。核心穩定優先，一次不要改太多。
