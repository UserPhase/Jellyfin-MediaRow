'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { Writable } = require('node:stream');
const { test } = require('node:test');
const { createFixtureServer } = require('./fixtures/aiostreams-addon.cjs');

function makeMediaDir() {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mediarow-fixture-'));
    fs.writeFileSync(path.join(dir, 'compatible.mp4'), Buffer.alloc(4096, 0x41));
    fs.writeFileSync(path.join(dir, 'surround.mkv'), Buffer.alloc(4096, 0x42));
    fs.writeFileSync(path.join(dir, 'playlist.m3u8'), '#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\nseg00.ts\n#EXT-X-ENDLIST\n');
    fs.writeFileSync(path.join(dir, 'seg00.ts'), Buffer.alloc(1024, 0x43));
    return dir;
}

function invoke(server, method, url, headers = {}) {
    const req = Object.assign(new EventEmitter(), { method, url, headers, destroyed: false });
    const chunks = [];
    let statusCode = 0;
    let responseHeaders = {};
    let ended = false;
    let resolveDone;
    const done = new Promise(resolve => { resolveDone = resolve; });

    const res = new Writable({
        write(chunk, _enc, cb) {
            chunks.push(Buffer.from(chunk));
            cb();
        }
    });
    res.writeHead = (code, hdrs = {}) => {
        statusCode = code;
        responseHeaders = Object.fromEntries(Object.entries(hdrs).map(([k, v]) => [k.toLowerCase(), String(v)]));
    };
    res.on('finish', () => {
        ended = true;
        resolveDone({ status: statusCode, headers: responseHeaders, body: Buffer.concat(chunks) });
    });

    const handlerPromise = server.handleRequest(req, res);
    return {
        done,
        handlerPromise,
        req,
        res,
        state: () => ({ status: statusCode, headers: responseHeaders, body: Buffer.concat(chunks), ended })
    };
}

test('fixture logs byte ranges and serves extensionless HLS with 206 on ranged requests', async () => {
    const dir = makeMediaDir();
    const logs = [];
    const base = 'http://127.0.0.1:18766';
    const server = createFixtureServer({ root: dir, baseUrl: base, log: msg => logs.push(msg) });
    try {
        const mp4 = await invoke(server, 'GET', '/media/compatible.mp4', { range: 'bytes=100-199' }).done;
        assert.equal(mp4.status, 206);
        assert.equal(mp4.headers['content-range'], 'bytes 100-199/4096');
        assert.equal(mp4.body.length, 100);

        const hls206 = await invoke(server, 'GET', '/media/hls', { referer: `${base}/allowed`, range: 'bytes=0-15' }).done;
        assert.equal(hls206.status, 206);
        assert.equal(hls206.headers['content-type'], 'application/vnd.apple.mpegurl');
        assert.equal(hls206.body.toString('utf8').length, 16);

        const hls200 = await invoke(server, 'GET', '/media/hls', { referer: `${base}/allowed` }).done;
        assert.equal(hls200.status, 200);
        assert.match(hls200.body.toString('utf8'), /#EXTM3U/);

        assert.ok(logs.some(line => line.includes('/media/compatible.mp4') && line.includes('range=bytes=100-199') && line.includes('-> 206')));
        assert.ok(logs.some(line => line.includes('/media/hls') && line.includes('range=bytes=0-15') && line.includes('-> 206')));
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('fixture injects HTTP 429 with Retry-After and recovers after FAIL_COUNT', async () => {
    const dir = makeMediaDir();
    const logs = [];
    const server = createFixtureServer({ root: dir, fail: '429:RetryAfter=5', failCount: 1, log: msg => logs.push(msg) });
    try {
        const first = await invoke(server, 'GET', '/stream/movie/tt999999991.json').done;
        assert.equal(first.status, 429);
        assert.equal(first.headers['retry-after'], '5');

        const second = await invoke(server, 'GET', '/stream/movie/tt999999991.json').done;
        assert.equal(second.status, 200);
        const body = JSON.parse(second.body.toString('utf8'));
        assert.ok(body.streams.some(s => s.url && s.url.includes('/media/hls')));
        assert.ok(logs.some(line => line.includes('-> 429 (Retry-After=5)')));
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('fixture supports artificial delay and expiring media tokens', async () => {
    const dir = makeMediaDir();
    const server = createFixtureServer({ root: dir, expireAfterSeconds: 0.06, log: () => {} });
    try {
        const started = Date.now();
        const res = await invoke(server, 'GET', '/stream/movie/tt999999991.json?delay=50').done;
        assert.equal(res.status, 200);
        assert.ok(Date.now() - started >= 40);
        const { streams } = JSON.parse(res.body.toString('utf8'));
        const mp4Path = new URL(streams[0].url).pathname + new URL(streams[0].url).search;
        assert.match(mp4Path, /\?token=tok\d+/);

        const fresh = await invoke(server, 'GET', mp4Path).done;
        assert.equal(fresh.status, 200);

        await new Promise(resolve => setTimeout(resolve, 80));
        const expired = await invoke(server, 'GET', mp4Path).done;
        assert.equal(expired.status, 403);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});

test('fixture stalls mid-stream after STALL_AFTER_BYTES without ending the response', async () => {
    const dir = makeMediaDir();
    const server = createFixtureServer({ root: dir, stallAfterBytes: 128, log: () => {} });
    try {
        const call = invoke(server, 'GET', '/media/compatible.mp4');
        await call.handlerPromise;
        await new Promise(resolve => setTimeout(resolve, 30));
        const snapshot = call.state();
        assert.equal(snapshot.status, 200);
        assert.equal(snapshot.body.length, 128);
        assert.equal(snapshot.ended, false);
    } finally {
        fs.rmSync(dir, { recursive: true, force: true });
    }
});
