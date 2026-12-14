import React from 'react';
import { AbsoluteFill, interpolate } from 'remotion';
import { COLORS, font, ease, FeatureBadge, SceneHeader, Reveal, Chip, useCurrentFrame } from '../theme';

export const HuaweiScene = () => {
  const frame = useCurrentFrame();
  const cards = [
    {
      title: 'ECS 云服务器',
      tag: 'Node.js / Express 后端',
      body: '承载业务服务与调度接口，Docker 化部署，连接池与分项健康检查。',
      color: COLORS.teal,
    },
    {
      title: 'RDS for MySQL',
      tag: '持久化状态',
      body: '工作流、调色预设与任务记录落库保存，换一台设备也能接着创作。',
      color: COLORS.orange,
    },
    {
      title: 'DCS for Redis',
      tag: '缓存与任务状态',
      body: '缓存会话、任务状态与热点数据，让手机与电脑之间的协同更顺滑。',
      color: COLORS.violet,
    },
    {
      title: 'OBS · ModelArts / MaaS',
      tag: '预留扩展接口',
      body: '对象存储与云端模型能力以预留接口接入，按需扩展而不绑定。',
      color: COLORS.rose,
    },
  ];
  const code = ease(frame, 54, 22);
  const ops = ease(frame, 66, 22);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 88px', fontFamily: font }}>
      <SceneHeader
        kicker="云边协同 · 华为云"
        title="算力留在本机，状态交给云"
        subtitle="华为云 ECS 承载后端，RDS for MySQL 持久化工作流与任务记录，DCS for Redis 缓存会话与任务状态；原图默认不出局域网。"
        frame={frame}
        accent={COLORS.violet}
        titleSize={54}
        maxSubtitle={1560}
        badge={<FeatureBadge feature="云边协同 · 华为云状态底座" step="端侧守住采集与隐私 · 云侧提供统一状态" color={COLORS.violet} frame={frame} />}
      />

      <div style={{ display: 'flex', gap: 18, marginTop: 30 }}>
        {cards.map((card, index) => {
          const p = ease(frame, 22 + index * 9, 18);
          return (
            <div
              key={card.title}
              style={{
                flex: 1,
                border: `1px solid ${COLORS.line}`,
                borderTop: `3px solid ${card.color}`,
                background: 'rgba(14,20,27,0.76)',
                borderRadius: 15,
                padding: '18px 20px',
                opacity: p,
                transform: `translateY(${interpolate(p, [0, 1], [20, 0])}px)`,
              }}
            >
              <div style={{ color: COLORS.paper, fontSize: 24, fontWeight: 800 }}>{card.title}</div>
              <div style={{ color: card.color, fontSize: 15.5, fontWeight: 700, marginTop: 5, letterSpacing: 0.5 }}>
                {card.tag}
              </div>
              <div style={{ color: 'rgba(255,250,241,0.62)', fontSize: 15.5, lineHeight: 1.55, marginTop: 9 }}>
                {card.body}
              </div>
            </div>
          );
        })}
      </div>

      <div style={{ display: 'flex', gap: 14, marginTop: 20 }}>
        <Reveal frame={frame} delay={54} style={{ flex: 1.35 }}>
          <div
            style={{
              height: '100%',
              display: 'flex',
              alignItems: 'center',
              gap: 16,
              padding: '15px 20px',
              borderRadius: 14,
              border: `1px solid ${COLORS.orange}55`,
              background: 'linear-gradient(110deg, rgba(243,154,75,0.13), rgba(14,20,27,0.74))',
              opacity: code,
            }}
          >
            <div
              style={{
                color: COLORS.orange,
                fontSize: 17,
                fontWeight: 800,
                letterSpacing: 0.5,
                whiteSpace: 'nowrap',
              }}
            >
              研发底座
            </div>
            <div style={{ color: 'rgba(255,250,241,0.84)', fontSize: 17, lineHeight: 1.5 }}>
              华为云码道 CodeArts Agent · DeepSeek：贯穿需求拆解、代码生成、构建排障与云上部署。
            </div>
          </div>
        </Reveal>
        <Reveal frame={frame} delay={66} style={{ flex: 1 }}>
          <div
            style={{
              height: '100%',
              display: 'flex',
              alignItems: 'center',
              padding: '15px 20px',
              borderRadius: 14,
              border: `1px solid ${COLORS.line}`,
              background: 'rgba(14,20,27,0.74)',
              color: 'rgba(255,250,241,0.78)',
              fontSize: 16,
              lineHeight: 1.5,
              opacity: ops,
            }}
          >
            连接池 · 分项健康检查 · Docker 化部署 · 优雅停机 · 本地 MySQL + Redis 端到端验证通过
          </div>
        </Reveal>
      </div>
    </AbsoluteFill>
  );
};

