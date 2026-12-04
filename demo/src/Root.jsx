import { Composition } from 'remotion';
import { FeatureDemo } from './FeatureDemo';

export const RemotionRoot = () => {
  return (
    <Composition
      id="FeatureDemo"
      component={FeatureDemo}
      durationInFrames={3402}
      fps={30}
      width={1920}
      height={1080}
    />
  );
};
