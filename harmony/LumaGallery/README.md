# LumaCraft 相册（HarmonyOS · LumaGallery）

> 独立 DevEco Studio Stage 工程 · bundleName `com.lumacraft.gallery`
> 与 `harmony/LumaCamera`（`com.lumacraft.camera`）构成「相机 + 相册」两个可独立安装的应用。
> API 目标：HarmonyOS NEXT 5.0.0(12) 及以上（DevEco Studio 5.0+）。

## 1. 功能概览

| Tab / 页面 | 能力 |
| --- | --- |
| 照片 | 时间线网格（Grid + LazyForEach、cachedCount 18、分页 100）、全部/图片/视频/收藏筛选、双指 2–5 列缩放并持久化、长按多选、全选、删除、2/4 张对比、批量导出入口 |
| 相册 | 用户相册与系统相册（PhotoAccessHelper.getAlbums）、收藏/视频/全部照片系统相册、整理扫描产生的事件相册、相册详情分页 |
| 搜索 | 本地文件名搜索（250ms 防抖、旧查询取消、分页扫描上限 2000/结果 300）、类型/收藏筛选、最近搜索持久化；不搜索画面语义 |
| 整理 | 端侧扫描（进度、可取消）、近重复分组（标记最佳）、模糊废片、旧截图、大视频建议、批量选择删除、结果缓存 |
| 我的 | 本地相册·无账号、存储统计、五主题 + 六强调色即时切换、网格列数、默认导出格式/质量、清除整理缓存、隐私/关于、回收站不可用说明 |
| 查看器 | 大图采样显示（最长边 2048）、双指缩放、双击缩放、拖动、左右滑动切换、信息面板、编辑入口、删除 |
| 编辑 | 9 工具：滤镜（30 项标准目录/29 款风格、10 分类、收藏、长按收藏）、三向 Lift/Gamma/Gain 色轮、专业调色 11 参数、亮度/RGB/R/G/B 曲线、Log 近似还原（S-Log3/V-Log/LogC/HLG）、径向/线性/范围局部遮罩、端侧启发式 AutoGrade、轻量人像 Beautify、信息/复制；撤销重做、按住看原图、分屏对比、150ms 防抖、预览采样 + 高清导出 |
| 对比 | 2 张 1×2 / 4 张 2×2、同步缩放/平移、独立 loading/error/retry、适应/1:1、双击 2.5× |
| 批量导出 | 1–300 张图片、滤镜/强度/尺寸/格式/质量/逐张自动调色、顺序处理、进度与取消、按 50 个分组系统确认保存、失败汇总 |
| 互通 | 相册首页「相机」按钮显式打开 LumaCamera；接收相机 `want.uri` 回传的照片 URI 并直接打开查看器 |

智能整理、AutoGrade 与全部调色/局部/美化处理均在端侧完成，不上传原图，不依赖 GMS / ML Kit / Google Play Services / Python。

## 2. 工程结构

