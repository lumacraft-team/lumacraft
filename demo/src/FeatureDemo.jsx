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
  Video,
} from 'remotion';

const COLORS = {
  ink: '#10161d',
  cream: '#f3eadb',
  paper: '#fffaf1',
  teal: '#2fc7bd',
  orange: '#f39a4b',
  violet: '#8ea7ff',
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

const Background = () => {
  const frame = useCurrentFrame();
  const drift = interpolate(frame, [0, 1900], [0, -90]);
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
            'linear-gradient(120deg, rgba(10,16,22,0.97) 0%, rgba(10,16,22,0.8) 46%, rgba(10,16,22,0.42) 100%)',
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

const SceneTitle = ({ kicker, title, subtitle, frame, start = 0 }) => {
  const reveal = ease(frame, start);
  return (
    <div
      style={{
        opacity: reveal,
        transform: `translateY(${interpolate(reveal, [0, 1], [26, 0])}px)`,
        fontFamily: font,
        color: COLORS.paper,
      }}
    >
      <div
        style={{
          color: COLORS.teal,
          fontSize: 22,
          letterSpacing: 5,
          fontWeight: 600,
          marginBottom: 14,
        }}
      >
        {kicker}
      </div>
      <div style={{ fontSize: 62, fontWeight: 700, lineHeight: 1.1 }}>{title}</div>
      {subtitle ? (
        <div
          style={{
            color: 'rgba(255,250,241,0.66)',
            fontSize: 25,
            lineHeight: 1.55,
            marginTop: 18,
            maxWidth: 1100,
          }}
        >
          {subtitle}
        </div>
      ) : null}
    </div>
  );
};

const PolicyIntro = () => {
  const frame = useCurrentFrame();
  const kicker = ease(frame, 8, 24);
  const title = ease(frame, 24, 30);
  const sub = ease(frame, 48, 24);
  const fadeOut = 1 - ease(frame, 200, 30);
  const cards = [
    {
      key: '端',
      title: '手机',
      body: '鸿蒙 / Android 原生相机与相册，实时 LUT、自动整理',
      color: COLORS.teal,
      delay: 70,
    },
    {
      key: '边',
      title: 'Windows',
      body: '本地 CUDA 模型链，超分 / 补帧 / 修复 / 调色',
      color: COLORS.orange,
      delay: 86,
    },
    {
      key: '云',
      title: '华为云',
      body: 'RDS / Redis / OBS，工作流与任务状态协同',
      color: COLORS.violet,
      delay: 102,
    },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 110px', fontFamily: font }}>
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
          fontSize: 74,
          fontWeight: 800,
          letterSpacing: -2,
          marginTop: 18,
          opacity: title * fadeOut,
          transform: `translateY(${interpolate(title, [0, 1], [28, 0])}px)`,
        }}
      >
        让算力，跟着创作走
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.84)',
          fontSize: 29,
          fontWeight: 500,
          marginTop: 16,
          opacity: sub * fadeOut,
        }}
      >
        云边端协同 · 开源生态 · 移动终端适配
      </div>

      <div style={{ display: 'flex', gap: 22, marginTop: 40 }}>
        {cards.map((card) => {
          const reveal = ease(frame, card.delay, 22) * fadeOut;
          return (
            <div
              key={card.key}
              style={{
                flex: 1,
                background: 'rgba(16,22,29,0.74)',
                border: `1px solid ${COLORS.line}`,
                borderRadius: 18,
                padding: '22px 24px',
                opacity: reveal,
                transform: `translateY(${interpolate(reveal, [0, 1], [26, 0])}px)`,
              }}
            >
              <div style={{ display: 'flex', alignItems: 'baseline', gap: 12 }}>
                <span style={{ color: card.color, fontSize: 34, fontWeight: 800 }}>{card.key}</span>
                <span style={{ color: COLORS.paper, fontSize: 24, fontWeight: 700 }}>{card.title}</span>
              </div>
              <div
                style={{
                  color: 'rgba(255,250,241,0.72)',
                  fontSize: 20,
                  lineHeight: 1.55,
                  marginTop: 10,
                }}
              >
                {card.body}
              </div>
            </div>
          );
        })}
      </div>

      <div style={{ marginTop: 20, opacity: ease(frame, 150, 22) * fadeOut }}>
        <div style={{ color: COLORS.teal, fontSize: 27, fontWeight: 700, marginBottom: 4 }}>
          政策依据
        </div>
        <div style={{ color: 'rgba(255,250,241,0.80)', fontSize: 27, lineHeight: 1.52 }}>
          国发〔2025〕11号《关于深入实施“人工智能+”行动的意见》
          <br />
          工信部联通信〔2023〕180号《算力基础设施高质量发展行动计划》
          <br />
          工信部规〔2021〕180号《“十四五”软件和信息技术服务业发展规划》
        </div>
      </div>
    </AbsoluteFill>
  );
};

