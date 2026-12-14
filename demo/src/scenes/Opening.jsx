import React from 'react';
import { AbsoluteFill, interpolate, useCurrentFrame } from 'remotion';
import { COLORS, font, ease, SceneHeader } from '../theme';

export const PolicyIntro = () => {
  const frame = useCurrentFrame();
  const kicker = ease(frame, 8, 24);
  const title = ease(frame, 22, 28);
  const sub = ease(frame, 42, 22);
  const fadeOut = 1 - ease(frame, 204, 28);
  const cards = [
    {
      key: '端',
      title: '手机',
      body: 'LumaCamera 取景实时 LUT\nLumaGallery 端侧智能整理',
      color: COLORS.teal,
      delay: 62,
    },
    {
      key: '管',
      title: 'LCP2 协议',
      body: '局域网直连 · AES-256-GCM\n分片校验 · 断点续传',
      color: COLORS.orange,
      delay: 74,
    },
    {
      key: '算',
      title: 'Windows',
      body: '本地 CUDA 节点工作流\n照片与视频统一处理',
      color: COLORS.violet,
      delay: 86,
    },
    {
      key: '云',
      title: '华为云',
      body: 'ECS · RDS for MySQL\nDCS for Redis 状态底座',
      color: COLORS.rose,
      delay: 98,
    },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 100px', fontFamily: font }}>
      <div
        style={{
          color: COLORS.teal,
          fontSize: 22,
          letterSpacing: 5,
          fontWeight: 600,
          opacity: kicker * fadeOut,
        }}
      >
        响应国家“人工智能+”行动
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 72,
          fontWeight: 800,
          letterSpacing: -2,
          marginTop: 14,
          opacity: title * fadeOut,
          transform: `translateY(${interpolate(title, [0, 1], [26, 0])}px)`,
        }}
      >
        让算力，跟着创作走
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.84)',
          fontSize: 29,
          fontWeight: 500,
          marginTop: 12,
          opacity: sub * fadeOut,
        }}
      >
        云边端协同 · 开源生态 · 移动终端适配
      </div>

      <div style={{ display: 'flex', gap: 18, marginTop: 30 }}>
        {cards.map((card) => {
          const reveal = ease(frame, card.delay, 20) * fadeOut;
          return (
            <div
              key={card.key}
              style={{
                flex: 1,
                background: 'rgba(15,21,28,0.76)',
                border: `1px solid ${COLORS.line}`,
                borderTop: `3px solid ${card.color}`,
                borderRadius: 16,
                padding: '16px 20px',
                opacity: reveal,
                transform: `translateY(${interpolate(reveal, [0, 1], [24, 0])}px)`,
              }}
            >
              <div style={{ display: 'flex', alignItems: 'baseline', gap: 10 }}>
                <span style={{ color: card.color, fontSize: 30, fontWeight: 800 }}>{card.key}</span>
                <span style={{ color: COLORS.paper, fontSize: 22, fontWeight: 700 }}>{card.title}</span>
              </div>
              <div
                style={{
                  color: 'rgba(255,250,241,0.72)',
                  fontSize: 17,
                  lineHeight: 1.55,
                  marginTop: 8,
                  whiteSpace: 'pre-line',
                }}
              >
                {card.body}
              </div>
            </div>
          );
        })}
      </div>

      <div style={{ marginTop: 20, opacity: ease(frame, 142, 22) * fadeOut }}>
        <div style={{ color: COLORS.teal, fontSize: 27, fontWeight: 700, marginBottom: 4 }}>政策依据</div>
        <div style={{ color: 'rgba(255,250,241,0.82)', fontSize: 27, lineHeight: 1.5 }}>
          《“十五五”规划纲要》：全面实施“人工智能+”行动，推进云边端协同发展
          <br />
          国发〔2025〕11号《关于深入实施“人工智能+”行动的意见》
          <br />
          工信部联通信〔2023〕180号《算力基础设施高质量发展行动计划》
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const Intro = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 4, 28);
  const line = ease(frame, 22, 24);
  const sub = ease(frame, 34, 24);
  const meta = ease(frame, 48, 20);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 140px', fontFamily: font }}>
      <div style={{ display: 'flex', alignItems: 'center', gap: 16, opacity: title }}>
        <span style={{ width: 34, height: 3, background: COLORS.teal, borderRadius: 2 }} />
        <span style={{ color: COLORS.teal, fontSize: 24, letterSpacing: 7, fontWeight: 700 }}>
          LUMACRAFT STUDIO
        </span>
        <span
          style={{
            border: `1px solid ${COLORS.lineStrong}`,
            borderRadius: 999,
            padding: '4px 12px',
            color: 'rgba(255,250,241,0.72)',
            fontSize: 17,
            letterSpacing: 1,
          }}
        >
          1.4.0
        </span>
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 84,
          fontWeight: 800,
          letterSpacing: -2.5,
          lineHeight: 1.12,
          marginTop: 18,
          opacity: title,
          transform: `translateY(${interpolate(title, [0, 1], [32, 0])}px)`,
        }}
      >
        拍得专业
        <span style={{ color: COLORS.teal, margin: '0 12px' }}>·</span>
        理得智能
        <span style={{ color: COLORS.orange, margin: '0 12px' }}>·</span>
        修得强大
      </div>
      <div
        style={{
          height: 4,
          width: `${line * 600}px`,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 26,
          borderRadius: 2,
        }}
      />
      <div
        style={{
          color: 'rgba(255,250,241,0.88)',
          fontSize: 34,
          fontWeight: 500,
          marginTop: 24,
          opacity: sub,
        }}
      >
        端—管—算—云，把拍摄、整理、增强与回传收进同一条链路
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.48)',
          fontSize: 22,
          marginTop: 16,
          letterSpacing: 1.5,
          opacity: meta,
        }}
      >
        Android · HarmonyOS · Windows · 华为云
      </div>
    </AbsoluteFill>
  );
};