```
harmony/LumaGallery/
├── AppScope/
│   ├── app.json5                       # bundleName / 版本 / 应用图标与名称
│   └── resources/base/{element,media}  # 应用级字符串与占位图标
├── build-profile.json5                 # 5.0.0(12) / HarmonyOS / strictMode
├── hvigorfile.ts                       # appTasks
├── oh-package.json5
├── entry/
│   ├── build-profile.json5             # stageMode，release 关闭混淆
│   ├── hvigorfile.ts                   # hapTasks
│   ├── oh-package.json5
│   └── src/main/
│       ├── module.json5                # EntryAbility + home skill + 权限 + 备份扩展
│       ├── ets/
│       │   ├── entryability/EntryAbility.ets
│       │   ├── entrybackupability/EntryBackupAbility.ets
│       │   ├── pages/
│       │   │   ├── Index.ets           # 权限门禁 + 5 Tabs + 安全区 + 相机入口
│       │   │   ├── ViewerPage.ets      # 查看器
│       │   │   ├── EditorPage.ets      # 9 工具编辑器 + 撤销/重做 + 高清导出
│       │   │   ├── AlbumPage.ets       # 相册/事件详情
│       │   │   ├── ComparePage.ets     # 2/4 图对比（1×2 / 2×2）
│       │   │   └── BatchPage.ets       # 批量导出进度/取消/结果
│       │   ├── components/
│       │   │   ├── PhotoTab.ets        # 照片网格（Grid + LazyForEach）
│       │   │   ├── AlbumsTab.ets       # 相册卡片
│       │   │   ├── SearchTab.ets       # 本地文件名搜索
│       │   │   ├── OrganizeTab.ets     # 整理页
│       │   │   ├── MeTab.ets           # 我的/主题/设置
│       │   │   ├── CurveChart.ets      # 曲线编辑（Polyline + 控制点）
│       │   │   ├── ColorWheelPad.ets   # 三向色轮单个轮盘
│       │   │   ├── PermissionGuide.ets # 权限被拒引导
│       │   │   ├── EmptyStateView.ets
│       │   │   └── MediaDataSource.ets # LazyForEach 数据源
│       │   └── common/
│       │       ├── MediaLib.ets        # PhotoAccessHelper 查询/相册/删除/保存/采样解码/批量保存
│       │       ├── Lut.ets             # .cube 解析 + 三线性插值 + 30 项标准目录/29 款风格
│       │       ├── Grading.ets         # 调色/色轮/曲线/Log/局部/美化渲染管线
│       │       ├── AutoGrade.ets       # 端侧启发式分析 → 最多 3 条建议
│       │       ├── Renderer.ets        # 单张渲染/编码/写临时文件（预览与批量共用）
│       │       ├── Settings.ets        # Preferences：主题/强调色/列数/导出/最近搜索/LUT 收藏
│       │       ├── Theme.ets           # 五主题 + 六强调色 + 语义令牌
│       │       ├── SafeArea.ets        # 状态栏/挖孔/手势条 inset
│       │       ├── SelectionBridge.ets # 多选 → 对比/批量桥接
│       │       ├── Organizer.ets       # dHash / 模糊 / 截图 / 事件聚类 / 缓存
│       │       ├── Interop.ets         # want 打开 com.lumacraft.camera、事件约定
│       │       ├── Types.ets           # 领域模型与扫描参数
│       │       ├── Async.ets           # 取消令牌、超时、错误描述
│       │       ├── ViewerBridge.ets    # 网格 → 查看器的进程内桥接
│       │       ├── Format.ets / Toast.ets / Logger.ets
│       └── resources/
│           ├── base/{element,media,profile}
│           ├── dark/element
│           ├── zh_CN/element
│           └── en_US/element
├── scripts/
│   ├── gen-placeholder-icons.mjs       # 生成占位 PNG（Node 标准库，可复现）
│   └── check-structure.mjs             # 静态结构自查（非 ArkTS 编译器）
└── README.md
```

## 3. 构建与运行

本仓库构建机使用 `.buildtools/harmony/command-line-tools` 实际构建过 unsigned HAP；
未进行真机运行与签名安装。以下为交付后的标准步骤：

1. 用 DevEco Studio 5.0+（API 12 SDK）打开 `harmony/LumaGallery`（不是仓库根目录）。
2. `File > Project Structure > Signing Configs` 勾选自动签名（工程内 `signingConfigs` 为空，需要 DevEco 生成调试/发布证书）。
3. 等待 ohpm 同步（根 `oh-package.json5` 的 hypium/hamock 为模板测试依赖，未启用测试目标，可按需移除）。
4. 选择 `entry` 模块与真机/模拟器运行。
5. 首次启动请求「照片和视频」读取权限；拒绝时进入引导页，可重新申请或按页面提示到系统设置手动开启。
6. 另行安装 `harmony/LumaCamera` 后，相册首页「相机」按钮可用。

仓库内纯逻辑/一致性检查（Node，无 Python）：

