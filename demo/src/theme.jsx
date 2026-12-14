import React from 'react';
import {
  AbsoluteFill,
  Easing,
  Img,
  interpolate,
  spring,
  staticFile,
  useCurrentFrame as useRemotionFrame,
  useVideoConfig,
} from 'remotion';

// All scene animations are authored in a 30-unit timebase. At 60fps this hook
// returns fractional frame values so motion is sampled twice as smoothly while
// every cue keeps its original timing. Scenes that enter behind a transition
// get a small pre-roll so their content is already alive when revealed.
export const SceneClockContext = React.createContext(0);

export const useCurrentFrame = () => {
  const frame = useRemotionFrame();
  const { fps } = useVideoConfig();
  const preRoll = React.useContext(SceneClockContext);
  return (frame * 30) / fps + preRoll;
};

export const COLORS = {
  ink: '#0d1319',
  inkSoft: '#121a22',
  cream: '#f3eadb',
  paper: '#fffaf1',
  teal: '#2fc7bd',
  orange: '#f39a4b',
  violet: '#8ea7ff',
  rose: '#ff7d8a',
  muted: '#8a929c',
  line: 'rgba(255,255,255,0.13)',
  lineStrong: 'rgba(255,255,255,0.24)',
};

export const font = '"Microsoft YaHei", "Noto Sans SC", "PingFang SC", "Segoe UI", sans-serif';

export const clamp01 = (value) => Math.max(0, Math.min(1, value));

// Silky ease-out curve (quint-like deceleration) used across every scene.
const SILK = Easing.bezier(0.22, 1, 0.36, 1);

export const ease = (frame, start, duration = 24) =>
  interpolate(frame, [start, start + duration], [0, 1], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
    easing: SILK,
  });

export const rise = (frame, delay = 0, damping = 17) =>
  clamp01(spring({ frame: Math.max(0, frame - delay), fps: 30, config: { damping, mass: 0.9, stiffness: 120 } }));

export const riseStyle = (progress, distance = 26) => ({
  opacity: progress,
  transform: `translateY(${interpolate(progress, [0, 1], [distance, 0])}px)`,
});

export const CountUp = ({ frame, start, duration = 28, to, decimals = 1, prefix = '', suffix = '' }) => {
  const p = ease(frame, start, duration);
  return (
    <>
      {prefix}
      {(to * p).toFixed(decimals)}
      {suffix}
    </>
  );
};

export const Background = () => {
  const frame = useCurrentFrame();
  const drift = interpolate(frame, [0, 5700], [0, -130]);
  const t = frame / 30;
  const g1x = Math.sin(t / 6.5) * 110;
  const g1y = Math.cos(t / 7.5) * 70;
  const g2x = Math.cos(t / 8.5) * 130;
  const g2y = Math.sin(t / 6) * 80;
  return (
    <AbsoluteFill style={{ backgroundColor: COLORS.ink }}>
      <Img
        src={staticFile('bg_china.png')}
        style={{
          position: 'absolute',
          inset: 0,
          width: '100%',
          height: '100%',
          objectFit: 'cover',
          opacity: 0.18,
          transform: `scale(1.08) translateY(${drift}px)`,
          filter: 'saturate(0.8)',
        }}
      />
      <AbsoluteFill
        style={{
          background:
            'linear-gradient(120deg, rgba(9,14,20,0.97) 0%, rgba(9,14,20,0.83) 46%, rgba(9,14,20,0.46) 100%)',
        }}
      />
      <div
        style={{
          position: 'absolute',
          left: 1160,
          top: -220,
          width: 900,
          height: 900,
          borderRadius: '50%',
          background: 'radial-gradient(circle, rgba(47,199,189,0.22), transparent 62%)',
          transform: `translate(${g1x}px, ${g1y}px) scale(${1 + Math.sin(t / 5) * 0.06})`,
          filter: 'blur(30px)',
        }}
      />
      <div
        style={{
          position: 'absolute',
          left: -180,
          top: 520,
          width: 860,
          height: 860,
          borderRadius: '50%',
          background: 'radial-gradient(circle, rgba(243,154,75,0.17), transparent 62%)',
          transform: `translate(${g2x}px, ${g2y}px) scale(${1 + Math.cos(t / 5.5) * 0.06})`,
          filter: 'blur(30px)',
        }}
      />
      <AbsoluteFill
        style={{
          backgroundImage:
            'linear-gradient(rgba(255,255,255,0.028) 1px, transparent 1px), linear-gradient(90deg, rgba(255,255,255,0.028) 1px, transparent 1px)',
          backgroundSize: '96px 96px',
          maskImage: 'radial-gradient(circle at 50% 45%, rgba(0,0,0,0.9), transparent 78%)',
          WebkitMaskImage: 'radial-gradient(circle at 50% 45%, rgba(0,0,0,0.9), transparent 78%)',
        }}
      />
    </AbsoluteFill>
  );
};

