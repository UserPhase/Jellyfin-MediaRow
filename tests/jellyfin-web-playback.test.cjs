'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const vm = require('node:vm');
const { patchBundle, patchDetailBundle, playWithPreparationErrorHandling, showDetailLoadError } = require('../tools/patch-jellyfin-web-playback.cjs');

const nativeMovie = { Id: 'native-movie' };

function fixture(overrides = {}) {
    const calls = [];
    const player = {};
    const play = playWithPreparationErrorHandling(
        player,
        options => { options.fullscreen = options.fullscreen !== false; },
        { show: () => calls.push('show'), hide: () => calls.push('hide') },
        overrides.lookup || (async (_server, query) => {
            calls.push(['lookup', query.Ids]);
            return { Items: [nativeMovie] };
        }),
        overrides.translate || (async items => items),
        async items => items.map(item => [item]),
        overrides.handoff || ((items, options) => calls.push(['PlaybackInfo', items[options.startIndex || 0].Id, options.mediaSourceId])),
        message => calls.push(['alert', message])
    );
    return { calls, play, player };
}

for (const [status, response, message] of [
    [409, { Error: 'The title is waiting for the Jellyfin library scan. Retry shortly.' }, /waiting.*Retry shortly/],
    [502, { error: 'Check the metadata provider before trying again.' }, /metadata provider/],
    [404, null, /unavailable.*Refresh/]
]) {
    test('poster HTTP ' + status + ' clears loading, reports the error and allows retry', async () => {
        let attempts = 0;
        const { calls, play } = fixture({
            lookup: async (_server, query) => {
                assert.equal(query.Ids, 'virtual-movie');
                if (++attempts === 1) {
                    throw new Response(response ? JSON.stringify(response) : null, { status });
                }
                return { Items: [nativeMovie] };
            }
        });

        await play({ ids: ['virtual-movie'], serverId: 'local' });
        assert.deepEqual(calls.slice(0, 2), ['show', 'hide']);
        assert.equal(calls.length, 3);
        assert.equal(calls[2][0], 'alert');
        assert.match(calls[2][1], message);
        await play({ ids: ['virtual-movie'], serverId: 'local' });
        assert.deepEqual(calls.slice(3), ['show', ['PlaybackInfo', 'native-movie', undefined]]);
    });
}

test('a successful poster lookup plays the returned ID', async () => {
    const { calls, play } = fixture();
    await play({ ids: ['virtual-movie'], serverId: 'local' });
    assert.deepEqual(calls, ['show', ['lookup', 'virtual-movie'], ['PlaybackInfo', 'native-movie', undefined]]);
});

test('detail-page play keeps the loaded item and the selected source', async () => {
    const { calls, play } = fixture();
    await play({ items: [nativeMovie], mediaSourceId: 'version' });
    assert.deepEqual(calls, ['show', ['PlaybackInfo', 'native-movie', 'version']]);
});

test('a failed series preparation hides the spinner before displaying escaped server text', async () => {
    const { calls, play } = fixture({
        translate: async () => {
            throw new Response(JSON.stringify({ Error: 'Could not load <Episodes> & retry.' }), { status: 502 });
        }
    });
    await play({ items: [{ Id: 'series', Type: 'Series' }] });
    assert.deepEqual(calls, ['show', 'hide', ['alert', 'Could not load &lt;Episodes&gt; &amp; retry.']]);
});

test('series preparation with no playable episodes cannot leave a spinner', async () => {
    const { calls, play } = fixture({ translate: async () => [] });
    await play({ items: [{ Id: 'series', Type: 'Series' }] });
    assert.deepEqual(calls, ['show', 'hide', ['alert', 'Jellyfin could not prepare playback. Try playing the title again.']]);
});

test('windowed preparation failures do not hide the fullscreen loading indicator', async () => {
    const { calls, play } = fixture({ lookup: async () => { throw new Error('offline'); } });
    await play({ ids: ['virtual-movie'], serverId: 'local', fullscreen: false });
    assert.deepEqual(calls, [['alert', 'Jellyfin could not prepare playback. Try playing the title again.']]);
});

