import React from 'react';
import { AbsoluteFill, Img, interpolate, staticFile, Video } from 'remotion';
import {
  COLORS,
  font,
  ease,
  rise,
  clamp01,
  useCurrentFrame,
  FeatureBadge,
  SceneHeader,
  Reveal,
  Chip,
  PhoneMock,
  WindowFrame,
  Arrow,
} from '../theme';

const Hotspot = ({ n, x, y, frame, delay }) => {
  const p = ease(frame, delay, 16);
  const cycle = ((frame - delay) % 60 + 60) % 60;
  const ring = clamp01(cycle / 40);
  return (
    <div
      style={{
        position: 'absolute',
        left: `${x}%`,
        top: `${y}%`,
        transform: 'translate(-50%, -50%)',
        opacity: p,
        zIndex: 3,
      }}
    >
      <div
        style={{
          position: 'absolute',
          left: '50%',
          top: '50%',
          transform: 'translate(-50%, -50%)',
          width: 30 + ring * 26,
          height: 30 + ring * 26,
          borderRadius: '50%',
          border: `2px solid ${COLORS.teal}`,
          opacity: (1 - ring) * 0.65,
        }}
      />
      <div
        style={{
          width: 30,
          height: 30,
          borderRadius: 15,
          background: COLORS.teal,
          color: '#06141a',
          fontSize: 16,
          fontWeight: 800,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          boxShadow: '0 0 0 2px rgba(8,14,20,0.85), 0 0 18px rgba(47,199,189,0.8)',
          fontFamily: font,
        }}
      >
        {n}
      </div>
    </div>
  );
};