// Slow virtual-camera move across each scene (Ken Burns push or pull, with a
// gentle lateral drift). Transitions between scenes are handled by
// TransitionSeries, so the stage itself stays fully opaque.
export const SceneStage = ({ durationInFrames, mode = 'in', children }) => {
  const frame = useRemotionFrame();
  const { fps } = useVideoConfig();
  const p = Math.min(1, Math.max(0, frame / Math.max(1, durationInFrames - 1)));
  const eased = Easing.inOut(Easing.quad)(p);
  const scale = mode === 'in' ? 1 + 0.026 * eased : 1.028 - 0.024 * eased;
  const driftX = mode === 'in' ? -14 * eased : 14 * eased;
  const driftY = mode === 'in' ? 6 * eased : -6 * eased;
  return (
    <AbsoluteFill
      style={{
        transform: `translate(${driftX}px, ${driftY}px) scale(${scale})`,
      }}
    >
      {children}
    </AbsoluteFill>
  );
};

export const FeatureBadge = ({ feature, step, color = COLORS.orange, frame }) => {
  const a = ease(frame, 4, 22);
  return (
    <div style={{ opacity: a, textAlign: 'right', flexShrink: 0, paddingTop: 2 }}>
      <div
        style={{
          display: 'inline-flex',
          alignItems: 'center',
          gap: 10,
          padding: '10px 18px',
          borderRadius: 999,
          border: `1px solid ${color}66`,
          background: 'rgba(11,17,23,0.74)',
          color: COLORS.paper,
          fontSize: 19,
          fontWeight: 700,
          letterSpacing: 0.5,
          transform: `translateY(${interpolate(a, [0, 1], [-10, 0])}px)`,
        }}
      >
        <span
          style={{
            width: 9,
            height: 9,
            borderRadius: 9,
            background: color,
            boxShadow: `0 0 14px ${color}`,
            flexShrink: 0,
          }}
        />
        {feature}
      </div>
      {step ? (
        <div
          style={{
            marginTop: 10,
            color: 'rgba(255,250,241,0.52)',
            fontSize: 16,
            letterSpacing: 1.2,
            opacity: ease(frame, 14, 22),
          }}
        >
          {step}
        </div>
      ) : null}
    </div>
  );
};

export const SceneHeader = ({
  kicker,
  title,
  subtitle,
  frame,
  accent = COLORS.teal,
  badge,
  titleSize = 54,
  subtitleSize = 23,
  maxSubtitle = 1280,
}) => {
  const k = ease(frame, 2, 22);
  const t = ease(frame, 9, 30);
  const s = ease(frame, 22, 28);
  return (
    <div
      style={{
        display: 'flex',
        justifyContent: 'space-between',
        alignItems: 'flex-start',
        gap: 40,
        fontFamily: font,
      }}
    >
      <div style={{ minWidth: 0 }}>
        <div
          style={{
            display: 'flex',
            alignItems: 'center',
            gap: 12,
            opacity: k,
            color: accent,
            fontSize: 20,
            fontWeight: 700,
            letterSpacing: 4,
          }}
        >
          <span
            style={{
              width: 30 * k,
              height: 3,
              borderRadius: 2,
              background: accent,
              display: 'inline-block',
            }}
          />
          {kicker}
        </div>
        <div
          style={{
            color: COLORS.paper,
            fontSize: titleSize,
            fontWeight: 800,
            letterSpacing: -1.6,
            lineHeight: 1.12,
            marginTop: 12,
            opacity: t,
            transform: `translateY(${interpolate(t, [0, 1], [26, 0])}px)`,
            filter: t < 0.999 ? `blur(${(1 - t) * 8}px)` : 'none',
          }}
        >
          {title}
        </div>
        {subtitle ? (
          <div
            style={{
              color: 'rgba(255,250,241,0.68)',
              fontSize: subtitleSize,
              lineHeight: 1.5,
              marginTop: 12,
              maxWidth: maxSubtitle,
              opacity: s,
              transform: `translateY(${interpolate(s, [0, 1], [14, 0])}px)`,
              filter: s < 0.999 ? `blur(${(1 - s) * 5}px)` : 'none',
            }}
          >
            {subtitle}
          </div>
        ) : null}
      </div>
      {badge}
    </div>
  );
};