const Intro = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 30);
  const line = ease(frame, 22, 26);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 140px', fontFamily: font }}>
      <div style={{ color: COLORS.teal, fontSize: 26, letterSpacing: 8, fontWeight: 600, opacity: title }}>
        LUMACRAFT STUDIO
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 116,
          fontWeight: 800,
          letterSpacing: -3,
          lineHeight: 1,
          marginTop: 16,
          opacity: title,
          transform: `translateY(${interpolate(title, [0, 1], [36, 0])}px)`,
        }}
      >
        1.4.0
      </div>
      <div
        style={{
          height: 4,
          width: `${line * 540}px`,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 30,
          borderRadius: 2,
        }}
      />
      <div
        style={{
          color: 'rgba(255,250,241,0.84)',
          fontSize: 38,
          fontWeight: 500,
          marginTop: 26,
          opacity: ease(frame, 36, 24),
        }}
      >
        把每一个瞬间，留在最好的光里
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.45)',
          fontSize: 23,
          marginTop: 16,
          opacity: ease(frame, 50, 20),
        }}
      >
        从按下快门，到值得珍藏
      </div>
    </AbsoluteFill>
  );
};

const PhoneCard = ({ src, frame, delay, width = 300, height = 590, label, note, rotate = 0 }) => {
  const rise = spring({ frame: frame - delay, fps: 30, config: { damping: 18 } });
  return (
    <div style={{ textAlign: 'center', width, fontFamily: font }}>
      <div
        style={{
          width,
          height,
          borderRadius: 40,
          padding: 10,
          background: 'linear-gradient(160deg, #2a313b, #10151b)',
          boxShadow: '0 36px 90px rgba(0,0,0,0.55)',
          opacity: clamp(rise),
          transform: `translateY(${interpolate(rise, [0, 1], [60, 0])}px) rotate(${rotate}deg)`,
        }}
      >
        <div style={{ width: '100%', height: '100%', borderRadius: 31, overflow: 'hidden', background: '#050708' }}>
          <Img src={staticFile(src)} style={{ width: '100%', height: '100%', objectFit: 'cover' }} />
        </div>
      </div>
      <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 700, marginTop: 18, opacity: clamp(rise) }}>
        {label}
      </div>
      {note ? (
        <div style={{ color: 'rgba(255,250,241,0.48)', fontSize: 16, marginTop: 6, opacity: clamp(rise) }}>
          {note}
        </div>
      ) : null}
    </div>
  );
};