```powershell
node harmony/scripts/recipe-roundtrip-test.mjs       # 配方 v1 编解码/迁移/校验
node harmony/scripts/camera-capabilities-test.mjs    # 48MP 预算与 1:1 档位
node harmony/scripts/check-i18n.mjs                  # base/zh_CN/en_US 资源键一致性
```

资源可复现生成：

```bash
node scripts/gen-placeholder-icons.mjs
node scripts/check-structure.mjs
```

`check-structure.mjs` 会校验 JSON 可解析、资源引用、相对导入与导出符号、页面清单、括号平衡、`any/unknown`、`@Builder` 链式属性等；它**不能替代 DevEco 的 ArkTS 编译**。

## 4. 权限与隐私

`entry/src/main/module.json5` 声明：

| 权限 | 用途 | 运行时是否请求 |
| --- | --- | --- |
| `ohos.permission.READ_IMAGEVIDEO` | 读取媒体库，生成时间线/相册/整理结果 | 是（首次启动与引导页重试） |
| `ohos.permission.CAMERA` | 按任务/实施计划预留应用内拍摄；当前拍摄由独立 LumaCamera 完成 | 否 |
| `ohos.permission.MICROPHONE` | 按实施计划预留后续应用内视频录音 | 否 |
| `ohos.permission.WRITE_IMAGEVIDEO` | 删除所选媒体（移入系统回收站） | 仅在用户确认删除时按需请求 |

- `READ_IMAGEVIDEO` / `WRITE_IMAGEVIDEO` 按 HarmonyOS 文档属于受限开放能力，通常需要在签名 ACL 中开通并经 AGC 审批；未开通时读取/删除会返回可读错误，应用不会崩溃；
- LUT 副本保存使用 ArkUI 安全控件 `SaveButton` 的一次性授权，不依赖 `WRITE_IMAGEVIDEO`；
- 删除使用 `MediaAssetChangeRequest.deleteAssets`（API 11+，移入回收站），应用自身另有确认弹窗；
- 整理缓存只包含 URI/分数/时间，不复制原图；
- 所有图片读取、哈希、模糊与事件聚类均在本机完成，不上传。

如果上架审核要求最小权限，可移除未使用的 `CAMERA`、`MICROPHONE` 声明（当前功能不依赖它们）。

## 5. 关键实现说明

### 5.1 媒体库访问（MediaLib）

- `getPhotoAccessHelper(context)` 统一封装；URI 直接交给 `fileIo.open`，不转沙箱路径；
- 查询按 `limit/offset` 分页（每页 ≤500，页面默认 100），只取元数据，LazyForEach 按需渲染；
- 读取列：URI、DISPLAY_NAME、PHOTO_TYPE、SIZE、DATE_ADDED、DURATION、WIDTH、HEIGHT、FAVORITE（HarmonyOS 枚举值为 `is_favorite`）；
- 相册列表通过 `getAlbums(USER, USER_GENERIC)` 与 `getAlbums(SYSTEM, ANY)` 获取；相册内媒体通过 `Album.getAssets` 分页查询；
- DATE_ADDED 兼容秒/毫秒（<1e11 视为秒并转毫秒）；
- 读取查询失败时**只重试一次**（250ms + 0–150ms 抖动）；权限错误不重试；
- 所有查询 15s、解码/编码 20s、删除 120s（含权限/系统弹窗等待）、保存 15s 超时；超时后的迟到 FetchResult 会被关闭；
- 大图解码通过 `DecodingOptions.desiredSize` 让解码器直接输出采样图，避免「先解全图再缩放」OOM；
- 删除单批最多 300（`MediaAssetChangeRequest.deleteAssets` 限制），失败/用户取消/权限不足返回可读错误，不崩溃；
- 文件名字符白名单清洗，防止路径注入。

### 5.2 智能整理（Organizer）

