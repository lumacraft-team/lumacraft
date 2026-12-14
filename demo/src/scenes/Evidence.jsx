import React from 'react';
import { AbsoluteFill, Easing, Img, interpolate, staticFile, useCurrentFrame } from 'remotion';
import {
  COLORS,
  font,
  ease,
  rise,
  clamp01,
  FeatureBadge,
  SceneHeader,
  Reveal,
} from '../theme';

export const WipeCompare = ({
  frame,
  leftSrc,
  rightSrc,
  leftLabel,
  rightLabel,
  leftColor = COLORS.teal,
  pos = 0.5,
  delay = 0,
  style = {},
}) => {
  const p = clamp01(rise(frame, delay));
  return (
    <div
      style={{
        position: 'relative',
        width: '100%',
        aspectRatio: '795 / 570',
        borderRadius: 16,
        overflow: 'hidden',
        border: `1px solid ${COLORS.line}`,
        background: '#06090c',
        boxShadow: '0 28px 74px rgba(0,0,0,0.48)',
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [26, 0])}px)`,
        ...style,
      }}
    >
      <Img
        src={staticFile(rightSrc)}
        style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', objectFit: 'cover', display: 'block' }}
      />
      <div style={{ position: 'absolute', inset: 0, clipPath: `inset(0 ${(1 - pos) * 100}% 0 0)` }}>
        <Img
          src={staticFile(leftSrc)}
          style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', objectFit: 'cover', display: 'block' }}
        />
      </div>

      <div
        style={{
          position: 'absolute',
          left: 14,
          top: 14,
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          padding: '7px 13px',
          borderRadius: 999,
          background: 'rgba(7,11,15,0.82)',
          border: `1px solid ${leftColor}88`,
          color: COLORS.paper,
          fontFamily: font,
          fontSize: 16,
          fontWeight: 700,
          opacity: pos > 0.12 ? 1 : 0.35,
        }}
      >
        <span style={{ width: 8, height: 8, borderRadius: 8, background: leftColor }} />
        {leftLabel}
      </div>
      <div
        style={{
          position: 'absolute',
          right: 14,
          top: 14,
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          padding: '7px 13px',
          borderRadius: 999,
          background: 'rgba(7,11,15,0.82)',
          border: '1px solid rgba(255,255,255,0.24)',
          color: 'rgba(255,250,241,0.9)',
          fontFamily: font,
          fontSize: 16,
          fontWeight: 700,
          opacity: pos < 0.88 ? 1 : 0.35,
        }}
      >
        <span style={{ width: 8, height: 8, borderRadius: 8, background: COLORS.muted }} />
        {rightLabel}
      </div>

      <div
        style={{
          position: 'absolute',
          top: 0,
          bottom: 0,
          left: `calc(${pos * 100}% - 1px)`,
          width: 2,
          background: 'rgba(255,255,255,0.94)',
          boxShadow: '0 0 14px rgba(0,0,0,0.65)',
        }}
      />
      <div
        style={{
          position: 'absolute',
          left: `${pos * 100}%`,
          top: '52%',
          transform: 'translate(-50%, -50%)',
          width: 46,
          height: 46,
          borderRadius: 23,
          background: COLORS.paper,
          color: COLORS.ink,
          display: 'flex',
          alignItems: 'center',
          justifyContent: 'center',
          fontSize: 21,
          fontWeight: 800,
          boxShadow: '0 8px 24px rgba(0,0,0,0.5)',
          border: `2px solid ${leftColor}`,
          fontFamily: font,
        }}
      >
        ⇄
      </div>
    </div>
  );
};

export const DetailInset = ({
  leftSrc,
  rightSrc,
  leftTag = '应用',
  rightTag = '原生',
  leftColor = COLORS.teal,
  width = 300,
  pos = 0.5,
  frame,
  delay = 34,
}) => {
  const p = ease(frame, delay, 20);
  return (
    <div
      style={{
        width,
        borderRadius: 12,
        overflow: 'hidden',
        border: '2px solid rgba(255,255,255,0.82)',
        boxShadow: '0 18px 44px rgba(0,0,0,0.55)',
        background: '#06090c',
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [14, 0])}px)`,
        fontFamily: font,
      }}
    >
      <div style={{ position: 'relative', width: '100%', aspectRatio: '940 / 520' }}>
        <Img
          src={staticFile(rightSrc)}
          style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', objectFit: 'cover', display: 'block' }}
        />
        <div style={{ position: 'absolute', inset: 0, clipPath: `inset(0 ${(1 - pos) * 100}% 0 0)` }}>
          <Img
            src={staticFile(leftSrc)}
            style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', objectFit: 'cover', display: 'block' }}
          />
        </div>
        <div
          style={{
            position: 'absolute',
            top: 0,
            bottom: 0,
            left: `calc(${pos * 100}% - 1px)`,
            width: 2,
            background: 'rgba(255,255,255,0.92)',
          }}
        />
        <div
          style={{
            position: 'absolute',
            left: 8,
            top: 7,
            padding: '3px 8px',
            borderRadius: 6,
            background: 'rgba(7,11,15,0.72)',
            color: leftColor,
            fontSize: 12.5,
            fontWeight: 700,
          }}
        >
          {leftTag}
        </div>
        <div
          style={{
            position: 'absolute',
            right: 8,
            top: 7,
            padding: '3px 8px',
            borderRadius: 6,
            background: 'rgba(7,11,15,0.72)',
            color: 'rgba(255,250,241,0.85)',
            fontSize: 12.5,
            fontWeight: 700,
          }}
        >
          {rightTag}
        </div>
      </div>
      <div
        style={{
          display: 'flex',
          justifyContent: 'space-between',
          alignItems: 'center',
          padding: '5px 10px',
          background: 'rgba(7,11,15,0.92)',
          color: 'rgba(255,250,241,0.66)',
          fontSize: 12.5,
          letterSpacing: 0.6,
        }}
      >
        <span>100% 细节放大</span>
        <span style={{ color: leftColor, fontWeight: 700 }}>左 {leftTag} / 右 {rightTag}</span>
      </div>
    </div>
  );
};

