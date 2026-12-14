import { Composition } from 'remotion';
import { FeatureDemo, TOTAL_FRAMES } from './FeatureDemo';

export const RemotionRoot = () => {
  return (
    <Composition
      id="FeatureDemo"
      component={FeatureDemo}
      durationInFrames={TOTAL_FRAMES}
      fps={30}
      width={1920}
      height={1080}
    />
  );
};
