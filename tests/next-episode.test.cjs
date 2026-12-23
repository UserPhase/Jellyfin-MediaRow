const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '..', 'Jellyfin.Plugin.Mediarow',
    'Web', 'mediarow-home.js'), 'utf8');
const context = vm.createContext({});
vm.runInContext(source.slice(source.indexOf('    var NEXT_EPISODE_COUNTDOWN_SECONDS'),
    source.indexOf('    function watchNextEpisodeCountdown(')), context);
const tick = (state, native, now, paused = false) =>
    JSON.parse(JSON.stringify(context.nextEpisodeCountdown(state, native, now, paused)));

test('prompt opened at the credits counts down 10 seconds and then starts the next episode once', () => {
    const state = {};
    assert.deepEqual(tick(state, 640, 0), { seconds: 10, progress: 0, start: false });
    assert.deepEqual(tick(state, Infinity, 4000), { seconds: 6, progress: 40, start: false });
    assert.deepEqual(tick(state, Infinity, 10000), { seconds: 0, progress: 100, start: true });
    assert.equal(tick(state, Infinity, 10250).start, false);
});

test('pausing playback pauses the credits countdown', () => {
    const state = {};
    tick(state, 300, 0);
    tick(state, Infinity, 3000);
    tick(state, Infinity, 20000, true);
    assert.equal(tick(state, Infinity, 20000).seconds, 7);
});

test('Jellyfin\'s own end-of-episode prompt keeps its countdown and never starts early', () => {
    const state = {};
    assert.deepEqual(tick(state, 40, 0), { seconds: 40, progress: 0, start: false });
    assert.deepEqual(tick(state, 10, 30000), { seconds: 10, progress: 75, start: false });
    assert.equal(tick(state, 0, 40000).start, false);
});

test('a missing countdown (autoplay turned off) does nothing', () => {
    assert.equal(context.nextEpisodeCountdown({}, NaN, 0, false), null);
});

const skipContext = vm.createContext({});
vm.runInContext(source.slice(source.indexOf('    function findActiveSkipSegment('),
    source.indexOf('    // Netflix keeps Skip Intro')), skipContext);

test('findActiveSkipSegment keeps Skip Intro and Skip Recap active for the entire segment duration like Netflix', () => {
    const TICKS = 10000000;
    const segments = [
        { Type: 'Recap', StartTicks: 0, EndTicks: 25 * TICKS },
        { Type: 'Intro', StartTicks: 30 * TICKS, EndTicks: 115 * TICKS },
        { Type: 'Outro', StartTicks: 1300 * TICKS, EndTicks: 1400 * TICKS }
    ];
    const dismissed = {};

    // Active throughout entire Recap and Intro (not hidden after 5-8 seconds).
    assert.equal(skipContext.findActiveSkipSegment(segments, 10 * TICKS, dismissed).label, 'Skip Recap');
    assert.equal(skipContext.findActiveSkipSegment(segments, 26 * TICKS, dismissed), null);

    const atStart = skipContext.findActiveSkipSegment(segments, 31 * TICKS, dismissed);
    assert.equal(atStart.label, 'Skip Intro');
    assert.equal(atStart.endTicks, 115 * TICKS);
    // Still active 60 seconds into an 85-second intro.
    assert.equal(skipContext.findActiveSkipSegment(segments, 90 * TICKS, dismissed).label, 'Skip Intro');
    // Gone once intro finishes; Outro is handled by Up Next prompt, not Skip Intro.
    assert.equal(skipContext.findActiveSkipSegment(segments, 115 * TICKS, dismissed), null);
    assert.equal(skipContext.findActiveSkipSegment(segments, 1320 * TICKS, dismissed), null);

    // Dismissing after clicking Skip hides it until user rewinds well before the intro.
    dismissed[atStart.key] = true;
    assert.equal(skipContext.findActiveSkipSegment(segments, 50 * TICKS, dismissed), null);
    // Rewinding before intro start clears dismissal so re-entering shows Skip Intro again.
    assert.equal(skipContext.findActiveSkipSegment(segments, 10 * TICKS, dismissed).label, 'Skip Recap');
    assert.equal(skipContext.findActiveSkipSegment(segments, 35 * TICKS, dismissed).label, 'Skip Intro');
});

test('findActiveSkipSegment shows Skip Preview and marks the tail when hiding before the end', () => {
    const TICKS = 10000000;
    const segments = [
        { Type: 'Intro', StartTicks: 30 * TICKS, EndTicks: 115 * TICKS },
        { Type: 'Preview', StartTicks: 1380 * TICKS, EndTicks: 1440 * TICKS }
    ];

    assert.equal(skipContext.findActiveSkipSegment(segments, 1400 * TICKS, {}).label, 'Skip Preview');
    // No hide setting: never in the tail.
    assert.equal(skipContext.findActiveSkipSegment(segments, 114 * TICKS, {}).inTail, false);
    // Hide 3 s before the end.
    assert.equal(skipContext.findActiveSkipSegment(segments, 100 * TICKS, {}, 3 * TICKS).inTail, false);
    assert.equal(skipContext.findActiveSkipSegment(segments, 113 * TICKS, {}, 3 * TICKS).inTail, true);
    // Always visible for at least 5 s, even with a large hide value.
    assert.equal(skipContext.findActiveSkipSegment(segments, 33 * TICKS, {}, 600 * TICKS).inTail, false);
    assert.equal(skipContext.findActiveSkipSegment(segments, 36 * TICKS, {}, 600 * TICKS).inTail, true);
});