test('remote playback and failures after the local handoff stay with their existing owners', async () => {
    const upstream = new Error('playback failed after preparation');
    const { calls, play, player } = fixture({ handoff: async () => { throw upstream; } });
    player._currentPlayer = { isLocalPlayer: false, play: options => options.ids[0] };
    assert.equal(await play({ ids: ['remote'] }), 'remote');
    assert.deepEqual(calls, []);
    player._currentPlayer = null;
    await assert.rejects(play({ items: [nativeMovie] }), error => error === upstream);
    assert.deepEqual(calls, ['show']);
});

test('unknown Jellyfin Web builds are rejected', () => {
    assert.throws(() => patchBundle('o.play=function(){var e=Oe(ke().m((function e(t){,o.getPlayerState=function'),
        /Unsupported Jellyfin Web bundle/);
    assert.throws(() => patchDetailBundle('function je(e,t){}'), /Unsupported Jellyfin Web detail chunk/);
});

test('detail errors report escaped server text or status-specific recovery guidance', async () => {
    for (const [status, body, expected] of [
        [404, '', /unavailable.*Refresh/],
        [409, JSON.stringify({ Error: 'The scan is pending. Try again.' }), /^The scan is pending. Try again\.$/],
        [502, JSON.stringify({ detail: 'Check <metadata> & try again.' }), /^Check &lt;metadata&gt; &amp; try again\.$/]
    ]) {
        const alerts = [];
        await showDetailLoadError(new Response(body, { status }), message => alerts.push(message));
        assert.equal(alerts.length, 1);
        assert.match(alerts[0], expected);
    }
});

test('poster play preparation also parses detail and plain-text error responses', async () => {
    for (const [status, body, expected] of [
        [502, JSON.stringify({ detail: 'Metadata <provider> offline' }), /^Metadata &lt;provider&gt; offline$/],
        [409, 'Library scan still running', /^Library scan still running$/]
    ]) {
        const { calls, play } = fixture({
            lookup: async () => { throw new Response(body, { status }); }
        });
        await play({ ids: ['virtual-movie'], serverId: 'local' });
        assert.deepEqual(calls.slice(0, 2), ['show', 'hide']);
        assert.match(calls[2][1], expected);
    }
});

test('mediarow-home.js dismisses stuck Jellyfin spinner and surfaces error on unhandled poster-play rejection', async () => {
    const homeSource = fs.readFileSync(
        path.join(__dirname, '..', 'Jellyfin.Plugin.Mediarow', 'Web', 'mediarow-home.js'),
        'utf8'
    );
    const listeners = { click: [], unhandledrejection: [] };
    const spinnerClasses = new Set(['docspinner', 'mdl-spinner--active']);
    const spinner = {
        classList: {
            remove: name => spinnerClasses.delete(name),
            add: name => spinnerClasses.add(name),
            contains: name => spinnerClasses.has(name)
        }
    };
    const toasts = [];
    let loadingHideCalls = 0;

    const sandbox = {
        console,
        Date,
        Promise,
        setTimeout,
        clearTimeout,
        document: {
            addEventListener: (name, fn) => { if (listeners[name]) listeners[name].push(fn); },
            querySelector: selector => spinnerClasses.has('mdl-spinner--active') ? spinner : null,
            querySelectorAll: () => [spinner]
        },
        window: {
            addEventListener: (name, fn) => { if (listeners[name]) listeners[name].push(fn); },
            loading: { hide: () => { loadingHideCalls++; spinnerClasses.delete('mdl-spinner--active'); } }
        },
        showToast: message => toasts.push(message)
    };
    vm.createContext(sandbox);
    vm.runInContext(
        homeSource.slice(homeSource.indexOf('    function readPlaybackError('), homeSource.indexOf('    function showPlaybackError(')) +
        homeSource.slice(homeSource.indexOf('    function findActionTarget('), homeSource.indexOf('    try {\r\n        watchNativePosterPlayErrors') !== -1
            ? homeSource.indexOf('    try {\r\n        watchNativePosterPlayErrors')
            : homeSource.indexOf('    try {\n        watchNativePosterPlayErrors')),
        sandbox
    );
    sandbox.watchNativePosterPlayErrors();

    const playIcon = {
        getAttribute: () => null,
        parentNode: { getAttribute: attr => attr === 'data-action' ? 'play' : null, parentNode: null }
    };
    listeners.click.forEach(fn => fn({ target: playIcon }));

    let prevented = false;
    listeners.unhandledrejection.forEach(fn => fn({
        reason: new Response(JSON.stringify({ Error: 'Enable library integration (persistence) in Mediarow settings.' }), { status: 409 }),
        preventDefault: () => { prevented = true; }
    }));

    await new Promise(resolve => setTimeout(resolve, 10));
    assert.equal(prevented, true);
    assert.equal(loadingHideCalls, 1);
    assert.equal(spinnerClasses.has('mdl-spinner--active'), false);
    assert.equal(spinnerClasses.has('hide'), true);
    assert.deepEqual(toasts, ['Enable library integration (persistence) in Mediarow settings.']);
});