const PhoneScene = () => {
  const frame = useCurrentFrame();
  return (
    <AbsoluteFill style={{ padding: '70px 120px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="01 / 手机相册"
          title="你拍下的，都在这里"
          subtitle="照片、视频、来不及整理的片段——打开，就是一间随身的暗房。"
          frame={frame}
        />
        <div style={{ color: COLORS.teal, fontSize: 20, fontWeight: 600, opacity: 0.9 }}>LUMAGALLERY</div>
      </div>
      <div style={{ display: 'flex', justifyContent: 'center', gap: 90, marginTop: 44 }}>
        <PhoneCard src="phone_albums.png" frame={frame} delay={10} label="相册总览" note="照片、视频、截图与夜景" rotate={-2} />
        <PhoneCard src="phone_editor.png" frame={frame} delay={20} label="编辑 · 滤镜" note="AI 色彩 / LUT / 曲线 / Log 还原" rotate={2} />
      </div>
    </AbsoluteFill>
  );
};

const EditorScene = () => {
  const frame = useCurrentFrame();
  const zoom = interpolate(frame, [0, 240], [1, 1.05]);
  return (
    <AbsoluteFill style={{ flexDirection: 'row', alignItems: 'center', padding: '0 130px', gap: 90, fontFamily: font }}>
      <div style={{ flex: 1 }}>
        <SceneTitle
          kicker="02 / 手机暗房"
          title="一张照片，也能慢慢打磨"
          subtitle="滤镜、调色、曲线——在手机上，先把感觉找对。"
          frame={frame}
        />
        <div style={{ display: 'flex', gap: 14, marginTop: 36 }}>
          {['滤镜', '调色', 'Log 还原', '曲线'].map((item, index) => (
            <div
              key={item}
              style={{
                border: `1px solid ${COLORS.line}`,
                background: 'rgba(255,250,241,0.05)',
                color: 'rgba(255,250,241,0.8)',
                padding: '11px 18px',
                borderRadius: 999,
                fontSize: 18,
                opacity: ease(frame, 18 + index * 7, 16),
              }}
            >
              {item}
            </div>
          ))}
        </div>
      </div>
      <div style={{ width: 470, display: 'flex', justifyContent: 'center', transform: `scale(${zoom})` }}>
        <PhoneCard
          src="phone_editor.png"
          frame={frame}
          delay={8}
          width={380}
          height={760}
          label="编辑 · 滤镜"
          note="AI 色彩 / LUT / 曲线 / Log 还原"
        />
      </div>
    </AbsoluteFill>
  );
};

const RemoteScene = () => {
  const frame = useCurrentFrame();
  const items = ['电脑工作流：风景 HDR 增强', '处理结果保存到 Pictures/LumaCraft', '自动批量处理新照片'];
  return (
    <AbsoluteFill style={{ flexDirection: 'row', alignItems: 'center', padding: '0 140px', gap: 100, fontFamily: font }}>
      <div style={{ width: 460, display: 'flex', justifyContent: 'center' }}>
        <PhoneCard
          src="phone_remote.png"
          frame={frame}
          delay={8}
          width={340}
          height={680}
          label="远程处理"
          note="选电脑工作流，一键处理"
        />
      </div>
      <div style={{ flex: 1 }}>
        <SceneTitle
          kicker="04 / 远程处理"
          title="把工作流，装进手机"
          subtitle="选一张照片，电脑替你把整套工序做完，结果回到相册。"
          frame={frame}
        />
        <div style={{ display: 'flex', flexDirection: 'column', gap: 12, marginTop: 30 }}>
          {items.map((item, index) => {
            const reveal = ease(frame, 20 + index * 8, 18);
            return (
              <div
                key={item}
                style={{
                  border: `1px solid ${COLORS.line}`,
                  background: 'rgba(255,250,241,0.05)',
                  borderRadius: 14,
                  padding: '16px 20px',
                  color: 'rgba(255,250,241,0.82)',
                  fontSize: 20,
                  opacity: reveal,
                  transform: `translateX(${interpolate(reveal, [0, 1], [-20, 0])}px)`,
                }}
              >
                {item}
              </div>
            );
          })}
        </div>
      </div>
    </AbsoluteFill>
  );
};

const Arrow = ({ frame, start }) => (
  <div
    style={{
      color: COLORS.teal,
      fontSize: 30,
      opacity: ease(frame, start, 16),
      alignSelf: 'center',
      marginBottom: 60,
    }}
  >
    →
  </div>
);

const TransferScene = () => {
  const frame = useCurrentFrame();
  const steps = [
    { src: 'phone_sync.png', label: '已连接电脑', note: '局域网直连 · 已接收 56 个文件' },
    { src: 'phone_picker.png', label: '选择照片 / 视频', note: '系统安全选择器 · 最多 50 项' },
    { src: 'phone_sync_done.png', label: '同步完成', note: '成功 1 张 · 原图无损传输' },
    { src: 'phone_remote.png', label: '远程处理', note: '选电脑工作流「风景 HDR 增强」' },
  ];
  return (
    <AbsoluteFill style={{ padding: '70px 110px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="03 / 手机 ↔ 电脑"
          title="让灵感，先一步到达"
          subtitle="同一个 Wi-Fi，手机里的画面转眼就到电脑；不用数据线，也不用等待。"
          frame={frame}
        />
        <div style={{ color: COLORS.orange, fontSize: 20, fontWeight: 600 }}>LAN DIRECT</div>
      </div>
      <div style={{ display: 'flex', justifyContent: 'center', alignItems: 'flex-start', gap: 26, marginTop: 40 }}>
        {steps.map((step, index) => (
          <React.Fragment key={step.src}>
            <PhoneCard
              src={step.src}
              frame={frame}
              delay={12 + index * 10}
              width={300}
              height={590}
              label={step.label}
              note={step.note}
            />
            {index < steps.length - 1 ? <Arrow frame={frame} start={24 + index * 10} /> : null}
          </React.Fragment>
        ))}
      </div>
    </AbsoluteFill>
  );
};

const NodeChip = ({ label, index, active, progress }) => (
  <div
    style={{
      minWidth: 150,
      padding: '16px 18px',
      borderRadius: 15,
      border: `1px solid ${active ? COLORS.teal : COLORS.line}`,
      background: active ? 'rgba(47,199,189,0.14)' : 'rgba(255,250,241,0.05)',
      color: active ? COLORS.teal : 'rgba(255,250,241,0.72)',
      boxShadow: active ? '0 0 36px rgba(47,199,189,0.16)' : 'none',
      opacity: progress,
      transform: `translateY(${interpolate(progress, [0, 1], [22, 0])}px)`,
      fontFamily: font,
      fontSize: 18,
      fontWeight: 600,
    }}
  >
    <div style={{ fontSize: 11, opacity: 0.55, marginBottom: 6 }}>NODE {index + 1}</div>
    {label}
  </div>
);

const WorkflowScene = () => {
  const frame = useCurrentFrame();
  const nodes = ['加载图像', 'AI 降采样 1K', '四向色轮', 'HSL 曲线', '人像美化', '人像修复', '超分放大', '压缩导出'];
  const phase = Math.min(nodes.length - 1, Math.floor(frame / 22));
  return (
    <AbsoluteFill style={{ padding: '60px 100px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="05 / 节点工作流"
          title="每一帧，都有它的工序"
          subtitle="降采样、去水印、超分、调色——顺序由你决定，剩下的交给它。"
          frame={frame}
        />
        <div style={{ color: COLORS.violet, fontSize: 20, fontWeight: 600 }}>8 NODES · 7 EDGES</div>
      </div>
      <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginTop: 26 }}>
        {nodes.map((node, index) => (
          <React.Fragment key={node}>
            <NodeChip label={node} index={index} active={index === phase} progress={ease(frame, 10 + index * 5, 16)} />
            {index < nodes.length - 1 ? (
              <div style={{ color: index < phase ? COLORS.teal : 'rgba(255,255,255,0.25)', fontSize: 26 }}>→</div>
            ) : null}
          </React.Fragment>
        ))}
      </div>
      <div
        style={{
          flex: 1,
          marginTop: 26,
          borderRadius: 18,
          overflow: 'hidden',
          border: `1px solid ${COLORS.line}`,
          boxShadow: '0 40px 110px rgba(0,0,0,0.45)',
          opacity: ease(frame, 18, 24),
          transform: `translateY(${interpolate(ease(frame, 18, 24), [0, 1], [30, 0])}px)`,
        }}
      >
        <Img
          src={staticFile('workflow_aids.png')}
          style={{ width: '100%', height: '100%', objectFit: 'contain', display: 'block' }}
        />
      </div>
    </AbsoluteFill>
  );
};

const GradeScene = () => {
  const frame = useCurrentFrame();
  const pan = interpolate(frame, [0, 450], [0, 1]);
  const panel = ease(frame, 200, 30);
  return (
    <AbsoluteFill style={{ padding: '50px 100px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="06 / 电脑调色"
          title="光与色，都在手里"
          subtitle="四向色轮、曲线、HSL 与 LUT——每一处微调，都算数。"
          frame={frame}
        />
        <div style={{ color: COLORS.orange, fontSize: 20, fontWeight: 600 }}>COLOR GRADING</div>
      </div>
      <div style={{ display: 'flex', gap: 10, marginTop: 18 }}>
        {['四向色轮', '曲线', 'HSL 颜色曲线', 'LUT', '大师场景'].map((item, index) => (
          <div
            key={item}
            style={{
              padding: '9px 15px',
              borderRadius: 999,
              border: `1px solid ${COLORS.line}`,
              background: 'rgba(255,250,241,0.05)',
              color: 'rgba(255,250,241,0.75)',
              fontSize: 17,
              opacity: ease(frame, 16 + index * 6, 16),
            }}
          >
            {item}
          </div>
        ))}
      </div>
      <div style={{ flex: 1, position: 'relative', marginTop: 22 }}>
        <div
          style={{
            position: 'absolute',
            inset: 0,
            borderRadius: 18,
            overflow: 'hidden',
            border: `1px solid ${COLORS.line}`,
            boxShadow: '0 40px 110px rgba(0,0,0,0.45)',
          }}
        >
          <Img
            src={staticFile('pc_grade_new.png')}
            style={{
              width: '100%',
              height: '100%',
              objectFit: 'cover',
              transform: `scale(${1 + pan * 0.03})`,
            }}
          />
        </div>
        <div
          style={{
            position: 'absolute',
            right: 26,
            top: 26,
            bottom: 26,
            width: 400,
            borderRadius: 16,
            overflow: 'hidden',
            border: `1px solid ${COLORS.line}`,
            background: 'rgba(12,17,23,0.96)',
            boxShadow: '0 30px 80px rgba(0,0,0,0.55)',
            opacity: panel,
            transform: `translateY(${interpolate(panel, [0, 1], [30, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('pc_grade_panel.png')}
            style={{ width: '100%', height: '100%', objectFit: 'cover' }}
          />
        </div>
      </div>
    </AbsoluteFill>
  );
};

const CompareScene = () => {
  const frame = useCurrentFrame();
  const caption = ease(frame, 26, 22);
  return (
    <AbsoluteFill style={{ padding: '40px 110px', fontFamily: font }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-end' }}>
        <SceneTitle
          kicker="07 / 对比与细节"
          title="细节，经得起放大"
          subtitle="拖动这条线，慢慢看：肤色、布料，还有相机上的每一道纹路。"
          frame={frame}
        />
        <div style={{ color: COLORS.teal, fontSize: 20, fontWeight: 600 }}>BEFORE / AFTER</div>
      </div>
      <div
        style={{
          flex: 1,
          marginTop: 22,
          borderRadius: 18,
          overflow: 'hidden',
          border: `1px solid ${COLORS.line}`,
          background: '#050708',
          boxShadow: '0 45px 120px rgba(0,0,0,0.5)',
          display: 'flex',
          flexDirection: 'column',
        }}
      >
        <div
          style={{
            height: 34,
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
          <div style={{ marginLeft: 14, color: 'rgba(255,255,255,0.55)', fontSize: 13 }}>
            LumaCraft Studio · 原图 / 对比 / 效果
          </div>
        </div>
        <div style={{ flex: 1, position: 'relative', overflow: 'hidden' }}>
          <Video
            src={staticFile('compare_demo_cut2.mp4')}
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
              background: 'rgba(8,12,16,0.72)',
              border: `1px solid ${COLORS.line}`,
              color: 'rgba(255,250,241,0.85)',
              fontSize: 16,
              opacity: caption,
            }}
          >
            拖动它，看清每一处细节
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

const VideoScene = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 24);
  const left = spring({ frame: frame - 20, fps: 30, config: { damping: 18 } });
  const right = spring({ frame: frame - 38, fps: 30, config: { damping: 18 } });
  return (
    <AbsoluteFill style={{ padding: '78px 96px', fontFamily: font }}>
      <div style={{ color: COLORS.teal, fontSize: 22, letterSpacing: 4, fontWeight: 600, opacity: title }}>
        视频处理
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 58,
          fontWeight: 800,
          letterSpacing: -1.5,
          marginTop: 10,
          opacity: title,
        }}
      >
        视频，也按同一套工作流
      </div>
      <div
        style={{
          color: 'rgba(255,250,241,0.68)',
          fontSize: 25,
          marginTop: 12,
          opacity: ease(frame, 18, 24),
        }}
      >
        实时调色 · 逐帧超分 / 补帧 / 人脸修复 · 成片回到手机
      </div>

      <div style={{ display: 'flex', gap: 26, marginTop: 34 }}>
        <div
          style={{
            flex: 1,
            opacity: left,
            transform: `translateY(${interpolate(left, [0, 1], [36, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('pc_video_live.png')}
            style={{
              width: '100%',
              borderRadius: 16,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 30px 80px rgba(0,0,0,0.35)',
            }}
          />
          <div style={{ color: COLORS.teal, fontSize: 22, fontWeight: 600, marginTop: 16 }}>
            播放中拖动色轮，下一帧即时生效
          </div>
        </div>
        <div
          style={{
            flex: 1,
            opacity: right,
            transform: `translateY(${interpolate(right, [0, 1], [36, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('pc_video_workflow.png')}
            style={{
              width: '100%',
              borderRadius: 16,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 30px 80px rgba(0,0,0,0.35)',
            }}
          />
          <div style={{ color: COLORS.orange, fontSize: 22, fontWeight: 600, marginTop: 16 }}>
            补帧 / 2x 超分 / 人脸修复逐帧执行
          </div>
        </div>
      </div>
    </AbsoluteFill>
  );
};

const OldPhoneCompatScene = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 24);
  const shot = spring({ frame: frame - 16, fps: 30, config: { damping: 18 } });
  const checks = ['拍照', '实时 LUT', '相册', '局域网回传', '电脑工作流'];
  const metrics = [
    { label: '结构一致性 SSIM', value: '0.899', color: COLORS.violet },
    { label: '色彩差异 ΔE', value: '5.47', color: COLORS.orange },
    { label: '亮度差', value: '−10.1%', color: COLORS.teal },
    { label: '对比度差', value: '−7.1%', color: COLORS.teal },
    { label: '高光裁剪', value: '0.86% vs 0%', color: COLORS.muted },
  ];
  return (
    <AbsoluteFill style={{ padding: '52px 84px', fontFamily: font }}>
      <div style={{ color: COLORS.teal, fontSize: 21, letterSpacing: 4, fontWeight: 600, opacity: title }}>
        低端机型兼容性
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 54,
          fontWeight: 800,
          letterSpacing: -1.5,
          marginTop: 8,
          opacity: title,
        }}
      >
        老手机，也能跑完整条链路
      </div>
      <div style={{ color: 'rgba(255,250,241,0.68)', fontSize: 23, marginTop: 8, opacity: ease(frame, 18, 24) }}>
        HUAWEI STK-AL00 · Kirin 710F · HarmonyOS 3.0 · 8GB + 128GB · 2340×1080
      </div>

      <div style={{ display: 'flex', gap: 20, marginTop: 18 }}>
        <div
          style={{
            flex: 1,
            position: 'relative',
            opacity: shot,
            transform: `translateY(${interpolate(shot, [0, 1], [30, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('old_compare.jpg')}
            style={{
              width: '100%',
              borderRadius: 14,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 26px 70px rgba(0,0,0,0.35)',
            }}
          />
          <div
            style={{
              position: 'absolute',
              right: 14,
              bottom: 14,
              width: 300,
              borderRadius: 10,
              overflow: 'hidden',
              border: `2px solid rgba(255,255,255,0.75)`,
              boxShadow: '0 16px 40px rgba(0,0,0,0.45)',
            }}
          >
            <Img src={staticFile('old_detail.jpg')} style={{ width: '100%', display: 'block' }} />
            <div
              style={{
                position: 'absolute',
                left: 8,
                top: 6,
                color: '#fff',
                fontSize: 14,
                fontWeight: 700,
                textShadow: '0 1px 4px rgba(0,0,0,0.9)',
              }}
            >
              100% 细节
            </div>
          </div>
        </div>

        <div style={{ width: 236, display: 'flex', flexDirection: 'column', gap: 10 }}>
          <Img
            src={staticFile('old_device.jpg')}
            style={{
              width: '100%',
              borderRadius: 12,
              border: `1px solid ${COLORS.line}`,
              opacity: shot,
            }}
          />
          <div style={{ color: COLORS.muted, fontSize: 15, lineHeight: 1.6, opacity: shot }}>
            2018 年机型
            <br />
            Kirin 710F · 8GB
            <br />
            HarmonyOS 3.0
            <br />
            2340 × 1080
          </div>
        </div>
      </div>

      <div style={{ display: 'flex', gap: 10, marginTop: 14 }}>
        {checks.map((check, index) => {
          const reveal = ease(frame, 46 + index * 6, 18);
          return (
            <div
              key={check}
              style={{
                padding: '7px 16px',
                borderRadius: 999,
                background: 'rgba(47,199,189,0.10)',
                border: '1px solid rgba(47,199,189,0.30)',
                color: COLORS.paper,
                fontSize: 17,
                fontWeight: 600,
                opacity: reveal,
              }}
            >
              ✓ {check}
            </div>
          );
        })}
      </div>

      <div style={{ display: 'flex', gap: 12, marginTop: 14 }}>
        {metrics.map((metric, index) => {
          const reveal = ease(frame, 70 + index * 6, 18);
          return (
            <div
              key={metric.label}
              style={{
                flex: 1,
                background: 'rgba(16,22,29,0.78)',
                border: `1px solid ${COLORS.line}`,
                borderRadius: 12,
                padding: '10px 14px',
                opacity: reveal,
              }}
            >
              <div style={{ color: COLORS.muted, fontSize: 14 }}>{metric.label}</div>
              <div style={{ color: metric.color, fontSize: 23, fontWeight: 800, marginTop: 3 }}>
                {metric.value}
              </div>
            </div>
          );
        })}
      </div>

      <div style={{ color: COLORS.muted, fontSize: 16, marginTop: 12, opacity: ease(frame, 100, 24) }}>
        结构与原生一致；亮度和细节略低，曝光/高光仍有优化空间。兼容性优先：不崩溃、可拍摄、可回传。
      </div>
    </AbsoluteFill>
  );
};

const HuaweiCompareScene = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 24);
  const shot = spring({ frame: frame - 16, fps: 30, config: { damping: 18 } });
  const metrics = [
    { label: '平均亮度', value: '+10.7%', color: COLORS.teal },
    { label: '对比度', value: '+8.4%', color: COLORS.teal },
    { label: '色彩丰富度', value: '+8.2%', color: COLORS.orange },
    { label: 'SSIM', value: '0.944', color: COLORS.violet },
    { label: 'ΔE2000', value: '4.43', color: COLORS.orange },
    { label: '高光裁剪', value: '0.19% vs 0.09%', color: COLORS.muted },
  ];
  return (
    <AbsoluteFill style={{ padding: '52px 84px', fontFamily: font }}>
      <div style={{ color: COLORS.teal, fontSize: 21, letterSpacing: 4, fontWeight: 600, opacity: title }}>
        华为平板实拍对比
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 54,
          fontWeight: 800,
          letterSpacing: -1.5,
          marginTop: 8,
          opacity: title,
        }}
      >
        同一台平板，两种成像
      </div>
      <div style={{ color: 'rgba(255,250,241,0.68)', fontSize: 24, marginTop: 8, opacity: ease(frame, 18, 24) }}>
        LumaCraft 应用 vs 华为原生相机 · 同一场景、同一分辨率
      </div>

      <div style={{ display: 'flex', gap: 20, marginTop: 20 }}>
        <div
          style={{
            flex: 1,
            position: 'relative',
            opacity: shot,
            transform: `translateY(${interpolate(shot, [0, 1], [30, 0])}px)`,
          }}
        >
          <Img
            src={staticFile('huawei_compare.jpg')}
            style={{
              width: '100%',
              borderRadius: 14,
              border: `1px solid ${COLORS.line}`,
              boxShadow: '0 26px 70px rgba(0,0,0,0.35)',
            }}
          />
          <div
            style={{
              position: 'absolute',
              right: 14,
              bottom: 14,
              width: 300,
              borderRadius: 10,
              overflow: 'hidden',
              border: `2px solid rgba(255,255,255,0.75)`,
              boxShadow: '0 16px 40px rgba(0,0,0,0.45)',
            }}
          >
            <Img src={staticFile('huawei_detail.jpg')} style={{ width: '100%', display: 'block' }} />
            <div
              style={{
                position: 'absolute',
                left: 8,
                top: 6,
                color: '#fff',
                fontSize: 14,
                fontWeight: 700,
                textShadow: '0 1px 4px rgba(0,0,0,0.9)',
              }}
            >
              100% 细节
            </div>
          </div>
        </div>

        <div style={{ width: 236, display: 'flex', flexDirection: 'column', gap: 10 }}>
          <Img
            src={staticFile('huawei_device.jpg')}
            style={{
              width: '100%',
              borderRadius: 12,
              border: `1px solid ${COLORS.line}`,
              opacity: shot,
            }}
          />
          <div style={{ color: COLORS.muted, fontSize: 15, lineHeight: 1.65, opacity: shot }}>
            HUAWEI MatePad · BTK-W00
            <br />
            HarmonyOS 4.2.0
            <br />
            骁龙 7 Gen 1 · 8GB + 256GB
            <br />
            2200 × 1440
          </div>
        </div>
      </div>

      <div style={{ display: 'flex', gap: 12, marginTop: 16 }}>
        {metrics.map((metric, index) => {
          const reveal = ease(frame, 40 + index * 6, 18);
          return (
            <div
              key={metric.label}
              style={{
                flex: 1,
                background: 'rgba(16,22,29,0.78)',
                border: `1px solid ${COLORS.line}`,
                borderRadius: 12,
                padding: '12px 14px',
                opacity: reveal,
                transform: `translateY(${interpolate(reveal, [0, 1], [16, 0])}px)`,
              }}
            >
              <div style={{ color: COLORS.muted, fontSize: 15 }}>{metric.label}</div>
              <div style={{ color: metric.color, fontSize: 24, fontWeight: 800, marginTop: 4 }}>
                {metric.value}
              </div>
            </div>
          );
        })}
      </div>

      <div style={{ color: COLORS.muted, fontSize: 16, marginTop: 12, opacity: ease(frame, 80, 24) }}>
        同一场景、同一分辨率；差异来自影调与色彩风格，细节不凭空生成；强光场景需控制高光。
      </div>
    </AbsoluteFill>
  );
};

const HuaweiScene = () => {
  const frame = useCurrentFrame();
  const cards = [
    { title: 'OBS 对象存储', body: '素材 / 成片 / 数据集', color: COLORS.teal },
    { title: 'RDS MySQL', body: '任务与项目元数据', color: COLORS.orange },
    { title: 'ECS 云服务器', body: '云端视频处理', color: COLORS.violet },
  ];
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 140px', fontFamily: font }}>
      <SceneTitle
        kicker="08 / 华为云"
        title="作品，值得被妥善安放"
        subtitle="素材与任务上云，换一台设备，也能接着往下走。"
        frame={frame}
      />
      <div style={{ display: 'flex', gap: 24, marginTop: 40 }}>
        {cards.map((card, index) => (
          <div
            key={card.title}
            style={{
              flex: 1,
              border: `1px solid ${COLORS.line}`,
              background: 'rgba(255,250,241,0.05)',
              borderRadius: 16,
              padding: '22px 24px',
              opacity: ease(frame, 14 + index * 8, 18),
              transform: `translateX(${interpolate(ease(frame, 14 + index * 8, 18), [0, 1], [-24, 0])}px)`,
            }}
          >
            <div style={{ color: COLORS.paper, fontSize: 24, fontWeight: 700 }}>{card.title}</div>
            <div style={{ color: 'rgba(255,250,241,0.5)', fontSize: 17, marginTop: 6 }}>{card.body}</div>
            <div style={{ width: 12, height: 12, borderRadius: 6, background: card.color, marginTop: 16 }} />
          </div>
        ))}
      </div>
    </AbsoluteFill>
  );
};

const ScenarioScene = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 24);
  const users = [
    {
      key: '01',
      title: '短视频博主 / 内容创作者',
      body: '拍摄、批量调色、工作流、手机回传，一条链路完成',
      color: COLORS.teal,
    },
    {
      key: '02',
      title: '摄影爱好者 / 旅拍用户',
      body: 'LUT、Log 还原、细节增强、前后对比，保留创作控制',
      color: COLORS.orange,
    },
    {
      key: '03',
      title: '电商 / 校园媒体 / 小型工作室',
      body: '批量套用模板、统一风格、快速交付成片',
      color: COLORS.violet,
    },
    {
      key: '04',
      title: '家庭 / 普通用户',
      body: '相册自动整理、去重、清理建议、一键调色',
      color: COLORS.teal,
    },
  ];
  const scenes = [
    {
      key: 'A',
      title: '活动现场 / 婚礼 / 旅拍',
      body: '手机拍摄，电脑批量处理，成片回到手机相册',
    },
    {
      key: 'B',
      title: '电商上新 / 商拍',
      body: '整个文件夹批量工作流，统一 LUT 与输出规格',
    },
    {
      key: 'C',
      title: '相册整理',
      body: '感知哈希去重、模糊/截图识别、时间地点事件聚类',
    },
    {
      key: 'D',
      title: '视频创作',
      body: '实时调色、RIFE 补帧、2× 超分、人脸修复逐帧执行',
    },
  ];
  const renderCards = (items, startX) =>
    items.map((item, index) => {
      const reveal = ease(frame, startX + index * 8, 20);
      return (
        <div
          key={item.key}
          style={{
            display: 'flex',
            gap: 14,
            alignItems: 'flex-start',
            padding: '13px 16px',
            background: 'rgba(16,22,29,0.72)',
            border: `1px solid ${COLORS.line}`,
            borderRadius: 12,
            opacity: reveal,
            transform: `translateY(${interpolate(reveal, [0, 1], [18, 0])}px)`,
          }}
        >
          <div
            style={{
              color: item.color ?? COLORS.teal,
              fontSize: 20,
              fontWeight: 800,
              minWidth: 34,
              letterSpacing: 1,
            }}
          >
            {item.key}
          </div>
          <div>
            <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 700 }}>{item.title}</div>
            <div style={{ color: 'rgba(255,250,241,0.66)', fontSize: 16, lineHeight: 1.5, marginTop: 3 }}>
              {item.body}
            </div>
          </div>
        </div>
      );
    });

  return (
    <AbsoluteFill style={{ padding: '52px 84px', fontFamily: font }}>
      <div style={{ color: COLORS.teal, fontSize: 21, letterSpacing: 4, fontWeight: 600, opacity: title }}>
        应用场景与目标用户
      </div>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 56,
          fontWeight: 800,
          letterSpacing: -1.5,
          marginTop: 8,
          opacity: title,
        }}
      >
        为谁而做，用在哪里
      </div>
      <div style={{ color: 'rgba(255,250,241,0.68)', fontSize: 24, marginTop: 8, opacity: ease(frame, 18, 24) }}>
        从个人创作者到小型工作室，从手机拍摄到桌面工作流
      </div>

      <div style={{ display: 'flex', gap: 28, marginTop: 26 }}>
        <div style={{ flex: 1 }}>
          <div style={{ color: COLORS.teal, fontSize: 22, fontWeight: 700, marginBottom: 12, opacity: title }}>
            目标用户
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {renderCards(users, 34)}
          </div>
        </div>
        <div style={{ flex: 1 }}>
          <div style={{ color: COLORS.orange, fontSize: 22, fontWeight: 700, marginBottom: 12, opacity: title }}>
            典型场景
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {renderCards(scenes, 52)}
          </div>
        </div>
      </div>

      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 18,
          marginTop: 22,
          padding: '12px 18px',
          borderRadius: 10,
          background: 'rgba(47,199,189,0.08)',
          border: `1px solid rgba(47,199,189,0.28)`,
          opacity: ease(frame, 86, 24),
        }}
      >
        <div style={{ color: COLORS.teal, fontSize: 18, fontWeight: 700 }}>价值主张</div>
        <div style={{ color: 'rgba(255,250,241,0.82)', fontSize: 18 }}>
          本地优先 · 端云协同 · 开源可扩展：数据不出局域网，模型按需下载，工作流可复用
        </div>
      </div>

      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 12,
          marginTop: 24,
          opacity: ease(frame, 112, 24),
        }}
      >
        {['拍摄', '整理', '调色', 'AI 增强', '回传'].map((step, index) => (
          <React.Fragment key={step}>
            <div
              style={{
                padding: '10px 24px',
                borderRadius: 999,
                border: `1px solid rgba(47,199,189,0.35)`,
                background: 'rgba(47,199,189,0.10)',
                color: COLORS.paper,
                fontSize: 20,
                fontWeight: 700,
              }}
            >
              {step}
            </div>
            {index < 4 ? <div style={{ color: COLORS.muted, fontSize: 24 }}>→</div> : null}
          </React.Fragment>
        ))}
        <div style={{ color: COLORS.muted, fontSize: 16, marginLeft: 12 }}>
          一套工作流，覆盖手机 / Windows / 华为云
        </div>
      </div>
    </AbsoluteFill>
  );
};

const Outro = () => {
  const frame = useCurrentFrame();
  const reveal = ease(frame, 6, 26);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', alignItems: 'center', fontFamily: font }}>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 84,
          fontWeight: 800,
          opacity: reveal,
          transform: `translateY(${interpolate(reveal, [0, 1], [28, 0])}px)`,
        }}
      >
        LumaCraft 1.4.0
      </div>
      <div style={{ color: COLORS.teal, fontSize: 28, letterSpacing: 4, marginTop: 18, opacity: ease(frame, 22, 20) }}>
        让每一次创作，都更接近你心中的样子
      </div>
      <div
        style={{
          width: 220,
          height: 3,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 36,
          opacity: ease(frame, 34, 16),
        }}
      />
    </AbsoluteFill>
  );
};