| 算法 | 实现 |
| --- | --- |
| 近重复 | dHash：9×8 灰度、比较相邻像素得 64bit；并查集按汉明距离 ≤5 分组；每组按 Laplacian 方差（清晰度）优先、分辨率/大小次之选「最佳」 |
| 模糊 | 分析图最长边 256 采样 → 灰度 → 3×3 Laplacian 方差；默认阈值 80（与 Android `BlurDetector.DEFAULT_BLUR_THRESHOLD` 对齐，**仍需按真机标定**） |
| 截图 | 文件名包含 screenshot / 截屏 / 截图；超过 30 天为「旧截图」。HarmonyOS API 12 不暴露 relative_path/EXIF，也没有公开的截图相册子类型，故仅做文件名启发式 |
| 事件 | 按时间排序，相邻间隔 ≤6h 聚为一组；双方有 GPS 时叠加 5km 距离约束（媒体库一般不给 GPS，实际退化为时间聚类） |
| 大视频 | 体积 >200MB 纳入清理建议 |
| 去重建议 | 同一 URI 只出现一次，优先级：重复 → 模糊 → 旧截图 → 大视频 |

扫描参数（`Types.defaultScanOptions`）：最多 2000 项、分析图最长边 256、汉明阈值 5、旧截图 30 天、事件间隔 6h、GPS 5km、大视频 200MB。扫描逐项检查取消令牌，单张失败只计数不中断。

缓存：`filesDir/organizer_cache.json`，结构含 `version=1`、`scannedAt`、`smartAlbums`、`duplicateGroups`、`cleanup`、`events`。写入采用 `.tmp` + 替换；读取会校验版本、数组类型、URI 字符串与数值边界，损坏缓存视作无缓存，不影响启动。

### 5.3 LUT、调色与编辑

- 支持 `.cube`：`LUT_3D_SIZE 17/32/33/64`、`DOMAIN_MIN/MAX`（1 或 3 分量）、`LUT_3D_INPUT_RANGE`、TITLE、注释、BOM、CRLF；数据顺序 R 最快、B 最慢；三线性插值 + `strength` 线性混合，alpha 不变；
- **标准目录 30 项 = 原始 + 29 款代码生成风格**；ID/名称/分类与 `docs/mobile-ui-layout-spec.md` 13.1 `LumaFilterCatalog v1`、Android `EditorLuts` 对齐；10 个分类（热门/人像/风光/胶片/夜景/美食/黑白/电影/潮流/收藏），热门与收藏为虚拟视图，不复制条目；旧 Harmony 滤镜 ID/规范别名通过迁移表解析到 canonical；前 5 款公式与 Android shared 一致，其余为 Harmony 既有原创近似公式（逐像素对齐仍待逐项移植）；
- 收藏使用 Preferences 持久化，滤镜卡片长按收藏/取消；LUT 缩略图按当前照片 96px 采样异步生成，不阻塞预览；
- 渲染管线（`common/Grading.ets`）：Log 近似还原 → 白平衡/曝光/对比/高光阴影/饱和度/自然饱和度 → 三向色轮（Lift/Gamma/Gain，Master/R/G/B）→ 亮度/RGB/R/G/B 曲线（最多 16 点）→ LUT → 径向/线性/范围局部遮罩（最多 8 个）→ 肤色掩膜 Beautify → 暗角/颗粒；
- Log：S-Log3/V-Log/LogC/HLG 近似还原，默认强度 80%，固定“近似还原，非厂商官方 Log 管线”免责声明；Log 属于工具，不混入 30 项标准目录；
- 配方：信息面板支持 `.lumarecipe.json` v1 导入/导出（DocumentViewPicker，无需存储权限）；字段与 Android `EditRecipe.kt` 对齐（lut/lutStrength/logProfile/logStrength/adjustments/curves/beautify），版本 >1 拒绝，范围钳制，旧滤镜 ID 迁移并提示；纯 codec 有 `harmony/scripts/recipe-roundtrip-test.mjs` round-trip 测试；
- 预览按最长边 **1280px** 采样，按 64 行分块并 `await` 让出 UI；150ms 防抖，`renderToken` 作废旧结果；撤销/重做最多 30 步快照；
- AutoGrade：直方图/亮度均值/对比度/饱和度/肤色/色偏启发式，最多 3 条建议（名称、理由、置信度 60–95%），不上传、不使用大模型；
- 保存：
  - 默认保存：安全控件 `SaveButton` 授权 → 按最长边 **3072** 内存预算重新渲染 → JPEG 质量 95 → `createImageAssetRequest`/`applyChanges`；授权被拒时回退系统 `showAssetsCreationDialog`。预览 1280 PixelMap 只用于显示，不再直接保存；
  - 高清导出：同样按最长边 **3072** 预算渲染 → 系统“创建媒体资产”确认 → 复制到媒体 URI；超限时明确提示“已按 X×Y 导出”，不静默降质；
  - 保存阶段显示进度/百分比并可取消（取消清理临时文件）；原图始终不写回、不修改；保存成功发媒体变更事件并刷新相册。