test('mediarow-home.js and bundle patcher dismiss spinner and report actionable messages on HTTP 504 and 503', async () => {
    const homeSource = fs.readFileSync(
        path.join(__dirname, '..', 'Jellyfin.Plugin.Mediarow', 'Web', 'mediarow-home.js'),
        'utf8'
    );
    const listeners = { click: [], unhandledrejection: [] };
    const toasts = [];
    let loadingHideCalls = 0;

    const sandbox = {
        Date, Promise, Response, console: { debug() {}, warn() {} },
        showToast: message => toasts.push(message),
        document: {
            addEventListener: (name, fn) => { if (listeners[name]) listeners[name].push(fn); },
            querySelector: () => null,
            querySelectorAll: () => []
        },
        window: {
            addEventListener: (name, fn) => { if (listeners[name]) listeners[name].push(fn); },
            loading: { hide: () => { loadingHideCalls++; } }
        }
    };
    vm.createContext(sandbox);
    vm.runInContext(
        homeSource.slice(homeSource.indexOf('    function readPlaybackError('), homeSource.indexOf('    function showPlaybackError(')) +
        homeSource.slice(homeSource.indexOf('    function findActionTarget('), homeSource.indexOf('    try {\r\n        watchNativePosterPlayErrors') !== -1
            ? homeSource.indexOf('    try {\r\n        watchNativePosterPlayErrors')
            : homeSource.indexOf('    try {\n        watchNativePosterPlayErrors')),
        sandbox
    );
    sandbox.watchNativePosterPlayErrors();

    const playIcon = { getAttribute: attr => attr === 'data-action' ? 'play' : null, parentNode: null };
    for (const [status, expectedPattern] of [[504, /timed out/i], [503, /temporarily unavailable/i]]) {
        listeners.click.forEach(fn => fn({ target: playIcon }));
        let prevented = false;
        listeners.unhandledrejection.forEach(fn => fn({
            reason: new Response('', { status }),
            preventDefault: () => { prevented = true; }
        }));
        await new Promise(resolve => setTimeout(resolve, 10));
        assert.equal(prevented, true, `Expected status ${status} to be handled`);
        assert.match(toasts.at(-1), expectedPattern);
    }
    assert.equal(loadingHideCalls, 2);

    // Also verify bundle patcher shows 504/503 fallback messages and hides loading.
    for (const [status, expectedPattern] of [[504, /timed out/i], [503, /temporarily unavailable/i]]) {
        const { calls, play } = fixture({
            lookup: async () => { throw new Response('', { status }); }
        });
        await play({ ids: ['item-1'], serverId: 'srv', fullscreen: true });
        assert.deepEqual(calls.slice(0, 2), ['show', 'hide']);
        assert.equal(calls[2][0], 'alert');
        assert.match(calls[2][1], expectedPattern);

        const detailAlerts = [];
        await showDetailLoadError(new Response('', { status }), msg => detailAlerts.push(msg));
        assert.equal(detailAlerts.length, 1);
        assert.match(detailAlerts[0], expectedPattern);
    }
});
