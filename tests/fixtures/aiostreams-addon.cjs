'use strict';
// Local-only Stremio fixture. Serve generated test media, never third-party video.
// Supports optional fault injection via env vars or query parameters for Stage 2 / Stage 4 testing:
//   DELAY_MS / ?delay=<ms>               Artificial delay before responding
//   FAIL=<status>[:RetryAfter=<sec>]     Return an error status on /stream/ (e.g. FAIL=429:RetryAfter=5)
//   FAIL_COUNT=<n>                       Limit FAIL to the first N /stream/ requests (default: unlimited)
//   EXPIRE_AFTER_S=<sec>                 Rotate signed media tokens and return 403 after N seconds
//   STALL_AFTER_BYTES=<n> / ?stallAfterBytes=<n>  Write N bytes of media then stall the socket
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');

function parseFailSpec(spec) {
    if (!spec) return null;
    const parts = String(spec).split(':');
    const status = Number(parts[0]);
    if (!Number.isInteger(status) || status < 400 || status > 599) return null;
    let retryAfter = null;
    for (const part of parts.slice(1)) {
        const match = /^RetryAfter=(.+)$/i.exec(part);
        if (match) retryAfter = match[1].trim();
    }
    return { status, retryAfter };
}

function createFixtureServer(options) {
    const root = options.root;
    if (!root || !path.isAbsolute(root)) {
        throw new Error('Pass an absolute folder containing generated compatible.mp4 and surround.mkv');
    }

    const host = options.host || '127.0.0.1';
    let base = options.baseUrl || `http://${host}:${options.port ?? 18766}`;
    const log = typeof options.log === 'function' ? options.log : (...args) => console.log(...args);
    const config = {
        delayMs: Number(options.delayMs ?? 0) || 0,
        fail: typeof options.fail === 'string' ? parseFailSpec(options.fail) : (options.fail || null),
        failCount: options.failCount != null && options.failCount !== '' ? Number(options.failCount) : Infinity,
        expireAfterMs: (Number(options.expireAfterSeconds ?? 0) || 0) * 1000,
        stallAfterBytes: options.stallAfterBytes != null && options.stallAfterBytes !== '' ? Number(options.stallAfterBytes) : null
    };

    const issuedTokens = new Map();
    let tokenSeq = 0;
    let streamFailRemaining = config.failCount;

    const movie = {
        id: 'tt999999991', imdb_id: 'tt999999991', type: 'movie', name: 'Dynamic Playback Test',
        description: 'Generated colour bars and sine-wave audio for local playback verification.',
        releaseInfo: '2020', released: '2020-01-01T00:00:00Z', runtime: '1 min', genres: ['Drama', 'Action'],
        imdbRating: '8'
    };
    const series = {
        ...movie, id: 'tt999999992', imdb_id: 'tt999999992', type: 'series', name: 'Dynamic Episode Test',
        videos: [1, 2].map(episode => ({
            id: `tt999999992:1:${episode}`, season: 1, episode,
            title: `Generated episode ${episode}`, released: '2020-01-01T00:00:00Z'
        }))
    };

    function mediaUrl(filePath) {
        if (config.expireAfterMs <= 0) return `${base}${filePath}`;
        const token = `tok${++tokenSeq}`;
        issuedTokens.set(token, Date.now());
        return `${base}${filePath}?token=${token}`;
    }

    function buildStreams() {
        return [
            { name: 'Generated MP4 / AAC', url: mediaUrl('/media/compatible.mp4'), behaviorHints: { filename: 'compatible.mp4' } },
            {
                name: 'Generated MKV / AC3', url: mediaUrl('/media/surround.mkv'),
                behaviorHints: {
                    filename: 'surround.mkv', notWebReady: true,
                    proxyHeaders: { request: { Referer: `${base}/allowed` } }
                }
            },
            {
                name: 'Generated HLS / AAC', url: mediaUrl('/media/playlist.m3u8'),
                behaviorHints: { filename: 'playlist.m3u8', proxyHeaders: { request: { Referer: `${base}/allowed` } } }
            },
            {
                name: 'Generated Extensionless HLS / AAC', url: mediaUrl('/media/hls'),
                behaviorHints: { proxyHeaders: { request: { Referer: `${base}/allowed` } } }
            },
            { name: 'Unsupported raw torrent', infoHash: 'fixture-only' }
        ];
    }

    function json(response, data, status = 200, extraHeaders = {}) {
        response.writeHead(status, {
            'Content-Type': 'application/json',
            'Access-Control-Allow-Origin': '*',
            ...extraHeaders
        });
        response.end(JSON.stringify(data));
    }

    function delay(ms) {
        return ms > 0 ? new Promise(resolve => setTimeout(resolve, ms)) : Promise.resolve();
    }

    const handleRequest = async (request, response) => {
        const parsed = new URL(request.url, base);
        const pathname = parsed.pathname;
        const queryDelay = Number(parsed.searchParams.get('delay') || 0) || 0;
        const waitMs = queryDelay > 0 ? queryDelay : config.delayMs;
        if (waitMs > 0) {
            await delay(waitMs);
            if (request.destroyed || response.destroyed) return;
        }

        if (pathname === '/manifest.json') {
            return json(response, {
                id: 'local.dynamic.playback.fixture', version: '1.0.0', name: 'Generated Playback Fixture',
                resources: ['catalog', 'meta', 'stream'], types: ['movie', 'series'],
                catalogs: [{ type: 'movie', id: 'top' }, { type: 'series', id: 'top' }]
            });
        }
        if (pathname.startsWith('/catalog/')) return json(response, { metas: [pathname.includes('/series/') ? series : movie] });
        if (pathname.startsWith('/meta/')) return json(response, { meta: pathname.includes('/series/') ? series : movie });
        if (pathname.startsWith('/stream/')) {
            const queryFail = parseFailSpec(parsed.searchParams.get('fail'));
            const queryRetryAfter = parsed.searchParams.get('retryAfter');
            const activeFail = queryFail
                ? { status: queryFail.status, retryAfter: queryRetryAfter || queryFail.retryAfter }
                : (config.fail && streamFailRemaining > 0 ? config.fail : null);
            if (activeFail) {
                if (!queryFail && Number.isFinite(streamFailRemaining)) streamFailRemaining--;
                const headers = activeFail.retryAfter ? { 'Retry-After': activeFail.retryAfter } : {};
                log(`${request.method} ${pathname} -> ${activeFail.status}${activeFail.retryAfter ? ` (Retry-After=${activeFail.retryAfter})` : ''}`);
                return json(response, { error: `Injected fixture fault ${activeFail.status}` }, activeFail.status, headers);
            }

            log(`${request.method} ${pathname} -> 200`);
            return json(response, { streams: buildStreams() });
        }

        const isExtensionlessHls = pathname === '/media/hls';
        if (isExtensionlessHls || /^\/media\/(?:compatible\.mp4|surround\.mkv|playlist\.m3u8|seg\d+\.ts)$/.test(pathname)) {
            const rangeHeader = request.headers.range || '-';
            if (config.expireAfterMs > 0) {
                const token = parsed.searchParams.get('token');
                const issuedAt = token ? issuedTokens.get(token) : null;
                if (!issuedAt || (Date.now() - issuedAt) >= config.expireAfterMs) {
                    log(`${request.method} ${pathname} range=${rangeHeader} -> 403 (expired)`);
                    return json(response, { error: 'Fixture media link expired' }, 403);
                }
            }
            if (!pathname.endsWith('.mp4') && request.headers.referer !== `${base}/allowed`) {
                log(`${request.method} ${pathname} range=${rangeHeader} -> 403 (referer)`);
                return json(response, { error: 'Referer required for fixture media' }, 403);
            }
            const fileName = isExtensionlessHls ? 'playlist.m3u8' : path.basename(pathname);
            const file = path.join(root, fileName);
            if (!fs.existsSync(file)) {
                log(`${request.method} ${pathname} range=${rangeHeader} -> 404`);
                return json(response, { error: `Missing generated fixture file ${fileName}` }, 404);
            }

            const size = fs.statSync(file).size;
            const range = /^bytes=(\d+)-(\d*)$/.exec(request.headers.range || '');
            const start = range ? Number(range[1]) : 0;
            const end = range && range[2] ? Math.min(Number(range[2]), size - 1) : size - 1;
            if (start >= size || start > end) {
                log(`${request.method} ${pathname} range=${rangeHeader} -> 416`);
                response.writeHead(416, { 'Content-Range': `bytes */${size}` });
                return response.end();
            }

            const status = range ? 206 : 200;
            const headers = {
                'Content-Type': (isExtensionlessHls || pathname.endsWith('.m3u8')) ? 'application/vnd.apple.mpegurl'
                    : pathname.endsWith('.ts') ? 'video/mp2t' : pathname.endsWith('.mp4') ? 'video/mp4' : 'video/x-matroska',
                'Content-Length': end - start + 1, 'Accept-Ranges': 'bytes', 'Access-Control-Allow-Origin': '*'
            };
            if (range) headers['Content-Range'] = `bytes ${start}-${end}/${size}`;
            log(`${request.method} ${pathname} range=${rangeHeader} -> ${status}`);
            response.writeHead(status, headers);
            if (request.method === 'HEAD') return response.end();

            const queryStall = parsed.searchParams.get('stallAfterBytes');
            const stallAfter = queryStall !== null ? Number(queryStall) : config.stallAfterBytes;
            if (stallAfter !== null && Number.isFinite(stallAfter) && stallAfter >= 0) {
                const sliceLen = Math.min(stallAfter, end - start + 1);
                if (sliceLen > 0) {
                    const buf = Buffer.alloc(sliceLen);
                    const fd = fs.openSync(file, 'r');
                    try { fs.readSync(fd, buf, 0, sliceLen, start); } finally { fs.closeSync(fd); }
                    response.write(buf);
                }
                // Intentionally hold the connection open until the client aborts or times out.
                return;
            }

            fs.createReadStream(file, { start, end }).pipe(response);
            return;
        }
        json(response, { error: 'Unknown fixture endpoint' }, 404);
    };

    const server = http.createServer(handleRequest);
    server.handleRequest = handleRequest;
    server.setBaseUrl = value => { base = value; };
    return server;
}

if (require.main === module) {
    const root = process.argv[2];
    const port = Number(process.env.PORT || 18766);
    const server = createFixtureServer({
        root,
        port,
        delayMs: process.env.DELAY_MS,
        fail: process.env.FAIL,
        failCount: process.env.FAIL_COUNT,
        expireAfterSeconds: process.env.EXPIRE_AFTER_S,
        stallAfterBytes: process.env.STALL_AFTER_BYTES
    });
    server.listen(port, '127.0.0.1', () => {
        const addr = server.address();
        const base = `http://127.0.0.1:${addr.port}`;
        server.setBaseUrl(base);
        console.log('Generated playback fixture ready at', base);
    });
}

module.exports = { createFixtureServer, parseFailSpec };