const HeroMetric = ({ frame, delay, label, note, value, color, barPct }) => {
  const p = ease(frame, delay, 18);
  return (
    <div
      style={{
        padding: '13px 18px',
        borderRadius: 14,
        background: 'rgba(14,20,27,0.78)',
        border: `1px solid ${COLORS.line}`,
        opacity: p,
        transform: `translateX(${interpolate(p, [0, 1], [20, 0])}px)`,
      }}
    >
      <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', gap: 14 }}>
        <div>
          <div style={{ color: 'rgba(255,250,241,0.88)', fontSize: 20, fontWeight: 700 }}>{label}</div>
          <div style={{ color: 'rgba(255,250,241,0.46)', fontSize: 14.5, marginTop: 3 }}>{note}</div>
        </div>
        <div style={{ color, fontSize: 50, fontWeight: 800, letterSpacing: -1.5, lineHeight: 1 }}>{value}</div>
      </div>
      <div style={{ height: 7, borderRadius: 4, background: 'rgba(255,255,255,0.09)', marginTop: 10, overflow: 'hidden' }}>
        <div
          style={{
            height: '100%',
            width: `${barPct * ease(frame, delay + 8, 28)}%`,
            borderRadius: 4,
            background: `linear-gradient(90deg, ${color}99, ${color})`,
          }}
        />
      </div>
    </div>
  );
};

