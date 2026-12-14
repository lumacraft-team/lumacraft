import React from 'react';
import {
  AbsoluteFill,
  Easing,
  Img,
  interpolate,
  spring,
  staticFile,
  useCurrentFrame,
} from 'remotion';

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

export const ease = (frame, start, duration = 24) =>
  interpolate(frame, [start, start + duration], [0, 1], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
    easing: Easing.out(Easing.cubic),
  });

export const fade = (frame, start, duration = 24) => ease(frame, start, duration);

export const rise = (frame, delay = 0, damping = 18) =>
  clamp01(spring({ frame: Math.max(0, frame - delay), fps: 30, config: { damping, mass: 1, stiffness: 110 } }));

export const riseStyle = (progress, distance = 26) => ({
  opacity: progress,
  transform: `translateY(${interpolate(progress, [0, 1], [distance, 0])}px)`,
});

export const Background = () => {
  const frame = useCurrentFrame();
  const drift = interpolate(frame, [0, 5400], [0, -120]);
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
      <AbsoluteFill
        style={{
          background:
            'radial-gradient(circle at 84% 14%, rgba(47,199,189,0.20), transparent 34%), radial-gradient(circle at 14% 88%, rgba(243,154,75,0.15), transparent 38%)',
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

export const FeatureBadge = ({ feature, step, color = COLORS.orange, frame }) => {
  const a = ease(frame, 4, 20);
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
            opacity: ease(frame, 14, 20),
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
  const k = ease(frame, 2, 20);
  const t = ease(frame, 10, 26);
  const s = ease(frame, 24, 24);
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
          <span style={{ width: 30, height: 3, borderRadius: 2, background: accent, display: 'inline-block' }} />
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
            transform: `translateY(${interpolate(t, [0, 1], [24, 0])}px)`,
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

export const Reveal = ({ frame, delay, children, distance = 22, style = {} }) => {
  const p = ease(frame, delay, 20);
  return (
    <div style={{ opacity: p, transform: `translateY(${interpolate(p, [0, 1], [distance, 0])}px)`, ...style }}>
      {children}
    </div>
  );
};

export const Chip = ({ children, color = COLORS.teal, frame, delay = 0, filled = false, size = 17 }) => {
  const p = ease(frame, delay, 16);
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
        transform: `translateY(${interpolate(p, [0, 1], [12, 0])}px)`,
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
          transform: `translateY(${interpolate(r, [0, 1], [54, 0])}px) rotate(${rotate}deg)`,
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
        transform: `translateY(${interpolate(clamp01(p), [0, 1], [28, 0])}px)`,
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

export const Arrow = ({ frame, start, color = COLORS.teal, size = 28 }) => (
  <div
    style={{
      color,
      fontSize: size,
      opacity: ease(frame, start, 14),
      alignSelf: 'center',
      flexShrink: 0,
      fontWeight: 700,
    }}
  >
    →
  </div>
);
