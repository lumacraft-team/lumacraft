import React from 'react';
import {
  AbsoluteFill,
  Easing,
  Img,
  Sequence,
  interpolate,
  spring,
  staticFile,
  useCurrentFrame,
} from 'remotion';

const COLORS = {
  ink: '#10161d',
  cream: '#f3eadb',
  paper: '#fffaf1',
  teal: '#2fc7bd',
  orange: '#f39a4b',
  muted: '#8a8f98',
  line: 'rgba(255,255,255,0.14)',
};

const font = '"Microsoft YaHei", "PingFang SC", "Segoe UI", sans-serif';

const clamp = (value, min = 0, max = 1) => Math.max(min, Math.min(max, value));

const ease = (frame, start, duration = 24) =>
  interpolate(frame, [start, start + duration], [0, 1], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
    easing: Easing.out(Easing.cubic),
  });

const fadeOut = (frame, start, duration = 20) =>
  interpolate(frame, [start, start + duration], [1, 0], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
  });

const Background = () => {
  const frame = useCurrentFrame();
  const drift = interpolate(frame, [0, 1560], [0, -80]);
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
          opacity: 0.2,
          transform: `scale(1.08) translateY(${drift}px)`,
          filter: 'saturate(0.8)',
        }}
      />
      <AbsoluteFill
        style={{
          background:
            'linear-gradient(120deg, rgba(10,16,22,0.96) 0%, rgba(10,16,22,0.78) 46%, rgba(10,16,22,0.42) 100%)',
        }}
      />
      <AbsoluteFill
        style={{
          background:
            'radial-gradient(circle at 82% 18%, rgba(47,199,189,0.20), transparent 34%), radial-gradient(circle at 18% 84%, rgba(243,154,75,0.16), transparent 38%)',
        }}
      />
    </AbsoluteFill>
  );
};

const SceneTitle = ({ kicker, title, subtitle, frame, start }) => {
  const reveal = ease(frame, start);
  return (
    <div
      style={{
        opacity: reveal,
        transform: `translateY(${interpolate(reveal, [0, 1], [28, 0])}px)`,
        fontFamily: font,
        color: COLORS.paper,
      }}
    >
      <div
        style={{
          color: COLORS.teal,
          fontSize: 24,
          letterSpacing: 5,
          fontWeight: 600,
          marginBottom: 18,
        }}
      >
        {kicker}
      </div>
      <div style={{ fontSize: 72, fontWeight: 700, lineHeight: 1.08 }}>{title}</div>
      {subtitle ? (
        <div
          style={{
            color: 'rgba(255,250,241,0.68)',
            fontSize: 28,
            lineHeight: 1.6,
            marginTop: 22,
            maxWidth: 760,
          }}
        >
          {subtitle}
        </div>
      ) : null}
    </div>
  );
};

const Intro = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 8, 32);
  const line = ease(frame, 26, 28);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 140px', fontFamily: font }}>
      <div
        style={{
          color: COLORS.teal,
          fontSize: 28,
          letterSpacing: 8,
          fontWeight: 600,
          opacity: title,
        }}
      >
        LUMACRAFT STUDIO
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 120,
          fontWeight: 800,
          letterSpacing: -3,
          lineHeight: 1,
          marginTop: 18,
          opacity: title,
          transform: `translateY(${interpolate(title, [0, 1], [40, 0])}px)`,
        }}
      >
        1.4.0
      </div>
      <div
        style={{
          height: 4,
          width: `${line * 560}px`,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 34,
          borderRadius: 2,
        }}
      />
      <div
        style={{
          color: 'rgba(255,250,241,0.82)',
          fontSize: 40,
          fontWeight: 500,
          marginTop: 30,
          opacity: ease(frame, 42, 26),
        }}
      >
        手机拍摄 · 电脑调色 · 视频 AI · 华为云
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.45)',
          fontSize: 24,
          marginTop: 18,
          opacity: ease(frame, 58, 20),
        }}
      >
        从一张照片，到一段视频的完整创作链路
      </div>
    </AbsoluteFill>
  );
};

