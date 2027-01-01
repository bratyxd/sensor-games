import { Debug, HostClock } from 'brought';
import {
  HostCommand,
  SimEvent,
  makeTargetPopSimulation,
  update,
} from './sim/index.ts';

export const lintTarget = () => {
  const runtime = makeTargetPopSimulation({
    debug: Debug.enable({ hostClock: HostClock.test() }),
  });

  return {
    runtime,
    schedules: { update },
    hostEvents: [HostCommand],
    hostReads: [SimEvent],
  };
};
