# 桌面手动调色与自动工作流

本文件定义 Windows 调色页的手动操作、预览管线、撤销历史和“手动步骤 → 工作流节点”的映射。实现必须使用 `LumaCraft.Core` 现有调色 API，不复制一套像素算法。

## 1. 交互目标

- 像 DaVinci Resolve 的 Color 页一样，以手动操作为主：主调色、四向色轮、曲线、LUT、细节、超分/降噪，而不是只能依赖预设工作流。
- 所有参数可实时预览（预览图最长边 1800 px），拖动时防抖，后台线程渲染，可取消旧任务。
- 每个功能不再显示椭圆说明徽标；说明文字放在分区标题下方的小号灰色文字中，不能截断或与控件重叠。
- 右侧检查器分区可折叠；滚动时标题与数值不能被裁切。
- 撤销/重做覆盖所有参数；历史记录列表可点击回到某一步。
- 手动调整自动生成/更新工作流节点；撤销一步或反复调整也同步更新。
- 工作流名称可编辑，自动生成时保留用户自定义名称。

## 2. 调色状态

```csharp
sealed record GradeState
{
    Primaries Primaries;          // 色温/色调/曝光/对比/轴心/饱和/色相
    ColorWheels Wheels;           // Lift/Gamma/Gain/Offset（RGB+Master）
    ColorAdjustments Adjustments; // 高光/阴影/自然饱和/清晰度/暗角/颗粒
    string LumaCurve;             // "0,0;0.5,0.55;1,1"
    string RedCurve, GreenCurve, BlueCurve;
    string Lut;                   // 内置预设名或 .cube 路径/文件名
    double LutStrength;           // 0..1
    double Sharpen;               // 0..5
    bool DenoiseEnabled; string DenoiseModel; double DenoiseStrength;
    bool UpscaleEnabled; string UpscaleModel; int UpscaleScale; double UpscaleStrength;
    double GlobalStrength;        // 0..1
}
```

默认值必须全部中性：`Primaries.Neutral`、`ColorWheels.Neutral`、`ColorAdjustments.Neutral`、曲线 `0,0;1,1`、LUT 空、强度 0、锐化 0、AI 增强关闭、全局强度 1。

## 3. 预览管线（顺序固定）

1. 解码原图到 1800 px 预览（`BitmapFactory.LoadPreviewWithInfo`），保存一份原始 RGBA 副本。
2. `ColorWheels.ApplyToRgbaBytes(work, ..., strength: 1)`
3. `Primaries.ApplyToRgbaBytes(work, ..., strength: 1)`
4. 曲线：`ColorAdjustments.ApplyToRgbaBytes(work, ..., ColorAdjustments.Neutral, curveSet, strength: 1)`。
5. 全局调整：再以仅高光/阴影/自然饱和/清晰度/暗角/颗粒的 `ColorAdjustments` 应用一次；曝光/对比/白平衡/饱和/色相保持中性，避免与 Primaries 重复。
6. LUT：`Lut3D` 应用，强度 = `LutStrength`。
7. 锐化：按 `SharpenNode` 的 3×3 反锐化公式，强度 = `Sharpen`（0..5）。
8. 降噪/超分：预览阶段不执行 ONNX（耗时且需模型），在界面明确标注“导出/工作流执行”；节点参数会带入自动工作流。
9. 全局强度：`out = original + (graded - original) * GlobalStrength`。
10. 转 BGRA 写入 `MainViewModel.AfterImage`；同时用 `Scopes.Histogram` 更新直方图。

预览渲染必须支持取消：新参数到达时取消上一帧任务；只有最新版本可以写入 UI。

## 4. 控件

- 主调色：滑杆 + 数值输入；曝光 -5..5 EV，对比 -1..1，轴心 0.05..0.95，其余 -1..1。
- 色轮：4 个圆形色轮（Lift/Gamma/Gain/Offset），拖动点映射到 `Red/Blue`，`Green = -(Red+Blue)/2` 保持亮度；每个色轮下方 Master 滑杆。双击/重置按钮归零。
- 曲线：Luma/R/G/B 四个页签；点击空白添加控制点，拖动移动，右键删除（端点不可删）；至少 2 个点，x 严格递增。
- LUT：内置预设下拉 + “导入 .cube”按钮；导入后复制到 `%LOCALAPPDATA%\LumaCraft\luts`，下拉选中；强度滑杆。
- 细节：锐化、清晰度、颗粒、暗角。
- AI：降噪（NAFNet，模型/强度）、超分（HEART/Real-ESRGAN，模型/倍率/强度）；带“预览不执行，导出时执行”提示。
- 全局强度与重置。
- 顶部工具条：撤销、重做、重置、直方图开关、自动同步工作流开关、生成/更新工作流、应用（全分辨率运行工作流）。
- 右侧历史列表：每步名称（如“曝光 +0.3”“Lift 色轮”“LUT：胶片金”），点击跳转。