### 5.4 互通契约（与 LumaCamera）

| 方向 | 契约 |
| --- | --- |
| 相册 → 相机 | 显式 Want：`bundleName=com.lumacraft.camera`、`abilityName=EntryAbility` |
| 相机 → 相册 | 显式 Want：`bundleName=com.lumacraft.gallery`、`abilityName=EntryAbility`，`want.uri` 携带媒体库 URI |
| 相册接收 | `EntryAbility.onCreate/onNewWant` 缓存 URI；热启动通过 `eventHub` 通知 Index；获得媒体权限后由 Index 打开 ViewerPage |
| 应用标识 | 两个独立 bundleName，桌面显示两个入口；不共享进程/私有文件 |

### 5.5 鲁棒性清单

- 权限被拒：引导页 + 重试 + 设置路径文案；运行中权限失效回退到引导页；
- 取消：整理扫描、编辑器渲染、查看器图片加载、相册加载均有取消/令牌检查；
- 超时：媒体查询、解码、编码、保存、删除；
- 内存：分页元数据、采样解码（预览 1280 / 查看 2048 / 对比 2 张 2048、4 张 1440 / 高清导出 3072）、PixelMap finally 释放、批量顺序处理、列表虚拟化；
- 降级：LUT 强度 0 直接复制缓冲；视频显示占位并尝试系统播放器；系统相册查询失败时保留已获取的用户相册，无数据时展示可刷新空状态；整理缓存损坏按无缓存处理；
- 异常隔离：单张图片解码/分析失败只计入 `failedCount`；单条缓存脏数据跳过；
- 输入校验：URI 长度/协议、扫描参数 clamp、文件名清洗、LUT 尺寸/行数/数值校验、路由参数校验；
- 日志：hilog 域 `0x4C47`，不记录用户隐私内容。

### 5.6 对比、批量、主题与安全区

- 对比：照片页多选恰好 2 或 4 张后进入；2 张仅 1×2、4 张仅 2×2；同步缩放默认开，双击 2.5×，适应/100% 采样；每格独立 loading/error/retry，解码并发 2（2 张 2048、4 张 1440 上限）；
- 批量：仅图片，最多 300；LUT + 基础调色（曝光/对比度/饱和度）+ Log；启动前按尺寸/格式估算一组输出并检查剩余空间；分组“渲染 50 张 → 保存 → 清理临时文件”，避免 300 张全部落盘；取消停止启动新文件并保留已完成项；保存失败计入汇总，最多 10 条明细；页面销毁先取消任务，保存流程结束后再清理临时文件；
- 主题：`ThemeService` 提供 system/dark/light/amoled/warm-paper 五模式 + cyan/violet/amber/emerald/sky/rose 六强调色；`accentContainer` 按强调色 14% 叠加表面色生成，强调色预览按当前明暗取色；页面通过 `@StorageProp('themeVersion')` 重绘，切换不重建页面；跟随系统通过 `onConfigurationUpdate` 同步；主题与相机 App 独立保存；
- 安全区：`SafeArea` 读取 `TYPE_SYSTEM`/`TYPE_NAVIGATION_INDICATOR`/`TYPE_CUTOUT`，换算为 vp 写入 `safeTop/safeBottom/safeLeft/safeRight`；监听 `avoidAreaChange` 与 `windowSizeChange`，旋转/折叠后重算；所有 TopBar、底部操作栏、面板与列表尾部按四类 inset 加 padding，不再硬编码 `top:44`；
- LazyForEach：照片/相册/详情/搜索均使用 `MediaDataSource` + `LazyForEach`，key 为 URI，`cachedCount(18)`，缩略图 `sourceSize(360)`。