export const ScenarioScene = () => {
  const frame = useCurrentFrame();
  const title = ease(frame, 6, 22);
  const users = [
    {
      key: '01',
      title: '短视频博主 / 内容创作者',
      body: '取景实时 LUT 定调；手机选电脑工作流出片，成片自动回到相册',
      color: COLORS.teal,
    },
    {
      key: '02',
      title: '摄影爱好者 / 旅拍用户',
      body: 'Log 还原、曲线、.cube 与万象色轮；保留完整的创作控制',
      color: COLORS.orange,
    },
    {
      key: '03',
      title: '电商 / 校园媒体 / 小工作室',
      body: '文件夹级批量工作流，统一 LUT 与输出规格，快速交付',
      color: COLORS.violet,
    },
    {
      key: '04',
      title: '鸿蒙 / 家庭与普通用户',
      body: '三端同构、老机型也能用；相册自动去重、识别截图与清理建议',
      color: COLORS.rose,
    },
  ];
  const scenes = [
    {
      key: 'A',
      title: '活动现场 / 婚礼 / 旅拍',
      body: '手机取景定色 → 局域网回传 → 电脑批量处理 → 成片回到手机',
      color: COLORS.teal,
    },
    {
      key: 'B',
      title: '电商上新 / 商拍',
      body: '整个文件夹套用工作流：统一 LUT、超分与命名，批量失败可重试',
      color: COLORS.orange,
    },
    {
      key: 'C',
      title: '相册整理 / 换机迁移',
      body: '最多 5 万张端侧扫描：去重、模糊 / 截图识别、人物与事件聚类',
      color: COLORS.violet,
    },
    {
      key: 'D',
      title: '视频创作',
      body: '播放中实时调色；RIFE 补帧 + 2× 超分 + 人脸修复逐帧执行',
      color: COLORS.rose,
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
            gap: 13,
            alignItems: 'flex-start',
            padding: '11px 15px',
            background: 'rgba(14,20,27,0.74)',
            border: `1px solid ${COLORS.line}`,
            borderLeft: `2px solid ${item.color}aa`,
            borderRadius: 12,
            opacity: reveal,
            transform: `translateY(${interpolate(reveal, [0, 1], [16, 0])}px)`,
          }}
        >
          <div style={{ color: item.color, fontSize: 20, fontWeight: 800, minWidth: 30, letterSpacing: 1 }}>
            {item.key}
          </div>
          <div>
            <div style={{ color: COLORS.paper, fontSize: 21, fontWeight: 800 }}>{item.title}</div>
            <div style={{ color: 'rgba(255,250,241,0.64)', fontSize: 16, lineHeight: 1.48, marginTop: 3 }}>
              {item.body}
            </div>
          </div>
        </div>
      );
    });

  const stats = [
    ['3 端同构', 'HarmonyOS / Android / Windows'],
    ['2 个手机应用', 'LumaCamera + LumaGallery'],
    ['A / B / C 三档自适应', '降级不崩溃'],
    ['11+ 个可选 ONNX 模型', '本机推理'],
    ['Windows 430+ 项测试', '云后端 36 项 · 全部通过'],
  ];
  const value = ease(frame, 86, 22);
  const flow = ease(frame, 112, 22);

  return (
    <AbsoluteFill style={{ justifyContent: 'center', padding: '0 80px', fontFamily: font }}>
      <SceneHeader
        kicker="应用场景与目标用户"
        title="为谁而做，用在哪里"
        subtitle="从一个人拍到一个小团队交付，从旗舰机到 2018 年的老手机——同一条链路，都接得住。"
        frame={frame}
        accent={COLORS.teal}
        titleSize={54}
        badge={
          <FeatureBadge
            feature="政策落地 · 真实场景与用户"
            step="拍摄 → 整理 → 增强 → 回传"
            color={COLORS.teal}
            frame={frame}
          />
        }
      />

      <div style={{ display: 'flex', gap: 26, marginTop: 18 }}>
        <div style={{ flex: 1 }}>
          <div style={{ color: COLORS.teal, fontSize: 22, fontWeight: 800, marginBottom: 10, opacity: title }}>
            目标用户
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 9 }}>{renderCards(users, 30)}</div>
        </div>
        <div style={{ flex: 1 }}>
          <div style={{ color: COLORS.orange, fontSize: 22, fontWeight: 800, marginBottom: 10, opacity: title }}>
            典型场景
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 9 }}>{renderCards(scenes, 44)}</div>
        </div>
      </div>

      <div style={{ display: 'flex', flexWrap: 'wrap', gap: 9, marginTop: 14 }}>
        {stats.map(([main, sub], index) => (
          <Chip key={main} color={index % 2 === 0 ? COLORS.teal : COLORS.orange} frame={frame} delay={66 + index * 5} size={15}>
            <span style={{ fontWeight: 800 }}>{main}</span>
            <span style={{ color: 'rgba(255,250,241,0.56)', fontSize: 13.5 }}>{sub}</span>
          </Chip>
        ))}
      </div>

      <div
        style={{
          display: 'flex',
          alignItems: 'center',
          gap: 16,
          marginTop: 14,
          padding: '11px 18px',
          borderRadius: 12,
          background: 'rgba(47,199,189,0.09)',
          border: `1px solid rgba(47,199,189,0.3)`,
          opacity: value,
        }}
      >
        <div style={{ color: COLORS.teal, fontSize: 17.5, fontWeight: 800, whiteSpace: 'nowrap' }}>我们的特点</div>
        <div style={{ color: 'rgba(255,250,241,0.86)', fontSize: 17.5 }}>
          一体化影像流水线
          <span style={{ color: COLORS.teal, margin: '0 8px' }}>·</span>
          可插拔本机模型插件总线
          <span style={{ color: COLORS.orange, margin: '0 8px' }}>·</span>
          多端同构与硬件分级自适应
          <span style={{ color: COLORS.violet, margin: '0 8px' }}>·</span>
          端云协同
        </div>
      </div>

      <div style={{ display: 'flex', alignItems: 'center', gap: 10, marginTop: 14, opacity: flow }}>
        {['拍摄（实时 LUT）', '整理（智能相册）', '互传（LCP2）', '增强（照片 / 视频）', '回传（相册）'].map((step, index) => (
          <React.Fragment key={step}>
            <div
              style={{
                padding: '9px 20px',
                borderRadius: 999,
                border: `1px solid rgba(47,199,189,0.36)`,
                background: 'rgba(47,199,189,0.10)',
                color: COLORS.paper,
                fontSize: 18.5,
                fontWeight: 700,
              }}
            >
              {step}
            </div>
            {index < 4 ? <div style={{ color: COLORS.muted, fontSize: 22 }}>→</div> : null}
          </React.Fragment>
        ))}
        <div style={{ color: 'rgba(255,250,241,0.5)', fontSize: 15.5, marginLeft: 8, lineHeight: 1.4 }}>
          一套工作流
          <br />
          覆盖 Android · HarmonyOS · Windows · 华为云
        </div>
      </div>
    </AbsoluteFill>
  );
};

