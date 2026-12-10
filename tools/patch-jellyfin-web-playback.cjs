#!/usr/bin/env node
'use strict';

const { createHash, randomUUID } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');

// Jellyfin Web v12.0 from the workspace's official portable release.
const originalHash = '91916989dadb9b35f366baf0099468f9b57cb1a60b4c273ddb99a4fb08be7c1a';
const originalStart = 'o.play=function(){var e=Oe(ke().m((function e(t){';
const nextMethod = ',o.getPlayerState=function';
const patchedStart = 'o.play=/* Mediarow playback preparation error handling */';
const alertHelper = 'function rt(e,t){(0,L.A)({text:_.Ay.translate(t),title:_.Ay.translate("HeaderPlaybackError")})}';
const preparationAlert = 'function showPlaybackPreparationAlert(text){(0,L.A)({text:text,title:_.Ay.translate("HeaderPlaybackError")})}';
const detailBundleName = 'itemDetails.247c5672436c37e44fe6.chunk.js';
const detailOriginalHash = 'f31e467592a213f77e82739f9cf0b6bd8d4fccf919f8590a96d70645cdc365b5';
const detailModuleAnchor = 'function je(e,t){';
const detailOriginalCatch = 'catch((function(e){console.error("failed to get item or current user: ",e)}))';
const detailPatchedCatch = 'catch((function(e){M.Ay.hide();console.error("failed to get item or current user: ",e);return showMediarowDetailError(e)}))';

function showDetailLoadError(error, showAlert) {
    var response = error && (error.response || error);
    var status = response && response.status;
    var fallback = 'Jellyfin could not open this title. Go back and try opening it again.';
    if (status === 404) {
        fallback = 'This title is unavailable. Refresh the list and try again.';
    } else if (status === 409) {
        fallback = 'The title is waiting for the Jellyfin library scan. Try again shortly.';
    } else if (status === 502) {
        fallback = 'The server could not prepare this title. Try again or check Mediarow’s settings.';
    } else if (status === 503) {
        fallback = 'The stream provider is temporarily unavailable. Retry shortly.';
    } else if (status === 504) {
        fallback = 'The stream lookup timed out. Try again in a moment.';
    }

    return Promise.resolve().then(function () {
        if (!response) return null;
        if (typeof response.text === 'function') return response.text();
        return response.data || response.responseJSON;
    }).then(function (body) {
        if (typeof body === 'string') {
            var text = body.trim();
            try {
                body = JSON.parse(text);
            } catch (_) {
                body = text.charAt(0) === '<' ? null : text;
            }
        }
        var message = typeof body === 'string' ? body : body && (body.Error || body.error || body.Message || body.message || body.detail || body.title);
        show(message);
    }, function () {
        show();
    });

    function show(message) {
        var text = typeof message === 'string' && message.trim() ? message.trim() : fallback;
        // The native dialog renders HTML. Keep the error text literal.
        return showAlert(text.replace(/[&<>"']/g, function (character) {
            return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character];
        }));
    }
}

const detailAlert = 'function showMediarowDetailError(error){return showDetailLoadError(error,function(text){(0,r(41177).A)({text:text,title:H.Ay.translate("Error")})})}';
const detailInjection = showDetailLoadError.toString() + '\n' + detailAlert;

function patchDetailBundle(source) {
    if (source.includes(detailInjection + detailModuleAnchor) && source.includes(detailPatchedCatch)) {
        return source;
    }
    if (createHash('sha256').update(source).digest('hex') !== detailOriginalHash ||
        !source.includes(detailModuleAnchor) || !source.includes(detailOriginalCatch)) {
        throw new Error('Unsupported Jellyfin Web detail chunk. This patch targets the verified v12.0 portable bundle.');
    }
    return source.replace(detailModuleAnchor, detailInjection + detailModuleAnchor)
        .replace(detailOriginalCatch, detailPatchedCatch);
}