export const Reveal = ({ frame, delay, children, distance = 24, style = {} }) => {
  const p = ease(frame, delay, 24);
  return (
    <div
      style={{
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [distance, 0])}px) scale(${0.985 + 0.015 * p})`,
        filter: p < 0.999 ? `blur(${(1 - p) * 7}px)` : 'none',
        ...style,
      }}
    >
      {children}
    </div>
  );
};

export const Chip = ({ children, color = COLORS.teal, frame, delay = 0, filled = false, size = 17 }) => {
  const p = ease(frame, delay, 20);
  return (
    <div
      style={{
        display: 'inline-flex',
        alignItems: 'center',
        gap: 8,
        padding: '9px 16px',
        borderRadius: 999,
        border: `1px solid ${color}55`,
        background: filled ? `${color}22` : 'rgba(255,250,241,0.045)',
        color: filled ? COLORS.paper : 'rgba(255,250,241,0.82)',
        fontSize: size,
        fontWeight: 600,
        fontFamily: font,
        whiteSpace: 'nowrap',
        opacity: p,
        transform: `translateY(${interpolate(p, [0, 1], [14, 0])}px) scale(${0.96 + 0.04 * p})`,
        filter: p < 0.999 ? `blur(${(1 - p) * 4}px)` : 'none',
      }}
    >
      {children}
    </div>
  );
};

export const PhoneMock = ({
  src,
  frame,
  delay = 0,
  width = 300,
  height = 590,
  label,
  note,
  rotate = 0,
  style = {},
  glow = null,
  screenChildren = null,
}) => {
  const r = rise(frame, delay);
  const pad = Math.max(6, Math.round(width * 0.026));
  const outerRadius = Math.round(width * 0.105);
  const floatY = r >= 0.999 ? Math.sin((frame - delay) / 38) * 3.5 : 0;
  const sheenP = (((frame - delay) % 170) + 170) % 170 / 170;
  const sheenLeft = -70 + sheenP * 240;
  return (
    <div style={{ width, textAlign: 'center', fontFamily: font, ...style }}>
      <div
        style={{
          width,
          height,
          borderRadius: outerRadius,
          padding: pad,
          background: 'linear-gradient(155deg, #3a4350 0%, #171d25 36%, #0a0f14 100%)',
          border: '1px solid rgba(255,255,255,0.16)',
          boxShadow: glow
            ? `0 34px 86px rgba(0,0,0,0.55), 0 0 72px ${glow}`
            : '0 34px 86px rgba(0,0,0,0.55)',
          opacity: r,
          transform: `translateY(${interpolate(r, [0, 1], [54, 0]) + floatY}px) scale(${0.93 + 0.07 * r}) rotate(${rotate}deg)`,
        }}
      >
        <div
          style={{
            position: 'relative',
            width: '100%',
            height: '100%',
            borderRadius: Math.max(8, outerRadius - pad),
            overflow: 'hidden',
            background: '#050708',
          }}
        >
          <Img src={staticFile(src)} style={{ width: '100%', height: '100%', objectFit: 'cover', display: 'block' }} />
          <div
            style={{
              position: 'absolute',
              top: 0,
              bottom: 0,
              width: '50%',
              left: `${sheenLeft}%`,
              transform: 'skewX(-18deg)',
              background: 'linear-gradient(90deg, rgba(255,255,255,0), rgba(255,255,255,0.10), rgba(255,255,255,0))',
              opacity: r >= 0.999 ? 0.8 : 0,
              pointerEvents: 'none',
            }}
          />
          <div
            style={{
              position: 'absolute',
              inset: 0,
              background: 'linear-gradient(125deg, rgba(255,255,255,0.10) 0%, rgba(255,255,255,0) 30%)',
              pointerEvents: 'none',
            }}
          />
          {screenChildren}
        </div>
      </div>
      {label ? (
        <div style={{ color: COLORS.paper, fontSize: 20, fontWeight: 700, marginTop: 16, opacity: r }}>{label}</div>
      ) : null}
      {note ? (
        <div
          style={{
            color: 'rgba(255,250,241,0.52)',
            fontSize: 15.5,
            marginTop: 5,
            lineHeight: 1.45,
            opacity: r,
            whiteSpace: 'pre-line',
          }}
        >
          {note}
        </div>
      ) : null}
    </div>
  );
};

export const WindowFrame = ({ title = 'LumaCraft Studio', children, style = {}, frame, delay = 0 }) => {
  const p = rise(frame, delay);
  return (
    <div
      style={{
        borderRadius: 18,
        overflow: 'hidden',
        border: `1px solid ${COLORS.line}`,
        background: '#050708',
        boxShadow: '0 42px 110px rgba(0,0,0,0.5)',
        display: 'flex',
        flexDirection: 'column',
        opacity: clamp01(p),
        transform: `translateY(${interpolate(clamp01(p), [0, 1], [30, 0])}px) scale(${0.965 + 0.035 * clamp01(p)})`,
        ...style,
      }}
    >
      <div
        style={{
          height: 36,
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          padding: '0 16px',
          background: '#1a222c',
          flexShrink: 0,
        }}
      >
        {['#ff6b5f', '#ffc14d', '#4cd964'].map((color) => (
          <div key={color} style={{ width: 9, height: 9, borderRadius: 5, background: color }} />
        ))}
        <div style={{ marginLeft: 14, color: 'rgba(255,255,255,0.55)', fontSize: 13, fontFamily: font }}>{title}</div>
      </div>
      <div style={{ flex: 1, position: 'relative', overflow: 'hidden', minHeight: 0 }}>{children}</div>
    </div>
  );
};

export const Arrow = ({ frame, start, color = COLORS.teal, size = 28 }) => {
  const p = ease(frame, start, 18);
  return (
    <div
      style={{
        color,
        fontSize: size,
        opacity: p,
        alignSelf: 'center',
        flexShrink: 0,
        fontWeight: 700,
        transform: `translateX(${interpolate(p, [0, 1], [-8, 0])}px)`,
      }}
    >
      →
    </div>
  );
};
