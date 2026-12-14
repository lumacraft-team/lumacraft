import React from 'react';
import { AbsoluteFill, Easing } from 'remotion';
import { TransitionSeries, linearTiming } from '@remotion/transitions';
import { fade } from '@remotion/transitions/fade';
import { slide } from '@remotion/transitions/slide';
import { wipe } from '@remotion/transitions/wipe';
import { flip } from '@remotion/transitions/flip';
import { Background, COLORS, SceneStage, SceneClockContext } from './theme';
import timeline from '../timeline.json';
import { PolicyIntro, Intro, PainPointScene } from './scenes/Opening';
import {
  CameraScene,
  GalleryScene,
  EditorScene,
  TransferScene,
  RemoteScene,
  WorkflowScene,
  GradeScene,
  CompareScene,
  VideoScene,
} from './scenes/Pipeline';
import { HuaweiCompareScene, OldPhoneCompatScene, MultiEndScene } from './scenes/Evidence';
import { HuaweiScene, ScenarioScene, Outro } from './scenes/Closing';

// Narrative order: policy → who/where → brand → pain point → Feature 1 → Feature 2 → Feature 3 → cloud → outro
const registry = {
  PolicyIntro,
  Scenario: ScenarioScene,
  Intro,
  PainPoint: PainPointScene,
  Camera: CameraScene,
  Gallery: GalleryScene,
  Editor: EditorScene,
  HuaweiCompare: HuaweiCompareScene,
  Transfer: TransferScene,
  Remote: RemoteScene,
  Grade: GradeScene,
  Compare: CompareScene,
  Video: VideoScene,
  Workflow: WorkflowScene,
  MultiEnd: MultiEndScene,
  OldPhone: OldPhoneCompatScene,
  Cloud: HuaweiScene,
  Outro,
};

export const FPS = timeline.fps;
const MULT = timeline.fps / timeline.baseFps;
const TRANSITION_FRAMES = Math.round(timeline.transitionDuration * MULT);

const presentationFor = (transition) => {
  switch (transition?.type) {
    case 'slide':
      return slide({ direction: transition.direction || 'from-right' });
    case 'wipe':
      return wipe({ direction: transition.direction || 'from-left' });
    case 'flip':
      return flip({ direction: transition.direction || 'from-right' });
    case 'fade':
    default:
      return fade();
  }
};

const transitionTiming = linearTiming({
  durationInFrames: TRANSITION_FRAMES,
  easing: Easing.inOut(Easing.cubic),
});

const totalBaseFrames =
  timeline.scenes.reduce((sum, scene) => sum + scene.duration, 0) -
  (timeline.scenes.length - 1) * timeline.transitionDuration;

export const TOTAL_FRAMES = Math.round(totalBaseFrames * MULT);

// Scene start positions in seconds (shared with scripts/make_soundtrack.py via timeline.json)
export const SCENE_STARTS = (() => {
  const out = [];
  let cursor = 0;
  timeline.scenes.forEach((scene, index) => {
    if (index > 0) {
      cursor -= timeline.transitionDuration;
    }
    out.push({ name: scene.name, start: cursor / timeline.baseFps, duration: scene.duration / timeline.baseFps });
    cursor += scene.duration;
  });
  return out;
})();

export const FeatureDemo = () => {
  const items = [];
  timeline.scenes.forEach((scene, index) => {
    if (index > 0) {
      items.push(
        <TransitionSeries.Transition
          key={`transition-${scene.name}`}
          presentation={presentationFor(scene.transitionIn)}
          timing={transitionTiming}
          motionBlur={
            scene.transitionIn?.type && scene.transitionIn.type !== 'fade'
              ? { shutterAngle: 180, samples: 8 }
              : undefined
          }
        />
      );
    }
    const Comp = registry[scene.name];
    const durationInFrames = Math.round(scene.duration * MULT);
    const transitionType = scene.transitionIn?.type;
    const preRoll = index === 0 ? 0 : transitionType === 'fade' ? 8 : 12;
    items.push(
      <TransitionSeries.Sequence key={`scene-${scene.name}`} durationInFrames={durationInFrames}>
        <SceneClockContext.Provider value={preRoll}>
          <SceneStage durationInFrames={durationInFrames} mode={index % 2 === 0 ? 'in' : 'out'}>
            <Comp />
          </SceneStage>
        </SceneClockContext.Provider>
      </TransitionSeries.Sequence>
    );
  });

  return (
    <AbsoluteFill style={{ backgroundColor: COLORS.ink }}>
      <Background />
      <TransitionSeries>{items}</TransitionSeries>
    </AbsoluteFill>
  );
};
