<p align="center"><img src="docs/icon.png" width="96" alt="" /></p>
<h1 align="center">MinePainter</h1>
<p align="center">你用什麼軟體做縮圖？我：黃金荷包蛋。</p>
<p align="center"><a href="https://dragonl0508.github.io/minepainter/"><b>下載</b></a> · <a href="https://github.com/DragonL0508/minepainter/releases">所有版本</a> · <a href="LICENSE">MIT 授權</a></p>
<p align="center"><a href="https://github.com/DragonL0508/minepainter/actions/workflows/ci.yml"><img src="https://github.com/DragonL0508/minepainter/actions/workflows/ci.yml/badge.svg" alt="CI" /></a></p>

<br />

## 安裝

解壓縮，執行 `MinePainter.exe`。不用裝 .NET。

第一次執行會自己裝到 `%LocalAppData%\Programs\MinePainter`，並登記檔案關聯。
移除：設定 → 應用程式 → MinePainter → 解除安裝。

Windows 10 / 11 64 位元。

## 格式

| | |
| --- | --- |
| **開啟** | `.mpp` `.pdn` `.psd` `.png` `.jpg` `.bmp` `.gif` `.webp` `.ico` `.tif` `.tga` `.dds` `.jxr`；`.heic` `.avif` `.jxl` 與相機 RAW（`.dng` `.cr2` `.cr3` `.nef` `.arw`…）要先裝 Microsoft Store 的影像延伸模組 |
| **儲存** | `.mpp` `.png` `.jpg` `.bmp` `.gif` `.webp` |
| **匯出** | `.psd`（圖層、群組、可編輯文字、圖層樣式、調整圖層盡量保留；對不上的效果轉成像素） `.pdn`（合併成單一圖層） |

## Minecraft 附魔效果

選取物件所在的圖層或群組，開啟「小工具 → Minecraft 附魔效果」。藍紫色斜向紋理以加光方式覆蓋原有內容，保留青綠色、白色高光與透明背景；可調強度、紋理大小、方向、光澤位置與顏色。這是可匯出的靜態效果，確定後可在圖層屬性重新調整，也可復原；有選取範圍時只套用到範圍內。

新版預設光色為 `#9C68FF`。若之前已使用過此效果，參數記憶與舊檔會保留原先選色，可手動改成此色以使用新版配色。

## 玩家頭像

工具面板的「玩家頭像」：在畫布上拖出一個正方形、輸入 Minecraft ID，就會向 Mojang 抓那位玩家的 skin，把臉（含帽子層）填進那個框、ID 寫在頭上，放成一層新圖層。ID 用系統安裝的「Minecraft」字型，沒裝就用內建字型。

## AI 去背

圖層 → AI 去背。第一次用會先下載模型（約 220 MB），之後不用上網，圖片不會上傳。
圖裡有好幾個東西、只想留其中一個時，先框選它再去背。
哪裡被多去掉了，用橡皮擦按住 Alt 刷回來；之後畫過、調過顏色也能刷，刷到的地方會變回去背前的樣子。縮放或旋轉過就不行，要先補再縮放。

## AI 修復畫質