export const CameraScene = () => {
  const frame = useCurrentFrame();
  const focus = ease(frame, 30, 20) * (0.55 + 0.25 * Math.sin(frame / 16));
  const features = [
    {
      n: '①',
      title: '实时 3D LUT 预览',
      desc: 'GLES 3.0 纹理实时渲染，取景即调色；LUT 强度 0–100% 随手调，取景框里就是成片。',
      color: COLORS.teal,
    },
    {
      n: '②',
      title: 'AI 场景识别',
      desc: '预览帧约每 2.5 秒采样，自动匹配人像 / 风光 / 夜景 / 胶片；鸿蒙端拍摄后自动套用。',
      color: COLORS.orange,
    },
    {
      n: '③',
      title: '专业手动控制',
      desc: 'ISO、快门、白平衡、对焦、曝光补偿；峰值对焦 · 直方图 · 斑马纹 · 水平仪 · 网格。',
      color: COLORS.violet,
    },
    {
      n: '④',
      title: '原画最高画质',
      desc: '支持 4:3 / 16:9 / 1:1 / 3:2 与最大分辨率；拍照直写系统媒体库，相机 ⇄ 相册无缝衔接。',
      color: COLORS.teal,
    },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="LUMACAMERA · 专业相机"
        title="取景框里，就是成片"
        subtitle="实时 3D LUT 直接渲染在预览之上——按下快门前，你已经看见最终色彩。"
        frame={frame}
        accent={COLORS.teal}
        titleSize={54}
        badge={<FeatureBadge feature="特色一 · 一体化影像流水线" step="六步链路 ① 拍摄 · 采集即处理" color={COLORS.teal} frame={frame} />}
      />

      <div style={{ display: 'flex', gap: 46, marginTop: 16, alignItems: 'flex-start' }}>
        <div style={{ width: 330, flexShrink: 0, display: 'flex', justifyContent: 'center' }}>
          <PhoneMock
            src="phone_camera.png"
            frame={frame}
            delay={8}
            width={306}
            height={680}
            glow="rgba(47,199,189,0.26)"
            label="LumaCamera · 取景即调色"
            screenChildren={
              <>
                <div
                  style={{
                    position: 'absolute',
                    left: '3%',
                    top: '52.4%',
                    width: '94%',
                    height: '24.4%',
                    borderRadius: 14,
                    border: `2px solid ${COLORS.teal}`,
                    boxShadow: `0 0 22px rgba(47,199,189,${0.35 + focus * 0.35}), inset 0 0 18px rgba(47,199,189,0.18)`,
                    opacity: focus,
                    pointerEvents: 'none',
                  }}
                />
                <Hotspot n="①" x={75.5} y={57.2} frame={frame} delay={34} />
                <Hotspot n="②" x={60} y={54.8} frame={frame} delay={46} />
                <Hotspot n="③" x={44} y={84.8} frame={frame} delay={58} />
                <Hotspot n="④" x={58} y={8.6} frame={frame} delay={70} />
              </>
            }
          />
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 14 }}>
          <Reveal frame={frame} delay={26}>
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                padding: '14px 22px',
                borderRadius: 14,
                border: `1px solid ${COLORS.teal}55`,
                background: 'linear-gradient(110deg, rgba(47,199,189,0.16), rgba(15,22,29,0.78) 62%)',
              }}
            >
              <div style={{ color: COLORS.paper, fontSize: 27, fontWeight: 800, letterSpacing: -0.3 }}>
                把调色，放进取景框
                <span style={{ color: 'rgba(255,250,241,0.6)', fontSize: 18.5, fontWeight: 500, marginLeft: 14 }}>
                  不是拍完再套滤镜，而是所见即所得
                </span>
              </div>
              <div style={{ color: COLORS.teal, fontSize: 17, fontWeight: 700, letterSpacing: 1 }}>LIVE LUT</div>
            </div>
          </Reveal>

          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 14 }}>
            {features.map((feature, index) => {
              const p = ease(frame, 42 + index * 9, 20);
              return (
                <div
                  key={feature.n}
                  style={{
                    padding: '16px 20px',
                    borderRadius: 14,
                    background: 'rgba(14,20,27,0.76)',
                    border: `1px solid ${COLORS.line}`,
                    borderLeft: `3px solid ${feature.color}`,
                    opacity: p,
                    transform: `translateY(${interpolate(p, [0, 1], [18, 0])}px)`,
                    minHeight: 152,
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', gap: 10 }}>
                    <span
                      style={{
                        width: 30,
                        height: 30,
                        borderRadius: 15,
                        background: `${feature.color}26`,
                        color: feature.color,
                        fontSize: 17,
                        fontWeight: 800,
                        display: 'flex',
                        alignItems: 'center',
                        justifyContent: 'center',
                      }}
                    >
                      {feature.n}
                    </span>
                    <span style={{ color: COLORS.paper, fontSize: 24, fontWeight: 800 }}>{feature.title}</span>
                  </div>
                  <div style={{ color: 'rgba(255,250,241,0.68)', fontSize: 17.5, lineHeight: 1.55, marginTop: 10 }}>
                    {feature.desc}
                  </div>
                </div>
              );
            })}
          </div>

          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 9, marginTop: 2 }}>
            {[
              ['GLES 3.0 实时 LUT', COLORS.teal],
              ['AI 自动选片', COLORS.orange],
              ['陀螺仪防抖 + 姿态 CSV 数据', COLORS.violet],
              ['硬件 A / B / C 三档自适应', COLORS.teal],
              ['拍摄参数写入 EXIF · 可复现', COLORS.orange],
            ].map(([label, color], index) => (
              <Chip key={label} color={color} frame={frame} delay={84 + index * 6} size={16}>
                {label}
              </Chip>
            ))}
          </div>

          <Reveal frame={frame} delay={100}>
            <div
              style={{
                marginTop: 4,
                padding: '14px 20px',
                borderRadius: 14,
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(14,20,27,0.66)',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                <div style={{ color: COLORS.paper, fontSize: 20, fontWeight: 800 }}>拍一张，同时留下两份</div>
                <div style={{ color: 'rgba(255,250,241,0.5)', fontSize: 15.5 }}>
                  同一套拍摄参数与 LUT 数据模型，Android / HarmonyOS 两端一致
                </div>
              </div>
              <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginTop: 12, flexWrap: 'wrap' }}>
                {['取景实时 LUT', '按下快门', '原始照片 + LUT 版本双保存', '直写系统媒体库 → 进入 LumaGallery'].map(
                  (step, index) => (
                    <React.Fragment key={step}>
                      <span
                        style={{
                          padding: '7px 14px',
                          borderRadius: 999,
                          border: `1px solid ${COLORS.lineStrong}`,
                          background: 'rgba(255,250,241,0.05)',
                          color: 'rgba(255,250,241,0.86)',
                          fontSize: 16,
                          fontWeight: 600,
                        }}
                      >
                        {step}
                      </span>
                      {index < 3 ? (
                        <span style={{ color: COLORS.teal, fontSize: 16, fontWeight: 700 }}>→</span>
                      ) : null}
                    </React.Fragment>
                  )
                )}
              </div>
            </div>
          </Reveal>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const GalleryScene = () => {
  const frame = useCurrentFrame();
  const cards = [
    { title: '重复照片', desc: '感知哈希去重，保留最清晰的一张', color: COLORS.teal },
    { title: '模糊 / 截图', desc: '自动识别，单独归档不打扰', color: COLORS.orange },
    { title: '人物聚类', desc: '同脸自动归类，端侧离线完成（实验性）', color: COLORS.violet },
    { title: '事件聚类', desc: '时间与地点，自动串成回忆', color: COLORS.teal },
    { title: '场景相册', desc: '夜景 / 花鸟 / 美食启发式归类（实验性）', color: COLORS.orange },
    { title: '清理建议', desc: '大视频、重复与截图一目了然，回收站可恢复', color: COLORS.violet },
  ];
  const scans = ['快速扫描', '深度扫描', '深度续扫（只处理新增）'];
  return (
    <AbsoluteFill style={{ padding: '44px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="LUMAGALLERY · 智能相册"
        title="拍完不用整理，相册自己会理"
        subtitle="快速 / 深度扫描最多 5 万张：重复、模糊、截图、人物与事件自动归类，给出清理建议——端侧完成，照片不出手机。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        badge={<FeatureBadge feature="特色一 · 一体化影像流水线" step="端侧 · 智能相册整理" color={COLORS.orange} frame={frame} />}
      />

      <div style={{ display: 'flex', gap: 34, marginTop: 16, alignItems: 'flex-start' }}>
        <div style={{ width: 572, height: 724, flexShrink: 0, position: 'relative' }}>
          <div style={{ position: 'absolute', left: 6, top: 4 }}>
            <PhoneMock
              src="phone_albums.png"
              frame={frame}
              delay={8}
              width={282}
              height={627}
              glow="rgba(47,199,189,0.22)"
              label="智能相册 · 一键直达"
              note="截图 775 · 夜景 417 自动归类"
            />
          </div>
          <div style={{ position: 'absolute', left: 318, top: 82, zIndex: 2 }}>
            <PhoneMock
              src="phone_video.png"
              frame={frame}
              delay={24}
              width={226}
              height={502}
              rotate={2.5}
              label="视频分栏 · 按日期归档"
              note="照片与视频统一检索"
            />
          </div>
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 14 }}>
          <Reveal frame={frame} delay={26}>
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                gap: 10,
                padding: '12px 18px',
                borderRadius: 14,
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(14,20,27,0.74)',
              }}
            >
              <span style={{ color: COLORS.orange, fontSize: 18, fontWeight: 800, letterSpacing: 1, flexShrink: 0 }}>
                端侧整理流水线
              </span>
              {scans.map((scan, index) => (
                <React.Fragment key={scan}>
                  <span style={{ color: 'rgba(255,250,241,0.5)', fontSize: 15 }}>→</span>
                  <span
                    style={{
                      padding: '5px 11px',
                      borderRadius: 999,
                      background: 'rgba(255,250,241,0.06)',
                      border: `1px solid ${COLORS.line}`,
                      color: 'rgba(255,250,241,0.85)',
                      fontSize: 15.5,
                      fontWeight: 600,
                      whiteSpace: 'nowrap',
                    }}
                  >
                    {scan}
                  </span>
                </React.Fragment>
              ))}
              <span style={{ marginLeft: 'auto', color: COLORS.teal, fontSize: 15.5, fontWeight: 700, whiteSpace: 'nowrap' }}>
                最多 5 万张 · 0 上传
              </span>
            </div>
          </Reveal>

          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 12 }}>
            {cards.map((card, index) => {
              const p = ease(frame, 42 + index * 8, 18);
              return (
                <div
                  key={card.title}
                  style={{
                    padding: '13px 16px',
                    borderRadius: 13,
                    background: 'rgba(14,20,27,0.74)',
                    border: `1px solid ${COLORS.line}`,
                    borderTop: `2px solid ${card.color}88`,
                    opacity: p,
                    transform: `translateY(${interpolate(p, [0, 1], [16, 0])}px)`,
                    minHeight: 104,
                  }}
                >
                  <div style={{ display: 'flex', alignItems: 'center', gap: 9 }}>
                    <span style={{ width: 7, height: 7, borderRadius: 7, background: card.color }} />
                    <span style={{ color: COLORS.paper, fontSize: 21.5, fontWeight: 800 }}>{card.title}</span>
                  </div>
                  <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 16, lineHeight: 1.5, marginTop: 7 }}>
                    {card.desc}
                  </div>
                </div>
              );
            })}
          </div>

          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 9 }}>
            {[
              ['相机 ⇄ 相册互通', COLORS.teal],
              ['一键 LUT', COLORS.orange],
              ['照片 / 视频 / 收藏 / 回收站', COLORS.violet],
              ['端侧计算 · 隐私不出手机', COLORS.teal],
            ].map(([label, color], index) => (
              <Chip key={label} color={color} frame={frame} delay={94 + index * 6} size={16}>
                {label}
              </Chip>
            ))}
          </div>

          <Reveal frame={frame} delay={108}>
            <div
              style={{
                marginTop: 2,
                display: 'flex',
                gap: 14,
                alignItems: 'center',
                padding: '13px 18px',
                borderRadius: 14,
                border: `1px solid ${COLORS.teal}55`,
                background: 'linear-gradient(110deg, rgba(47,199,189,0.13), rgba(14,20,27,0.7))',
              }}
            >
              <div style={{ color: COLORS.teal, fontSize: 18.5, fontWeight: 800, whiteSpace: 'nowrap' }}>
                端侧完成，照片不出手机
              </div>
              <div style={{ color: 'rgba(255,250,241,0.76)', fontSize: 16, lineHeight: 1.5 }}>
                扫描与分类全部在手机本地离线运行；整理只给分类与清理建议，是否清理由你决定，回收站可恢复。
              </div>
            </div>
          </Reveal>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const EditorScene = () => {
  const frame = useCurrentFrame();
  const items = [
    {
      title: '24–30 款原创程序化 LUT',
      desc: '分类 / 热门 / 收藏，强度实时可调；支持导入 .cube，把自己的风格带在身上。',
      color: COLORS.teal,
    },
    {
      title: '万象色轮（手机版）',
      desc: '三向色轮、曲线、直方图；桌面端升级为四向色轮、HSL 与局部调整。',
      color: COLORS.orange,
    },
    {
      title: 'Log 还原',
      desc: 'S-Log3 / V-Log / LogC / HLG 近似还原，界面如实标注，不夸大。',
      color: COLORS.violet,
    },
    {
      title: 'AI 自动调色建议',
      desc: '3 个风格建议 + 理由与置信度，一键轻度调色，拿不准时先给参考。',
      color: COLORS.teal,
    },
    {
      title: '批量套用与导出',
      desc: '多选照片套用同一配方，统一导出；手机与电脑共享同一套 LUT 数据模型。',
      color: COLORS.orange,
    },
  ];
  return (
    <AbsoluteFill style={{ padding: '44px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="手机暗房 · 万象色轮"
        title="手机里，也有一间暗房"
        subtitle="滤镜、调色、Log 还原、曲线装进同一个界面；把喜欢的风格，变成随手可用的配方。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        badge={<FeatureBadge feature="特色一 · 一体化影像流水线" step="端侧 · 手机暗房" color={COLORS.orange} frame={frame} />}
      />

      <div style={{ display: 'flex', gap: 46, marginTop: 16, alignItems: 'center' }}>
        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 12 }}>
          {items.map((item, index) => {
            const p = ease(frame, 34 + index * 8, 18);
            return (
              <div
                key={item.title}
                style={{
                  display: 'flex',
                  gap: 14,
                  alignItems: 'flex-start',
                  padding: '12px 18px',
                  borderRadius: 13,
                  background: 'rgba(14,20,27,0.74)',
                  border: `1px solid ${COLORS.line}`,
                  opacity: p,
                  transform: `translateX(${interpolate(p, [0, 1], [-18, 0])}px)`,
                }}
              >
                <div
                  style={{
                    width: 30,
                    height: 30,
                    borderRadius: 9,
                    background: `${item.color}22`,
                    color: item.color,
                    fontSize: 14,
                    fontWeight: 800,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    flexShrink: 0,
                    marginTop: 2,
                  }}
                >
                  {String(index + 1).padStart(2, '0')}
                </div>
                <div>
                  <div style={{ color: COLORS.paper, fontSize: 23, fontWeight: 800 }}>{item.title}</div>
                  <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 16.5, lineHeight: 1.5, marginTop: 4 }}>
                    {item.desc}
                  </div>
                </div>
              </div>
            );
          })}
          <Reveal frame={frame} delay={78}>
            <div
              style={{
                marginTop: 4,
                padding: '13px 18px',
                borderRadius: 14,
                border: `1px solid ${COLORS.teal}66`,
                background: 'linear-gradient(110deg, rgba(47,199,189,0.16), rgba(14,20,27,0.72))',
              }}
            >
              <div style={{ color: COLORS.paper, fontSize: 20, fontWeight: 800 }}>
                调色即工作流
                <span style={{ color: COLORS.teal, fontSize: 16.5, fontWeight: 700, marginLeft: 10 }}>
                  load → 调色 → save，一键生成
                </span>
              </div>
              <div style={{ color: 'rgba(255,250,241,0.68)', fontSize: 15.5, lineHeight: 1.5, marginTop: 4 }}>
                调色参数、LUT 与曲线都存进可编辑节点链，下一次 100% 复现，跨照片、跨设备复用。
              </div>
            </div>
          </Reveal>
        </div>

        <div style={{ width: 390, flexShrink: 0, display: 'flex', justifyContent: 'center' }}>
          <PhoneMock
            src="phone_editor.png"
            frame={frame}
            delay={6}
            width={330}
            height={733}
            glow="rgba(243,154,75,0.24)"
            label="编辑 · 滤镜 / 调色 / Log 还原 / 曲线"
            note="导入 .cube · 强度实时可调"
          />
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const TransferScene = () => {
  const frame = useCurrentFrame();
  const steps = [
    { src: 'phone_sync.png', label: '已连接电脑', note: '6 位配对码 / BLE 免码\n已接收 56 个文件' },
    { src: 'phone_picker.png', label: '选择照片 / 视频', note: '系统安全选择器\n单文件上限 4 GB' },
    { src: 'phone_sync_done.png', label: '同步完成', note: '原图无损传输\n新照片自动同步' },
    { src: 'phone_remote.png', label: '远程处理', note: '选择电脑工作流\n成片自动回传' },
  ];
  const chips = [
    ['LCP2 自研协议', COLORS.teal],
    ['AES-256-GCM + HMAC 双向认证', COLORS.orange],
    ['64 KiB 分片 · CRC32 / SHA-256 · 断点续传', COLORS.violet],
    ['局域网直连优先 · 跨网自动切换加密中继', COLORS.teal],
  ];
  return (
    <AbsoluteFill style={{ padding: '44px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="手机 ↔ 电脑 · 无数据线"
        title="不插线，不过云，原图直达"
        subtitle="同一个 Wi-Fi 下 LCP2 局域网直连；AES-256-GCM 加密 + HMAC 双向认证，需要跨网时自动切换加密中继。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="特色一 · 一体化影像流水线"
            step="管侧 · LCP2 加密直连 · 六步链路 ② 局域网互传"
            color={COLORS.orange}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginTop: 12, opacity: ease(frame, 26, 18) }}>
        <div style={{ color: 'rgba(255,250,241,0.55)', fontSize: 17 }}>一次配对，之后免配对重连</div>
        <div style={{ color: COLORS.orange, fontSize: 17, fontWeight: 700 }}>已实测：Android ↔ Windows 局域网同步</div>
      </div>

      <div style={{ display: 'flex', justifyContent: 'center', alignItems: 'flex-start', gap: 22, marginTop: 10 }}>
        {steps.map((step, index) => (
          <React.Fragment key={step.src}>
            <PhoneMock
              src={step.src}
              frame={frame}
              delay={14 + index * 9}
              width={240}
              height={533}
              label={step.label}
              note={step.note}
            />
            {index < steps.length - 1 ? <Arrow frame={frame} start={24 + index * 9} size={28} /> : null}
          </React.Fragment>
        ))}
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'center', gap: 10, marginTop: 16 }}>
        {chips.map(([label, color], index) => (
          <Chip key={label} color={color} frame={frame} delay={64 + index * 7} size={16.5}>
            {label}
          </Chip>
        ))}
      </div>
    </AbsoluteFill>
  );
};