const SmallMetric = ({ frame, delay, label, value, color }) => {
  const p = ease(frame, delay, 18);
  return (
    <div
      style={{
        flex: 1,
        padding: '11px 12px',
        borderRadius: 12,
        background: 'rgba(14,20,27,0.72)',
        border: `1px solid ${COLORS.line}`,
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [14, 0])}px)`,
        textAlign: 'center',
      }}
    >
      <div style={{ color: COLORS.muted, fontSize: 14 }}>{label}</div>
      <div style={{ color, fontSize: 26, fontWeight: 800, marginTop: 4, letterSpacing: -0.5 }}>{value}</div>
    </div>
  );
};

export const HuaweiCompareScene = () => {
  const frame = useCurrentFrame();
  const pos = interpolate(
    frame,
    [30, 145, 175, 295, 325, 380, 420],
    [0.5, 0.9, 0.9, 0.12, 0.12, 0.5, 0.5],
    {
      extrapolateLeft: 'clamp',
      extrapolateRight: 'clamp',
      easing: Easing.inOut(Easing.cubic),
    }
  );
  const caption = ease(frame, 24, 20);
  const verdict = ease(frame, 92, 24);
  const footnote = ease(frame, 116, 22);
  return (
    <AbsoluteFill style={{ padding: '48px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="实拍对比 01 · 华为 MatePad（BTK-W00 · HarmonyOS 4.2.0）"
        title="同一台平板，为什么我们的照片更出彩"
        subtitle="LumaCraft 应用 vs 华为原生相机直出 · 同一场景、同一机位、2200×1440 原图"
        frame={frame}
        accent={COLORS.teal}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="特色一 · 一体化影像流水线"
            step="拍摄环节 · 影调与色彩实拍实证"
            color={COLORS.teal}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 28, marginTop: 22, alignItems: 'flex-start' }}>
        <div style={{ width: 1040, flexShrink: 0 }}>
          <div style={{ position: 'relative' }}>
            <WipeCompare
              frame={frame}
              delay={8}
              leftSrc="hw_app.jpg"
              rightSrc="hw_native.jpg"
              leftLabel="LumaCraft 应用"
              rightLabel="华为原生相机"
              leftColor={COLORS.teal}
              pos={pos}
            />
            <div style={{ position: 'absolute', right: 16, bottom: 16 }}>
              <DetailInset
                frame={frame}
                delay={38}
                leftSrc="hw_detail_app.jpg"
                rightSrc="hw_detail_native.jpg"
                leftTag="应用"
                rightTag="原生"
                width={292}
                pos={0.5}
              />
            </div>
          </div>
          <div
            style={{
              display: 'flex',
              justifyContent: 'space-between',
              alignItems: 'center',
              marginTop: 10,
              opacity: caption,
            }}
          >
            <div style={{ color: 'rgba(255,250,241,0.46)', fontSize: 15.5 }}>
              MatePad · 骁龙 7 Gen 1 · 8GB + 256GB · HarmonyOS 4.2.0 · 2200×1440
            </div>
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                gap: 8,
                padding: '6px 13px',
                borderRadius: 999,
                border: `1px solid ${COLORS.lineStrong}`,
                background: 'rgba(10,16,22,0.72)',
                color: 'rgba(255,250,241,0.85)',
                fontSize: 15.5,
                fontWeight: 600,
              }}
            >
              <span style={{ color: COLORS.teal }}>⇄</span>
              滑动分割线，看同一场景的两种成像
            </div>
          </div>
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 11 }}>
          <div style={{ color: COLORS.teal, fontSize: 19, fontWeight: 700, letterSpacing: 1.5, opacity: ease(frame, 30, 18) }}>
            比原生相机，我们强在哪
          </div>
          <HeroMetric frame={frame} delay={38} label="平均亮度" note="画面更通透，暗部不灰" value="+10.7%" color={COLORS.teal} barPct={89} />
          <HeroMetric frame={frame} delay={48} label="对比度" note="层次更分明，画面不发平" value="+8.4%" color={COLORS.teal} barPct={70} />
          <HeroMetric frame={frame} delay={58} label="色彩丰富度" note="花木与建筑色彩更饱满" value="+8.2%" color={COLORS.orange} barPct={68} />

          <div style={{ display: 'flex', gap: 10 }}>
            <SmallMetric frame={frame} delay={70} label="结构一致性 SSIM" value="0.944" color={COLORS.violet} />
            <SmallMetric frame={frame} delay={76} label="色彩偏差 ΔE2000" value="4.43" color={COLORS.orange} />
            <SmallMetric frame={frame} delay={82} label="高光裁剪（应用 / 原生）" value="0.19% / 0.09%" color={COLORS.muted} />
          </div>

          <div
            style={{
              marginTop: 4,
              padding: '13px 18px',
              borderRadius: 14,
              border: `1px solid ${COLORS.teal}66`,
              background: 'linear-gradient(120deg, rgba(47,199,189,0.15), rgba(14,20,27,0.72))',
              opacity: verdict,
              transform: `translateY(${interpolate(verdict, [0, 1], [14, 0])}px)`,
            }}
          >
            <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 800 }}>
              不是套一层滤镜
              <span style={{ color: COLORS.teal, fontWeight: 700, fontSize: 18, marginLeft: 10 }}>
                亮度 · 层次 · 色彩三项同时提升
              </span>
            </div>
            <div style={{ color: 'rgba(255,250,241,0.72)', fontSize: 16.5, lineHeight: 1.55, marginTop: 5 }}>
              差异来自影调与色彩风格；像素结构仍贴近原生（SSIM 0.944），细节不凭空生成。
            </div>
          </div>
          <div style={{ color: 'rgba(255,250,241,0.42)', fontSize: 14.5, lineHeight: 1.5, opacity: footnote }}>
            诚实说明：高光裁剪 0.19% vs 0.09%，强光场景的高光控制仍有优化空间。
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const OldPhoneCompatScene = () => {
  const frame = useCurrentFrame();
  const pos = interpolate(
    frame,
    [30, 140, 170, 280, 310, 360, 390],
    [0.5, 0.88, 0.88, 0.13, 0.13, 0.5, 0.5],
    {
      extrapolateLeft: 'clamp',
      extrapolateRight: 'clamp',
      easing: Easing.inOut(Easing.cubic),
    }
  );
  const checks = ['拍照', '实时 LUT', '相册整理', '局域网回传', '电脑工作流'];
  const tiers = [
    { key: 'A', name: '旗舰', note: '满配预览与 LUT 能力', color: COLORS.teal },
    { key: 'B', name: '均衡', note: '自动降预览分辨率', color: COLORS.orange },
    { key: 'C', name: '稳定优先', note: '功能裁剪，不崩溃', color: COLORS.violet },
  ];
  const tiles = [
    { label: '结构一致性 SSIM', value: '0.899', color: COLORS.violet },
    { label: '色彩偏差 ΔE2000', value: '5.47', color: COLORS.orange },
    { label: '平均亮度差', value: '−10.1%', color: COLORS.teal },
    { label: '对比度差', value: '−7.1%', color: COLORS.teal },
  ];
  const device = ease(frame, 24, 20);
  return (
    <AbsoluteFill style={{ padding: '48px 80px', fontFamily: font }}>
      <SceneHeader
        kicker="实拍对比 02 · 老机型兼容（2018 年机型）"
        title="四年前的老手机，也能跑通整条链路"
        subtitle="HUAWEI STK-AL00 · Kirin 710F · HarmonyOS 3.0.0 · 8GB + 128GB · 2340×1080"
        frame={frame}
        accent={COLORS.violet}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="特色三 · 多端同构与硬件分级自适应"
            step="HarmonyOS / Android / Windows · A / B / C 三档降载"
            color={COLORS.violet}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 28, marginTop: 22, alignItems: 'flex-start' }}>
        <div style={{ width: 960, flexShrink: 0 }}>
          <div style={{ position: 'relative' }}>
            <WipeCompare
              frame={frame}
              delay={8}
              leftSrc="old_app.jpg"
              rightSrc="old_native.jpg"
              leftLabel="LumaCraft 应用（老手机）"
              rightLabel="华为原生相机（老手机）"
              leftColor={COLORS.violet}
              pos={pos}
            />
            <div style={{ position: 'absolute', right: 16, bottom: 16 }}>
              <DetailInset
                frame={frame}
                delay={38}
                leftSrc="old_detail_app.jpg"
                rightSrc="old_detail_native.jpg"
                leftTag="应用"
                rightTag="原生"
                leftColor={COLORS.violet}
                width={276}
                pos={0.5}
              />
            </div>
          </div>
          <div
            style={{
              display: 'flex',
              justifyContent: 'space-between',
              alignItems: 'center',
              marginTop: 10,
              opacity: device,
            }}
          >
            <div style={{ color: 'rgba(255,250,241,0.46)', fontSize: 15.5 }}>
              HUAWEI STK-AL00 · 2018 年机型 · Kirin 710F · 8GB + 128GB · HarmonyOS 3.0.0 · 2340×1080
            </div>
            <div
              style={{
                display: 'flex',
                alignItems: 'center',
                gap: 8,
                padding: '6px 13px',
                borderRadius: 999,
                border: `1px solid ${COLORS.lineStrong}`,
                background: 'rgba(10,16,22,0.72)',
                color: 'rgba(255,250,241,0.85)',
                fontSize: 15.5,
                fontWeight: 600,
              }}
            >
              <span style={{ color: COLORS.violet }}>⇄</span>
              滑动对比
            </div>
          </div>
        </div>

        <div style={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', gap: 12 }}>
          <Reveal frame={frame} delay={34}>
            <div
              style={{
                padding: '13px 18px',
                borderRadius: 14,
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(14,20,27,0.78)',
              }}
            >
              <div style={{ display: 'flex', alignItems: 'baseline', gap: 12 }}>
                <span style={{ color: COLORS.paper, fontSize: 21, fontWeight: 800 }}>硬件分级，降级不崩溃</span>
                <span style={{ color: 'rgba(255,250,241,0.5)', fontSize: 14.5 }}>
                  按设备能力自动调整预览分辨率、LUT 路径与 Pro 功能
                </span>
              </div>
              <div style={{ display: 'flex', gap: 10, marginTop: 10 }}>
                {tiers.map((tier, index) => {
                  const p = ease(frame, 42 + index * 7, 16);
                  return (
                    <div
                      key={tier.key}
                      style={{
                        flex: 1,
                        display: 'flex',
                        alignItems: 'center',
                        gap: 9,
                        padding: '7px 10px',
                        borderRadius: 10,
                        background: 'rgba(255,250,241,0.045)',
                        border: `1px solid ${tier.color}44`,
                        opacity: p,
                      }}
                    >
                      <span
                        style={{
                          width: 24,
                          height: 24,
                          borderRadius: 8,
                          background: `${tier.color}26`,
                          color: tier.color,
                          fontSize: 14,
                          fontWeight: 800,
                          display: 'flex',
                          alignItems: 'center',
                          justifyContent: 'center',
                          flexShrink: 0,
                        }}
                      >
                        {tier.key}
                      </span>
                      <div style={{ minWidth: 0 }}>
                        <div style={{ color: COLORS.paper, fontSize: 14.5, fontWeight: 700 }}>{tier.name}</div>
                        <div style={{ color: 'rgba(255,250,241,0.48)', fontSize: 12.5, whiteSpace: 'nowrap' }}>
                          {tier.note}
                        </div>
                      </div>
                    </div>
                  );
                })}
              </div>
            </div>
          </Reveal>

          <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8 }}>
            {checks.map((check, index) => {
              const p = ease(frame, 62 + index * 8, 16);
              return (
                <React.Fragment key={check}>
                  <div
                    style={{
                      display: 'inline-flex',
                      alignItems: 'center',
                      gap: 7,
                      padding: '7px 13px',
                      borderRadius: 999,
                      background: 'rgba(47,199,189,0.10)',
                      border: '1px solid rgba(47,199,189,0.34)',
                      color: COLORS.paper,
                      fontSize: 16,
                      fontWeight: 600,
                      opacity: p,
                      transform: `translateY(${interpolate(p, [0, 1], [10, 0])}px)`,
                    }}
                  >
                    <span style={{ color: COLORS.teal, fontWeight: 800 }}>✓</span>
                    {check}
                  </div>
                  {index < checks.length - 1 ? (
                    <span style={{ color: 'rgba(255,250,241,0.3)', fontSize: 15, opacity: p }}>→</span>
                  ) : null}
                </React.Fragment>
              );
            })}
          </div>

          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10 }}>
            {tiles.map((tile, index) => {
              const p = ease(frame, 82 + index * 7, 16);
              return (
                <div
                  key={tile.label}
                  style={{
                    padding: '10px 14px',
                    borderRadius: 12,
                    background: 'rgba(14,20,27,0.72)',
                    border: `1px solid ${COLORS.line}`,
                    opacity: p,
                    transform: `translateY(${interpolate(p, [0, 1], [12, 0])}px)`,
                  }}
                >
                  <div style={{ color: COLORS.muted, fontSize: 14 }}>{tile.label}</div>
                  <div style={{ color: tile.color, fontSize: 27, fontWeight: 800, marginTop: 2 }}>{tile.value}</div>
                </div>
              );
            })}
          </div>
          <div style={{ color: 'rgba(255,250,241,0.46)', fontSize: 14.5, opacity: ease(frame, 104, 18) }}>
            高光裁剪 0.86% vs 0% · 细节能量（Laplacian）−15.6% · 色彩丰富度 −9.4%
          </div>

          <div
            style={{
              padding: '12px 18px',
              borderRadius: 14,
              border: `1px solid ${COLORS.orange}66`,
              background: 'linear-gradient(120deg, rgba(243,154,75,0.14), rgba(14,20,27,0.72))',
              opacity: ease(frame, 112, 22),
              transform: `translateY(${interpolate(ease(frame, 112, 22), [0, 1], [14, 0])}px)`,
            }}
          >
            <div style={{ color: COLORS.paper, fontSize: 20, fontWeight: 800 }}>
              结论：兼容性优先
              <span style={{ color: COLORS.orange, fontWeight: 700, fontSize: 16.5, marginLeft: 10 }}>
                不崩溃 · 能拍 · 能回传 · 能跑通工作流
              </span>
            </div>
            <div style={{ color: 'rgba(255,250,241,0.72)', fontSize: 16, lineHeight: 1.55, marginTop: 5 }}>
              结构与原生基本一致；亮度与细节仍有差距，曝光与高光策略列入下一版优化。
            </div>
          </div>

          <Reveal frame={frame} delay={128}>
            <div
              style={{
                padding: '12px 16px',
                borderRadius: 14,
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(14,20,27,0.66)',
              }}
            >
              <div style={{ color: COLORS.paper, fontSize: 18, fontWeight: 800, marginBottom: 9 }}>
                多端同构：一次定义，三端降级
              </div>
              <div style={{ display: 'flex', gap: 9 }}>
                {[
                  { name: 'HarmonyOS', desc: '双原生应用 · ArkTS / ArkUI', color: COLORS.teal },
                  { name: 'Android', desc: '双原生应用 · Kotlin', color: COLORS.orange },
                  { name: 'Windows', desc: '.NET / WPF · ONNX Runtime', color: COLORS.violet },
                ].map((platform) => (
                  <div
                    key={platform.name}
                    style={{
                      flex: 1,
                      padding: '8px 10px',
                      borderRadius: 10,
                      background: 'rgba(255,250,241,0.045)',
                      borderLeft: `2px solid ${platform.color}`,
                    }}
                  >
                    <div style={{ color: platform.color, fontSize: 15.5, fontWeight: 800 }}>{platform.name}</div>
                    <div style={{ color: 'rgba(255,250,241,0.55)', fontSize: 12.5, marginTop: 3, whiteSpace: 'nowrap' }}>
                      {platform.desc}
                    </div>
                  </div>
                ))}
              </div>
            </div>
          </Reveal>
        </div>
      </div>
    </AbsoluteFill>
  );
};
