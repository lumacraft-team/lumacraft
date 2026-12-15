import React from 'react';
import { AbsoluteFill, Easing, Img, interpolate, staticFile } from 'remotion';
import {
  COLORS,
  font,
  ease,
  rise,
  clamp01,
  useCurrentFrame,
  CountUp,
  FeatureBadge,
  SceneHeader,
  Reveal,
  Chip,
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
  const pulse = 0.5 + 0.5 * Math.sin(frame / 8);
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
        transform: `translateY(${interpolate(p, [0, 1], [28, 0])}px) scale(${0.965 + 0.035 * p})`,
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
          width: 64 + pulse * 12,
          height: 64 + pulse * 12,
          borderRadius: '50%',
          border: `2px solid ${leftColor}`,
          opacity: 0.35 * (1 - pulse),
          pointerEvents: 'none',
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
          boxShadow: `0 8px 24px rgba(0,0,0,0.5), 0 0 ${14 + pulse * 14}px ${leftColor}88`,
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
  const p = clamp01(rise(frame, delay, 16));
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
        transform: `translateY(${interpolate(p, [0, 1], [18, 0])}px) scale(${0.86 + 0.14 * p})`,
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

const HeroMetric = ({ frame, delay, label, note, value, color, barPct, count }) => {
  const p = ease(frame, delay, 22);
  return (
    <div
      style={{
        padding: '13px 18px',
        borderRadius: 14,
        background: 'rgba(14,20,27,0.78)',
        border: `1px solid ${COLORS.line}`,
        opacity: p,
        transform: `translateX(${interpolate(p, [0, 1], [26, 0])}px) scale(${0.985 + 0.015 * p})`,
      }}
    >
      <div style={{ display: 'flex', alignItems: 'baseline', justifyContent: 'space-between', gap: 14 }}>
        <div>
          <div style={{ color: 'rgba(255,250,241,0.88)', fontSize: 20, fontWeight: 700 }}>{label}</div>
          <div style={{ color: 'rgba(255,250,241,0.46)', fontSize: 14.5, marginTop: 3 }}>{note}</div>
        </div>
        <div style={{ color, fontSize: 50, fontWeight: 800, letterSpacing: -1.5, lineHeight: 1, fontVariantNumeric: 'tabular-nums' }}>
          {count ? (
            <CountUp
              frame={frame}
              start={delay + 4}
              duration={30}
              to={count.to}
              decimals={count.decimals ?? 1}
              prefix={count.prefix ?? ''}
              suffix={count.suffix ?? ''}
            />
          ) : (
            value
          )}
        </div>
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

const SmallMetric = ({ frame, delay, label, value, color, count }) => {
  const p = ease(frame, delay, 20);
  return (
    <div
      style={{
        flex: 1,
        padding: '11px 12px',
        borderRadius: 12,
        background: 'rgba(14,20,27,0.72)',
        border: `1px solid ${COLORS.line}`,
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [16, 0])}px) scale(${0.97 + 0.03 * p})`,
        textAlign: 'center',
      }}
    >
      <div style={{ color: COLORS.muted, fontSize: 14 }}>{label}</div>
      <div style={{ color, fontSize: 26, fontWeight: 800, marginTop: 4, letterSpacing: -0.5, fontVariantNumeric: 'tabular-nums' }}>
        {count ? (
          <CountUp
            frame={frame}
            start={delay + 2}
            duration={26}
            to={count.to}
            decimals={count.decimals ?? 2}
            prefix={count.prefix ?? ''}
            suffix={count.suffix ?? ''}
          />
        ) : (
          value
        )}
      </div>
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
            feature="特色三 · 多端同构与硬件自适应"
            step="实拍对比 01 · 华为 MatePad · HarmonyOS 4.2.0"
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
          <HeroMetric
            frame={frame}
            delay={38}
            label="平均亮度"
            note="画面更通透，暗部不灰"
            value="+10.7%"
            color={COLORS.teal}
            barPct={89}
            count={{ to: 10.7, prefix: '+', suffix: '%' }}
          />
          <HeroMetric
            frame={frame}
            delay={48}
            label="对比度"
            note="层次更分明，画面不发平"
            value="+8.4%"
            color={COLORS.teal}
            barPct={70}
            count={{ to: 8.4, prefix: '+', suffix: '%' }}
          />
          <HeroMetric
            frame={frame}
            delay={58}
            label="色彩丰富度"
            note="花木与建筑色彩更饱满"
            value="+8.2%"
            color={COLORS.orange}
            barPct={68}
            count={{ to: 8.2, prefix: '+', suffix: '%' }}
          />

          <div style={{ display: 'flex', gap: 10 }}>
            <SmallMetric
              frame={frame}
              delay={70}
              label="结构一致性 SSIM"
              value="0.944"
              color={COLORS.violet}
              count={{ to: 0.944, decimals: 3 }}
            />
            <SmallMetric
              frame={frame}
              delay={76}
              label="色彩偏差 ΔE2000"
              value="4.43"
              color={COLORS.orange}
              count={{ to: 4.43, decimals: 2 }}
            />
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
            feature="特色三 · 多端同构与硬件自适应"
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

export const MultiEndScene = () => {
  const frame = useCurrentFrame();
  const ends = [
    {
      key: '01',
      name: 'HarmonyOS',
      role: '双原生应用 · 手机 / 平板',
      stack: 'ArkTS / ArkUI · Camera Kit · PhotoAccessHelper',
      desc: '相机与相册两个独立工程，共享拍摄参数、LUT 与相册数据模型。',
      img: 'phone_camera.png',
      imgPos: 'center 56%',
      color: COLORS.teal,
    },
    {
      key: '02',
      name: 'Android',
      role: '双原生应用 · 手机',
      stack: 'Kotlin · Camera2 / CameraX · MediaStore',
      desc: '实时预览 LUT 与 AI 场景识别，智能相册端侧整理。',
      img: 'phone_albums.png',
      imgPos: 'center 30%',
      color: COLORS.orange,
    },
    {
      key: '03',
      name: 'Windows',
      role: 'LumaCraft Studio · 桌面工作台',
      stack: '.NET / WPF · SkiaSharp · ONNX Runtime',
      desc: '本地 CUDA 模型链、动态工作流与万象色轮调色台。',
      img: 'workflow_aids.png',
      imgPos: 'center 42%',
      color: COLORS.violet,
    },
  ];
  const tiers = [
    { key: 'A', name: '旗舰档 · 满配', desc: '高分辨率实时预览 · 完整 LUT 路径 · 全部 Pro 功能', width: 100, color: COLORS.teal },
    { key: 'B', name: '均衡档 · 自动降载', desc: '降低预览分辨率 · 保留核心 LUT 与拍摄能力', width: 64, color: COLORS.orange },
    { key: 'C', name: '稳定优先 · 功能裁剪', desc: '裁剪重型 Pro 功能 · 换取低端机稳定运行', width: 38, color: COLORS.violet },
  ];
  const stats = [
    ['3 端同构', 'HarmonyOS / Android / Windows'],
    ['2 个手机平台 × 2 个原生应用', '相机 + 相册'],
    ['A / B / C 三档自适应', '降级不崩溃'],
    ['Windows 430+ 项测试', '云后端 36 项 · 全部通过'],
    ['500 张缩略图虚拟化加载', '2–4 图同步对比'],
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="多端同构 · 一次定义，三端降级"
        title="同一套模型，从旗舰到入门都稳"
        subtitle="同一套数据模型覆盖 HarmonyOS / Android / Windows；按设备能力划分 A / B / C 三档，低端机以功能裁剪换取稳定运行。"
        frame={frame}
        accent={COLORS.violet}
        titleSize={54}
        maxSubtitle={1500}
        badge={
          <FeatureBadge
            feature="特色三 · 多端同构与硬件自适应"
            step="3 端 · 2 个手机平台 · 3 档自适应策略"
            color={COLORS.violet}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 18, marginTop: 20 }}>
        {ends.map((item, index) => {
          const p = clamp01(rise(frame, 20 + index * 8));
          const floatY = p >= 0.999 ? Math.sin((frame - index * 14) / 34) * 3 : 0;
          return (
            <div
              key={item.name}
              style={{
                flex: 1,
                borderRadius: 16,
                overflow: 'hidden',
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(14,20,27,0.78)',
                boxShadow: '0 26px 70px rgba(0,0,0,0.36)',
                opacity: p,
                transform: `translateY(${interpolate(p, [0, 1], [30, 0]) + floatY}px) scale(${0.96 + 0.04 * p})`,
              }}
            >
              <div style={{ padding: '15px 20px 13px' }}>
                <div style={{ display: 'flex', alignItems: 'baseline', gap: 10 }}>
                  <span style={{ color: item.color, fontSize: 15, fontWeight: 800, letterSpacing: 1.5 }}>{item.key}</span>
                  <span style={{ color: COLORS.paper, fontSize: 29, fontWeight: 800 }}>{item.name}</span>
                  <span style={{ marginLeft: 'auto', color: 'rgba(255,250,241,0.52)', fontSize: 14.5 }}>{item.role}</span>
                </div>
                <div style={{ color: item.color, fontSize: 14.5, fontWeight: 700, marginTop: 6 }}>{item.stack}</div>
                <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 15.5, lineHeight: 1.5, marginTop: 7 }}>{item.desc}</div>
              </div>
              <div style={{ height: 108, position: 'relative', overflow: 'hidden', borderTop: `1px solid ${COLORS.line}` }}>
                <Img
                  src={staticFile(item.img)}
                  style={{ width: '100%', height: '100%', objectFit: 'cover', objectPosition: item.imgPos, display: 'block' }}
                />
                <div
                  style={{
                    position: 'absolute',
                    inset: 0,
                    background: 'linear-gradient(180deg, rgba(10,15,20,0.35) 0%, rgba(10,15,20,0) 40%, rgba(10,15,20,0.55) 100%)',
                  }}
                />
              </div>
            </div>
          );
        })}
      </div>

      <div
        style={{
          marginTop: 16,
          padding: '14px 20px 16px',
          borderRadius: 16,
          border: `1px solid ${COLORS.line}`,
          background: 'rgba(14,20,27,0.74)',
          opacity: ease(frame, 46, 22),
          transform: `translateY(${interpolate(ease(frame, 46, 22), [0, 1], [18, 0])}px)`,
        }}
      >
        <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
          <div style={{ color: COLORS.paper, fontSize: 20, fontWeight: 800 }}>
            同一套代码，按硬件能力自动降载
            <span style={{ color: 'rgba(255,250,241,0.55)', fontSize: 15.5, fontWeight: 500, marginLeft: 12 }}>
              高端机满配，低端机在保证可用性的前提下裁剪功能
            </span>
          </div>
          <div style={{ color: COLORS.teal, fontSize: 16, fontWeight: 700, letterSpacing: 1 }}>降级不崩溃</div>
        </div>
        <div style={{ display: 'flex', gap: 16, marginTop: 12 }}>
          {tiers.map((tier, index) => {
            const p = ease(frame, 58 + index * 8, 24);
            return (
              <div
                key={tier.key}
                style={{
                  flex: 1,
                  padding: '10px 14px',
                  borderRadius: 12,
                  background: 'rgba(255,250,241,0.04)',
                  border: `1px solid ${tier.color}3d`,
                  opacity: p,
                  transform: `translateY(${interpolate(p, [0, 1], [14, 0])}px)`,
                }}
              >
                <div style={{ display: 'flex', alignItems: 'center', gap: 9 }}>
                  <span
                    style={{
                      width: 26,
                      height: 26,
                      borderRadius: 8,
                      background: `${tier.color}26`,
                      color: tier.color,
                      fontSize: 15,
                      fontWeight: 800,
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'center',
                    }}
                  >
                    {tier.key}
                  </span>
                  <span style={{ color: COLORS.paper, fontSize: 17, fontWeight: 700 }}>{tier.name}</span>
                </div>
                <div style={{ color: 'rgba(255,250,241,0.56)', fontSize: 13.5, marginTop: 6, whiteSpace: 'nowrap' }}>
                  {tier.desc}
                </div>
                <div style={{ height: 7, borderRadius: 4, background: 'rgba(255,255,255,0.08)', marginTop: 9, overflow: 'hidden' }}>
                  <div
                    style={{
                      height: '100%',
                      width: `${tier.width * ease(frame, 66 + index * 8, 30)}%`,
                      borderRadius: 4,
                      background: `linear-gradient(90deg, ${tier.color}88, ${tier.color})`,
                      boxShadow: `0 0 12px ${tier.color}66`,
                    }}
                  />
                </div>
              </div>
            );
          })}
        </div>
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 9, marginTop: 14 }}>
        {stats.map(([main, sub], index) => (
          <Chip key={main} color={index % 2 === 0 ? COLORS.violet : COLORS.teal} frame={frame} delay={92 + index * 6} size={15}>
            <span style={{ fontWeight: 800 }}>{main}</span>
            <span style={{ color: 'rgba(255,250,241,0.56)', fontSize: 13.5 }}>{sub}</span>
          </Chip>
        ))}
      </div>
    </AbsoluteFill>
  );
};