export const Outro = () => {
  const frame = useCurrentFrame();
  const reveal = ease(frame, 4, 26);
  return (
    <AbsoluteFill style={{ justifyContent: 'center', alignItems: 'center', fontFamily: font }}>
      <div
        style={{
          color: COLORS.paper,
          fontSize: 86,
          fontWeight: 800,
          opacity: reveal,
          transform: `translateY(${interpolate(reveal, [0, 1], [28, 0])}px)`,
        }}
      >
        LumaCraft 1.4.0
      </div>
      <div style={{ display: 'flex', alignItems: 'center', gap: 12, fontSize: 32, fontWeight: 600, marginTop: 18, opacity: ease(frame, 18, 20) }}>
        <span style={{ color: COLORS.paper }}>拍得专业</span>
        <span style={{ color: COLORS.teal }}>·</span>
        <span style={{ color: COLORS.paper }}>理得智能</span>
        <span style={{ color: COLORS.orange }}>·</span>
        <span style={{ color: COLORS.paper }}>修得强大</span>
      </div>
      <div
        style={{
          width: 260,
          height: 3,
          background: `linear-gradient(90deg, ${COLORS.teal}, ${COLORS.orange})`,
          marginTop: 30,
          opacity: ease(frame, 30, 16),
          borderRadius: 2,
        }}
      />
      <div style={{ color: 'rgba(255,250,241,0.72)', fontSize: 23, marginTop: 22, opacity: ease(frame, 40, 20), letterSpacing: 1 }}>
        端—管—算—云 · 从按下快门，到值得珍藏
      </div>
      <div style={{ color: 'rgba(255,250,241,0.4)', fontSize: 17, marginTop: 46, opacity: ease(frame, 56, 20), letterSpacing: 3 }}>
        南京邮电大学 · 邮物云智
      </div>
    </AbsoluteFill>
  );
};