const PhoneMockup = ({ frame }) => {
  const rise = spring({ frame: frame - 8, fps: 30, config: { damping: 18 } });
  return (
    <div
      style={{
        width: 400,
        height: 830,
        borderRadius: 54,
        padding: 14,
        background: 'linear-gradient(160deg, #2a313b, #10151b)',
        boxShadow: '0 50px 120px rgba(0,0,0,0.55)',
        transform: `translateY(${interpolate(rise, [0, 1], [70, 0])}px) rotate(-2deg)`,
      }}
    >
      <div
        style={{
          width: '100%',
          height: '100%',
          borderRadius: 42,
          overflow: 'hidden',
          background: '#050708',
        }}
      >
        <Img
          src={staticFile('phone_ui.png')}
          style={{ width: '100%', height: '100%', objectFit: 'cover' }}
        />
      </div>
    </div>
  );
};

const PhoneScene = () => {
  const frame = useCurrentFrame();
  return (
    <AbsoluteFill style={{ flexDirection: 'row', alignItems: 'center', padding: '0 130px', gap: 100 }}>
      <div style={{ flex: 1 }}>
        <SceneTitle
          kicker="01 / 手机采集"
          title="手机相册里，已经有视频"
          subtitle="LumaGallery 支持照片与视频筛选；局域网直连电脑，不再绕 P2P 中继。"
          frame={frame}
          start={0}
        />
        <div style={{ display: 'flex', gap: 16, marginTop: 44 }}>
          {['照片 / 视频', '局域网直传', '4 GB 大文件'].map((item, index) => (
            <div
              key={item}
              style={{
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(255,250,241,0.06)',
                color: 'rgba(255,250,241,0.82)',
                padding: '12px 18px',
                borderRadius: 999,
                fontSize: 18,
                opacity: ease(frame, 18 + index * 7, 18),
              }}
            >
              {item}
            </div>
          ))}
        </div>
      </div>
      <div style={{ width: 460, display: 'flex', justifyContent: 'center' }}>
        <PhoneMockup frame={frame} />
      </div>
    </AbsoluteFill>
  );
};

const Wipe = ({ before, after, progress, labelBefore, labelAfter }) => {
  return (
    <div
      style={{
        position: 'relative',
        width: '100%',
        height: '100%',
        overflow: 'hidden',
        borderRadius: 28,
        border: `1px solid ${COLORS.line}`,
        boxShadow: '0 40px 100px rgba(0,0,0,0.42)',
        background: '#050708',
      }}
    >
      <Img
        src={staticFile(before)}
        style={{ position: 'absolute', inset: 0, width: '100%', height: '100%', objectFit: 'cover' }}
      />
      <div
        style={{
          position: 'absolute',
          inset: 0,
          clipPath: `inset(0 0 0 ${clamp(progress) * 100}%)`,
        }}
      >
        <Img
          src={staticFile(after)}
          style={{ width: '100%', height: '100%', objectFit: 'cover' }}
        />
      </div>
      <div
        style={{
          position: 'absolute',
          left: `${clamp(progress) * 100}%`,
          top: 0,
          bottom: 0,
          width: 4,
          background: COLORS.teal,
          boxShadow: '0 0 22px rgba(47,199,189,0.9)',
        }}
      />
      <div
        style={{
          position: 'absolute',
          left: 24,
          bottom: 22,
          color: '#fff',
          background: 'rgba(0,0,0,0.55)',
          padding: '8px 14px',
          borderRadius: 9,
          fontSize: 18,
          fontFamily: font,
        }}
      >
        {labelBefore}
      </div>
      <div
        style={{
          position: 'absolute',
          right: 24,
          bottom: 22,
          color: '#fff',
          background: 'rgba(0,0,0,0.55)',
          padding: '8px 14px',
          borderRadius: 9,
          fontSize: 18,
          fontFamily: font,
        }}
      >
        {labelAfter}
      </div>
    </div>
  );
};