export const PainPointScene = () => {
  const frame = useCurrentFrame();
  const tools = [
    { key: '01', name: '手机相机', desc: '拍完，存进系统图库' },
    { key: '02', name: '系统图库', desc: '想修，得先导出' },
    { key: '03', name: '传输工具', desc: '数据线，或聊天软件' },
    { key: '04', name: '桌面修图', desc: '手调参数，难复现' },
    { key: '05', name: '格式转换', desc: '再导回手机相册' },
  ];
  const dim = 1 - ease(frame, 114, 20) * 0.5;
  const solution = ease(frame, 112, 26);
  const footer = ease(frame, 168, 22);
  const chain = ['拍摄', '整理', '互传', '工作流', '调色', '增强', '回传'];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 84px', fontFamily: font }}>
      <SceneHeader
        kicker="为什么做 · 一条链路的答案"
        title="一条成片，不该被切成五段"
        subtitle="相机、图库、传输工具、修图软件、格式转换——创作者的日常，被切分在四五个互不相通的软件里。"
        frame={frame}
        accent={COLORS.rose}
        titleSize={54}
      />

      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginTop: 28, opacity: dim }}>
        <div style={{ color: COLORS.rose, fontSize: 20, fontWeight: 700, letterSpacing: 1 }}>过去：五个工具，来回切换</div>
        <div style={{ color: 'rgba(255,250,241,0.55)', fontSize: 18 }}>5 个工具 · 3 次格式转换 · 2 次手动搬运</div>
      </div>

      <div style={{ display: 'flex', alignItems: 'stretch', gap: 0, marginTop: 14, opacity: dim }}>
        {tools.map((tool, index) => {
          const p = ease(frame, 26 + index * 9, 18);
          return (
            <React.Fragment key={tool.key}>
              <div
                style={{
                  flex: 1,
                  padding: '18px 20px',
                  borderRadius: 14,
                  border: `1px solid ${COLORS.line}`,
                  background: 'rgba(15,21,28,0.72)',
                  opacity: p,
                  transform: `translateY(${interpolate(p, [0, 1], [20, 0])}px)`,
                }}
              >
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between' }}>
                  <span style={{ color: COLORS.paper, fontSize: 24, fontWeight: 700 }}>{tool.name}</span>
                  <span style={{ color: 'rgba(255,250,241,0.32)', fontSize: 15, fontWeight: 700, letterSpacing: 1 }}>
                    {tool.key}
                  </span>
                </div>
                <div style={{ color: 'rgba(255,250,241,0.55)', fontSize: 17, marginTop: 10 }}>{tool.desc}</div>
              </div>
              {index < tools.length - 1 ? (
                <div
                  style={{
                    width: 52,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    opacity: ease(frame, 32 + index * 9, 14),
                  }}
                >
                  <div style={{ position: 'relative', width: 40, height: 2, background: 'rgba(255,125,138,0.35)' }}>
                    <div
                      style={{
                        position: 'absolute',
                        left: '50%',
                        top: '50%',
                        transform: 'translate(-50%, -50%)',
                        width: 24,
                        height: 24,
                        borderRadius: 12,
                        background: '#1a1114',
                        border: `1px solid ${COLORS.rose}`,
                        color: COLORS.rose,
                        fontSize: 13,
                        fontWeight: 800,
                        display: 'flex',
                        alignItems: 'center',
                        justifyContent: 'center',
                      }}
                    >
                      ✕
                    </div>
                  </div>
                </div>
              ) : null}
            </React.Fragment>
          );
        })}
      </div>

      <div
        style={{
          marginTop: 36,
          borderRadius: 20,
          padding: '24px 28px',
          border: `1px solid rgba(47,199,189,0.45)`,
          background:
            'linear-gradient(120deg, rgba(47,199,189,0.14) 0%, rgba(15,22,29,0.9) 46%, rgba(243,154,75,0.10) 100%)',
          boxShadow: '0 30px 80px rgba(0,0,0,0.35)',
          opacity: solution,
          transform: `translateY(${interpolate(solution, [0, 1], [34, 0])}px)`,
          display: 'flex',
          alignItems: 'center',
          gap: 36,
        }}
      >
        <div style={{ flex: 1 }}>
          <div style={{ color: COLORS.teal, fontSize: 19, fontWeight: 700, letterSpacing: 3 }}>LUMACRAFT · 一体化影像流水线</div>
          <div style={{ color: COLORS.paper, fontSize: 36, fontWeight: 800, letterSpacing: -0.5, marginTop: 8 }}>
            一条链路，取代五个工具
          </div>
          <div style={{ display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: 8, marginTop: 16 }}>
            {chain.map((step, index) => (
              <React.Fragment key={step}>
                <span
                  style={{
                    padding: '6px 14px',
                    borderRadius: 999,
                    border: `1px solid ${COLORS.lineStrong}`,
                    background: 'rgba(255,250,241,0.06)',
                    color: COLORS.paper,
                    fontSize: 17,
                    fontWeight: 600,
                  }}
                >
                  {step}
                </span>
                {index < chain.length - 1 ? (
                  <span style={{ color: COLORS.teal, fontSize: 16, fontWeight: 700 }}>→</span>
                ) : null}
              </React.Fragment>
            ))}
          </div>
        </div>
        <div style={{ display: 'flex', gap: 18, flexShrink: 0 }}>
          {[
            { from: '5', to: '1', label: '个工具 → 1 条链路', color: COLORS.teal },
            { from: '2', to: '0', label: '次手动搬运', color: COLORS.orange },
            { from: '100', to: '%', label: '调色可复现为工作流', color: COLORS.violet, percent: true },
          ].map((stat, index) => {
            const p = ease(frame, 132 + index * 8, 18);
            return (
              <div
                key={stat.label}
                style={{
                  width: 196,
                  padding: '14px 16px',
                  borderRadius: 14,
                  background: 'rgba(9,14,20,0.62)',
                  border: `1px solid ${COLORS.line}`,
                  opacity: p,
                  transform: `translateY(${interpolate(p, [0, 1], [16, 0])}px)`,
                }}
              >
                <div style={{ display: 'flex', alignItems: 'baseline', gap: 8 }}>
                  {stat.percent ? (
                    <span style={{ color: stat.color, fontSize: 42, fontWeight: 800, lineHeight: 1 }}>100%</span>
                  ) : (
                    <>
                      <span style={{ color: 'rgba(255,250,241,0.4)', fontSize: 24, fontWeight: 700, textDecoration: 'line-through' }}>
                        {stat.from}
                      </span>
                      <span style={{ color: stat.color, fontSize: 22, fontWeight: 700 }}>→</span>
                      <span style={{ color: stat.color, fontSize: 42, fontWeight: 800, lineHeight: 1 }}>{stat.to}</span>
                    </>
                  )}
                </div>
                <div style={{ color: 'rgba(255,250,241,0.6)', fontSize: 14.5, marginTop: 8, lineHeight: 1.4 }}>
                  {stat.label}
                </div>
              </div>
            );
          })}
        </div>
      </div>

      <div
        style={{
          color: 'rgba(255,250,241,0.6)',
          fontSize: 20,
          lineHeight: 1.5,
          marginTop: 20,
          opacity: footer,
          transform: `translateY(${interpolate(footer, [0, 1], [12, 0])}px)`,
        }}
      >
        价值不在于再做一个修图软件，而在于为移动影像提供一套可复用的
        <span style={{ color: COLORS.teal, fontWeight: 700 }}>「采集 — 算力 — 编排」</span>
        框架：算力留在本机，数据留在局域网，编排交给用户。
      </div>
    </AbsoluteFill>
  );
};