// This function runs inside the existing Jellyfin playback module when inserted into the bundle.
function playWithPreparationErrorHandling(
    manager, normalizePlayOptions, loading, getItemsForPlayback, translateItemsForPlayback,
    getAdditionalParts, playWithIntros, showPlaybackError
) {
    function showPreparationError(error) {
        var response = error && (error.response || error);
        var status = response && response.status;
        var fallback = 'Jellyfin could not prepare playback. Try playing the title again.';
        if (status === 409) {
            fallback = 'The title is waiting for the Jellyfin library scan. Try again shortly.';
        } else if (status === 502) {
            fallback = 'The server could not prepare this title. Try again or check Mediarow’s settings.';
        } else if (status === 503) {
            fallback = 'The stream provider is temporarily unavailable. Retry shortly.';
        } else if (status === 504) {
            fallback = 'The stream lookup timed out. Try again in a moment.';
        } else if (status === 404) {
            fallback = 'This title is unavailable. Refresh the list and try again.';
        }

        function show(body) {
            if (typeof body === 'string') {
                var trimmed = body.trim();
                try {
                    body = JSON.parse(trimmed);
                } catch (_) {
                    body = trimmed.charAt(0) === '<' ? null : trimmed;
                }
            }
            var message = typeof body === 'string'
                ? body
                : body && (body.Error || body.error || body.Message || body.message || body.detail || body.title);
            var text = typeof message === 'string' && message.trim() ? message.trim() : fallback;
            // Jellyfin's alert uses an HTML container. Display the server message as literal text.
            showPlaybackError(text.replace(/[&<>"']/g, function (character) {
                return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[character];
            }));
        }

        // The v12.0 ApiClient rejects with a fetch Response for completed HTTP errors.
        if (response && typeof response.text === 'function') {
            return Promise.resolve().then(function () {
                return response.text();
            }).then(show, function () {
                show();
            });
        }
        if (response && typeof response.json === 'function') {
            return Promise.resolve().then(function () {
                return response.json();
            }).then(show, function () {
                show();
            });
        }
        show(response && (response.data || response.responseJSON || response.responseText));
    }

    return function play(options) {
        return Promise.resolve().then(function () {
            normalizePlayOptions(options);
            if (manager._currentPlayer && !manager._currentPlayer.isLocalPlayer) {
                if (options.enableRemotePlayers === false) {
                    throw new Error('Remote players are disabled');
                }
                return manager._currentPlayer.play(options);
            }

            var fullscreen = options.fullscreen;
            if (fullscreen) {
                loading.show();
            }

            var prepared = Promise.resolve().then(function () {
                if (options.items) {
                    return options.items;
                }
                if (!options.serverId) {
                    throw new Error('serverId required!');
                }
                return getItemsForPlayback(options.serverId, { Ids: options.ids.join(',') }).then(function (result) {
                    return result.Items;
                });
            }).then(function (items) {
                return translateItemsForPlayback(items, options);
            }).then(function (items) {
                return getAdditionalParts(items, options.mediaSourceId, options.startIndex || 0);
            }).then(function (parts) {
                if (options.startIndex) {
                    var adjustedStartIndex = 0;
                    for (var index = 0; index < options.startIndex; index++) {
                        adjustedStartIndex += parts[index].length;
                    }
                    options.startIndex = adjustedStartIndex;
                }
                var items = parts.flat();
                if (!items.length) {
                    throw new Error('No playable items were returned');
                }
                return items;
            });

            return prepared.then(function (items) {
                return playWithIntros(items, options);
            }, function (error) {
                if (fullscreen) {
                    loading.hide();
                }
                // Native poster actions do not await play(). Handle this failure here and leave the card retryable.
                return showPreparationError(error);
            });
        });
    };
}

const replacement = patchedStart + '\n(' + playWithPreparationErrorHandling.toString() + ')'
    + '(o,it,M.Ay,ze,j,B,q,showPlaybackPreparationAlert)';

function patchBundle(source) {
    const start = source.indexOf(originalStart);
    if (start === -1 && source.includes(replacement) && source.includes(alertHelper + preparationAlert)) {
        return source;
    }

    const hash = createHash('sha256').update(source).digest('hex');
    const end = source.indexOf(nextMethod, start);
    if (hash !== originalHash || start === -1 || end === -1 || !source.includes(alertHelper)) {
        throw new Error('Unsupported Jellyfin Web bundle. This patch targets the verified v12.0 portable bundle.');
    }
    // The alert/localization imports are in the outer module. The player constructor shadows their names.
    return (source.slice(0, start) + replacement + source.slice(end))
        .replace(alertHelper, alertHelper + preparationAlert);
}

if (require.main === module) {
    try {
        if (process.argv.length !== 3) {
            throw new Error('Usage: node tools/patch-jellyfin-web-playback.cjs <main.jellyfin.bundle.js or ' + detailBundleName + '>');
        }
        const bundle = path.resolve(process.argv[2]);
        const original = fs.readFileSync(bundle, 'utf8');
        const patched = path.basename(bundle) === detailBundleName ? patchDetailBundle(original) : patchBundle(original);
        if (original === patched) {
            console.log('The Jellyfin Web playback fix is already applied.');
        } else {
            const backup = bundle + '.before-playback-fix';
            try {
                fs.copyFileSync(bundle, backup, fs.constants.COPYFILE_EXCL);
            } catch (error) {
                if (error.code !== 'EEXIST' || fs.readFileSync(backup, 'utf8') !== original) throw error;
            }
            const temporary = bundle + '.' + randomUUID() + '.tmp';
            try {
                fs.writeFileSync(temporary, patched, { flag: 'wx', mode: fs.statSync(bundle).mode });
                fs.renameSync(temporary, bundle);
            } finally {
                fs.rmSync(temporary, { force: true });
            }
            console.log('Applied the Jellyfin Web playback fix to ' + bundle);
            console.log('Original bundle saved to ' + backup);
        }
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}

module.exports = { patchBundle, patchDetailBundle, playWithPreparationErrorHandling, showDetailLoadError, patchedStart, nextMethod };