const BeforeAfterScene = () => {
  const frame = useCurrentFrame();
  const first = interpolate(frame, [10, 110], [0.1, 0.86], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
    easing: Easing.inOut(Easing.cubic),
  });
  const second = interpolate(frame, [160, 260], [0.12, 0.84], {
    extrapolateLeft: 'clamp',
    extrapolateRight: 'clamp',
    easing: Easing.inOut(Easing.cubic),
  });
  const phase = frame < 145 ? 0 : 1;
  return (
    <AbsoluteFill style={{ padding: '70px 120px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="02 / 自定义工作流"
          title={phase === 0 ? '手机照片，电影感直出' : '人物肤色与质感，一起处理'}
          subtitle={
            phase === 0
              ? '胶片风格工作流：曲线、LUT、锐化与颗粒，一次完成。'
              : '人物工作流：肤色保护、提亮与质感增强，保留皮肤细节。'
          }
          frame={frame}
          start={0}
        />
        <div style={{ color: COLORS.teal, fontSize: 22, fontWeight: 600, opacity: 0.9 }}>
          {phase === 0 ? 'FILM LOOK' : 'PORTRAIT'}
        </div>
      </div>
      <div style={{ flex: 1, marginTop: 34 }}>
        {phase === 0 ? (
          <Wipe
            before="phone_before.jpg"
            after="phone_after.png"
            progress={first}
            labelBefore="原图"
            labelAfter="胶片风格"
          />
        ) : (
          <Wipe
            before="portrait_before.jpg"
            after="portrait_after.png"
            progress={second}
            labelBefore="原图"
            labelAfter="人物"
          />
        )}
      </div>
    </AbsoluteFill>
  );
};

const BrowserCard = ({ src, frame, start, label }) => {
  const reveal = ease(frame, start, 28);
  return (
    <div
      style={{
        borderRadius: 20,
        overflow: 'hidden',
        border: `1px solid ${COLORS.line}`,
        background: '#0c1117',
        boxShadow: '0 45px 120px rgba(0,0,0,0.5)',
        opacity: reveal,
        transform: `translateY(${interpolate(reveal, [0, 1], [40, 0])}px)`,
      }}
    >
      <div
        style={{
          height: 38,
          display: 'flex',
          alignItems: 'center',
          gap: 8,
          padding: '0 16px',
          background: '#1a222c',
        }}
      >
        {['#ff6b5f', '#ffc14d', '#4cd964'].map((color) => (
          <div key={color} style={{ width: 10, height: 10, borderRadius: 5, background: color }} />
        ))}
        <div
          style={{
            marginLeft: 16,
            color: 'rgba(255,255,255,0.55)',
            fontSize: 13,
            fontFamily: font,
          }}
        >
          {label}
        </div>
      </div>
      <Img src={staticFile(src)} style={{ width: '100%', display: 'block' }} />
    </div>
  );
};

const DesktopScene = () => {
  const frame = useCurrentFrame();
  const pan = interpolate(frame, [0, 300], [0, -40], { extrapolateRight: 'clamp' });
  return (
    <AbsoluteFill style={{ padding: '60px 110px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="03 / 电脑调色"
          title="色轮、曲线、LUT，一套工作区"
          subtitle="照片和视频进入同一套调色逻辑：参数调好后，直接应用或生成工作流。"
          frame={frame}
          start={0}
        />
        <div style={{ color: COLORS.orange, fontSize: 22, fontWeight: 600 }}>STUDIO 1.4.0</div>
      </div>
      <div style={{ flex: 1, marginTop: 30, transform: `translateX(${pan}px)` }}>
        <BrowserCard src="pc_grade.png" frame={frame} start={10} label="LumaCraft Studio · 调色" />
      </div>
    </AbsoluteFill>
  );
};

const VideoScene = () => {
  const frame = useCurrentFrame();
  return (
    <AbsoluteFill style={{ padding: '60px 110px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="04 / 视频调色"
          title="视频是和照片一样的调色功能"
          subtitle="导入视频后，原图 / 对比 / 效果照常切换；色轮、曲线、LUT 与 AI 节点直接作用到视频。"
          frame={frame}
          start={0}
        />
        <div style={{ color: COLORS.teal, fontSize: 22, fontWeight: 600 }}>VIDEO GRADE</div>
      </div>
      <div style={{ flex: 1, marginTop: 30 }}>
        <BrowserCard src="pc_grade.png" frame={frame} start={12} label="LumaCraft Studio · 调色 / 视频" />
      </div>
    </AbsoluteFill>
  );
};

const NodeChip = ({ label, index, active, progress }) => {
  return (
    <div
      style={{
        minWidth: 170,
        padding: '18px 20px',
        borderRadius: 16,
        border: `1px solid ${active ? COLORS.teal : COLORS.line}`,
        background: active ? 'rgba(47,199,189,0.14)' : 'rgba(255,250,241,0.05)',
        color: active ? COLORS.teal : 'rgba(255,250,241,0.72)',
        boxShadow: active ? '0 0 40px rgba(47,199,189,0.18)' : 'none',
        opacity: progress,
        transform: `translateY(${interpolate(progress, [0, 1], [24, 0])}px)`,
        fontFamily: font,
        fontSize: 20,
        fontWeight: 600,
      }}
    >
      <div style={{ fontSize: 12, opacity: 0.55, marginBottom: 8 }}>NODE {index + 1}</div>
      {label}
    </div>
  );
};

const AiPipelineScene = () => {
  const frame = useCurrentFrame();
  const nodes = ['抽帧', 'AI 降噪', '超分', '调色', '编码'];
  const phase = Math.min(nodes.length - 1, Math.floor(frame / 48));
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 120px', fontFamily: font }}>
      <SceneTitle
        kicker="05 / AI 视频流水线"
        title="先让一个模型，把所有帧过完"
        subtitle="按节点批处理全部帧：模型只加载一次，帧并行处理，再进入下一个节点。"
        frame={frame}
        start={0}
      />
      <div style={{ display: 'flex', alignItems: 'center', gap: 16, marginTop: 52 }}>
        {nodes.map((node, index) => (
          <React.Fragment key={node}>
            <NodeChip
              label={node}
              index={index}
              active={index === phase}
              progress={ease(frame, 16 + index * 7, 18)}
            />
            {index < nodes.length - 1 ? (
              <div
                style={{
                  color: index < phase ? COLORS.teal : 'rgba(255,255,255,0.25)',
                  fontSize: 34,
                  transition: 'color 0.2s',
                }}
              >
                →
              </div>
            ) : null}
          </React.Fragment>
        ))}
      </div>
      <div style={{ display: 'flex', gap: 10, marginTop: 44 }}>
        {Array.from({ length: 12 }).map((_, index) => {
          const active = index % 4 === 0 ? frame > 40 : true;
          const shift = interpolate(frame, [0, 180], [0, 18]);
          return (
            <div
              key={index}
              style={{
                width: 74,
                height: 46,
                borderRadius: 8,
                background: active
                  ? `linear-gradient(135deg, rgba(47,199,189,${0.5 + (index % 4) * 0.1}), rgba(243,154,75,0.28))`
                  : 'rgba(255,255,255,0.06)',
                border: `1px solid ${COLORS.line}`,
                transform: `translateY(${Math.sin((frame + index * 12) / 18) * 5 + shift}px)`,
              }}
            />
          );
        })}
        <div style={{ color: 'rgba(255,250,241,0.55)', fontSize: 18, alignSelf: 'center', marginLeft: 16 }}>
          2–8 帧并行 · 模型会话复用
        </div>
      </div>
    </AbsoluteFill>
  );
};

const HuaweiScene = () => {
  const frame = useCurrentFrame();
  const cards = [
    { title: 'OBS 对象存储', body: '视频 / 大文件 / 数据集', color: COLORS.teal },
    { title: 'RDS MySQL', body: '任务与项目元数据', color: COLORS.orange },
    { title: 'ECS 云服务器', body: '云端视频处理', color: '#8ea7ff' },
  ];
  return (
    <AbsoluteFill style={{ flexDirection: 'row', alignItems: 'center', gap: 70, padding: '0 110px', fontFamily: font }}>
      <div style={{ width: 820 }}>
        <SceneTitle
          kicker="06 / 华为云"
          title="OBS · RDS · ECS 接入创作链路"
          subtitle="素材与结果进 OBS，任务状态进 RDS，重负载交给 ECS；本地与云端保持同步。"
          frame={frame}
          start={0}
        />
        <div style={{ display: 'flex', flexDirection: 'column', gap: 14, marginTop: 36 }}>
          {cards.map((card, index) => (
            <div
              key={card.title}
              style={{
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(255,250,241,0.05)',
                borderRadius: 16,
                padding: '18px 22px',
                opacity: ease(frame, 18 + index * 9, 18),
                transform: `translateX(${interpolate(ease(frame, 18 + index * 9, 18), [0, 1], [-24, 0])}px)`,
              }}
            >
              <div>
                <div style={{ color: COLORS.paper, fontSize: 24, fontWeight: 700 }}>{card.title}</div>
                <div style={{ color: 'rgba(255,250,241,0.5)', fontSize: 17, marginTop: 5 }}>{card.body}</div>
              </div>
              <div style={{ width: 12, height: 12, borderRadius: 6, background: card.color }} />
            </div>
          ))}
        </div>
      </div>
      <div style={{ flex: 1 }}>
        <BrowserCard src="huawei_obs.png" frame={frame} start={12} label="HuaweiCloud · OBS 桶 lumacraft-media-20261204" />
      </div>
    </AbsoluteFill>
  );
};

const Outro = () => {
  const frame = useCurrentFrame();
  const reveal = ease(frame, 8, 28);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', alignItems: 'center', fontFamily: font }}>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 86,
          fontWeight: 800,
          opacity: reveal,
          transform: `translateY(${interpolate(reveal, [0, 1], [30, 0])}px)`,
        }}
      >
        LumaCraft 1.4.0
      </div>
      <div
        style={{
          color: COLORS.teal,
          fontSize: 30,
          letterSpacing: 4,
          marginTop: 20,
          opacity: ease(frame, 24, 22),
        }}
      >
        手机 · 电脑 · 视频 AI · 华为云
      </div>
      <div
        style={{
          width: 220,
          height: 3,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 40,
          opacity: ease(frame, 38, 18),
        }}
      />
    </AbsoluteFill>
  );
};

export const FeatureDemo = () => {
  return (
    <AbsoluteFill style={{ backgroundColor: COLORS.ink }}>
      <Background />
      <Sequence from={0} durationInFrames={150}>
        <Intro />
      </Sequence>
      <Sequence from={150} durationInFrames={270}>
        <PhoneScene />
      </Sequence>
      <Sequence from={420} durationInFrames={300}>
        <BeforeAfterScene />
      </Sequence>
      <Sequence from={720} durationInFrames={300}>
        <DesktopScene />
      </Sequence>
      <Sequence from={1020} durationInFrames={240}>
        <VideoScene />
      </Sequence>
      <Sequence from={1260} durationInFrames={180}>
        <AiPipelineScene />
      </Sequence>
      <Sequence from={1440} durationInFrames={180}>
        <HuaweiScene />
      </Sequence>
      <Sequence from={1620} durationInFrames={120}>
        <Outro />
      </Sequence>
    </AbsoluteFill>
  );
};
