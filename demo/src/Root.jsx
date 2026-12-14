import { Composition } from 'remotion';
import { FeatureDemo, TOTAL_FRAMES, FPS } from './FeatureDemo';

export const RemotionRoot = () => {
  return (
    <Composition
      id="FeatureDemo"
      component={FeatureDemo}
      durationInFrames={TOTAL_FRAMES}
      fps={FPS}
      width={1920}
      height={1080}
    />
  );
};
