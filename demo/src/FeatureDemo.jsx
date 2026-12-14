import React from 'react';
import { AbsoluteFill, Sequence } from 'remotion';
import { Background, COLORS } from './theme';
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
import { HuaweiCompareScene, OldPhoneCompatScene } from './scenes/Evidence';
import { HuaweiScene, ScenarioScene, Outro } from './scenes/Closing';

export const TIMELINE = [
  { name: 'PolicyIntro', from: 0, duration: 240, Comp: PolicyIntro },
  { name: 'Intro', from: 240, duration: 150, Comp: Intro },
  { name: 'PainPoint', from: 390, duration: 225, Comp: PainPointScene },
  { name: 'Camera', from: 615, duration: 360, Comp: CameraScene },
  { name: 'Gallery', from: 975, duration: 330, Comp: GalleryScene },
  { name: 'Editor', from: 1305, duration: 240, Comp: EditorScene },
  { name: 'HuaweiCompare', from: 1545, duration: 420, Comp: HuaweiCompareScene },
  { name: 'OldPhone', from: 1965, duration: 390, Comp: OldPhoneCompatScene },
  { name: 'Transfer', from: 2355, duration: 360, Comp: TransferScene },
  { name: 'Remote', from: 2715, duration: 240, Comp: RemoteScene },
  { name: 'Workflow', from: 2955, duration: 360, Comp: WorkflowScene },
  { name: 'Grade', from: 3315, duration: 300, Comp: GradeScene },
  { name: 'Compare', from: 3615, duration: 600, Comp: CompareScene },
  { name: 'Video', from: 4215, duration: 360, Comp: VideoScene },
  { name: 'Cloud', from: 4575, duration: 210, Comp: HuaweiScene },
  { name: 'Scenario', from: 4785, duration: 450, Comp: ScenarioScene },
  { name: 'Outro', from: 5235, duration: 150, Comp: Outro },
];

export const TOTAL_FRAMES = 5385;

export const FeatureDemo = () => {
  return (
    <AbsoluteFill style={{ backgroundColor: COLORS.ink }}>
      <Background />
      {TIMELINE.map(({ name, from, duration, Comp }) => (
        <Sequence key={name} from={from} durationInFrames={duration}>
          <Comp />
        </Sequence>
      ))}
    </AbsoluteFill>
  );
};