export const FeatureDemo = () => {
  return (
    <AbsoluteFill style={{ backgroundColor: COLORS.ink }}>
      <Background />
      <Sequence from={0} durationInFrames={240}>
        <PolicyIntro />
      </Sequence>
      <Sequence from={240} durationInFrames={180}>
        <Intro />
      </Sequence>
      <Sequence from={420} durationInFrames={300}>
        <PhoneScene />
      </Sequence>
      <Sequence from={720} durationInFrames={420}>
        <HuaweiCompareScene />
      </Sequence>
      <Sequence from={1140} durationInFrames={420}>
        <OldPhoneCompatScene />
      </Sequence>
      <Sequence from={1560} durationInFrames={240}>
        <EditorScene />
      </Sequence>
      <Sequence from={1800} durationInFrames={420}>
        <TransferScene />
      </Sequence>
      <Sequence from={2220} durationInFrames={210}>
        <RemoteScene />
      </Sequence>
      <Sequence from={2430} durationInFrames={390}>
        <WorkflowScene />
      </Sequence>
      <Sequence from={2820} durationInFrames={450}>
        <GradeScene />
      </Sequence>
      <Sequence from={3270} durationInFrames={822}>
        <CompareScene />
      </Sequence>
      <Sequence from={4092} durationInFrames={300}>
        <VideoScene />
      </Sequence>
      <Sequence from={4392} durationInFrames={240}>
        <HuaweiScene />
      </Sequence>
      <Sequence from={4632} durationInFrames={480}>
        <ScenarioScene />
      </Sequence>
      <Sequence from={5112} durationInFrames={150}>
        <Outro />
      </Sequence>
    </AbsoluteFill>
  );
};
