import { describe, expect, it } from 'vitest';
import { parseHubCliArgs } from '../src/main/cli.js';

describe('parseHubCliArgs', () => {
  it('returns clean defaults when argv is empty', () => {
    const opts = parseHubCliArgs([]);
    expect(opts).toEqual({
      mode: 'hub',
      launchGame: null,
      windowed: false,
      dataDir: null,
      catalogUrl: null,
      feedbackUrl: null,
      tuioPort: null,
      noTuio: false,
      noLidar: false,
      verifyStartup: false,
      smokeFrames: null,
      smokeMs: null,
      screenshotPath: null,
    });
  });

  it('parses all space-separated CLI flags accurately', () => {
    const opts = parseHubCliArgs([
      '--mode',
      'wallpulse',
      '--launch-game',
      'target-pop',
      '--windowed',
      '--data-dir',
      'C:\\Temp\\HubData',
      '--catalog-url',
      'https://example.com/manifest-brought.json',
      '--feedback-url',
      'https://example.com/v1/feedback',
      '--tuio-port',
      '4444',
      '--no-tuio',
      '--no-lidar',
      '--verify-startup',
      '--smoke-frames',
      '30',
      '--smoke-ms',
      '2000',
      '--screenshot',
      'C:\\Temp\\shot.png',
    ]);

    expect(opts).toEqual({
      mode: 'wallpulse',
      launchGame: 'target-pop',
      windowed: true,
      dataDir: 'C:\\Temp\\HubData',
      catalogUrl: 'https://example.com/manifest-brought.json',
      feedbackUrl: 'https://example.com/v1/feedback',
      tuioPort: 4444,
      noTuio: true,
      noLidar: true,
      verifyStartup: true,
      smokeFrames: 30,
      smokeMs: 2000,
      screenshotPath: 'C:\\Temp\\shot.png',
    });
  });

  it('supports --flag=value inline syntax and ignores invalid ports/numbers', () => {
    const opts = parseHubCliArgs([
      '--mode=wall-pulse',
      '--launch-game=target-pop',
      '--tuio-port=99999',
      '--smoke-frames=-5',
      '--smoke-ms=0',
    ]);

    expect(opts.mode).toBe('wallpulse');
    expect(opts.launchGame).toBe('target-pop');
    expect(opts.tuioPort).toBeNull();
    expect(opts.smokeFrames).toBeNull();
    expect(opts.smokeMs).toBe(0);
  });
});