## 6. 已知限制与待真机验证

1. **未在真机运行**：构建机使用项目内 CLT 实际编译出 unsigned HAP，但未配置签名、未安装真机；系统 API 行为仍需真机验证。
2. 以下系统行为为按 API 文档实现、**未在本机验证**（代码内均有 TODO 或降级）：
   - `SaveButton` 一次性授权 + `createImageAssetRequest(context, sandboxFileUri)`/`applyChanges` 保存副本；
   - `showAssetsCreationDialog` 降级保存与文件复制；
   - `deleteAssets`（`MediaAssetChangeRequest`）的回收站行为与 `WRITE_IMAGEVIDEO` 授权（受限权限，需 ACL/AGC）随 ROM/API 版本差异；
   - `getAlbums(USER/SYSTEM, ...)` 返回的系统相册集合与命名随 HarmonyOS 版本/设备略有差异；
   - 视频交给系统播放器的隐式 Want；
   - 媒体库 `date_added` 单位（代码兼容秒/毫秒）与部分厂商相册列支持情况。
3. 查看器首版不内置视频播放（显示占位 + 尝试系统播放器），视频缩略图不渲染。
4. HarmonyOS Stage 模型不提供 MediaStore 的 bucket/`RELATIVE_PATH`；相册页改用官方 `getAlbums`（用户相册 + 系统相册），因此没有 Android 那种按目录聚合的相册；API 12 未公开截图相册子类型，系统相册集合是否含截图取决于设备，整理页始终按文件名启发式识别旧截图；整理扫描默认最多 2000 项。
5. 编辑预览按最长边 1280px 采样；默认保存与高清导出均按最长边 3072px 内存预算重新渲染，原图更大时等比降采样并在结果中提示，并非无限全分辨率；无实时 LUT（相册侧不需要）。
6. 事件相册来自最近一次整理扫描的缓存；相册页不会自动后台重扫，可点刷新或到整理页重扫。
7. 外部（其他应用）对媒体库的变更不会实时监听；通过页面刷新、从相机返回、应用内删除/保存事件刷新。
8. `CAMERA`、`MICROPHONE` 为任务/计划预留声明，当前运行时只主动请求 `READ_IMAGEVIDEO`；`WRITE_IMAGEVIDEO` 仅在删除时按需请求，且属于受限权限（需签名 ACL/AGC 审批），未开通时删除不可用。
9. 未实现照片分享/收藏写入与非破坏性旁车编辑；LUT 收藏已用 Preferences 实现；查看器可展示系统收藏状态，编辑采用烘焙副本。
10. 图片方向依赖 ImageSource 对 EXIF 的自动处理；未做二次旋转校正，若真机出现方向不一致，可读取 `ORIENTATION` 或改用 `PhotoAsset.getThumbnail`（待验证）。
11. 未实现回收站浏览/恢复；设备若通过系统相册暴露隐藏/回收站集合，可按 `getAlbums` 扩展（待验证）；“我的 > 回收站”只显示不可用说明，不提供假入口。
12. 未实现文档/白板识别与「旅行」跨天合并；首版整理聚焦近重复、模糊、旧截图、大视频与事件。
13. 时间线当前为连续 Grid（日期分组/吸顶与下拉刷新尚未按规范 8.2 完整实现）；筛选、双指 2–5 列、多选、LazyForEach 与分页已实现。
14. 批量导出与高清导出依赖系统“创建媒体资产”确认弹窗；用户取消/部分失败时，已写入系统相册的文件保留，沙箱临时文件会清理。批量单次最多处理 300 项、每组确认最多 50 项。
15. 对比页仅支持图片；2 张进入 1×2、4 张进入 2×2，3 张或其他数量在入口处拦截。
16. 主题切换后的系统栏图标明暗由 `setWindowSystemBarProperties` 尽力同步，部分设备/系统版本可能忽略，不影响应用内语义色。
17. 搜索首版只按文件名匹配；相册名与用户标签搜索为后续增强，UI 不宣称已支持。