圖層 → AI 修復畫質。把糊掉、被壓縮過、小圖拉大的圖片變清楚，畫面上的大小不變，修完再拉大也還是清楚的。
第一次用會先下載模型（約 67 MB，[Real-ESRGAN](https://github.com/xinntao/Real-ESRGAN)，BSD-3-Clause），之後不用上網，圖片不會上傳。
只想修一部分就先框選。細節是 AI 補的：糊到看不出來的小字救不回來，臉可能會跟本人有點不一樣。

## 自動對位

圖層 → 自動對位到下方影像。原圖已經縮放、搬過、蓋上文字了，才想把去背的主體疊回去時用：它會自己縮到一樣大、搬到重合的位置。
剛貼上的圖，選取框旁邊也有同一顆按鈕（磁鐵）；對完還浮動著，可以再微調，按 Esc 是取消貼上。已經變成圖層的，先點那個圖層再用選單。
下面有兩份同樣的圖（例如放大模糊墊底，上面再疊一張清楚的），對的是上面那份。
只認等比縮放和移動。轉過、翻面過、拉變形過，或下面根本沒有那張圖，會說找不到，不會亂放。

## 開發

.NET 8 + Avalonia 11.3 + SkiaSharp 2.88。只出 Windows x64。

```
run.bat                     建置並啟動（Release）
dotnet test MinePainter.sln 全部測試（Core + App headless）
publish.bat [sc|fd] [版本]   發佈到 dist\（sc 自包含、fd 依賴框架）
release.bat 1.8.2           推標籤，GitHub Actions 跑測試、建置、出 Release
```

| | |
| --- | --- |
| `src/MinePainter.Core` | 文件模型、工具、歷史、效果、格式。**只依賴 SkiaSharp 與 ONNX Runtime（AI 去背、修復畫質），沒有任何 UI 相依** |
| `src/MinePainter.App` | Avalonia 介面、平台整合、渲染上屏 |
| `src/MinePainter.Thumbnails` | 檔案總管縮圖處理常式（NativeAOT，publish.bat 才建） |
| `tools/ThumbPack` | 把 YouTube 預覽縮圖原檔轉成 WebP 內嵌資源 |
| `tests/MinePainter.Core.Tests` | Core 的行為測試（xUnit） |
| `tests/MinePainter.App.Tests` | 介面互動測試（Avalonia.Headless.XUnit） |

以下是這個專案的守則。**新加的程式碼一律照這裡走；改了守則就改這裡。**
每一條都是踩過雷才寫下來的，括號裡是為什麼。

### 分層

- **Core 不知道 UI 存在。** Core 只依賴 SkiaSharp 與 ONNX Runtime；任何 Avalonia 型別、對話框、剪貼簿、檔案挑選器都在 App。Core 要通知使用者用 `EditorSession.Notify`（App 接成 toast）。
- **App 不直接改文件。** 所有改到 `Document`／圖層的操作都是 Core 的指令（`History/*Commands.cs`），App 只呼叫指令、刷新畫面。（同一個操作要能從選單、快捷鍵、測試三個入口叫到，邏輯只能在一處。）
- **圖層面板是多選的。** 拿選取一律用 `LayersPanel.SelectedNodes`，交給 `LayerCommands` 的多節點版（`GroupNodes`／`MoveNodes`／`ShiftNodes`／`RemoveNodes`，內部先 `NormalizeSelection` 去掉祖先已選的子層）並綑成一步 undo；作用中圖層永遠是選取裡的一個。守門：`MultiSelectLayerCommandTests`、`LayersPanelMultiSelectTests`。
- **Core 子目錄職責**：`Documents` 文件與縮放規則 · `Layers` 圖層樹、原始高清來源 · `Tiles` 稀疏像素表面、遮罩 · `History` 所有可 undo 的指令 · `Tools` 互動工具與 `EditorSession` · `Effects` 非破壞性效果堆疊 · `Adjustments` 色彩調整 · `Vectors` 文字／形狀物件 · `Selections` 選取與浮動內容 · `Compositing` 合成 · `IO` `.mpp`／`.pdn`／`.psd`／影像編解碼 · `AI` 去背。
- **App 子目錄職責**：`Views` 視窗與面板 · `Controls` 可重用控制項（含 `Motion`） · `Rendering` 畫布上屏與 GPU 路徑 · `Services` 設定、字型、更新、安裝 · `Platform` Win32 互通 · `Workspace` 開啟中的文件（`OpenDocument`：session、檔案路徑、dirty），不碰任何 Avalonia 型別。
- **大型元件依狀態與資源擁有權拆分。** `EditorSession` 保留工具入口與選取協調；`FloatingEditor` 擁有浮動像素、續接來源與暫定貼上圖層，`SessionTransforms` 擁有變形提交／取消，`SessionOverlays` 擁有覆疊交接與影像退役，`SessionPixelReader` 負責滴管取像，`CopySnapshot` 負責複製。`TransformSession` 的來源擷取、物件預覽、蓋章分別在 `TransformSourceCapture`、`TransformElementPreviews`、`TransformSession.Stamping`。釋放仍先停止合成器，再收變形、浮動內容、覆疊，最後釋放合成器與文件。
- **UI 的手勢狀態有自己的擁有者。** `LayersPanel.LayerDragController` 管拖曳／框選／效果複製，`LayerEffectStackEditor` 管效果卡片與排序；`CanvasNudgeController` 管微調與 Undo 併步，`CanvasViewportController` 管視口動畫，`CanvasCursor` 管游標幾何與繪製。視窗與面板仍負責模型綁定及事件入口。
- **格式解析與合成運算和外層流程分開。** `PsdFormat` 保留開檔入口與區塊解析，`ChannelDecoder`／`LayerBuilder`／`Reader` 分別負責通道解碼、文件圖層建構與大端序讀取；`Compositor` 保留排程、鎖、快取與退役佇列，同步像素合成交給 `TileCompositing`。物件效果與距離轉換等工具按既有型別分檔，不改演算法。
- **合成器平常「有人要才算」。** 畫面走 GPU 圖層樹時 `Compositor.OnDemand` 開著：不主動合成、不佔記憶體，滴管（`SamplePixel`）當場合成那一格；GPU 路徑畫到一半出錯才整份合成（`GpuLayerRenderer.DrawFrame` 每幀回報）。沒合成過的格都算髒的，`IsTileClean`／`IsRegionClean` 不能說謊 —— 覆疊與殘影靠它決定何時把畫面交還。合成執行緒沒事就一直睡、不會定時醒來：改了它在等的條件（髒格、暫停、`OnDemand`）就要自己叫醒它，漏叫的那個分頁會一直是棋盤格。分段握鎖的背景工作，段與段之間要空 `Compositor.LockGapSpins`（Monitor 不排隊，一放手就再搶等於沒放）。守門：`CompositorOnDemandTests`。
- **縮圖在背景畫，要不要重畫看內容。** 介面執行緒只呼叫 `Rendering/LayerThumbnail.Show`，有疑問就整排都問，不要自己記哪層髒了；背景執行緒抄下 `LayerThumbnailScene`（鎖內只多佔 tile 的引用），跟上次一樣就不畫。縮圖上會看到的新東西要進那份清單，不然改了它縮圖不會動。守門：`LayerThumbnailSceneTests`、`LayerThumbnailSchedulerTests`。
- **MainWindow 只做視窗層的 orchestration，不擁有文件狀態。** 文件的 session／路徑／dirty／訂閱生命週期都在 `OpenDocument`：dirty 是「`History.StateId` ≠ 存檔時的 StateId」的衍生值（存成功了才算數，記的是按下存檔那一刻的），undo 回存檔點就變回乾淨；`StateId` 是狀態身分不是深度，分支／淘汰／併步都不會讓它說謊，守門：`HistoryStateIdTests`，關分頁只 `Dispose()`；分頁的視口與控制項在 `DocumentTabView`。`OpenDocument` 的事件不保證在 UI 執行緒，要 `Dispatcher.UIThread.Post` 的是訂閱端。守門：`OpenDocumentTests`。

### 文件與像素的鐵律

1. **所有像素讀寫都在 `Document.SyncRoot` 內。** 合成器在背景執行緒讀，工具在 UI 執行緒寫；連 `Snapshot()` 也要在鎖內。長時間的運算（推論、重取樣）在鎖外做，只在讀出／寫回時短暫持鎖。鎖內要分給多核心只能用 `Compositing/CompositeWorkers`，**不要用 `Parallel.For`**：它等的那些執行緒可能還在算別的，甚至在等同一把鎖。鎖外的平行計算一律 `Parallel.For(…, BackgroundCores.Options(取消), …)`，不要直接用 ThreadPool：整個行程共用固定幾條，不管同時算幾份效果都留得出核心給畫面（介面、上屏、合成執行緒另外高一級）。不要反過來把背景的降級：使用者一邊轉影片，效果就永遠算不完。守門：`BackgroundCoresTests`。
   沿遮罩往圖層寫像素（筆劃落地、油漆桶、填色、清除、提起挖洞、選取裡畫形狀與鋼筆路徑）只有 `Tiles/MaskPainter` 一條路；整格同色、複製圖層、undo 快照都是**共用 tile**（誰先寫誰才複製）。守門：`MaskPainterTests`、`TileSurfaceTests`。
   要讀完整份文件的輸出，既不能一路握著鎖，也不能分段放鎖邊放邊讀：進度視窗只擋主視窗，浮動面板照樣點得到，出來的圖會一半新一半舊。先用 `OutputRender.Freeze` 在鎖內拍凍結複本（tile、物件、算好的效果都共用，幾毫秒），之後都從複本算、不必上鎖。整張合成（`Compositor.RenderComposite`）、快速模式輸出、開檔轉模式、`.psd`／`.pdn` 匯出都是。守門：`OfflineCompositeTests`、`FastModeOutputTests`。
2. **一個使用者動作＝一步 undo。** 每個改文件的指令都 `History.Push` 一個 `IHistoryEntry`；多個子步驟用 `CompositeHistoryEntry` 綁成一步。像素變更用 `TileDeltaEntry.Capture`（只存動到的格）；互為反操作的（翻轉、旋轉、畫布大小）不存像素，復原要把內容重算一遍的標 `Recomputes`（翻轉、旋轉）：呼叫時不握著 `SyncRoot`、由它自己分段取鎖，介面經 `EditorSession.BackgroundRunner` 放背景跑；整份文件都換的（裁切、調整影像大小）在 `ContentDraft` 草稿上改 —— 鎖內拍、鎖外算、鎖內對調 —— 再交給 `DocumentSwapEntry`，復原與重做只是再對調一次，不重算。undo 之後畫面上「什麼都沒變」的空步驟是 bug。守門：`ContentSwapTests`、`BackgroundUndoTests`。
3. **UI 走 `EditorSession.Undo/Redo`**，不直接碰 `HistoryManager`（它是 internal）。session 會先落地浮動內容與變形。
   **變形手勢從頭到尾不動圖層。** 畫面端照層序拿 `TransformSession.Overlay` 頂替那一層；放開後在背景重取樣（`EndGesture(defer)`），算好才一次換進去，覆疊頂到效果也算好為止。變形還開著時要讀那一層像素的程式先 `FinishStamp()`。畫面端不照層序畫的（`LiveElementRendering` 關著）才照舊先把像素拿掉。算不出來（放大到記憶體不夠）時變形要留在使用者手上並講一聲：成功了才能放掉 session。整張圖的重取樣（蓋章、浮動內容落地、開檔重建）只有 `Tiles/TileStamp` 一條路，它等的是背景核心，**不可以握著 `SyncRoot` 呼叫**。守門：`DeferredStampTests`、`TileStampTests`、`RotationDisplayTests`。
4. **文字圖層不變式：有物件（文字／形狀）的圖層永遠沒有像素。** 任何會往圖層寫像素的入口（筆刷、貼上、填滿、去背、合併）遇到文字圖層要拒絕或改貼到新圖層。守門：`TextLayerInvariantTests`。
5. **原始高清來源（快速模式的命脈）。** 圖層可帶 `LayerPixelSource`（原圖＋矩陣），失效判準是 `Revision` 對不上。**任何改圖層像素的操作，能保留它就要保留**：寫像素前 `ValidPixelSource` + `TakePixelSource()`，寫完掛新來源並對齊 `Revision`，undo/redo 用 `PixelSourceSwapEntry`。工具箱：`Masked`（遮罩套到原圖）、`Rebased`（仿射映射串進矩陣；矩陣與呈現框是文件座標，圖層位移只記在 `BaseOffset`，不要再扣一次）、`Copy`、`OutputRender.RenderLayerAsSource`（含效果在輸出解析度算一份）。刻意作廢的只有筆刷、填色、文字平面化、向下合併。守門：`PixelSourceSurvivalTests`、`FastModeWorkflowTests`。
6. **整份文件縮放的規則只有一份：`ScaleRules`。** 調整影像大小、快速模式輸出、開檔轉模式都走它（像素從原圖重畫、效果的像素長度參數與遮罩跟著縮、文字重新排版）。兩條路結果要一樣。
7. **效果快取是圖層座標，與畫布無關。** 平移圖層不重算效果：位置變了用 `InvalidateComposite`，內容變了才 `Invalidate`；整層連物件一起搬一律走 `RasterLayer.MoveTo`，復原、重做、取消也是（守門：`LayerMoveEffectTests`）。例外是看畫布位置的效果（暈影、聚焦、放射狀模糊……，`IsPositionIndependent` 為 false）：圖層停住了才照新位置重算，手還在搬就重算的話，圓心一下跟著圖層走、一下彈回畫布中央。守門：`EffectPlacementTests`。筆劃拖曳中筆劃還在 `StrokeBuffer`、圖層像素沒動，也只能 `InvalidateComposite`（`Invalidate` 會讓效果堆疊每動一下滑鼠重算一次，合成器又等它算完才合成，效果多就一頓一頓；守門：`BrushEffectCacheTests`）。放開一律走 `BrushTool.Land`（烙進圖層、一步 undo、留餘暉）。效果的輸出會延伸 `SourceMargin`，任何「重算範圍」都要含 margin。守門：`EffectCacheInvalidationTests`。
   位置相關的效果（`IsPositionIndependent = false`：暈影、聚焦、像素化…）以**畫布**為範圍、永遠整層重算 —— 圓心與半對角線看的是範圍，只算髒區或拿內容框當範圍都會讓圓跑掉（顯示切換後聚焦變深就是這樣來的）。
   **Photoshop 語意（遮色片、限制通道、直通群組、Skia 沒有的混合模式）兩條路各有快速路徑，語意只有一份。** CPU 合成器（`GroupCompositing`）與 GPU 路徑（`GpuLayerRenderer.Psd`）都先把遮色片分成「整片 255／整片 0／部分」：整片 255 當沒有遮色片、整片 0 的子層直接不畫，只有「部分」才逐像素內插（整列一次取覆蓋值，不要逐像素呼叫 `LayerMask.At` —— 2026-09-10 一格 26 萬次虛擬呼叫讓 50 層的 PSD 只剩 20 fps）。GPU 那邊整個可見範圍畫進池子裡重用的離屏 surface，需要「畫之前」就 Snapshot，快照一律幀末才釋放（SkiaSharp 對沒變的 surface 會回同一個 `SKImage`，內層先 Dispose 會害到外層）；遮色片貼圖按 `LayerMask.Rendered` 實例快取、只含畫布內那段，不能每幀重傳（羽化 1000 的群組遮色片是 52 MB）。自訂混合模式在 GPU 用 runtime shader（`PsdBlendShader`）算，公式與 `CustomBlend` 同一份；render thread 上炸掉一律接住退回 tile 路徑（Avalonia 會整個停止重繪、沒有任何錯誤）。守門：`MaskCompositingFastPathTests`、`PsdPreviewFallbackTests`（GPU 路徑的軟體退路要跟合成器對得上）。
   **上屏（`GpuLayerRenderer.DrawFrame`）不等人，也不貼錯。** 內容先畫進 renderer 自己的畫面快取，再整張貼到螢幕。內容序號沒變的幀只貼快取、不取鎖 —— 只有螞蟻線計時與「沒有工具按著的滑鼠移動」算這種幀，其他會改到畫面的一律 `CanvasView.RequestRedraw`。要重畫時 `SyncRoot` 最多等 2 ms，拿不到就貼上一幀、下一幀再試；鎖內只記下這一刻要畫什麼（`GpuLayerRenderer.Scene`：不可變的值、佔住引用的格與影像），縮小（`TileMip`）、上傳、畫都在鎖外 —— **畫的那一半不准碰文件、圖層或工具**，會被畫到的影像一律交給 `Compositor.Retire`、不就地 Dispose。會跟圖層交接的東西（浮動內容、變形預覽、物件快照、筆劃、落地殘影）一律跟圖層一起畫進快取，交接的兩邊要在同一把鎖裡改；螞蟻線、把手、格線才是每幀疊上去的。貼圖認內容版本（`Tile.Version`）不認圖層；每幀上傳量有上限，補不完的先用別階的同一份內容頂著：**只能延後變清楚，不能延後變正確**。看得到的裝不進貼圖預算就整批改用粗一階（關掉 LOD 也一樣），不然每一幀都在丟掉重傳、永遠補不完。守門：`DrawFrameTests`、`LargeOverlayTests`、`LodSwitchTests`、`CanvasRedrawTests`、`FloatingOverlayTests`；真的 GPU 由 CI 的 `PerfBench --gpu` 對照像素。
   **效果追上之前，正在搬的東西也要剛好看得到一份。** 效果在背景重算，放開的那一刻套過效果的那一份裡還沒有新內容。單層用殘影墊在它自己那一層上（`OverlayGhost.Layer`），算好才收（看 `FxCache.UpToDate`）；有效果的群組裡有東西在搬，見下一條。所以**放開與標髒要在同一把鎖裡**，提起時也要把畫面正在看的那幾份一起挖掉（`LayerEffectCache.Patch`）。中間會先來一張預覽（見下）：放回圖層的那一刻蓋個時戳（`Mark`），預覽是在那之後畫的就已經有它了（`ProxyHas`），殘影、筆劃再疊上去半透明的會深一倍；之前就在畫的那張不准上畫面。畫筆刷不能整組都改逐層畫，不然每畫一筆外框、陰影就消失一次：整組的那份照貼，只有筆跡蓋到的地方改看子層（`StrokeBuffer.MissingFrom`）。守門：`EffectHandoverTests`、`FloatingOverlayTests`、`GroupStrokeTests`。
   **搬、縮放、轉的時候，外框與陰影一路跟著。** 重算追不上手，所以途中不等它。縮放與旋轉是拿手勢開始時套好效果的那一份去變形（`TransformElementPreviews`，跟效果快取共用格子，不複製；文字、整組都是），開始時還沒算好就等算好再補上（`CatchUp`）。圖層搬家一律走 `GroupMotion`，由它決定包著的群組看什麼：看得到的內容全部一起搬，算好的那份平移過去就還是對的（`LayerEffectCache.Shift`）；只搬其中一部分，整組邊搬邊看預覽（`IsFollowed`）。預覽落後超過 0.1 秒（`GpuLayerRenderer.LateMs`）就改成逐層畫、先不看整組的效果，直到這次拖完：外框在後面追，比暫時沒有外框更難看。其餘跟不上的（組裡單獨縮放一層、群組裡還有群組）也是逐層畫，放開後一直到整組重算好（`OpenGroups`）。算好的那份也有不能用的時候：只調過色的看原圖補調色（那份只有現在這麼大，拉大會糊），效果只算到畫布邊的不拿去疊整組（縮進來會缺一塊）。守門：`LiveOutlineTests`、`EffectHandoverTests`。
   **效果算爆了不能悄悄略過。** renderer 會跳過那一條讓其餘照算，但一定透過 `LayerEffectRenderer.EffectFailed` 回報（App 記 `error.log` ＋ toast），同一條只報一次、算成功後才重置。守門：`EffectFailureReportTests`。
   **筆尖只碰會變的像素，結果要跟逐像素照定義算的逐位元相同。** 形狀與「每一列從哪到哪要算」在 `Capsule`，蓋進遮罩只有 `Tools/BrushRaster` 一條路（筆刷、鉛筆、去背筆；反向橡皮擦直接寫圖層，共用同一個 `Capsule`）。標準答案是測試專案的 `Reference/ScalarBrushes`，改快不改它。沒有像素變大的遮罩格不換版本號（換了貼圖就重傳）；筆劃遮罩的陣列是跟池子借的（`MaskSurface.Recycled`），`Clear()` 之後誰都不能再讀，會被快照或歷史握著的遮罩（選取）不可以開。放開要寫的格，記憶體在拖曳時就先備好（`TilePool.Reserve`）。守門：`BrushRasterTests`、`PixelAwareEraserTests`、`StrokeLingerTests`。
   **效果有自己的執行緒**（`Compositor.Effects.cs`，不搭合成 worker 的便車），什麼時候開工由 `LayerEffectCache` 記帳：堆疊單獨換一次立刻算、接連在換就等停下來 100 ms，像素編輯跟著合成器的冷卻。來源又變了就叫停；只看鄰域的堆疊，沒被波及的格照樣寫回、其餘留給下一份，**不能升級成整層重算**（連續快畫就永遠算不完）。像素在鎖外寫好，鎖內只換 tile 的主人；內容一樣的格沿用原本那格，版本號不變、畫面不必重傳。效果裡的平行迴圈一律用 `BackgroundCores.Options(ctx.Cancellation)`。守門：`EffectSchedulingTests`、`EffectCancellationTests`。
   **效果一律拿 CPU 算好的那份**，畫面、匯出、烙印、魔術棒看的是同一份。**例外只有剛改過（換堆疊、畫一筆、打字、復原……）、那份還沒跟上的時候**（`LayerEffectCache.IsBehind`），畫面先看預覽（`GpuLayerRenderer.ShootPixels`；CPU 合成器不看）：只差最後一道、沒有遮罩的色彩調整就由畫面套色彩濾鏡（`PendingAdjustment`；像素與物件一起先過濾鏡，再套圖層的不透明度與混合），其他的看代理（`LayerEffectRenderer.Proxy.cs`；一樣是 CPU 算的，但只算看得到、而且還不對的那一塊，趕不上手就縮小了算，長度參數照 `ScaleRules` 縮）。直接畫原始像素的時候（變形中的整層、提起的選取、畫到一半的筆劃、效果一份都還沒算好）調色也由畫面補上（圖層用 `ColorsOf`；逐層畫的群組把它當成疊在最上面的調整圖層），顏色才不會一拖就跳回原本的。原寸的代理要跟正式結果一樣，才跟旁邊算好的接得起來；要看整層、看畫布位置的（`NeedsWhole`）跟正式的拿同一塊範圍（`ResultRegion`）整塊一起算，只留看得到的。縮小了算、看起來也一樣的效果才列進 `ScalesDown`：對話框開著（`IsHeld`）就不算全解析度的，確定才開工；沒列的拖的時候先看個大概，手一停就換正式的。**群組只有這時候有預覽，而且一律是代理**（組裡有東西在動時不一定看它，見上面那條），來源是整組疊起來的樣子，拖滑桿時留著重用（`GroupSource`）；堆疊改回算好的那份（`RenderedStack`）不重算。**換像素與收掉預覽在同一把鎖裡；畫面正拿快取再套一道濾鏡時（`PendingAdjustment` 的 `OnBase` 為 false），結果要一次全換（`EffectJob.Whole`）**，不然有一幀會套兩次或沒套。其他時候一格一格換：接著畫的每一筆都把整份叫停的話，手不停就一直看不到新的效果。守門：`EffectPreviewTests`、`WholeEffectPreviewTests`、`GroupEffectPreviewTests`、`EffectPreviewFrameTests`。
   **新效果要縮得小、接得起來。** 參數裡的長度標 `Geometric`；寫死在算法裡、以像素計的東西（鄰格的差、雜訊的顆粒、固定的位移）自己乘上 `ctx.Scale`，不然縮小的預覽會比正式的重好幾倍。圖樣從 `ctx.PatternOrigin` 長出來（釘在圖層上，整層就是一個物件時釘在物件上），畫布的邊看 `ctx.Canvas`（圖層搬動過、裁切過就不是從 (0,0) 起），都用 `ctx.Region` 換算；不要拿「算的那一塊」的角落當原點，只補一小塊時才跟旁邊接得起來。貼著畫布邊的那一側不算物件的邊的（羽化、內光暈沒勾「畫布邊緣」時）標 `SparesCanvasEdge`，內容搬到、搬離畫布邊時那幾格才會重算。標髒「整張畫布」等於整層換過樣子，伸出畫布的那一截會一起重算，不必自己算多大。長度不要自己訂上限，要擋壞檔案就用 `EffectMath.MaxLength`：快速模式的輸出會把長度放大好幾倍，撞到上限就比畫布上看到的細（守門：`FastModeOutputTests`）。守門：`WholeEffectPreviewTests` 對每一個登錄的效果都量、`EffectPlacementTests`。
   **效果要把 `ctx.Dst` 寫滿**：配置時不清零，透明的像素也要寫 0。**裡面要用的大塊暫存跟 `ScratchArrays` 借，不要 `new`**（一張預覽要好幾塊、一塊好幾 MB，拖滑桿時每張都新配的話，垃圾回收會讓整個程式一頓一頓）：`Render` 結束就全部收回去，不必自己還，也不能留著。只套在選取裡的效果只算選取碰得到的那幾格，其餘直接共用底圖的格子。守門：`EffectShortcutTests`、`EffectPreviewTests`。
   **只換疊法用 `InvalidateAppearance`**（不透明度、混合模式、顯示、遮色片、順序）：效果吃的是圖層內容，不必重算。守門：`LayerAppearanceTests`。反過來，整份文件一起變（翻轉、旋轉、裁切、縮放）時每個節點的 `FxCache` 都要標髒，**群組也是** —— 子層自己沒有效果，就沒有別人會標它。守門：`GroupEffectTests`。
   **會用 `StrokeBuffer` 的工具，`Begin` 之前先 `SettleLinger`**：上一筆可能還靠餘暉撐著，直接收掉會從畫面上閃掉。守門：`StrokeSettleTests`。
8. **「內容範圍」不能只信 em box，要含實際著墨。** 字面超出行高的字型、重音、外框都會超出排版框（`TextElement.Bounds` = 排版框 ∪ 著墨框）。
9. **效果、調整、物件都是不可變 record。** 改參數用 `with`；參數描述在 `ParamDef`／`SliderParam`，像素長度的參數標 `Geometric = true`（縮放時才會跟著縮）。
   調整預設是 Skia 色彩濾鏡；濾鏡表達不了的（3D LUT）標 `RequiresPixelPath = true` 並實作 `ApplyPixels`，合成器與破壞性套用走像素路徑。畫面有 GPU 時改用 shader 查表（`GpuLayerRenderer.Lut`），照 `ApplyPixels` 同一套整數捨入、逐通道最多差 1，**改了一邊就要改另一邊**；表的貼圖認 `Lut3D` 實例，拖強度不重傳。沒有 GPU 時（runtime shader 在 raster surface 上會直接中止）把離屏讀回來呼叫 `ApplyPixels`，不必為它退回合成器。守門：`GpuMatchesCompositorTests`、`PsdPreviewFallbackTests`、`DrawFrameTests`，真的 GPU 由 CI 的 `PerfBench --gpu` 對照每一套內建預設集與隨機的表。參數之外的大塊資料走 `SaveData`（.mpp 的 `AdjustmentData`、效果堆疊的 `data`）。
10. **`.psd` 匯出以「Photoshop 裡還能改」為準。** `PsdFormat.Save` 是 `Load` 的反向：文字寫 `TySh`、效果寫 `lfx2`、調整寫參數區塊，鍵與單位照讀取端；對不上的效果整層烙成像素並回報 warnings，不准悄悄少一條效果。守門：`PsdSaveTests`（寫出再讀回）。`.pdn` 匯出只寫單一圖層（paint.net 沒有群組／文字／效果，逐層搬只會得到烙死的像素），物件圖照 paint.net 5.1 真檔逐欄位寫，改欄位前先用真檔傾印對照；守門：`PdnSaveTests`。
11. **`.mpp` 向後相容。** 加欄位要 bump `MppFormat.FormatVersion`、舊檔照讀、新檔在舊版開得起來或明確拒絕。每次改格式都要有 `MppFormatTests`。
    圖層像素、原始來源、遮罩與匯出的 PNG 都由 `IO/ParallelPng` 寫：影像橫切成條、各條自己壓，接起來仍是標準 PNG，所以不必升版本、舊版照樣打得開。切法記在私有的輔助塊 `mpTS`，開檔照著平行解；檔案有任何一點對不上就整張交給 Skia 解，寫的時候接不起來也整張退回 Skia 編。守門：`ParallelPngTests`（來回一趟逐位元相同、匯出的檔不比 Skia 預設參數大超過 2%）、`MppPixelsTests`。
12. **Skia 物件的生命週期要明確。** `SKImage`／`SKBitmap`／`SKPath` 誰擁有誰釋放寫在註解裡；多份物件共用同一張 `SKImage` 時（`LayerPixelSource.Rebased`），只有一個擁有者，其餘 `Detach()`。合成執行緒可能在物件釋放後才畫到它，尺寸類屬性建構時就快取。GPU 上的東西只能在 render thread 放：畫布從介面執行緒拆下來時 `GpuLayerRenderer.Dispose` 只留個話，下次畫之前才放。離開鎖之後還要讀原始像素的（存檔、匯出）先 `LayerPixelSource.HoldPixels()` 再進鎖抓來源：期間被丟掉的來源延後到沒人用了才釋放。守門：`MppPixelsTests`。
13. **漸層與兩色之間的過渡在 OKLab 內插（`Adjustments/OkLab`），alpha 線性。** `GradientStops.ColorAt`、文字漸層都走它；Skia 的著色器只會在 sRGB 內插，要餵它一串 OKLab 取好的中間色（`OkLab.Ramp`）。像素合成（不透明度、圖層混合）仍是 premul sRGB，不要改。刻意不做的：`.psd` 匯出的漸層節點照寫，Photoshop 端會用它自己的內插，中段會略有差異。守門：`OkLabGradientTests`。
14. **像素圖放大走 `ResampleMode.PixelArt`（`Documents/PixelArtScale`，Scale2x／3x）**：只用輸入裡有的顏色、把樓梯削成斜線；先疊 2×／3× 到不小於目標，整數倍時直接搬、不再重取樣。有原始高清來源的圖層不走它（從原圖重畫更準）。守門：`PixelArtScaleTests`。
15. **色彩：進出都對齊 sRGB，中間不做色彩管理。** 匯入時解碼目標指定 `SKColorSpace.CreateSrgb()`，帶 ICC 的檔案（P3 截圖、Adobe RGB 相片）由 codec 轉成 sRGB，不指定會照數值搬、整張偏淡；JPEG 匯出用 4:4:4（`SKJpegEncoderDownsample.Downsample444`），預設 4:2:0 會把紅字邊緣糊成粉紅。刻意不做的：合成與效果在 sRGB gamma 空間算（與 paint.net、Photoshop 預設一致，改成線性會讓所有既有文件變色）；顯示端不做螢幕設定檔管理（paint.net 也沒有）。Skia 不認得的格式走 Windows 的解碼器（`IO/WicCodec`，再不行試 `TgaCodec`），那條路不套 ICC、不看 EXIF 方向；新增影像副檔名只改 `ImageCodec.Extensions`（守門：`ExtraImageFormatTests`）。`.psd` 的內嵌 ICC（影像資源 1039）也要套（Adobe RGB／P3 的檔案不轉會整張偏淡）；解析不了的設定檔當成沒有，不能讓匯入炸掉。16 位元 `.psd` 降成 8 位元走有序抖色（Bayer 8×8，同 Photoshop 轉 8 位元的預設），直接四捨五入會讓平滑漸層出色帶。守門：`ColorAccuracyTests`、`PsdColorTests`。
    **天花板是刻意的**：tile 是 8 位元 BGRA premul，不做 16 位元／FP32 管線、不做 CMYK、不做 HDR。輸出是 8 位元的 PNG／JPEG，換來的是小上四倍的記憶體與簡單的合成器。天花板以下該準的要準。
16. **出血與安全框是輔助線，不是像素。** `Document.Print`（`Documents/PrintSpec`）只有兩個數字：出血、安全距離（公釐）。**畫布本身就是含出血的尺寸**，裁切線＝畫布往內縮一個出血、安全框＝再往內縮安全距離 —— 刻意不存「裁切尺寸」，存了就會有「規格與畫布對不上」的狀態要處理。`Document.Dpi` 講的是輸出的那張圖，公釐換成畫布座標一律用 `CanvasDpi`（快速模式的畫布是縮小的）。輔助線只由 `CanvasDrawOperation` 畫在畫面上，**任何輸出路徑都不能有它**（守門：`PrintSpecTests.匯出不含輔助線`）。送印檢查（`Documents/PrintCheck`）對應印刷廠的兩條規則：出血環不能有透明像素、圖文不能超出安全框；「圖文」的判準是「內容沒蓋滿畫布的圖層」，滿版底圖本來就該延伸到出血，不該被警告。守門：`PrintSpecTests`、`PrintCheckTests`。
17. **畫布外的像素是一等公民。** 圖層可以持有畫布外的像素（放大、平移出去的部分），選取卻永遠夾在畫布內 —— 兩者交會的地方要明確處理：清除（Delete）沿選取貼到的畫布邊往外延伸（`EditCommands.ReadCoverageRow`，沒有選取＝整層含畫布外）；翻轉與旋轉整格搬 tile、圖層位移照畫布映射（`GeometryTransform`），畫布外的內容、遮色片、效果遮罩與它的錨點一起轉，不裁掉；效果「限套用當時的選取」遇到全選就當整層、不帶遮罩（`LayerEffect.CreateFor` 是唯一入口）。效果遮罩釘在**圖層**上（`LayerEffect.MaskAnchor`＝建立當時的圖層位移），不是釘在畫布上，圖層平移遮罩跟著內容走；位移併進像素時（縮放）錨點要先扣掉它。守門：`EraseBeyondCanvasTests`、`EffectMaskAnchorTests`、`GeometryTileTests`、`ContentSwapTests`。
18. **選取類工具選的是畫面上看到的樣子。** 魔術棒、物件選取讀 `DisplaySurface`（效果堆疊算好的那份，先 `RenderLayerNow`），不是基底像素；會寫回基底像素的工具（油漆桶）才讀基底。守門：`RenderedSelectionTests`。
19. **undo 步驟握著的東西，別的路徑不能先釋放。** 圖層、原始高清來源都可能被某一步握著等 undo／redo 放回來：`RasterLayer.SetPixelSource`／`ValidPixelSource` 只換不釋放（沒人握著的交給 GC）；會釋放圖層的 `ActionHistoryEntry` 用 `onDispose(undone)` 分辨兩種丟法 —— 「新增」類只在已復原（redo 被清掉）時釋放，「刪除」類只在未復原（太舊被淘汰）時釋放，不能只看 `layer.Document == null`。Undo／Redo 做成功才移出堆疊，`CompositeHistoryEntry` 中途失敗會退回已做的子步驟。握著圖層、整片表面或選取遮罩的步驟要回報 `memoryCost(undone)`，只算不在文件上的那一份；共用的 tile 由持有者平分（`Tile.CostShare`），不重複計價。守門：`UndoOwnershipTests`、`MemoryFootprintTests`。
20. **寫使用者的檔案一律 `IO/AtomicFile.Write`**（寫到同資料夾暫存檔，成功才蓋過去）；直接 `File.Create` 會先清空舊檔，寫到一半失敗專案就沒了。守門：`AtomicFileTests`。
21. **選取（`SelectionMask`）建好就不再改。** 要改就算一份新的（寫它的遮罩會丟例外）：沒變的格在新舊兩份、復原紀錄、效果遮罩之間共用，而且任何執行緒不取鎖就在讀。搬選取、拉把手的途中只發布 `EditorSession.SelectionPreview`（手勢開始那份＋矩陣），放開才一次變形到位、記一步 undo —— 每一步都重算的話，相片上的魔術棒選取一步要 0.4 秒。守門：`SelectionMaskTests`、`SelectionGestureTests`、`FloodFillReferenceTests`。
    **選取在畫面上的樣子（螞蟻線、淡藍底、形狀預覽的裁切）只走 `Rendering/SelectionOverlay`**：以螢幕解析度算成一張影像，視埠或選取變了才重算。不要把選取描成路徑，零碎的選取有幾十萬個轉角，留在畫面上每一幀光重描就要 60 ms 以上。條紋是斜的，往「/」走的邊跟它平行、會整段同色一起閃，那幾格換成反方向的條紋（`SelectionRaster.SlashCells`）；矩形的邊永遠不換。守門：`SelectionRasterTests`、`SelectionOverlayTests`、`PerfBench --gpu`。
    **算很久的事走 `EditorSession.RunInBackground`**（App 接上進度視窗；沒接就當場做完）：鎖內只借走 tile，算完才回介面執行緒換上結果。還沒落地就復原＝取消它（工作要收 `CancellationToken`）；重做與歷史跳轉在它落地前一律不做，不然退回去的步驟會跟著重做一起被清掉、再也回不來。物件選取是第一個，守門：`GrabCutTests`、`BackgroundJobInputTests`。
22. **自動對位（`Tools/AutoAlign*`）寧可說找不到，也不能放錯。** 下面那層還留著原圖（`LayerPixelSource`）就照它的矩陣擺，影像只用來確認；沒有才在看得見的合成上搜（邊緣方向的相關 → 逐層收斂，還在大步移動的不採信），合成上認不出來最後才到原圖上搜。同一張圖有兩份時對最上面那份，它有沒有留原圖都一樣。及格線 `AutoAlignSolver.Needed` 是拿互不相干的圖兩兩量出來的，要動它、動比對的東西都得重量一次。浮動內容只換 `TargetRect`、不記 undo；圖層走 `SessionTransforms.TransformOnce`：一步 undo、原圖留著，還框在舊位置的選取一起收掉。守門：`AutoAlignTests`。
23. **複製、貼上、落地都不讓介面等像素。** 按下複製只拍 `CopySnapshot`（鎖內只抄引用，群組與效果也不在鎖內合成），畫影像、鋪 DIB、壓 PNG 全在背景；本程式裡貼上直接拿留著的那份（`ClipboardImage.OwnCopy`），不等系統剪貼簿，但別的程式之後放了新東西就一定用別人的。照選取抄像素只有 `Tiles/MaskedCopy` 一條路；整張影像要給好幾個人用走 `Tiles/SharedPixels`（同一塊像素、各拿各的 `SKImage`），不要複製。
    放上系統剪貼簿的每一步都接在背景做，不繞回介面執行緒：關程式時訊息迴圈已經停了，排回去的事不會跑。`Program.Main` 等它全部放好才結束（PNG 也要等，少了它透明的地方重開後貼上是白底），等之前先 `SingleInstance.Stop()`，不然這幾秒點開的檔案沒有人會開。超過 0.3 秒還沒放好要講一聲，那時系統剪貼簿上還是上一次的內容。Win32 剪貼簿只從 `Platform/SystemClipboard` 碰，測試一律換成假的。
    浮動內容拖曳中圖層像素沒變，只准 `InvalidateComposite`。剛貼上、手勢一放開就先在背景算落地（`FloatingEditor.Landing.cs`），要用之前逐項比對輸入有沒有變，不靠別人記得來通知；落地與取消都只動真的有變的格。
    **貼上的內容落地後不留選取框**（paint.net 會留，刻意不照做）：留著的話，接著畫圖、套效果、換圖層拖曳都被它框住，要先點一下空白處才正常。取消與復原把貼上之前的選取還回去。對選取範圍動手的指令（複製、剪下、填滿、反轉、裁切）用 `CommitFloating(keepPastedSelection: true)` 留著框，不然會變成動到整層；還浮動著就按 Delete 是丟掉貼上的那塊。守門：`ClipboardOpsTests`、`CopySnapshotTests`、`MaskedCopyTests`、`SharedPixelsTests`、`FloatingLandingTests`、`ClipboardImageTests`、`SingleInstanceTests`。

### UI 一致性

- **對照物是 paint.net（與其開源複刻 Pinta）。** 拿不定行為時先看它們怎麼做；刻意不採納的要寫下原因。
- **動畫時長只從 `Controls/Motion.cs` 拿**：Quick 100ms（退場、按壓）、Base 160ms（進場、狀態）、Move 200ms（FLIP）、Emphasis 240ms（toast）；進場 CubicEaseOut、退場 CubicEaseIn。不要寫死毫秒數。**動畫只用來交代「東西從哪來、到哪去」**（圖層補位、指示器滑動、視窗與彈出層進退場）；hover／focus 的顏色過渡一律 Quick；清單列與選單項的高亮不過渡；按壓不縮放、選中不放大；彈出層只做淡入＋4px 位移；最頻繁的動作（換工具、換分頁）不讓使用者等動畫。長 toast 換行並延長停留，不用跑馬燈。
- **滾輪往上＝數值變小**（與拉條方向一致）；**拉條雙擊＝回預設值**；**彈出層一律置頂**。
- **拖曳中的指標移動每幀才交給手勢一次**（`CanvasView.Pointer`）：來一個處理一個的話，介面卡過一下之後積下來的事件會讓它繼續卡。放開、捕獲被收走之前先 `FlushMoves()`。工具預設只看最後位置；每個中間點都要吃的（筆刷類、套索）覆寫 `ITool.OnPointerMoves`，整批只拿一次鎖、只標一次髒。**例外不能穿出每幀的回呼**（Avalonia 從此不再排下一輪繪製，整個視窗停住）：`FlushMoves` 接住工具的例外，丟回事件迴圈交給 `CrashLog`。守門：`PointerBatchTests`、`CanvasPointerTests`。
- **選單子清單點開後滑鼠移出不自動關**；按鈕下拉用 `ClickSubmenuMenuFlyout`。
- **圖層面板的拖曳手勢**：直接拖＝搬圖層；**按住 Alt 拖＝把那一層的效果複製到落點圖層（疊加），再加 Shift＝取代**（Alt 在這個 App 一律是「複製」，同畫布上的 Alt 拖曳複製）。來源永遠保留自己的效果，複本拿新的 `Id`（兩層之後各改各的）。Alt 按下時要把 PointerPressed 吃掉、不讓 `ListBox` 動到選取 —— 不然 Alt+Shift 會被當成連選，把落點那一列也拖進來而失效。落點框走 `DragOverlay` 上的覆疊 Border，**不要去改 `ListBoxItem.Background`** —— 那個屬性當時有 160ms 漸變（現已拿掉），掃過一串列會留下一整排還在褪色的殘影（2026-09-07 回報「一堆圖層都會變成紫色」）。拖曳中角標與落點框就是「放開會發生什麼」的唯一真相，判斷用畫面上最後顯示的狀態，不是放開滑鼠那一刻的按鍵。守門：`LayersPanelEffectDragTests`、`EffectCopyBetweenLayersTests`。
- **文字精簡繁中**：選單、toast、對話框都是一句話講完，技術詞（PNG、GPU）保留原文。
- **每個會改文件的入口先落地進行中的編輯**：選單走 `MainWindow.RunCommand`／`CommitPending`，圖層面板走 `LayersPanel.CommitPending`（做完才收的話，浮動內容落地時圖層已經不在了）。畫布上拖到一半的手勢也是（`CanvasView.FinishGestures`）：滑鼠還沒放開就按旋轉，那一筆不先落地就會不見；拖著文字時按 Delete，物件先被刪掉，下一次移動就找不到它。離開移動工具的落地守在 `EditorSession.ActiveTool`（切回分頁時換工具也會走到，不能只看按了哪個按鈕）；關檔前問 `OpenDocument.HasUnsavedChanges()` 而不是 `IsDirty`（還沒落地的變形不在歷史裡）。守門：`LayersPanelPendingEditTests`、`CanvasGestureTests`、`CanvasPointerTests`、`DeferredStampTests`、`OpenDocumentTests`。
- **背景作業期間的操作由 `ProgressDialog` 一處擋掉**（每個視窗的按下、滾輪、按鍵、雙擊、選單項目）：進度視窗 150ms 後才出來，而且只停得住它的主人，浮動面板與屬性視窗照樣點得到。不是從滑鼠鍵盤進來的入口（拖放檔案、存檔、自動備份、歷史面板換選取）自己看 `IsRunning`。守門：`ProgressDialogTests`、`BackgroundJobInputTests`。
- **開檔與匯入的讀檔、解碼一律在背景**（`MainWindow.OpenFile`），介面執行緒只掛上做好的結果；開檔排隊一次一個，期間關分頁也要擋（同樣看 `ProgressDialog.IsRunning`）。匯入圖層拆成 `ImageCommands.BuildImageLayer`（背景）與 `AttachImageLayer`（一步 undo）。守門：`ImageCommandTests`。
- **存檔不擋手。** `OpenDocument.SaveAsync` 當場拍下 `MppFormat.Capture`（鎖內只加引用，幾毫秒），寫檔在背景、只借少數核心，途中照常可以畫，畫下去的不算在這次裡。接著就要關掉文件的（`SaveAsync(closing: true)`、關分頁、`ClosingFlow`）才等它寫完，等的時候擋著不給改。守門：`OpenDocumentTests`、`MppPixelsTests`。
- **自動備份在 `Services/Recovery`**（`MainWindow.Recovery`）：有變動的文件每三分鐘存一份到 `%AppData%\MinePainter\Recovery`，存檔、關分頁、正常關閉時刪掉；啟動時還在＝上次沒正常關閉，開回來並 `MarkUnsaved`。存的時候使用者正在畫：`MppFormat.Save(background: true)` 只借四分之一的核心，也不合成縮圖。
- **關主視窗前的詢問收在 `Views/ClosingFlow`**：漏問一份，那份會連同它的自動備份一起消失。拿到 `_openGate`（開到一半、復原到一半的都掛好了）才開始問，關掉之前不還；每答一份就重新看還有誰沒存，不要先拍一份清單；「問過了」只在呼叫 `Close()` 的那一下算數，被子視窗擋下來就重新問。守門：`ClosingFlowTests`。
- **使用者設定都在 `Services/AppSettings`**，改完 `Save()`；不要各自存檔。
- **回饋用 toast（`Toasts.Show`）**，不用 MessageBox；會擋住流程的才開對話框。
- **快速模式要「能做就做」**：使用者在代理畫布上的每個操作，輸出時都應該拿到原始解析度的結果（見鐵律 5）；做不到的操作要在 UI 上講清楚（`WarnIfPixelToolInFastMode`）。

### 程式碼風格

- 格式由 `.editorconfig` 定：4 空格、UTF-8、檔案範圍命名空間、私有欄位 `_camelCase`。
- `Nullable` 開、`ImplicitUsings` 開、`LangVersion latest`。型別能 `sealed` 就 `sealed`，不可變資料用 `record`。
- **建置零警告**（`TreatWarningsAsErrors` 在 `Directory.Build.props`）。過時 API 要換掉，不是壓掉。
- **註解寫繁中，講「為什麼」不講「做什麼」**：每個公開型別／方法有 `<summary>`；踩過的雷寫在出事的那一行旁邊（含日期與使用者回報的原話更好）。程式碼本身講得清楚的不重複。
- 不留 `TODO`／`FIXME`：要做就做，不做就開 issue。
- 一個檔案一個主要型別；新功能的邏輯放 Core 指令或獨立的 View／Service，不要往 `MainWindow` 裡堆。`MainWindow` 已按職責拆成 partial 檔：`MainWindow.axaml.cs` 只留欄位、建構子、工具切換與 `RefreshUiState`；選單各一檔（`FileMenu`／`EditMenu`／`ImageMenu`／`EffectsMenu`／`LayersMenu`／`ViewMenu`）、`OpenFile` 開檔與匯入、`Tabs` 文件分頁、`DragDrop` 拖放、`ToolOptions`／`TextOptions` 工具列選項、`Shortcuts`、`Settings`、`Update`、`Panels` 浮動面板、`CanvasTextEdit` 畫布內文字編輯、`Debug` 除錯種子與計時。新的選單項目或工具列群組放進對應的 partial；沒有對應的就開新 partial，單檔不要超過 700 行。
- 路徑含中文（`桌面`）：跑 `.bat` 用 PowerShell 並設 `$env:CI="true"` 跳過 `pause`；PowerShell 腳本存成含 BOM 的 UTF-8。

### 測試規範

- **每個功能、每個修掉的 bug 都要有守門測試**，放在最貼近行為的測試檔；名稱直接寫行為（中文或 `Subject_Behavior` 都可，但要讓人一眼看懂失敗的是什麼），Assert 的訊息寫「這代表什麼壞了」。
- **Core 測試不碰 GUI**：用 `EditorSession`＋指令重現使用者流程，驗輸出像素（`OutputRender.Render`、`ImageCommands.ReadRegion`）。像素比對用容許值與統計（銳利像素比例、半透明像素數），不要逐像素相等。
- **App 測試走 Avalonia.Headless**（`[AvaloniaFact]`，`TestApp` 只載 FluentTheme），合成的滑鼠鍵盤只進 headless 視窗。**絕對不對使用者的桌面注入輸入、不搶焦點**；要看真的畫面只用被動截圖。
- 需要外部資源的測試（模型、API Key）用環境變數開關（`MINEPAINTER_TEST_MODELS`），沒設就跳過或走本機替代，CI 上一定要能跑。
- 偶發失敗不是「再跑一次」：效果快取、合成器都是多執行緒，偶發＝競態，找到根因（`RenderLayerNow` 等 worker 的那類修法）。
- **commit 前 `dotnet test MinePainter.sln` 全綠、建置零警告。** CI 跑同一組：每次 push 到 `main` 或 `perf/**` 分支、每個 PR 都跑（`.github/workflows/ci.yml`）；大改動先推 `perf/**` 讓 GitHub 跑完整測試，綠了才進 `main`，不必佔用自己的電腦。發版前 `release.yml` 再跑一次。

### 除錯鉤子

環境變數 `MINEPAINTER_DEBUG_*` 只在開發用，程式碼裡要註明用途：
`PERF`／`PERF_CYCLE`／`PERF_BENCH`（效能記錄）、`PERF_FRAMES=<檔案>`（每秒記畫布幀成本：fps、等文件鎖、整幀毫秒、GPU／tile 路徑、合成器格數；搭配 `PERF_STRESS=zoom|drag` 用視口與移動工具 API 連續施壓，不注入輸入）、`OPEN_MODE=full|fast`（開大檔時替使用者選解析度模式，離螢幕驗證沒人能按對話框）、`OFFSCREEN`（離螢幕啟動供截圖）、`EFFECT`（直接開某個效果／模式）、`OVERLAY`、`HIDECANVAS`、`MENU_CYCLE`、`TEXTFX`、`TEXTBENCH`、`FONTCACHE`、`STREAMFONT`、`NOFALLBACK`、`NOTOUI`、`NOANIM`、`SPLASH_HOLD`、`PRESETS`／`PRESETS_DIR`／`PRESETS_DROP`／`PRESETS_EDIT`。
離螢幕驗證程序的單一實例名字含 `|debug`，不會接走使用者正在用的實例。

### 效能量測

8000×4501 的整套量測是 `tests/MinePainter.Core.Tests/Perf/LargeImagePerf*.cs`，平常不跑（設了 `MINEPAINTER_PERF_OUT` 才量，開關寫在檔頭）。要量就在 GitHub 上跑，不要佔用自己的電腦：Actions →「大圖效能量測」→ 選分支、`base` 填要比的 commit，結果並排列在 Summary；只有同一輪的兩欄能比。改了效能就附上前後數字，新的慢操作先加一項量測再改。

### 流程

- **每個功能做完就 commit + push**，不累積。commit message 繁中、Conventional Commits 前綴（`feat` `fix` `refactor` `perf` `chore`），第一行講使用者看得到的結果，內文講為什麼與怎麼做。
- 發版：`release.bat x.y.z`（會擋未 commit 的變更）→ Actions 跑測試、`publish.bat sc`／`fd`、建 Release。Release 說明先「### 這一版」列變更（使用者角度），最後保留「### 下載哪一個？」兩行；沒有 `gh` 的機器用 REST API PATCH `body`。
- 使用者平常跑的是 `dist\` 的發佈版：改完 Core／App 要重新 `publish.bat` 或發版才看得到。
- `dist/`、`bin/`、`obj/`、`.claude/`、AOT 產出的原生 DLL 不進版控（見 `.gitignore`）。

## 授權

[MIT](LICENSE)。內嵌的 Noto Sans TC 字型是 SIL OFL 1.1；YouTube 縮圖預覽的週邊縮圖屬各頻道所有，只作版面佔位，不在 MIT 範圍內。
