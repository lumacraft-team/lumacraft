# 电影质感调教指南（LumaCraft 相机/调色）

> 目标：说明“飓风类”专业相机观感由哪些环节构成，以及 LumaCraft 当前能力、差距和落地顺序。
> 结论先行：电影质感约 70% 来自光线、镜头与运动，30% 来自色彩管线；单个 LUT 不能替代。

## 1. 电影质感的五个来源

1. **宽容度与高光滚降**：高光柔和过渡，不硬切白；暗部保留细节。
2. **色彩分离**：阴影偏冷/青，高光偏暖/肤色自然；中间调有厚度。
3. **运动语言**：24p + 180° 快门（1/48s）产生电影运动模糊；稳定、缓慢的运镜。
4. **镜头与光线**：浅景深、逆光/侧逆光、柔光、负补光；避免数码变焦与过度锐化。
5. **胶片质感**：克制的高光 halation、2–3% 颗粒、轻微暗角、柔和高光 bloom。

## 2. 推荐色彩管线

```
传感器/素材
  → 输入变换（sRGB/HLG/P3 → 线性）
  → 线性曝光/白平衡
  → Filmic Tone Mapping（ACES RRT 近似 / Hable / Uncharted 2）
  → 创意调色（Lift/Gamma/Gain、曲线、肤色限定器、3D LUT 60–80%）
  → 输出变换（Rec.709 / P3）
  → Halation + Bloom + Grain + Vignette
```

当前 LumaCraft：
- Android：GLES 3 实时 LUT、手动 ISO/快门/WB/对焦；缺 filmic tone mapping、halation/bloom、24p/180°、波形/伪色。
- HarmonyOS：Camera Kit 预览为系统 Surface，实时 LUT 不可用；拍摄后套用 LUT/AI 调色。
- Windows：调色页已有主调色/色轮/曲线/LUT/细节/降噪/超分；缺 halation/bloom 与 24p 素材工作流。

## 3. 拍摄端 P0（优先落地）

- **Cine 模式**：24fps、180° 快门（1/48s）、基准 ISO、ND 控曝光。
- **高光保护**：ETTR + 斑马线 95% + 伪色；避免高光死白。
- **取景辅助**：2.39:1 / 2.00:1 遮幅参考线；波形图；峰值对焦。
- **色彩**：固定 5600K/3200K，关闭自动白平衡漂移。
- **LUT**：只做创意调色，放在 filmic tone mapping 之后；强度 60–80%。

## 4. 现场配方（起点，不是固定答案）

- 24p，1/48s，基准 ISO，ND 控曝光；
- 逆光/侧逆光 + 柔光/反光板，人物与背景拉开亮度；
- Lift：阴影 +2% 蓝、-1% 红；
- Gamma：中间调 +3% 对比；
- Gain：高光 +2% 暖；
- 曲线：轻微 S，黑位 0.02、白位 0.98；
- 饱和度 90–95%，自然饱和度 +5；
- LUT 60–80%，grain 2–3%，halation 阈值 0.8；
- 肤色限定器守住矢量线，避免“橙脸”。

## 5. 与飓风相机的差距与优先级

| 能力 | 现状 | 优先级 |
| --- | --- | --- |
| 实时 LUT 预览 | Android 已实现；Harmony 受平台限制 | P0（Harmony 需 Native/GL） |
| 手动 ISO/快门/WB/对焦 | 两端已有（能力相关） | 已完成 |
| Log / 10-bit / HDR | 未实现 | P1（依赖硬件与 Camera2/Kit 能力） |
| Filmic tone mapping + halation/grain | 未实现 | P0（Android GL/Windows 调色） |
| 24p / 180° / 波形 / 伪色 / 2.39:1 | 未实现 | P0 |
| 3D LUT 导入与强度 | 已有 | 已完成 |
| 电影感 LUT 库 | 两端已有原创预设，数量/Harmony 对齐中 | P1 |

## 6. 落地建议

1. 先在 Android GL 预览加 filmic tone curve + halation + grain 三个着色器阶段，保持 30fps 预算。
2. 相机 UI 加 Cine 模式（24p/180°、2.39:1、波形/伪色），不改变默认拍照体验。
3. Windows 调色页加 halation/bloom 节点，并把 24p 素材的色调映射做成可保存工作流。
4. Harmony 在 Camera Kit 能力允许时接 10-bit HLG；否则明确“拍摄后应用”，不宣称实时 Log。
5. 不复制品牌 LUT；所有电影风格使用原创公式/预设，标注近似与非官方。