## 7. 与 Android / Windows 的一致性

- LUT：标准目录 30 项（含原始）、29 款风格与 10 分类；原有 5 款风格（胶片/青橙/黑白/日落/冷调）+ 原始 的 id/显示名/公式与 Android `LutPresets.kt` / LumaCamera `Lut.ets` 对齐；全部 33³ 代码生成，strength 混合与 .cube 数据顺序一致；
- 编辑：调色参数名称/范围/顺序、Log 近似还原、局部遮罩、Beautify 语义与 Android 6.7.6 对齐；手机端不做 Offset 四向色轮、完整 HSL 限定器与示波器；
- 自动整理：dHash 9×8、汉明 ≤5、Laplacian 方差（阈值 80）、截图启发式、事件 6h/5km（与 Android `shared/organize` 语义对齐）；
  - HarmonyOS 端截图识别仅基于文件名；未读取 EXIF/路径，也未实现 Android 的「屏幕比例 + 明确无相机 EXIF」兜底，避免把普通 16:9 照片误判为截图；
  - 事件聚类未合并「旅行」候选（Android 的 mergeTrips），首版只输出事件；后续可扩展；
  - 扫描上限 2000 项低于 Android 默认的 20000 项元数据 + 2000 张分析，属于移动端资源折中；
- 互通：bundleName/abilityName 与 `InteropContract.kt`、LumaCamera `Interop.ets` 对齐；
- 编辑结果：统一保存为新资产/新图片，不覆盖原图（Android 保存到 `Pictures/LumaCraft`，HarmonyOS 保存到系统媒体库）。

## 8. 验证记录（本次交付）

- `node scripts/check-structure.mjs`：35 个 `.ets`、60 个文件的 JSON、资源引用、相对导入/导出、main_pages、括号平衡、禁止项检查通过；
- 使用 TypeScript 转译器对 `common/` 纯逻辑文件做语法检查通过；并对 `Lut/Grading/AutoGrade` 做 Node 逻辑冒烟：
  - 30 项目录 = 原始 + 29 款风格，10 个分类均有条目；
  - 30 个 LUT 均可应用且无异常；RenderContext 在曝光/对比/色轮/曲线/Log/局部/美化/暗角/颗粒组合下无 NaN；
  - AutoGrade 能返回建议并正确写入 EditState；
- 生成 4 个 PNG 占位资源（AppScope/entry 图标、启动图、图片占位图），资源引用全部存在；
- 使用项目内 CLT 实际执行过 hvigor 编译（unsigned HAP 成功），但未在真机运行，因此**不声称上述系统 API 行为已在设备验证**。

## 9. 参考资料

- PhotoAccessHelper / Album / getAlbums：
  https://developer.huawei.com/consumer/cn/doc/harmonyos-references/arkts-apis-photoaccesshelper-photoaccesshelper
- MediaAssetChangeRequest（createImageAssetRequest / deleteAssets）：
  https://developer.huawei.com/consumer/en/doc/doccenter-references/api/arkts-apis-photoaccesshelper-mediaassetchangerequest
- 使用 SaveButton 保存媒体资产（OpenHarmony 文档）：
  https://raw.githubusercontent.com/openharmony/docs/master/en/application-dev/media/medialibrary/photoAccessHelper-savebutton.md
- SaveButton 安全控件：
  https://raw.githubusercontent.com/openharmony/docs/master/en/application-dev/reference/apis-arkui/arkui-ts/ts-security-components-savebutton.md