export const RemoteScene = () => {
  const frame = useCurrentFrame();
  const steps = [
    {
      key: '01',
      title: '在手机上选工作流',
      desc: '实时获取电脑端工作流列表：风景 HDR 增强、人物精修……随时刷新。',
      color: COLORS.teal,
    },
    {
      key: '02',
      title: '电脑 GPU 执行节点链',
      desc: '本地 CUDA 逐节点推理，手机端可见处理进度；也可开启自动批量处理新照片。',
      color: COLORS.orange,
    },
    {
      key: '03',
      title: '成片自动回传相册',
      desc: '保存到 Pictures/LumaCraft，原图保留、可回滚；处理过程与进度两端可见。',
      color: COLORS.violet,
    },
  ];
  return (
    <AbsoluteFill style={{ padding: '44px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="手机远程处理 · 算力在电脑"
        title="电脑的算力，手机一键调用"
        subtitle="在手机上选一个电脑工作流，上传 → 电脑 GPU 执行 → 成片自动回到相册；原图保留，可回滚。"
        frame={frame}
        accent={COLORS.teal}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="特色一 · 一体化影像流水线"
            step="端边协同 · 手机选工作流 → 电脑执行 → 回传相册"
            color={COLORS.teal}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 48, marginTop: 16, alignItems: 'center' }}>
        <div style={{ width: 360, flexShrink: 0, display: 'flex', justifyContent: 'center' }}>
          <PhoneMock
            src="phone_remote.png"
            frame={frame}
            delay={8}
            width={300}
            height={667}
            glow="rgba(47,199,189,0.24)"
            label="远程处理 · 已连接电脑"
            note="电脑工作流「风景 HDR 增强」"
          />
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 14 }}>
          {steps.map((step, index) => {
            const p = ease(frame, 34 + index * 10, 20);
            return (
              <React.Fragment key={step.key}>
                <div
                  style={{
                    display: 'flex',
                    gap: 18,
                    alignItems: 'center',
                    padding: '16px 22px',
                    borderRadius: 15,
                    background: 'rgba(14,20,27,0.76)',
                    border: `1px solid ${COLORS.line}`,
                    borderLeft: `3px solid ${step.color}`,
                    opacity: p,
                    transform: `translateX(${interpolate(p, [0, 1], [24, 0])}px)`,
                  }}
                >
                  <div
                    style={{
                      width: 46,
                      height: 46,
                      borderRadius: 14,
                      background: `${step.color}20`,
                      color: step.color,
                      fontSize: 19,
                      fontWeight: 800,
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'center',
                      flexShrink: 0,
                    }}
                  >
                    {step.key}
                  </div>
                  <div>
                    <div style={{ color: COLORS.paper, fontSize: 25, fontWeight: 800 }}>{step.title}</div>
                    <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 17.5, lineHeight: 1.5, marginTop: 4 }}>
                      {step.desc}
                    </div>
                  </div>
                </div>
                {index < steps.length - 1 ? (
                  <div style={{ paddingLeft: 42, color: 'rgba(255,250,241,0.3)', fontSize: 18, lineHeight: 0.6, opacity: p }}>
                    ↓
                  </div>
                ) : null}
              </React.Fragment>
            );
          })}

          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 9, marginTop: 4 }}>
            {[
              ['单张 / 批量上传', COLORS.teal],
              ['自动批量处理新照片', COLORS.orange],
              ['原图不动 · 可回滚', COLORS.violet],
              ['P2P 加密传输', COLORS.teal],
            ].map(([label, color], index) => (
              <Chip key={label} color={color} frame={frame} delay={82 + index * 6} size={16.5}>
                {label}
              </Chip>
            ))}
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const WorkflowScene = () => {
  const frame = useCurrentFrame();
  const blocks = [
    {
      value: '11+',
      unit: '个开源 ONNX 模型',
      title: '本机推理，零云端 GPU 费用',
      desc: '人脸修复、超分、降噪、抠图、补帧、去水印；模型按需下载，断点续传 + SHA-256 校验。',
      color: COLORS.teal,
    },
    {
      value: 'CUDA',
      unit: '优先 · CPU 回退',
      title: '把推理约束在可控的显存之内',
      desc: 'tile 分块 + 显存上限；缺少独立显卡也能跑，任务可取消、资源可释放。',
      color: COLORS.orange,
    },
    {
      value: 'DAG',
      unit: 'JSON 工作流',
      title: '拖拽连线，参数表单自动生成',
      desc: '新增模型不改界面代码；导入导出、预设复用都是零代码。',
      color: COLORS.violet,
    },
    {
      value: '按需',
      unit: '只被调用时才加载',
      title: '插件总线，把“模型”抽象成“能力”',
      desc: '描述符声明能力与参数 schema，节点自由组合；已接入 HEART、Real-ESRGAN、NAFNet、RestoreFormer++、BiRefNet-lite、RIFE 等。',
      color: COLORS.teal,
    },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="LUMACRAFT STUDIO · 节点工作流"
        title="把模型，变成可拖拽的能力"
        subtitle="按需下载 → 哈希校验 → 注册为节点 → 编排执行：模型只在被调用时加载，新增模型不改界面代码。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="特色二 · 可插拔本机模型总线"
            step="按需下载 → 哈希校验 → 注册为节点 → 编排执行"
            color={COLORS.orange}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 26, marginTop: 16, alignItems: 'stretch' }}>
        <div style={{ flex: 1, minWidth: 0, position: 'relative' }}>
          <WindowFrame
            title="LumaCraft Studio · 人物工作流 8 节点 7 连线"
            frame={frame}
            delay={10}
            style={{ width: '100%', height: 690 }}
          >
            <Img
              src={staticFile('workflow_aids.png')}
              style={{ width: '100%', height: '100%', objectFit: 'cover', objectPosition: 'center 42%', display: 'block' }}
            />
          </WindowFrame>
          <div
            style={{
              position: 'absolute',
              right: 18,
              bottom: 18,
              width: 356,
              borderRadius: 12,
              overflow: 'hidden',
              border: '2px solid rgba(255,255,255,0.78)',
              background: '#f5efe4',
              boxShadow: '0 18px 46px rgba(0,0,0,0.55)',
              opacity: ease(frame, 48, 22),
              transform: `translateY(${interpolate(ease(frame, 48, 22), [0, 1], [18, 0])}px)`,
            }}
          >
            <Img src={staticFile('pc_models.png')} style={{ width: '100%', display: 'block' }} />
            <div
              style={{
                padding: '7px 12px',
                background: '#11181f',
                color: COLORS.paper,
                fontSize: 14,
                fontWeight: 700,
                display: 'flex',
                justifyContent: 'space-between',
              }}
            >
              <span>模型管理 · 按需下载</span>
              <span style={{ color: COLORS.teal }}>SHA-256 · 断点续传</span>
            </div>
          </div>
        </div>

        <div style={{ width: 560, flexShrink: 0, display: 'flex', flexDirection: 'column', gap: 12 }}>
          {blocks.map((block, index) => {
            const p = ease(frame, 34 + index * 9, 20);
            return (
              <div
                key={block.value}
                style={{
                  flex: 1,
                  padding: '13px 18px',
                  borderRadius: 14,
                  background: 'rgba(14,20,27,0.76)',
                  border: `1px solid ${COLORS.line}`,
                  borderTop: `2px solid ${block.color}88`,
                  opacity: p,
                  transform: `translateY(${interpolate(p, [0, 1], [18, 0])}px)`,
                }}
              >
                <div style={{ display: 'flex', alignItems: 'baseline', gap: 10 }}>
                  <span style={{ color: block.color, fontSize: 34, fontWeight: 800, letterSpacing: -1 }}>{block.value}</span>
                  <span style={{ color: 'rgba(255,250,241,0.72)', fontSize: 17, fontWeight: 700 }}>{block.unit}</span>
                  <span style={{ marginLeft: 'auto', color: COLORS.paper, fontSize: 17, fontWeight: 700 }}>{block.title}</span>
                </div>
                <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 15.5, lineHeight: 1.5, marginTop: 6 }}>
                  {block.desc}
                </div>
              </div>
            );
          })}
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const ModelManagerScene = () => {
  const frame = useCurrentFrame();
  const p = rise(frame, 8);
  const cards = [
    {
      n: '①',
      title: '已安装 10 / 12 · 按需下载',
      desc: '模型只在被工作流调用时加载，不长期占用磁盘与内存；版本、体积、许可证一目了然。',
      color: COLORS.orange,
      box: { left: '20.6%', top: '11.2%', width: '16.8%', height: '5.6%' },
    },
    {
      n: '②',
      title: 'FP16 · CUDA / INT8 · CPU 兼容',
      desc: '同一能力提供不同精度与设备路径：有独显优先走 CUDA，没有独显自动回退 CPU。',
      color: COLORS.teal,
      box: { left: '20.8%', top: '35.2%', width: '50.6%', height: '11.8%' },
    },
    {
      n: '③',
      title: '本地导入 .onnx · 注册为节点',
      desc: '自定义模型直接加入节点库；新增模型由 schema 自动生成参数表单，不改界面代码。',
      color: COLORS.violet,
      box: { left: '59.2%', top: '24.6%', width: '11.4%', height: '9.6%' },
    },
    {
      n: '④',
      title: '断点续传 + 显式 SHA-256 校验',
      desc: '下载使用 .part 临时文件，支持暂停 / 取消后继续；未完成校验不会写成“已验证”。',
      color: COLORS.teal,
      box: { left: '20.8%', top: '74.6%', width: '49.4%', height: '4.8%' },
    },
    {
      n: '⑤',
      title: '视频专用 Real-ESRGAN x2plus · 2×',
      desc: '1080p→4K，512 分块；相比 4× 到 8K，显存与编码压力更低、吞吐更高。',
      color: COLORS.orange,
      box: { left: '20.8%', top: '60.8%', width: '50.6%', height: '12.6%' },
    },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="模型管理 · 具体展示"
        title="模型，按需下载；能力，一键接入"
        subtitle="模型只在被工作流调用时加载：下载支持断点续传，安装前可显式校验 SHA-256；导入 .onnx 即注册为节点，新增模型不改界面代码。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        maxSubtitle={1560}
        badge={
          <FeatureBadge
            feature="特色二 · 可插拔本机模型总线"
            step="具体展示 · 模型管理界面"
            color={COLORS.orange}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 26, marginTop: 18, alignItems: 'flex-start' }}>
        <div
          style={{
            width: 1010,
            flexShrink: 0,
            position: 'relative',
            aspectRatio: '1380 / 1025',
            borderRadius: 16,
            overflow: 'hidden',
            border: `1px solid ${COLORS.line}`,
            boxShadow: '0 34px 90px rgba(0,0,0,0.5)',
            opacity: clamp01(p),
            transform: `translateY(${interpolate(clamp01(p), [0, 1], [26, 0])}px) scale(${0.965 + 0.035 * clamp01(p)})`,
          }}
        >
          <Img src={staticFile('pc_models.png')} style={{ width: '100%', height: '100%', objectFit: 'cover', display: 'block' }} />
          {cards.map((card, index) => {
            const hp = ease(frame, 38 + index * 10, 20);
            const pulse = 0.5 + 0.5 * Math.sin((frame - index * 9) / 14);
            return (
              <div
                key={card.n}
                style={{
                  position: 'absolute',
                  left: card.box.left,
                  top: card.box.top,
                  width: card.box.width,
                  height: card.box.height,
                  borderRadius: 10,
                  border: `2px solid ${card.color}`,
                  background: `${card.color}12`,
                  boxShadow: `0 0 0 3px ${card.color}30, 0 0 22px ${card.color}66`,
                  opacity: hp * (0.58 + 0.34 * pulse),
                  pointerEvents: 'none',
                }}
              >
                <span
                  style={{
                    position: 'absolute',
                    left: -16,
                    top: -16,
                    width: 30,
                    height: 30,
                    borderRadius: 15,
                    background: card.color,
                    color: '#06141a',
                    fontSize: 16,
                    fontWeight: 800,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    boxShadow: '0 4px 14px rgba(0,0,0,0.45)',
                    opacity: hp,
                  }}
                >
                  {card.n}
                </span>
              </div>
            );
          })}
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 10 }}>
          <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', opacity: ease(frame, 28, 18) }}>
            <div style={{ color: COLORS.orange, fontSize: 19, fontWeight: 700, letterSpacing: 1.5 }}>
              把这个界面放大看：模型管理
            </div>
            <div style={{ color: 'rgba(255,250,241,0.5)', fontSize: 15 }}>Ctrl+M · 已安装 10 / 12</div>
          </div>
          {cards.map((card, index) => {
            const cp = ease(frame, 34 + index * 9, 20);
            return (
              <div
                key={card.n}
                style={{
                  display: 'flex',
                  gap: 13,
                  alignItems: 'flex-start',
                  padding: '11px 15px',
                  borderRadius: 14,
                  background: 'rgba(14,20,27,0.78)',
                  border: `1px solid ${COLORS.line}`,
                  borderLeft: `3px solid ${card.color}`,
                  opacity: cp,
                  transform: `translateX(${interpolate(cp, [0, 1], [22, 0])}px)`,
                }}
              >
                <div
                  style={{
                    width: 32,
                    height: 32,
                    borderRadius: 10,
                    background: `${card.color}22`,
                    color: card.color,
                    fontSize: 17,
                    fontWeight: 800,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    flexShrink: 0,
                    marginTop: 2,
                  }}
                >
                  {card.n}
                </div>
                <div style={{ minWidth: 0 }}>
                  <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 800 }}>{card.title}</div>
                  <div style={{ color: 'rgba(255,250,241,0.66)', fontSize: 15.5, lineHeight: 1.5, marginTop: 4 }}>
                    {card.desc}
                  </div>
                </div>
              </div>
            );
          })}
          <div style={{ display: 'flex', flexWrap: 'wrap', gap: 8, marginTop: 2 }}>
            {[
              ['11+ 个开源 ONNX 模型', COLORS.orange],
              ['模型只被调用时加载', COLORS.teal],
              ['零云端 GPU 费用', COLORS.violet],
            ].map(([label, color], index) => (
              <Chip key={label} color={color} frame={frame} delay={86 + index * 6} size={15.5}>
                {label}
              </Chip>
            ))}
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const GradeScene = () => {
  const frame = useCurrentFrame();
  const pan = interpolate(frame, [0, 300], [0, 1]);
  const panel = ease(frame, 140, 28);
  const chips = ['四向色轮', '主调色', '曲线', 'HSL 限定器', 'Power Window', 'LUT', '示波器', '2–4 图同步对比', '撤销历史'];
  return (
    <AbsoluteFill style={{ padding: '44px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="电脑调色 · 万象色轮"
        title="一次调色，100% 复现"
        subtitle="四向色轮、主调色、曲线、HSL、局部调整与 LUT——手动步骤可一键生成 load → 调色 → save 工作流。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={54}
        badge={<FeatureBadge feature="特色一 · 万象色轮（桌面调色台）" step="六步链路 ④ 调色 · 调色即工作流" color={COLORS.orange} frame={frame} />}
      />
      <div style={{ display: 'flex', gap: 10, marginTop: 14 }}>
        {chips.map((chip, index) => (
          <Chip key={chip} color={index % 2 === 0 ? COLORS.orange : COLORS.teal} frame={frame} delay={24 + index * 5} size={16}>
            {chip}
          </Chip>
        ))}
      </div>
      <div style={{ flex: 1, position: 'relative', marginTop: 14, minHeight: 0 }}>
        <div
          style={{
            position: 'absolute',
            inset: 0,
            borderRadius: 16,
            overflow: 'hidden',
            border: `1px solid ${COLORS.line}`,
            boxShadow: '0 36px 100px rgba(0,0,0,0.45)',
            opacity: ease(frame, 10, 22),
          }}
        >
          <Img
            src={staticFile('pc_grade_new.png')}
            style={{
              width: '100%',
              height: '100%',
              objectFit: 'cover',
              transform: `scale(${1 + pan * 0.028})`,
            }}
          />
          <div
            style={{
              position: 'absolute',
              inset: 0,
              background: 'linear-gradient(180deg, rgba(8,12,16,0) 55%, rgba(8,12,16,0.62) 100%)',
            }}
          />
        </div>
        <div
          style={{
            position: 'absolute',
            right: 22,
            top: 22,
            bottom: 22,
            width: 372,
            borderRadius: 14,
            overflow: 'hidden',
            border: `1px solid ${COLORS.lineStrong}`,
            background: 'rgba(12,17,23,0.97)',
            boxShadow: '0 28px 74px rgba(0,0,0,0.55)',
            opacity: panel,
            transform: `translateX(${interpolate(panel, [0, 1], [34, 0])}px)`,
          }}
        >
          <Img src={staticFile('pc_grade_panel.png')} style={{ width: '100%', height: '100%', objectFit: 'cover' }} />
        </div>
        <div
          style={{
            position: 'absolute',
            left: 20,
            bottom: 20,
            width: 560,
            padding: '14px 18px',
            borderRadius: 14,
            border: `1px solid ${COLORS.teal}66`,
            background: 'rgba(10,16,22,0.9)',
            boxShadow: '0 18px 44px rgba(0,0,0,0.45)',
            opacity: ease(frame, 54, 22),
            transform: `translateY(${interpolate(ease(frame, 54, 22), [0, 1], [16, 0])}px)`,
          }}
        >
          <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 800 }}>
            调色即工作流
            <span style={{ color: COLORS.teal, fontSize: 17, fontWeight: 700, marginLeft: 10 }}>
              参数 100% 复现，跨照片复用
            </span>
          </div>
          <div style={{ color: 'rgba(255,250,241,0.66)', fontSize: 15.5, lineHeight: 1.5, marginTop: 4 }}>
            手动调色一键生成 load → 调色 → save 的确定性工作流；调色预设随工作流保存，换设备、换照片都能复用。
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const CompareScene = () => {
  const frame = useCurrentFrame();
  const caption = ease(frame, 30, 22);
  return (
    <AbsoluteFill style={{ padding: '40px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="调色前后 · 细节放大"
        title="细节，经得起放大"
        subtitle="拖动分割线，从整体影调到 100% 细节；不是“一键滤镜”，而是可解释、可复现的调色。"
        frame={frame}
        accent={COLORS.teal}
        titleSize={52}
        badge={<FeatureBadge feature="特色一 · 前后对比与细节放大" step="调色 · 不靠猜，靠看" color={COLORS.teal} frame={frame} />}
      />
      <WindowFrame
        title="LumaCraft Studio · 原图 / 对比 / 效果"
        frame={frame}
        delay={8}
        style={{ width: 1500, height: 834, margin: '16px auto 0' }}
      >
        <Video
          src={staticFile('compare_demo_fast.mp4')}
          muted
          style={{ width: '100%', height: '100%', objectFit: 'cover', display: 'block' }}
        />
        <div
          style={{
            position: 'absolute',
            left: 22,
            bottom: 18,
            padding: '10px 16px',
            borderRadius: 10,
            background: 'rgba(8,12,16,0.76)',
            border: `1px solid ${COLORS.line}`,
            color: 'rgba(255,250,241,0.9)',
            fontSize: 17,
            fontFamily: font,
            opacity: caption,
          }}
        >
          拖动分割线，看清每一处细节
        </div>
        <div
          style={{
            position: 'absolute',
            right: 22,
            top: 18,
            padding: '8px 14px',
            borderRadius: 999,
            background: 'rgba(8,12,16,0.72)',
            border: '1px solid rgba(255,255,255,0.2)',
            color: 'rgba(255,250,241,0.82)',
            fontSize: 15,
            fontFamily: font,
            opacity: caption,
          }}
        >
          万象色轮 · 四向色轮 + 曲线 + HSL
        </div>
      </WindowFrame>
    </AbsoluteFill>
  );
};

export const VideoScene = () => {
  const frame = useCurrentFrame();
  const left = rise(frame, 16);
  const right = rise(frame, 28);
  const pipe = [
    { title: '抽帧 / 预取解码', desc: 'FFmpeg 抽帧 · 预取通道', color: COLORS.violet },
    { title: '逐帧融合链', desc: '降采样 · 调色 · 美颜 · 人脸修复，内存中一趟完成', color: COLORS.teal },
    { title: 'RIFE 补帧 2× / 4×', desc: '序列级节点；单张图片自动跳过', color: COLORS.orange },
    { title: '异步写盘 → 编码', desc: '保留原音轨 · 并发路数 1–8 可调', color: COLORS.teal },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="视频处理 · 同一条节点链"
        title="视频，也按同一套工作流修"
        subtitle="播放中实时调色，拖动进度条即时生效；正式导出时 RIFE 补帧、2× 超分、人脸修复逐帧执行，并保留原音轨。"
        frame={frame}
        accent={COLORS.orange}
        titleSize={52}
        badge={
          <FeatureBadge
            feature="特色一 · 一体化影像流水线"
            step="六步链路 ③ 工作流批量处理 · 视频逐帧节点处理"
            color={COLORS.orange}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', justifyContent: 'center', gap: 24, marginTop: 14 }}>
        <div
          style={{
            width: 790,
            opacity: left,
            transform: `translateY(${interpolate(left, [0, 1], [26, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('pc_video_live.png')}
            style={{
              width: '100%',
              height: 436,
              objectFit: 'cover',
              borderRadius: 14,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 26px 68px rgba(0,0,0,0.38)',
              display: 'block',
            }}
          />
          <div style={{ color: COLORS.teal, fontSize: 18.5, fontWeight: 700, marginTop: 9 }}>
            播放中实时调色：拖动色轮，下一帧即时生效
          </div>
        </div>
        <div
          style={{
            width: 790,
            opacity: right,
            transform: `translateY(${interpolate(right, [0, 1], [26, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('pc_video_workflow.png')}
            style={{
              width: '100%',
              height: 436,
              objectFit: 'cover',
              borderRadius: 14,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 26px 68px rgba(0,0,0,0.38)',
              display: 'block',
            }}
          />
          <div style={{ color: COLORS.orange, fontSize: 18.5, fontWeight: 700, marginTop: 9 }}>
            视频工作流：补帧（RIFE）· 2× 超分 · 导出保留原音轨
          </div>
        </div>
      </div>

      <div style={{ display: 'flex', alignItems: 'stretch', gap: 0, marginTop: 12 }}>
        {pipe.map((step, index) => {
          const p = ease(frame, 48 + index * 10, 18);
          return (
            <React.Fragment key={step.title}>
              <div
                style={{
                  flex: 1,
                  padding: '11px 15px',
                  borderRadius: 12,
                  border: `1px solid ${step.color}55`,
                  background: 'rgba(14,20,27,0.76)',
                  opacity: p,
                  transform: `translateY(${interpolate(p, [0, 1], [14, 0])}px)`,
                }}
              >
                <div style={{ color: step.color, fontSize: 12.5, fontWeight: 700, letterSpacing: 1.5 }}>
                  STEP {index + 1}
                </div>
                <div style={{ color: COLORS.paper, fontSize: 19.5, fontWeight: 800, marginTop: 3 }}>{step.title}</div>
                <div style={{ color: 'rgba(255,250,241,0.6)', fontSize: 14.5, lineHeight: 1.45, marginTop: 3 }}>
                  {step.desc}
                </div>
              </div>
              {index < pipe.length - 1 ? (
                <div
                  style={{
                    width: 34,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    color: COLORS.teal,
                    fontSize: 22,
                    fontWeight: 700,
                    opacity: p,
                  }}
                >
                  →
                </div>
              ) : null}
            </React.Fragment>
          );
        })}
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', justifyContent: 'center', gap: 9, marginTop: 10 }}>
        {[
          ['视频超分自动切换 Real-ESRGAN x2plus 2×（tile 512）', COLORS.teal],
          ['补帧 2×：帧率 ×2、帧数 (N−1)×2+1', COLORS.orange],
          ['compress 节点视频自动跳过', COLORS.violet],
          ['192 MB 像素预算 · GPU 不空转', COLORS.teal],
        ].map(([label, color], index) => (
          <Chip key={label} color={color} frame={frame} delay={86 + index * 6} size={15.5}>
            {label}
          </Chip>
        ))}
      </div>
    </AbsoluteFill>
  );
};