## 5. 撤销/重做

- `GradeState` 快照栈，最多 200 步。
- 参数连续拖动时 350 ms 合并为一步；每次提交记录一个可读标签。
- 撤销/重做恢复快照、重新渲染、触发工作流同步。
- `Ctrl+Z` / `Ctrl+Y` / `Ctrl+Shift+Z`。

## 6. 手动步骤 → 工作流节点

按固定线性链生成，只包含非中性阶段：

| 条件 | 节点 | 参数 |
| --- | --- | --- |
| 总是 | `load` | path 由运行/导出时填入 |
| 色轮或主调色非中性 | `colorWheels` | lift/gamma/gain/offset 的 RGB+Master，temperature/tint/exposure/contrast/pivot/saturation/hue |
| 任一曲线非恒等 | `curves` | luma/red/green/blue 字符串，格式 `x,y;x,y` |
| 高光/阴影/自然饱和/清晰度/暗角/颗粒非中性 | `colorAdjust` | 六项参数 + `strength`（全局强度） |
| LUT 非空且强度 > 0 | `lut` | `lut`, `strength`（LUT 强度 × 全局强度） |
| 降噪开启且强度 > 0 | `denoise` | `model`, `strength`（降噪强度 × 全局强度） |
| 锐化 > 0 | `sharpen` | `amount`（锐化 × 全局强度） |
| 超分开启且强度 > 0 | `upscale` | `model`, `scale`, `strength`（超分强度 × 全局强度）, `preferCuda` |
| 总是 | `save` | `format=png`、`suffix=_graded`、目录留空 |

管线顺序：colorWheels → curves → colorAdjust → lut → denoise → sharpen → upscale → save。预览顺序中降噪/超分不执行，但节点顺序与参数保持不变。全局强度会缩放色轮/主调色、曲线、LUT、锐化、降噪、超分；`colorAdjust` 用节点 `strength` 混合。曲线缩放为每个控制点 y 向恒等线收缩。

- 自动同步去抖 600 ms；撤销/重做立即同步。
- 若当前画布为空或上一次就是调色自动生成的工作流：直接重建节点并保留名称。
- 若当前画布是用户已有工作流：不静默覆盖；在调色页状态栏提示“当前工作流非自动生成，点击‘生成工作流’覆盖”，用户点击后才替换。
- 自动生成工作流默认名：`手动调色 · <图片文件名不含扩展名>`；用户改名后，后续同步保留用户名称。
- 自动生成后 `WorkflowCanvasViewModel.IsGradeGenerated = true`；用户手动编辑节点参数/连线时置 false，避免自动同步覆盖手工编辑。
- 可选自动保存：同步成功且画布是自动生成时，写回用户工作流目录；失败只记录日志，不打断调色。

## 7. 应用/导出

- “应用”按钮：先确保自动工作流已同步，再调用现有 `RunWorkflowAsync`，用全分辨率原图执行；结果走 `save` 节点，`AfterImage` 显示结果。
- 若画布被用户改过（`IsGradeGenerated=false`），提示先重新生成或允许直接运行当前工作流。
- 预览与导出使用同一组参数；AI 阶段只在导出执行。
- 不在 UI 宣称与 DaVinci 逐像素一致；使用“近似 ASC CDL / 近似 sRGB 管线”的说明。

## 8. 验收

- 打开图片 → 调曝光/色轮/曲线 → 预览变化；撤销/重做恢复。
- 调色后自动出现 load→…→save 节点；改名后再次调整不被覆盖。
- 应用后全分辨率输出文件存在，参数与预览一致（AI 阶段除外）。
- 浅色/深色主题下所有文字、滑杆、色轮、曲线可读；无椭圆功能说明徽标；无截断。
- `dotnet test windows/LumaCraft.Tests` 通过；新增曲线节点/工作流映射有单测。
