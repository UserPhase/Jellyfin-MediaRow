// Kept to ES5 without polyfills: older LG webOS, Xbox and embedded TV browsers load this file
// directly from the server and reject newer syntax outright.
(function () {
    'use strict';
    var isLoading = false;
    var maxConcurrentSections = 4;
    var selectedCategory = 'Home';
    var loadVersion = 0;

    function projectHomeSections(sections, categories, view) {
        var rows = [];
        var genreIndex = 0;
        var ordered = sections.slice().sort(function (left, right) { return left.Order - right.Order; });
        ordered.forEach(function (section) {
            var isContinueWatching = section.Id === 'Mediarow_ContinueWatching';
            var isPopular = section.Id === 'Mediarow_Popular';
            var isCatalog = section.Id.indexOf('MediarowCatalog_') === 0;
            var isAnime = (section.AdditionalData || section.DisplayTitle || '').toLowerCase() === 'anime';
            var rowCategories;
            if (categories.length === 0) {
                return;
            }
            if (view !== 'Home') {
                if (!contains(categories, view) || (isAnime && view !== 'Anime')) {
                    return;
                }
                rowCategories = [view];
            } else if (isContinueWatching || isCatalog) {
                // Admin catalog rows carry their own movie/series choice.
                rowCategories = [null];
            } else if (isPopular) {
                rowCategories = categories;
            } else {
                if (genreIndex >= 6 || (isAnime && !contains(categories, 'Anime'))) {
                    return;
                }
                rowCategories = [isAnime ? 'Anime' : categories[genreIndex % categories.length]];
                genreIndex++;
            }
            rowCategories.forEach(function (category) {
                rows.push(extend({}, section, {
                    ContentCategory: category,
                    DisplayTitle: isContinueWatching || isCatalog || !category || isAnime
                        ? section.DisplayTitle
                        : section.DisplayTitle + ' ' + category,
                    Order: rows.length
                }));
            });
        });
        return rows;
    }

    function contains(list, value) {
        return list.indexOf(value) !== -1;
    }

    function extend(target) {
        for (var index = 1; index < arguments.length; index++) {
            var source = arguments[index];
            for (var key in source) {
                if (Object.prototype.hasOwnProperty.call(source, key)) {
                    target[key] = source[key];
                }
            }
        }
        return target;
    }

    function isAttached(element) {
        if (!element) {
            return false;
        }
        return typeof element.isConnected === 'boolean'
            ? element.isConnected
            : document.documentElement.contains(element);
    }

    function findAncestor(element, className) {
        while (element && element.classList) {
            if (element.classList.contains(className)) {
                return element;
            }
            element = element.parentNode;
        }
        return null;
    }

    function escapeAttrSelector(value) {
        return String(value).replace(/\\/g, '\\\\').replace(/"/g, '\\"');
    }

    function getApiClient() {
        return window.ApiClient || window.apiClient;
    }

    function getUserId(apiClient) {
        return apiClient.getCurrentUserId ? apiClient.getCurrentUserId() : null;
    }

    var activePerfTrace = null;

    function isPerfTracingEnabled() {
        try {
            return typeof window !== 'undefined' && window.localStorage && window.localStorage.getItem('mediarowPerf') === '1';
        } catch (_) {
            return false;
        }
    }

    function nextPlayId() {
        return (Math.random().toString(36).slice(2, 8) + Date.now().toString(36).slice(-6)).replace(/[^a-z0-9]/gi, '').slice(0, 12);
    }

    function perfMark(name) {
        try {
            if (typeof performance !== 'undefined' && typeof performance.mark === 'function') {
                performance.mark(name);
            }
        } catch (_) {}
    }

    function perfMeasure(name, startMark, endMark) {
        try {
            if (typeof performance !== 'undefined' && typeof performance.measure === 'function') {
                performance.measure(name, startMark, endMark);
            }
        } catch (_) {}
    }

    function startPerfTrace(itemId) {
        if (!isPerfTracingEnabled()) {
            activePerfTrace = null;
            return null;
        }
        var now = typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : Date.now();
        activePerfTrace = {
            playId: nextPlayId(),
            itemId: itemId,
            clickAt: now,
            resolvedAt: null,
            resolvedId: null
        };
        perfMark('mr:click');
        return activePerfTrace.playId;
    }

    function markPerfResolved(resolvedId) {
        if (!activePerfTrace) return;
        activePerfTrace.resolvedAt = typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : Date.now();
        activePerfTrace.resolvedId = resolvedId;
        perfMark('mr:resolved');
        perfMeasure('mr:click->resolve', 'mr:click', 'mr:resolved');
    }

    function recordFirstFrame(target) {
        if (!activePerfTrace || !target || target.tagName !== 'VIDEO') return;
        var trace = activePerfTrace;
        activePerfTrace = null;
        var now = typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : Date.now();
        perfMark('mr:firstframe');
        perfMeasure('mr:click->firstframe', 'mr:click', 'mr:firstframe');
        if (trace.resolvedAt !== null) {
            perfMeasure('mr:resolve->firstframe', 'mr:resolved', 'mr:firstframe');
        }
        try {
            console.info('[Mediarow perf]', {
                playId: trace.playId,
                itemId: trace.itemId,
                resolvedId: trace.resolvedId,
                clickToResolveMs: trace.resolvedAt !== null ? Math.round((trace.resolvedAt - trace.clickAt) * 10) / 10 : null,
                resolveToFirstFrameMs: trace.resolvedAt !== null ? Math.round((now - trace.resolvedAt) * 10) / 10 : null,
                clickToFirstFrameMs: Math.round((now - trace.clickAt) * 10) / 10
            });
        } catch (_) {}
    }

    try {
        if (typeof document !== 'undefined' && document.addEventListener) {
            document.addEventListener('playing', function (event) {
                recordFirstFrame(event && event.target);
            }, true);
        }
    } catch (_) {}

    // JSON request through Jellyfin's ApiClient (adds auth headers); plain fetch for clients without ajax().
    // A 204 / empty body resolves to null.
    function sendJson(apiClient, method, url, body, extraHeaders) {
        var expectsBody = method !== 'DELETE';
        var hasBody = method !== 'DELETE' || body !== undefined;
        var payload = hasBody ? JSON.stringify(body === undefined ? {} : body) : undefined;
        if (apiClient.ajax) {
            var ajaxOptions = {
                url: url,
                type: method,
                dataType: expectsBody ? 'json' : undefined
            };
            if (hasBody) {
                ajaxOptions.data = payload;
                ajaxOptions.contentType = 'application/json; charset=utf-8';
            }
            if (extraHeaders) {
                ajaxOptions.headers = extraHeaders;
            }
            return apiClient.ajax(ajaxOptions);
        }

        var headers = {};
        if (hasBody) {
            headers['Content-Type'] = 'application/json';
        }
        if (extraHeaders) {
            for (var key in extraHeaders) {
                if (Object.prototype.hasOwnProperty.call(extraHeaders, key)) {
                    headers[key] = extraHeaders[key];
                }
            }
        }
        var accessToken = typeof apiClient.accessToken === 'function'
            ? apiClient.accessToken()
            : apiClient._accessToken || apiClient.accessToken;
        if (accessToken) {
            headers.Authorization = 'MediaBrowser Token="' + accessToken + '"';
        }

        var fetchOptions = {
            method: method,
            credentials: 'same-origin',
            headers: headers
        };
        if (hasBody) {
            fetchOptions.body = payload;
        }

        return fetch(url, fetchOptions).then(function (response) {
            if (!response.ok) {
                return response.text().then(function (text) {
                    var error = new Error(method + ' failed: ' + response.status);
                    error.status = response.status;
                    error.responseText = text;
                    throw error;
                });
            }
            return response.status === 204 || !expectsBody ? null : response.json();
        });
    }

    function resolvePlaybackItem(apiClient, itemId, playId) {
        var extraHeaders = playId ? { 'X-Mediarow-Play-Id': playId } : null;
        return sendJson(apiClient, 'POST', apiClient.getUrl('Mediarow/Playback/Resolve/' + encodeURIComponent(itemId)), undefined, extraHeaders);
    }

    function openResolvedDetails(event, apiClient, item) {
        event.preventDefault();
        var card = event.currentTarget;
        if (card.dataset.mediarowResolving === 'true') {
            return;
        }

        card.dataset.mediarowResolving = 'true';
        card.setAttribute('aria-busy', 'true');
        var root = findAncestor(card, 'mediarowSeeAllPanel') || findAncestor(card, 'mediarowHomeRows');
        var previousError = root && root.querySelector('.mediarowPlaybackError');
        if (previousError) {
            previousError.remove();
        }

        function finish() {
            delete card.dataset.mediarowResolving;
            card.removeAttribute('aria-busy');
        }

        var playId = typeof startPerfTrace === 'function' ? startPerfTrace(item.Id) : null;

        return Promise.resolve().then(function () {
            return resolvePlaybackItem(apiClient, item.Id, playId);
        }).then(function (result) {
            finish();
            var resolvedId = result && (result.ItemId || result.itemId);
            if (resolvedId) {
                if (typeof markPerfResolved === 'function') {
                    markPerfResolved(resolvedId);
                }
                navigateToDetails(apiClient, resolvedId);
                return;
            }
            showPlaybackError(root, (result && (result.Message || result.message)) || 'The title is waiting for a library scan. Try again shortly.');
        }, function (error) {
            console.warn('Mediarow playback resolve failed', error);
            var message = 'This title could not be opened for playback. Check persistence, library folders and addon settings.';
            var response = error && (error.response || error);
            if (response && response.status === 401) {
                message = 'Your Jellyfin session has expired. Sign in again and retry.';
            } else if (response && response.status === 403) {
                message = 'Jellyfin denied this playback request. Check this user\'s permissions.';
            } else if (response && response.status === 404) {
                message = 'This catalog title or playback endpoint is unavailable. Refresh Home and check that Mediarow is installed and enabled.';
            } else if (response && response.status === 503) {
                message = 'The stream provider is temporarily unavailable. Retry shortly.';
            } else if (response && response.status === 504) {
                message = 'The stream lookup timed out. Try again in a moment.';
            }
            return readPlaybackError(response).then(function (serverMessage) {
                finish();
                showPlaybackError(root, serverMessage || message);
            });
        });
    }

    function readPlaybackError(response) {
        return Promise.resolve().then(function () {
            if (!response) return null;
            if (typeof response.text === 'function') return response.text();
            return response.responseJSON || response.responseText || response.data;
        }).then(function (body) {
            if (typeof body === 'string') {
                var text = body.trim();
                try {
                    body = JSON.parse(text);
                } catch (_) {
                    return text.charAt(0) === '<' ? null : text;
                }
            }
            var message = typeof body === 'string' ? body : body && (body.Error || body.error || body.Message || body.message || body.detail || body.title);
            return typeof message === 'string' ? message.trim() : null;
        }, function () {
            return null;
        });
    }

    function showPlaybackError(root, message) {
        if (!root) return;
        var alert = root.querySelector('.mediarowPlaybackError');
        if (!alert) {
            alert = document.createElement('p');
            alert.className = 'mediarowPlaybackError';
            alert.setAttribute('role', 'alert');
            var header = root.querySelector('.mediarowSeeAllHeader');
            if (header) {
                header.appendChild(alert);
            } else {
                root.insertBefore(alert, root.firstChild);
            }
        }
        alert.textContent = message;
    }

    function navigateToDetails(apiClient, itemId) {
        window.location.hash = '#/details?id=' + encodeURIComponent(itemId);
    }

    function createCard(apiClient, item, index, dismissible) {
        var card = document.createElement('a');
        card.className = 'mediarowHomeCard';
        card.href = '#/details?id=' + encodeURIComponent(item.Id);
        card.title = item.Name || '';
        card.draggable = false;
        card.setAttribute('data-mediarow-index', String(index));
        card.setAttribute('data-mediarow-item', item.Id);
        card.addEventListener('click', function (event) { openResolvedDetails(event, apiClient, item); });

        var image = document.createElement('img');
        image.className = 'mediarowHomeCardImage';
        image.setAttribute('loading', 'lazy');
        image.alt = item.Name || '';
        image.draggable = false;
        var imagePath = 'Mediarow/Items/' + encodeURIComponent(item.Id) + '/Images/Primary';
        var imageToken = typeof apiClient.accessToken === 'function'
            ? apiClient.accessToken()
            : (apiClient._accessToken || (apiClient._serverInfo && apiClient._serverInfo.AccessToken) || apiClient.accessToken);
        var rawImageUrl = apiClient.getUrl(imagePath);
        var authImageUrl = imageToken
            ? apiClient.getUrl(imagePath + '?ApiKey=' + encodeURIComponent(imageToken))
            : rawImageUrl;
        var retriedWithHeader = false;
        image.addEventListener('error', function () {
            if (retriedWithHeader) {
                return;
            }
            retriedWithHeader = true;
            if (imageToken && typeof fetch === 'function' && typeof URL !== 'undefined' && typeof URL.createObjectURL === 'function') {
                fetch(rawImageUrl, {
                    credentials: 'same-origin',
                    headers: { Authorization: 'MediaBrowser Token="' + imageToken + '"' }
                }).then(function (response) {
                    if (response.ok) {
                        return response.blob();
                    }
                    if (response.status === 404) {
                        image.src = apiClient.getUrl('Items/' + encodeURIComponent(item.Id) + '/Images/Primary');
                    }
                    return null;
                }).then(function (blob) {
                    if (!blob) {
                        return;
                    }
                    var objectUrl = URL.createObjectURL(blob);
                    image.addEventListener('load', function () {
                        if (typeof URL.revokeObjectURL === 'function') {
                            URL.revokeObjectURL(objectUrl);
                        }
                    });
                    image.src = objectUrl;
                }).catch(function () {});
            }
        });
        image.src = authImageUrl;
        card.appendChild(image);

        if (dismissible) {
            // Kept out of the tab order so remote/arrow navigation still moves card by card; Delete on a focused card does the same.
            var isContinueWatchingRemove = dismissible === 'continueWatching';
            var dismiss = document.createElement('button');
            dismiss.type = 'button';
            dismiss.className = 'mediarowDismiss';
            dismiss.tabIndex = -1;
            if (isContinueWatchingRemove) {
                dismiss.setAttribute('data-mediarow-action', 'remove-continue-watching');
                dismiss.title = 'Remove from Continue Watching';
                dismiss.setAttribute('aria-label', 'Remove ' + (item.Name || 'this title') + ' from Continue Watching');
            } else {
                dismiss.title = 'Not interested';
                dismiss.setAttribute('aria-label', 'Not interested in ' + (item.Name || 'this title'));
            }
            dismiss.textContent = '\u00d7';
            dismiss.addEventListener('click', function (event) {
                event.preventDefault();
                event.stopPropagation();
                if (isContinueWatchingRemove) {
                    removeFromContinueWatching(apiClient, item);
                } else {
                    dismissTitle(apiClient, item);
                }
            });
            card.appendChild(dismiss);
            card.setAttribute('aria-keyshortcuts', 'Delete');
            card.addEventListener('keydown', function (event) {
                if (event.key === 'Delete' || event.keyCode === 46) {
                    event.preventDefault();
                    if (isContinueWatchingRemove) {
                        removeFromContinueWatching(apiClient, item);
                    } else {
                        dismissTitle(apiClient, item);
                    }
                }
            });
        }

        var title = document.createElement('div');
        title.className = 'mediarowHomeCardTitle';
        title.textContent = item.Name || '';
        card.appendChild(title);
        return card;
    }

    function preferencesUrl(apiClient, path) {
        return apiClient.getUrl('Plugins/AIOStreams/' + path + '?userId=' + encodeURIComponent(getUserId(apiClient)));
    }

    // Removes a title from every rendered row and See all grid at once. Rows are rebuilt from their
    // remaining items so the carousel clones and keyboard order stay consistent.
    function removeTitleEverywhere(apiClient, itemId) {
        var safeId = escapeAttrSelector(itemId);
        Array.prototype.slice.call(document.querySelectorAll('.mediarowHomeRow')).forEach(function (row) {
            if (!row.mediarowSection || !row.querySelector('[data-mediarow-item="' + safeId + '"]')) {
                return;
            }
            var remaining = (row.mediarowItems || []).filter(function (item) { return item.Id !== itemId; });
            var replacement = createRow(apiClient, row.mediarowSection, { Items: remaining });
            if (replacement) {
                row.parentNode.replaceChild(replacement, row);
            } else {
                row.parentNode.removeChild(row);
            }
        });
        Array.prototype.slice.call(document.querySelectorAll('.mediarowSeeAllCard[data-mediarow-item="' + safeId + '"]')).forEach(function (card) {
            card.parentNode.removeChild(card);
        });
    }

    function continueWatchingUrl(apiClient, itemId) {
        return apiClient.getUrl('Mediarow/Home/ContinueWatching/' + encodeURIComponent(itemId) + '?userId=' + encodeURIComponent(getUserId(apiClient)));
    }

    // Removes a title only from the Continue Watching row without hiding it from discovery rows.
    function removeFromContinueWatchingRow(apiClient, itemId) {
        var safeId = escapeAttrSelector(itemId);
        Array.prototype.slice.call(document.querySelectorAll('.mediarowHomeRow[data-mediarow-section="Mediarow_ContinueWatching"]')).forEach(function (row) {
            if (!row.mediarowSection || !row.querySelector('[data-mediarow-item="' + safeId + '"]')) {
                return;
            }
            var remaining = (row.mediarowItems || []).filter(function (item) { return item.Id !== itemId; });
            var replacement = createRow(apiClient, row.mediarowSection, { Items: remaining });
            if (replacement) {
                row.parentNode.replaceChild(replacement, row);
            } else {
                row.parentNode.removeChild(row);
            }
        });
    }

    function removeFromContinueWatching(apiClient, item) {
        var name = item.Name || 'This title';
        var url = continueWatchingUrl(apiClient, item.Id);
        removeFromContinueWatchingRow(apiClient, item.Id);
        showToast('Removed ' + name + ' from Continue Watching.');
        return Promise.resolve(sendJson(apiClient, 'DELETE', url)).then(function () {
            if (typeof hideStockSectionCard === 'function') {
                hideStockSectionCard(item.Id, null, 'continueWatching');
            }
            if (typeof invalidateJellyfinHomeQueryCache === 'function') {
                return invalidateJellyfinHomeQueryCache('continueWatching').then(function () {
                    return true;
                });
            }
            return true;
        }, function (error) {
            console.warn('Mediarow could not remove from Continue Watching', error);
            showToast('Could not remove ' + name + ' from Continue Watching. Try again.');
            refreshHome();
            return false;
        });
    }

    function dismissTitle(apiClient, item) {
        var name = item.Name || 'This title';
        var url = preferencesUrl(apiClient, 'NotInterested/' + encodeURIComponent(item.Id));
        removeTitleEverywhere(apiClient, item.Id);
        var saved = Promise.resolve(sendJson(apiClient, 'POST', url)).then(function () { return true; }, function (error) {
            console.warn('Mediarow could not save Not interested', error);
            showToast('Could not hide ' + name + '. Try again.');
            refreshHome();
            return false;
        });
        showToast(name + ' won\u2019t be suggested again.', 'Undo', function () {
            // Undo waits for the save so the DELETE can never overtake the POST.
            saved.then(function (wasSaved) {
                return wasSaved ? sendJson(apiClient, 'DELETE', url) : null;
            }).then(refreshHome, function (error) {
                console.warn('Mediarow could not undo Not interested', error);
                showToast('Could not undo. Remove it under Customize instead.');
            });
        });
    }

    var toastTimer = null;

    function showToast(message, actionLabel, action) {
        var existing = document.querySelector('.mediarowToast');
        if (existing) {
            existing.parentNode.removeChild(existing);
        }
        clearTimeout(toastTimer);
        var toast = document.createElement('div');
        toast.className = 'mediarowToast';
        toast.setAttribute('role', 'status');
        var text = document.createElement('span');
        text.textContent = message;
        toast.appendChild(text);
        function hide() {
            if (toast.parentNode) {
                toast.parentNode.removeChild(toast);
            }
        }
        if (actionLabel && action) {
            var button = document.createElement('button');
            button.type = 'button';
            button.className = 'mediarowToastAction';
            button.textContent = actionLabel;
            button.addEventListener('click', function () {
                hide();
                action();
            });
            toast.appendChild(button);
        }
        document.body.appendChild(toast);
        toastTimer = setTimeout(hide, 7000);
    }

    function refreshHome() {
        var root = document.querySelector('[data-mediarow-home="true"]');
        if (root && root.parentNode) {
            root.parentNode.removeChild(root);
        }
        isLoading = false;
        return loadRows();
    }

    function setupCarousel(apiClient, items, catalogItems, previousButton, nextButton, dismissible) {
        var originals = Array.prototype.slice.call(items.children);
        var cycleWidth = 0;
        var pointer = null;
        var suppressClick = false;
        var lastWidth = 0;

        function stillAttached() {
            return typeof items.isConnected === 'boolean'
                ? items.isConnected
                : document.documentElement.contains(items);
        }

        function normalizePosition(position) {
            if (!cycleWidth) {
                return Math.max(0, Math.min(position, items.scrollWidth - items.clientWidth));
            }
            return cycleWidth + ((position - cycleWidth) % cycleWidth + cycleWidth) % cycleWidth;
        }

        function moveBy(distance) {
            items.scrollLeft = normalizePosition(items.scrollLeft + distance);
        }

        function updateLayout() {
            var width = items.clientWidth;
            if (!width || width === lastWidth) {
                return;
            }
            lastWidth = width;
            var oldPosition = cycleWidth ? items.scrollLeft - cycleWidth : items.scrollLeft;
            Array.prototype.slice.call(items.querySelectorAll('[data-carousel-copy]')).forEach(function (card) {
                card.remove();
            });
            cycleWidth = 0;
            var overflowing = items.scrollWidth > width + 1;
            previousButton.hidden = nextButton.hidden = !overflowing;
            if (overflowing) {
                var prefix = document.createDocumentFragment();
                var suffix = document.createDocumentFragment();
                catalogItems.forEach(function (item, index) {
                    [prefix, suffix].forEach(function (fragment) {
                        var card = createCard(apiClient, item, index, dismissible);
                        card.dataset.carouselCopy = 'true';
                        card.setAttribute('aria-hidden', 'true');
                        card.tabIndex = -1;
                        fragment.appendChild(card);
                    });
                });
                items.insertBefore(prefix, originals[0]);
                items.appendChild(suffix);
                cycleWidth = originals[0].offsetLeft - items.children[0].offsetLeft;
                items.scrollLeft = normalizePosition(cycleWidth + oldPosition);
            } else {
                items.scrollLeft = 0;
            }
        }

        previousButton.addEventListener('click', function () { moveBy(-items.clientWidth * .8); });
        nextButton.addEventListener('click', function () { moveBy(items.clientWidth * .8); });
        items.addEventListener('scroll', function () {
            if (cycleWidth && (items.scrollLeft < cycleWidth || items.scrollLeft >= cycleWidth * 2)) {
                items.scrollLeft = normalizePosition(items.scrollLeft);
            }
        }, { passive: true });
        items.addEventListener('pointerdown', function (event) {
            // Touch keeps the browser's native momentum scrolling; only mouse/pen drags are emulated.
            if (!event.isPrimary || event.button !== 0 || event.pointerType === 'touch') {
                return;
            }
            suppressClick = false;
            pointer = { id: event.pointerId, startX: event.clientX, startY: event.clientY, lastX: event.clientX, dragging: false };
        });
        items.addEventListener('pointermove', function (event) {
            if (!pointer || pointer.id !== event.pointerId) {
                return;
            }
            if (!pointer.dragging) {
                var distanceX = Math.abs(event.clientX - pointer.startX);
                var distanceY = Math.abs(event.clientY - pointer.startY);
                if (distanceX < 8 && distanceY < 8) {
                    return;
                }
                if (distanceY > distanceX) {
                    pointer = null;
                    return;
                }
                pointer.dragging = true;
                suppressClick = true;
                items.setPointerCapture(event.pointerId);
                items.classList.add('isDragging');
            }
            event.preventDefault();
            moveBy(pointer.lastX - event.clientX);
            pointer.lastX = event.clientX;
        });
        function finishDrag(event) {
            if (!pointer || pointer.id !== event.pointerId) {
                return;
            }
            pointer = null;
            items.classList.remove('isDragging');
            if (items.hasPointerCapture(event.pointerId)) {
                items.releasePointerCapture(event.pointerId);
            }
        }
        items.addEventListener('pointerup', finishDrag);
        items.addEventListener('pointercancel', finishDrag);
        items.addEventListener('lostpointercapture', finishDrag);
        items.addEventListener('pointerleave', function (event) {
            if (pointer && !pointer.dragging) {
                finishDrag(event);
            }
        });
        items.addEventListener('click', function (event) {
            if (suppressClick && event.detail !== 0) {
                event.preventDefault();
                event.stopImmediatePropagation();
            }
        }, true);
        items.addEventListener('dragstart', function (event) { event.preventDefault(); });
        // Remote controls, gamepads and keyboards move focus card by card and wrap at the ends.
        // Handling the key here also stops Jellyfin's spatial navigation from leaving the row sideways.
        items.addEventListener('keydown', function (event) {
            var key = event.key || (event.keyCode === 37 ? 'ArrowLeft' : event.keyCode === 39 ? 'ArrowRight' : '');
            if (key !== 'ArrowLeft' && key !== 'ArrowRight') {
                return;
            }
            var direction = key === 'ArrowLeft' ? -1 : 1;
            event.preventDefault();
            var index = event.target && event.target.getAttribute
                ? parseInt(event.target.getAttribute('data-mediarow-index'), 10)
                : NaN;
            if (isNaN(index) || !originals.length) {
                moveBy(direction * items.clientWidth * .8);
                return;
            }
            originals[(index + direction + originals.length) % originals.length].focus();
        });
        if (window.ResizeObserver) {
            var resizeObserver = new ResizeObserver(function () {
                if (!stillAttached()) {
                    resizeObserver.disconnect();
                    return;
                }
                updateLayout();
            });
            resizeObserver.observe(items);
        } else {
            window.addEventListener('resize', function onResize() {
                if (!stillAttached()) {
                    window.removeEventListener('resize', onResize);
                    return;
                }
                updateLayout();
            });
        }
        requestAnimationFrame(updateLayout);
    }

    var seeAllPageSize = 40;

    function catalogPageUrl(apiClient, section, pageIndex) {
        var query = '?userId=' + encodeURIComponent(getUserId(apiClient)) +
            '&pageIndex=' + pageIndex + '&pageSize=' + seeAllPageSize;
        if (section.ContentCategory) {
            query += '&contentCategory=' + encodeURIComponent(section.ContentCategory);
        }
        return apiClient.getUrl('Mediarow/Home/Catalog/' + encodeURIComponent(section.Id) + '/Page' + query);
    }

    // Full-screen grid for one row. Pages are requested with pageIndex/pageSize; the server turns them
    // into upstream offsets (Stremio skip / TMDB page) so page 2+ continues where page 1 ended.
    function openSeeAll(apiClient, section) {
        var existing = document.querySelector('.mediarowSeeAllPanel');
        if (existing) {
            existing.parentNode.removeChild(existing);
        }
        var opener = document.activeElement;
        var panel = document.createElement('div');
        panel.className = 'mediarowSeeAllPanel';
        panel.setAttribute('role', 'dialog');
        panel.setAttribute('aria-modal', 'true');
        panel.setAttribute('aria-label', section.DisplayTitle);

        var header = document.createElement('div');
        header.className = 'mediarowSeeAllHeader';
        var title = document.createElement('h2');
        title.className = 'mediarowSeeAllTitle';
        title.textContent = section.DisplayTitle;
        var close = document.createElement('button');
        close.type = 'button';
        close.className = 'mediarowSeeAllClose';
        close.setAttribute('aria-label', 'Close ' + section.DisplayTitle);
        close.textContent = '\u00d7';
        header.appendChild(title);
        header.appendChild(close);
        panel.appendChild(header);

        var grid = document.createElement('div');
        grid.className = 'mediarowSeeAllGrid';
        panel.appendChild(grid);
        var status = document.createElement('p');
        status.className = 'mediarowSeeAllStatus';
        status.setAttribute('role', 'status');
        panel.appendChild(status);
        var more = document.createElement('button');
        more.type = 'button';
        more.className = 'mediarowSeeAllMore';
        more.textContent = 'Load more';
        more.hidden = true;
        panel.appendChild(more);

        var nextPage = 0;
        var loading = false;
        var seen = {};
        var count = 0;

        function dismiss() {
            if (!panel.parentNode) {
                return;
            }
            panel.parentNode.removeChild(panel);
            document.removeEventListener('keydown', onKey, true);
            window.removeEventListener('hashchange', dismiss);
            document.documentElement.classList.remove('mediarowSeeAllOpen');
            if (opener && opener.focus && isAttached(opener)) {
                opener.focus();
            }
        }

        function onKey(event) {
            if (event.key === 'Escape' || event.key === 'Backspace' || event.keyCode === 27 || event.keyCode === 461 || event.keyCode === 10009) {
                if (event.key === 'Backspace' && /^(INPUT|TEXTAREA)$/.test((event.target || {}).tagName || '')) {
                    return;
                }
                event.preventDefault();
                event.stopPropagation();
                dismiss();
            }
        }

        function loadPage() {
            if (loading) {
                return;
            }
            loading = true;
            more.disabled = true;
            status.textContent = nextPage === 0 ? 'Loading...' : 'Loading more...';
            var pageIndex = nextPage;
            Promise.resolve(apiClient.getJSON(catalogPageUrl(apiClient, section, pageIndex))).then(function (page) {
                if (!panel.parentNode) {
                    return;
                }
                var firstNew = null;
                (page.Items || []).forEach(function (item) {
                    if (seen[item.Id]) {
                        return;
                    }
                    seen[item.Id] = true;
                    var card = createCard(apiClient, item, count++, true);
                    card.className += ' mediarowSeeAllCard';
                    grid.appendChild(card);
                    firstNew = firstNew || card;
                });
                nextPage = pageIndex + 1;
                more.hidden = !page.HasMore;
                status.textContent = count === 0 ? 'Nothing to show in this row.' : (page.HasMore ? '' : count + ' titles');
                if (pageIndex > 0 && firstNew) {
                    firstNew.focus();
                } else if (pageIndex === 0) {
                    (grid.firstChild || close).focus();
                }
            }, function (error) {
                console.warn('Mediarow See all failed to load', error);
                status.textContent = 'Could not load more titles. Try again.';
                more.hidden = false;
            }).then(function () {
                loading = false;
                more.disabled = false;
            });
        }

        close.addEventListener('click', dismiss);
        more.addEventListener('click', loadPage);
        document.addEventListener('keydown', onKey, true);
        // Opening a title changes the hash; the panel must not cover the details page.
        window.addEventListener('hashchange', dismiss);
        document.documentElement.classList.add('mediarowSeeAllOpen');
        document.body.appendChild(panel);
        close.focus();
        loadPage();
    }

    function moveInList(list, index, delta) {
        var target = index + delta;
        if (index < 0 || target < 0 || target >= list.length) {
            return list.slice();
        }
        var copy = list.slice();
        var moved = copy.splice(index, 1)[0];
        copy.splice(target, 0, moved);
        return copy;
    }

    var sectionKindLabels = {
        ContinueWatching: 'Your progress',
        Popular: 'Trending now',
        Catalog: 'Catalog',
        Genre: 'Genre'
    };

    function el(tag, className, text) {
        var element = document.createElement(tag);
        if (className) {
            element.className = className;
        }
        if (text !== undefined) {
            element.textContent = text;
        }
        return element;
    }

    function createSwitch(label, checked, onChange) {
        var input = el('input', 'mediarowSwitch');
        input.type = 'checkbox';
        input.checked = checked;
        input.setAttribute('role', 'switch');
        input.setAttribute('aria-label', label);
        input.addEventListener('change', function () { onChange(input.checked); });
        return input;
    }

    // Personal Home controls: row order and visibility, Hide watched and the Not interested list.
    // Layout changes are saved together; Not interested removals apply immediately.
    function openCustomize(apiClient) {
        var existing = document.querySelector('.mediarowCustomize');
        if (existing) {
            existing.parentNode.removeChild(existing);
        }
        var opener = document.activeElement;
        var state = null;
        var homeChanged = false;

        var panel = el('div', 'mediarowCustomize');
        var backdrop = el('div', 'mediarowCustomizeBackdrop');
        var sheet = el('div', 'mediarowCustomizeSheet');
        sheet.setAttribute('role', 'dialog');
        sheet.setAttribute('aria-modal', 'true');
        sheet.setAttribute('aria-labelledby', 'mediarowCustomizeTitle');
        panel.appendChild(backdrop);
        panel.appendChild(sheet);

        var header = el('header', 'mediarowCustomizeHeader');
        var headings = el('div');
        headings.appendChild(el('p', 'mediarowCustomizeEyebrow', 'Personal Home'));
        var title = el('h2', 'mediarowCustomizeTitle', 'Make Home yours');
        title.id = 'mediarowCustomizeTitle';
        headings.appendChild(title);
        var close = el('button', 'mediarowSeeAllClose', '\u00d7');
        close.type = 'button';
        close.setAttribute('aria-label', 'Close Home settings');
        header.appendChild(headings);
        header.appendChild(close);
        sheet.appendChild(header);

        var body = el('div', 'mediarowCustomizeBody');
        sheet.appendChild(body);
        var status = el('p', 'mediarowCustomizeStatus', 'Loading your Home\u2026');
        status.setAttribute('role', 'status');
        body.appendChild(status);

        var footer = el('footer', 'mediarowCustomizeFooter');
        var reset = el('button', 'mediarowCustomizeGhost', 'Reset rows');
        reset.type = 'button';
        var save = el('button', 'mediarowCustomizePrimary', 'Save');
        save.type = 'button';
        footer.appendChild(reset);
        footer.appendChild(save);
        sheet.appendChild(footer);
        reset.disabled = save.disabled = true;

        function dismiss() {
            if (!panel.parentNode) {
                return;
            }
            panel.parentNode.removeChild(panel);
            document.removeEventListener('keydown', onKey, true);
            window.removeEventListener('hashchange', dismiss);
            document.documentElement.classList.remove('mediarowSeeAllOpen');
            if (homeChanged) {
                refreshHome();
            } else if (opener && opener.focus && isAttached(opener)) {
                opener.focus();
            }
        }

        function onKey(event) {
            if (event.key === 'Escape' || event.key === 'Backspace' || event.keyCode === 27 || event.keyCode === 461 || event.keyCode === 10009) {
                if (event.key === 'Backspace' && /^(INPUT|TEXTAREA)$/.test((event.target || {}).tagName || '') && event.target.type !== 'checkbox') {
                    return;
                }
                event.preventDefault();
                event.stopPropagation();
                dismiss();
            }
        }

        function load(focusSelector) {
            status.textContent = 'Loading your Home\u2026';
            status.hidden = false;
            return Promise.resolve(apiClient.getJSON(preferencesUrl(apiClient, 'UserPreferences'))).then(function (preferences) {
                state = {
                    hideWatched: !!preferences.HideWatched,
                    sections: (preferences.Sections || []).map(function (section) {
                        return { id: section.Id, title: section.DisplayTitle, kind: section.Kind, visible: section.Visible };
                    }),
                    notInterested: preferences.NotInterested || []
                };
                reset.disabled = save.disabled = false;
                render(focusSelector);
            }, function (error) {
                console.warn('Mediarow could not load Home preferences', error);
                status.textContent = 'Could not load your Home settings. Close and try again.';
            });
        }

        function render(focusSelector) {
            while (body.firstChild) {
                body.removeChild(body.firstChild);
            }

            var watched = el('section', 'mediarowCustomizeGroup');
            var watchedRow = el('label', 'mediarowCustomizeToggle');
            var watchedText = el('span', 'mediarowCustomizeToggleText');
            watchedText.appendChild(el('strong', null, 'Hide watched titles'));
            watchedText.appendChild(el('span', 'mediarowCustomizeHint', 'Hide watched movies and fully watched, ended shows from recommendations. Unfinished or continuing shows stay visible. Search, library browsing and Continue Watching are unchanged.'));
            watchedRow.appendChild(watchedText);
            watchedRow.appendChild(createSwitch('Hide watched titles', state.hideWatched, function (checked) { state.hideWatched = checked; }));
            watched.appendChild(watchedRow);
            body.appendChild(watched);

            var rows = el('section', 'mediarowCustomizeGroup');
            rows.appendChild(el('h3', 'mediarowCustomizeGroupTitle', 'Rows'));
            rows.appendChild(el('p', 'mediarowCustomizeHint', 'Move rows with the arrows and switch off the ones you never use. Home shows the first six genre rows.'));
            var list = el('ol', 'mediarowCustomizeRows');
            state.sections.forEach(function (section, index) {
                var item = el('li', 'mediarowCustomizeRow' + (section.visible ? '' : ' isHidden'));
                item.setAttribute('data-section', section.id);
                item.appendChild(el('span', 'mediarowCustomizeIndex', (index < 9 ? '0' : '') + (index + 1)));
                var text = el('span', 'mediarowCustomizeRowText');
                text.appendChild(el('span', 'mediarowCustomizeRowTitle', section.title));
                text.appendChild(el('span', 'mediarowCustomizeKind', sectionKindLabels[section.kind] || section.kind));
                item.appendChild(text);
                [['up', '\u2191', -1, 'Move ' + section.title + ' up'], ['down', '\u2193', 1, 'Move ' + section.title + ' down']].forEach(function (spec) {
                    var button = el('button', 'mediarowCustomizeMove', spec[1]);
                    button.type = 'button';
                    button.setAttribute('data-move', spec[0]);
                    button.setAttribute('aria-label', spec[3]);
                    button.disabled = index + spec[2] < 0 || index + spec[2] >= state.sections.length;
                    button.addEventListener('click', function () {
                        state.sections = moveInList(state.sections, index, spec[2]);
                        var targetIndex = index + spec[2];
                        var edge = targetIndex === 0 || targetIndex === state.sections.length - 1;
                        // Keep focus on the moved row; at an edge the pressed arrow is disabled, so use the other one.
                        render('[data-section="' + escapeAttrSelector(section.id) + '"] [data-move="' + (edge ? (spec[0] === 'up' ? 'down' : 'up') : spec[0]) + '"]');
                    });
                    item.appendChild(button);
                });
                item.appendChild(createSwitch('Show ' + section.title, section.visible, function (checked) {
                    section.visible = checked;
                    item.className = 'mediarowCustomizeRow' + (checked ? '' : ' isHidden');
                }));
                list.appendChild(item);
            });
            rows.appendChild(list);
            body.appendChild(rows);

            var dismissed = el('section', 'mediarowCustomizeGroup');
            dismissed.appendChild(el('h3', 'mediarowCustomizeGroupTitle', 'Not interested' + (state.notInterested.length ? ' \u00b7 ' + state.notInterested.length : '')));
            if (!state.notInterested.length) {
                dismissed.appendChild(el('p', 'mediarowCustomizeHint', 'Titles you dismiss with \u00d7 on a poster are listed here so you can bring them back.'));
            }
            var hiddenList = el('ul', 'mediarowCustomizeDismissed');
            state.notInterested.forEach(function (entry) {
                var item = el('li', 'mediarowCustomizeDismissedItem');
                item.appendChild(el('span', null, (entry.Name || 'Unknown title') + (entry.ProductionYear ? ' (' + entry.ProductionYear + ')' : '')));
                var restore = el('button', 'mediarowCustomizeGhost', 'Show again');
                restore.type = 'button';
                restore.setAttribute('aria-label', 'Show ' + (entry.Name || 'this title') + ' again');
                restore.addEventListener('click', function () {
                    restore.disabled = true;
                    Promise.resolve(sendJson(apiClient, 'DELETE', preferencesUrl(apiClient, 'NotInterested/' + encodeURIComponent(entry.ItemId)))).then(function () {
                        homeChanged = true;
                        state.notInterested = state.notInterested.filter(function (other) { return other.ItemId !== entry.ItemId; });
                        render('.mediarowCustomizeDismissed button, .mediarowCustomizePrimary');
                    }, function (error) {
                        console.warn('Mediarow could not restore title', error);
                        restore.disabled = false;
                        showToast('Could not restore ' + (entry.Name || 'this title') + '.');
                    });
                });
                item.appendChild(restore);
                hiddenList.appendChild(item);
            });
            dismissed.appendChild(hiddenList);
            body.appendChild(dismissed);

            var focusTarget = focusSelector && sheet.querySelector(focusSelector);
            (focusTarget || close).focus();
        }

        save.addEventListener('click', function () {
            if (!state) {
                return;
            }
            save.disabled = true;
            save.textContent = 'Saving\u2026';
            Promise.resolve(sendJson(apiClient, 'POST', preferencesUrl(apiClient, 'UserPreferences'), {
                UserId: getUserId(apiClient),
                HideWatched: state.hideWatched,
                SectionOrder: state.sections.map(function (section) { return section.id; }),
                HiddenSections: state.sections.filter(function (section) { return !section.visible; }).map(function (section) { return section.id; })
            })).then(function () {
                homeChanged = true;
                dismiss();
            }, function (error) {
                console.warn('Mediarow could not save Home preferences', error);
                save.disabled = false;
                save.textContent = 'Save';
                showToast('Could not save your Home settings. Try again.');
            });
        });

        reset.addEventListener('click', function () {
            reset.disabled = true;
            Promise.resolve(sendJson(apiClient, 'POST', preferencesUrl(apiClient, 'UserPreferences'), {
                UserId: getUserId(apiClient),
                SectionOrder: [],
                HiddenSections: []
            })).then(function () {
                homeChanged = true;
                return load('.mediarowCustomizeFooter .mediarowCustomizeGhost');
            }, function (error) {
                console.warn('Mediarow could not reset Home rows', error);
                reset.disabled = false;
                showToast('Could not reset rows. Try again.');
            });
        });

        close.addEventListener('click', dismiss);
        backdrop.addEventListener('click', dismiss);
        document.addEventListener('keydown', onKey, true);
        window.addEventListener('hashchange', dismiss);
        document.documentElement.classList.add('mediarowSeeAllOpen');
        document.body.appendChild(panel);
        close.focus();
        load();
    }

    function createRow(apiClient, section, result) {
        var row = document.createElement('section');
        row.className = 'mediarowHomeRow';
        row.setAttribute('data-mediarow-section', section.Id);
        row.setAttribute('data-mediarow-order', String(section.Order));
        row.setAttribute('data-mediarow-category', section.ContentCategory || 'Mixed');

        var heading = document.createElement('h2');
        heading.className = 'mediarowHomeRowTitle';
        heading.textContent = section.DisplayTitle;
        var header = document.createElement('div');
        header.className = 'mediarowHomeRowHeader';
        header.appendChild(heading);
        var controls = document.createElement('div');
        controls.className = 'mediarowCarouselControls';
        function createButton(label, text) {
            var button = document.createElement('button');
            button.type = 'button';
            button.className = 'mediarowCarouselButton';
            button.setAttribute('aria-label', label + ' in ' + section.DisplayTitle);
            button.textContent = text;
            button.hidden = true;
            controls.appendChild(button);
            return button;
        }
        var previousButton = createButton('Previous items', '<');
        var nextButton = createButton('Next items', '>');
        if (section.Id !== 'Mediarow_ContinueWatching') {
            var seeAll = document.createElement('button');
            seeAll.type = 'button';
            seeAll.className = 'mediarowSeeAll';
            seeAll.textContent = 'See all';
            seeAll.setAttribute('aria-label', 'See all ' + section.DisplayTitle);
            seeAll.addEventListener('click', function () { openSeeAll(apiClient, section); });
            header.appendChild(seeAll);
        }
        header.appendChild(controls);
        row.appendChild(header);

        var items = document.createElement('div');
        items.className = 'mediarowHomeRowItems';
        items.setAttribute('role', 'group');
        items.setAttribute('aria-label', section.DisplayTitle + ' carousel. Drag, swipe or use the arrow keys to browse.');
        var dismissible = section.Id === 'Mediarow_ContinueWatching' ? 'continueWatching' : 'dismiss';
        (result.Items || []).forEach(function (item, index) {
            items.appendChild(createCard(apiClient, item, index, dismissible));
        });
        if (items.children.length > 0) {
            row.appendChild(items);
            row.mediarowSection = section;
            row.mediarowItems = result.Items;
            setupCarousel(apiClient, items, result.Items, previousButton, nextButton, dismissible);
            return row;
        }
        return null;
    }

    function insertRowInOrder(root, row) {
        var order = Number(row.getAttribute('data-mediarow-order'));
        var nextRow = null;
        for (var index = 0; index < root.children.length; index++) {
            if (Number(root.children[index].getAttribute('data-mediarow-order')) > order) {
                nextRow = root.children[index];
                break;
            }
        }
        root.insertBefore(row, nextRow);
    }

    // Jellyfin's "Recently Added" block is the only built-in Home section rendered without
    // .verticalSection. Every title opened through Mediarow lands there, so keep it below our rows.
    function moveRecentlyAddedBelow(root) {
        var container = root && root.parentElement;
        if (!container) {
            return;
        }
        Array.prototype.slice.call(container.children).forEach(function (child) {
            if (child !== root && /(?:^|\s)section\d+(?:\s|$)/.test(child.className) &&
                !child.classList.contains('verticalSection') &&
                (root.compareDocumentPosition(child) & Node.DOCUMENT_POSITION_PRECEDING)) {
                container.appendChild(child);
            }
        });
    }

    function loadRows() {
        var apiClient = getApiClient();
        if (homeRowsDisabled || !/^#\/home(?:[?]|$)/.test(window.location.hash) ||
            !apiClient || !apiClient.getJSON || isLoading || document.querySelector('[data-mediarow-home="true"]')) {
            return Promise.resolve();
        }

        var userId = getUserId(apiClient);
        if (!userId) {
            return Promise.resolve();
        }

        isLoading = true;
        var currentLoadVersion = ++loadVersion;
        var root = null;

        function finish() {
            if (currentLoadVersion === loadVersion) {
                isLoading = false;
                if (root && !isAttached(root)) {
                    setTimeout(loadRows, 0);
                }
            }
        }

        function showFailure(error) {
            console.warn('Mediarow Home rows failed to load', error);
            if (currentLoadVersion === loadVersion && /^#\/home(?:[?]|$)/.test(window.location.hash)) {
                var errorContainer = findHomeContainer();
                if (!root && errorContainer) {
                    root = document.createElement('div');
                    root.dataset.mediarowHome = 'true';
                    root.className = 'mediarowHomeRows';
                    errorContainer.appendChild(root);
                }
                if (root) {
                    var message = document.createElement('p');
                    message.setAttribute('role', 'alert');
                    message.textContent = 'Mediarow could not load. Refresh to retry and check the server catalog settings.';
                    root.appendChild(message);
                }
            }
        }

        return Promise.resolve(apiClient.getJSON(apiClient.getUrl('Mediarow/Home/Sections?userId=' + encodeURIComponent(userId))))
            .then(function (sectionsResponse) {
                if (sectionsResponse && sectionsResponse.HomeRowsEnabled === false) {
                    homeRowsDisabled = true;
                    if (retryTimer && typeof clearInterval === 'function') {
                        clearInterval(retryTimer);
                        retryTimer = null;
                    }
                    if (homeObserver) {
                        homeObserver.disconnect();
                        homeObserver = null;
                    }
                    return null;
                }
                var categories = (sectionsResponse.ContentCategories || []).filter(function (category) {
                    return contains(['Movies', 'Series', 'Anime'], category);
                });
                if (selectedCategory !== 'Home' && !contains(categories, selectedCategory)) {
                    selectedCategory = 'Home';
                }
                var sections = projectHomeSections(sectionsResponse.Items || [], categories, selectedCategory);
                var container = findHomeContainer();
                if (!container || currentLoadVersion !== loadVersion || !/^#\/home(?:[?]|$)/.test(window.location.hash)) {
                    return null;
                }

                root = document.createElement('div');
                root.dataset.mediarowHome = 'true';
                root.className = 'mediarowHomeRows';
                container.appendChild(root);
                moveRecentlyAddedBelow(root);

                var filters = document.createElement('nav');
                filters.className = 'mediarowHomeFilters';
                filters.setAttribute('aria-label', 'Browse Mediarow content');
                ['Home'].concat(categories).forEach(function (category) {
                    var button = document.createElement('button');
                    button.type = 'button';
                    button.className = 'mediarowHomeFilter';
                    button.textContent = category;
                    button.setAttribute('aria-pressed', String(category === selectedCategory));
                    button.addEventListener('click', function () {
                        if (category !== selectedCategory) {
                            selectedCategory = category;
                            root.remove();
                            isLoading = false;
                            loadRows();
                        }
                    });
                    filters.appendChild(button);
                });
                var customize = document.createElement('button');
                customize.type = 'button';
                customize.className = 'mediarowHomeFilter mediarowCustomizeButton';
                customize.textContent = 'Customize';
                customize.setAttribute('aria-haspopup', 'dialog');
                customize.addEventListener('click', function () { openCustomize(apiClient); });
                filters.appendChild(customize);
                root.appendChild(filters);
                var status = document.createElement('p');
                status.className = 'mediarowHomeStatus';
                status.setAttribute('role', 'status');
                status.textContent = sections.length ? 'Loading ' + selectedCategory.toLowerCase() + ' rows...' : 'No rows to show. Turn rows back on under Customize, or enable content categories in Mediarow settings.';
                root.appendChild(status);
                var rowsContainer = document.createElement('div');
                root.appendChild(rowsContainer);
                var nextSectionIndex = 0;
                var failedSections = 0;

                function loadNextSection() {
                    if (!isAttached(root) || nextSectionIndex >= sections.length) {
                        return Promise.resolve();
                    }
                    var section = sections[nextSectionIndex++];
                    var query = '?userId=' + encodeURIComponent(userId);
                    if (section.ContentCategory) {
                        query += '&contentCategory=' + encodeURIComponent(section.ContentCategory);
                    }
                    return Promise.resolve(apiClient.getJSON(apiClient.getUrl('Mediarow/Home/Section/' + encodeURIComponent(section.Id) + query)))
                        .then(function (result) {
                            var row = createRow(apiClient, section, result);
                            if (row && isAttached(root)) {
                                insertRowInOrder(rowsContainer, row);
                            }
                        }, function (error) {
                            failedSections++;
                            console.warn('Mediarow Home section failed to load', section.Id, error);
                        })
                        .then(loadNextSection);
                }

                var workers = [];
                for (var workerIndex = 0; workerIndex < Math.min(maxConcurrentSections, sections.length); workerIndex++) {
                    workers.push(loadNextSection());
                }
                return Promise.all(workers).then(function () {
                    if (sections.length > 0) {
                        status.hidden = rowsContainer.children.length > 0 && failedSections === 0;
                        status.textContent = failedSections > 0
                            ? 'Some rows could not load. Select another category or refresh to retry.'
                            : 'No results for this category from your catalog provider.';
                    }
                });
            })
            .then(null, showFailure)
            .then(finish);
    }

    function findHomeContainer() {
        return document.querySelector('.sections') || document.querySelector('.homeSections') || document.querySelector('.homePage');
    }

    var homeRowsDisabled = false;
    var retryTimer = null;
    var homeObserver = null;

    var NEXT_EPISODE_COUNTDOWN_SECONDS = 10;
    // Jellyfin's own prompt opens at most 40 seconds before the end; earlier means the credits started.
    var NATIVE_UP_NEXT_SECONDS = 45;

    // Jellyfin counts down to the end of the file, which can include minutes of credits.
    // When the prompt opened at the credits, Netflix-style: count down a few seconds and start the next episode.
    function nextEpisodeCountdown(state, nativeRemaining, nowMs, paused) {
        if (!(nativeRemaining >= 0)) {
            return null;
        }
        if (state.credits === undefined) {
            state.credits = nativeRemaining > NATIVE_UP_NEXT_SECONDS;
            state.total = state.credits ? NEXT_EPISODE_COUNTDOWN_SECONDS : Math.max(nativeRemaining, 1);
            state.deadline = nowMs + NEXT_EPISODE_COUNTDOWN_SECONDS * 1000;
            state.last = nowMs;
        }
        if (paused && state.credits) {
            state.deadline += nowMs - state.last;
        }
        state.last = nowMs;
        var seconds = nativeRemaining;
        if (state.credits) {
            seconds = Math.min(nativeRemaining, Math.max(0, Math.ceil((state.deadline - nowMs) / 1000)));
        } else if (nativeRemaining > state.total) {
            state.total = nativeRemaining;
        }
        var start = state.credits && seconds <= 0 && !state.started;
        if (start) {
            state.started = true;
        }
        return {
            seconds: seconds,
            progress: Math.round((1 - seconds / state.total) * 1000) / 10,
            start: start
        };
    }

    function watchNextEpisodeCountdown() {
        if (!window.getComputedStyle || !document.documentElement ||
            !getComputedStyle(document.documentElement).getPropertyValue('--mediarow-player-skin').trim()) {
            return;
        }
        var state = {};
        var observer = null;
        var shown = null;

        function showSeconds(text) {
            var countdown = text.querySelector('.upNextDialog-countdownText');
            var match = countdown && /\d+/.exec(countdown.textContent || '');
            if (match && shown !== null && parseInt(match[0], 10) !== shown) {
                countdown.textContent = countdown.textContent.replace(/\d+/, String(shown));
            }
        }

        function reset() {
            state = {};
            shown = null;
            if (observer) {
                observer.disconnect();
                observer = null;
            }
        }

        setInterval(function () {
            var dialog = document.querySelector('.upNextContainer:not(.hide):not(.upNextDialog-hidden)');
            var button = dialog && dialog.querySelector('.btnStartNow');
            var text = dialog && dialog.querySelector('.upNextDialog-nextVideoText');
            if (!button || !text) {
                reset();
                return;
            }
            var native = NaN;
            if (state.credits) {
                native = Infinity;
            } else {
                var match = /\d+/.exec((text.querySelector('.upNextDialog-countdownText') || {}).textContent || '');
                native = match ? parseInt(match[0], 10) : NaN;
            }
            var video = document.querySelector('video');
            var result = nextEpisodeCountdown(state, native, Date.now(), !!(video && video.paused));
            button.style.setProperty('--mediarow-next-progress', result === null ? '100%' : result.progress + '%');
            if (!result || !state.credits) {
                return;
            }
            shown = result.seconds;
            if (!observer && window.MutationObserver) {
                // Jellyfin rewrites its countdown text every 400 ms; replace it before it is painted.
                observer = new MutationObserver(function () {
                    showSeconds(text);
                });
                observer.observe(text, { childList: true, subtree: true, characterData: true });
            }
            showSeconds(text);
            if (result.start) {
                button.click();
            }
        }, 250);
    }

    try {
        watchNextEpisodeCountdown();
    } catch (error) {
        console.debug('Mediarow: player skin unavailable', error);
    }

    function findActiveSkipSegment(segments, currentTicks, dismissed, hideBeforeEndTicks) {
        if (!segments || !segments.length || !(currentTicks >= 0)) {
            return null;
        }
        var active = null;
        for (var i = 0; i < segments.length; i++) {
            var seg = segments[i];
            if (!seg) {
                continue;
            }
            var rawType = String(seg.Type || seg.type || '').toLowerCase();
            if (rawType !== 'intro' && rawType !== 'recap' && rawType !== 'preview') {
                continue;
            }
            var startTicks = Number(seg.StartTicks !== undefined ? seg.StartTicks : seg.startTicks);
            var endTicks = Number(seg.EndTicks !== undefined ? seg.EndTicks : seg.endTicks);
            if (!(startTicks >= 0) || !(endTicks > startTicks)) {
                continue;
            }
            var key = rawType + ':' + startTicks + ':' + endTicks;
            if (dismissed && dismissed[key]) {
                if (currentTicks < startTicks - 50000000) {
                    delete dismissed[key];
                }
                continue;
            }
            if (!active && currentTicks >= startTicks && currentTicks < endTicks) {
                // Like Intro Skipper's SkipButtonVisibleSeconds: hide N seconds before the end, but show for at least 5 s.
                var cutoff = hideBeforeEndTicks > 0 ? Math.max(startTicks + 50000000, endTicks - hideBeforeEndTicks) : endTicks;
                active = {
                    type: rawType,
                    label: rawType === 'recap' ? 'Skip Recap' : (rawType === 'preview' ? 'Skip Preview' : 'Skip Intro'),
                    startTicks: startTicks,
                    endTicks: endTicks,
                    key: key,
                    inTail: currentTicks >= cutoff
                };
            }
        }
        return active;
    }

    // Netflix keeps Skip Intro / Skip Recap visible for the full segment instead of hiding after a few seconds.
    function watchSkipIntroButton() {
        if (!window.getComputedStyle || !document.documentElement) {
            return;
        }
        var skinActive = !!getComputedStyle(document.documentElement).getPropertyValue('--mediarow-player-skin').trim();

        var activeItemId = null;
        var loadedSegments = [];
        var dismissed = {};
        var fallbackContainer = null;
        var playerSettings = {
            SkipButtonHideBeforeEndSeconds: 0,
            AutoSkipIntro: false,
            AutoSkipRecap: false,
            DeferSkipButtonToIntroSkipper: true,
            IntroSkipperManagesSkipButton: false
        };

        function syncDeferredClass() {
            var deferred = deferToIntroSkipper();
            if (document.documentElement.classList) {
                document.documentElement.classList.toggle('mediarowSkipDeferred', deferred);
            }
            return deferred;
        }

        function loadPlayerSettings() {
            var apiClient = getApiClient();
            if (!apiClient || typeof apiClient.getJSON !== 'function') {
                return;
            }
            Promise.resolve(apiClient.getJSON(apiClient.getUrl('Mediarow/Home/PlayerSettings'))).then(function (response) {
                if (response && typeof response === 'object') {
                    playerSettings = response;
                    syncDeferredClass();
                }
            }, function () {
                // Keep defaults when the endpoint is unavailable.
            });
        }

        // Intro Skipper manages the button through its File Transformation patch or its skip-button CSS.
        function deferToIntroSkipper() {
            if (playerSettings.DeferSkipButtonToIntroSkipper === false) {
                return false;
            }
            if (playerSettings.IntroSkipperManagesSkipButton === true) {
                return true;
            }
            return !!getComputedStyle(document.documentElement).getPropertyValue('--skip-hide-duration').trim();
        }

        function setTailHidden(hidden) {
            Array.prototype.slice.call(document.querySelectorAll('.skip-button, .skip-button-container')).forEach(function (el) {
                if (el.getAttribute && el.getAttribute('data-mediarow-skip-fallback') === 'true') {
                    return;
                }
                if (hidden) {
                    el.setAttribute('data-mediarow-skip-tail', 'true');
                } else if (el.removeAttribute) {
                    el.removeAttribute('data-mediarow-skip-tail');
                }
            });
        }

        function getPlayingItemId() {
            var pm = window.playbackManager;
            if (!pm) {
                return null;
            }
            try {
                if (typeof pm.currentItem === 'function') {
                    var item = pm.currentItem();
                    if (item && item.Id) {
                        return item.Id;
                    }
                }
                if (pm._currentPlayer && pm._currentPlayer._currentPlayOptions && pm._currentPlayer._currentPlayOptions.item) {
                    return pm._currentPlayer._currentPlayOptions.item.Id || null;
                }
            } catch (error) {
                return null;
            }
            return null;
        }

        function removeFallback() {
            if (fallbackContainer && fallbackContainer.parentNode) {
                fallbackContainer.parentNode.removeChild(fallbackContainer);
            }
            fallbackContainer = null;
        }

        function clearNativeKeepVisible() {
            if (!document || !document.querySelectorAll) {
                return;
            }
            Array.prototype.slice.call(document.querySelectorAll('[data-mediarow-keep-visible="true"]')).forEach(function (el) {
                if (el.removeAttribute) {
                    el.removeAttribute('data-mediarow-keep-visible');
                }
            });
        }

        function seekToTicks(ticks, video) {
            var pm = window.playbackManager;
            if (pm && typeof pm.seek === 'function') {
                try {
                    pm.seek(ticks);
                    return;
                } catch (error) {
                    // Fall back to direct HTML5 video seek below.
                }
            }
            if (video && typeof video.currentTime === 'number') {
                video.currentTime = ticks / 10000000;
            }
        }

        function findNativeSkipButton() {
            if (!document || !document.querySelectorAll) {
                return null;
            }
            var buttons = Array.prototype.slice.call(document.querySelectorAll('.skip-button'));
            for (var i = 0; i < buttons.length; i++) {
                var button = buttons[i];
                if (button && button.getAttribute && button.getAttribute('data-mediarow-skip-fallback') !== 'true') {
                    return button;
                }
            }
            return null;
        }

        function ensureFallbackButton(active, video) {
            if (!document || !document.body) {
                return;
            }
            if (!fallbackContainer || !isAttached(fallbackContainer)) {
                fallbackContainer = document.createElement('div');
                fallbackContainer.className = 'skip-button-container mediarowSkipButtonContainer';
                var button = document.createElement('button');
                button.type = 'button';
                button.className = 'skip-button emby-button';
                button.setAttribute('data-mediarow-skip-fallback', 'true');
                fallbackContainer.appendChild(button);
                document.body.appendChild(fallbackContainer);
            }
            var btn = fallbackContainer.querySelector('button');
            if (btn) {
                if (btn.textContent !== active.label) {
                    btn.textContent = active.label;
                }
                btn.onclick = function () {
                    dismissed[active.key] = true;
                    removeFallback();
                    seekToTicks(active.endTicks, video);
                };
            }
        }

        function loadSegmentsForItem(itemId) {
            var apiClient = getApiClient();
            if (!apiClient || typeof apiClient.getJSON !== 'function') {
                return;
            }
            var url = apiClient.getUrl('MediaSegments/' + encodeURIComponent(itemId));
            Promise.resolve(apiClient.getJSON(url)).then(function (response) {
                if (activeItemId !== itemId) {
                    return;
                }
                var items = (response && (response.Items || response.items)) || [];
                loadedSegments = Array.isArray(items) ? items : [];
            }, function () {
                if (activeItemId === itemId) {
                    loadedSegments = [];
                }
            });
        }

        if (document && document.addEventListener) {
            document.addEventListener('click', function (event) {
                var target = event && event.target;
                var button = findAncestor(target, 'skip-button');
                if (button && button.getAttribute && button.getAttribute('data-mediarow-skip-fallback') !== 'true') {
                    var video = document.querySelector('video');
                    if (video) {
                        var currentTicks = Math.floor((video.currentTime || 0) * 10000000);
                        var current = findActiveSkipSegment(loadedSegments, currentTicks, null);
                        if (current) {
                            dismissed[current.key] = true;
                        }
                    }
                    clearNativeKeepVisible();
                    removeFallback();
                }
            }, true);
        }

        setInterval(function () {
            var video = document && document.querySelector ? document.querySelector('video') : null;
            var itemId = video ? getPlayingItemId() : null;
            if (!video || !itemId) {
                activeItemId = null;
                loadedSegments = [];
                dismissed = {};
                clearNativeKeepVisible();
                setTailHidden(false);
                removeFallback();
                return;
            }

            if (itemId !== activeItemId) {
                activeItemId = itemId;
                loadedSegments = [];
                dismissed = {};
                clearNativeKeepVisible();
                setTailHidden(false);
                removeFallback();
                loadPlayerSettings();
                loadSegmentsForItem(itemId);
                return;
            }

            var deferred = syncDeferredClass();
            if (!loadedSegments.length) {
                return;
            }

            var hideTicks = deferred ? 0 : Math.max(0, Number(playerSettings.SkipButtonHideBeforeEndSeconds) || 0) * 10000000;
            var currentTicks = Math.floor((video.currentTime || 0) * 10000000);
            var active = findActiveSkipSegment(loadedSegments, currentTicks, dismissed, hideTicks);
            if (!active) {
                clearNativeKeepVisible();
                setTailHidden(false);
                removeFallback();
                return;
            }

            if (!active.inTail && ((active.type === 'intro' && playerSettings.AutoSkipIntro === true) ||
                (active.type === 'recap' && playerSettings.AutoSkipRecap === true))) {
                dismissed[active.key] = true;
                clearNativeKeepVisible();
                removeFallback();
                seekToTicks(active.endTicks, video);
                return;
            }

            if (deferred || !skinActive) {
                // Intro Skipper (or Jellyfin's stock player) owns the button's timing and style.
                clearNativeKeepVisible();
                setTailHidden(false);
                removeFallback();
                return;
            }

            if (active.inTail) {
                clearNativeKeepVisible();
                removeFallback();
                setTailHidden(true);
                return;
            }
            setTailHidden(false);

            var nativeButton = findNativeSkipButton();
            if (nativeButton) {
                removeFallback();
                if (nativeButton.classList) {
                    nativeButton.classList.remove('hide');
                    nativeButton.classList.remove('skip-button-hidden');
                }
                nativeButton.setAttribute('data-mediarow-keep-visible', 'true');
                var nativeContainer = findAncestor(nativeButton, 'skip-button-container');
                if (nativeContainer) {
                    if (nativeContainer.classList) {
                        nativeContainer.classList.remove('hide');
                        nativeContainer.classList.remove('skip-button-hidden');
                    }
                    nativeContainer.setAttribute('data-mediarow-keep-visible', 'true');
                }
            } else {
                ensureFallbackButton(active, video);
            }
        }, 250);
    }

    try {
        watchSkipIntroButton();
    } catch (error) {
        console.debug('Mediarow: skip intro keeper unavailable', error);
    }

    var attempts = 0;
    retryTimer = setInterval(function () {
        attempts++;
        loadRows();
        if (homeRowsDisabled || document.querySelector('[data-mediarow-home="true"]') || attempts >= 30) {
            clearInterval(retryTimer);
            retryTimer = null;
        }
    }, 1000);

    if (window.MutationObserver) {
        homeObserver = new MutationObserver(function () {
            if (homeRowsDisabled) {
                if (homeObserver) {
                    homeObserver.disconnect();
                    homeObserver = null;
                }
                return;
            }
            moveRecentlyAddedBelow(document.querySelector('[data-mediarow-home="true"]'));
            loadRows();
        });
        homeObserver.observe(document.documentElement, { childList: true, subtree: true });
    }
    window.addEventListener('hashchange', function () {
        loadVersion++;
        isLoading = false;
        var root = document.querySelector('[data-mediarow-home="true"]');
        if (root) {
            root.remove();
        }
        loadRows();
    });
    setTimeout(loadRows, 500);

    function findActionTarget(element) {
        while (element && element.getAttribute) {
            var action = element.getAttribute('data-action');
            if (action === 'play' || action === 'resume') {
                return element;
            }
            element = element.parentNode;
        }
        return null;
    }

    function hideStuckLoadingSpinner() {
        try {
            if (window.loading && typeof window.loading.hide === 'function') {
                window.loading.hide();
            }
        } catch (error) {
            console.debug('Mediarow: loading.hide failed', error);
        }

        if (!document || !document.querySelectorAll) {
            return;
        }
        Array.prototype.slice.call(document.querySelectorAll('.docspinner')).forEach(function (spinner) {
            if (spinner.classList) {
                spinner.classList.remove('mdl-spinner--active');
                spinner.classList.remove('is-active');
                spinner.classList.add('hide');
            }
        });
    }

    function isSpinnerVisible() {
        if (!document || !document.querySelector) {
            return false;
        }
        return !!document.querySelector('.docspinner.mdl-spinner--active, .docspinner.is-active, .docspinner:not(.hide)');
    }

    function getPrePlayFallbackMessage(response, reason) {
        var status = response && response.status;
        if (status === 409) {
            return 'The title is waiting for the Jellyfin library scan. Try again shortly.';
        }
        if (status === 502) {
            return 'The server could not prepare this title. Try again or check Mediarow\u2019s settings.';
        }
        if (status === 503) {
            return 'The stream provider is temporarily unavailable. Retry shortly.';
        }
        if (status === 504) {
            return 'The stream lookup timed out. Try again in a moment.';
        }
        if (status === 404) {
            return 'This title is unavailable. Refresh the list and try again.';
        }
        if (reason && typeof reason.message === 'string' && /No playable items/i.test(reason.message)) {
            return 'Jellyfin could not prepare playback. Try playing the title again.';
        }
        return 'Jellyfin could not prepare playback. Try playing the title again.';
    }

    function isPrePlayFailure(reason) {
        if (!reason) {
            return false;
        }
        var response = reason.response || reason;
        var status = response && response.status;
        if (status === 404 || status === 409 || status === 502 || status === 503 || status === 504) {
            return true;
        }
        return typeof reason.message === 'string' &&
            /No playable items were returned|item or serverId cannot be null/i.test(reason.message);
    }

    // Stock Jellyfin Web opens a fullscreen loading spinner before poster-card playback preparation and
    // leaves it stuck if the lookup rejects (404/409/502) or translates to no playable items.
    function watchNativePosterPlayErrors() {
        var lastPosterPlayAt = 0;

        function handleFailure(reason, event) {
            if (!isPrePlayFailure(reason)) {
                return;
            }
            var recentPlay = lastPosterPlayAt && (Date.now() - lastPosterPlayAt) <= 60000;
            if (!recentPlay && !isSpinnerVisible()) {
                return;
            }
            lastPosterPlayAt = 0;
            if (event && typeof event.preventDefault === 'function') {
                event.preventDefault();
            }
            hideStuckLoadingSpinner();
            var response = reason && (reason.response || reason);
            var fallback = getPrePlayFallbackMessage(response, reason);
            readPlaybackError(response).then(function (serverMessage) {
                showToast(serverMessage || fallback);
            });
        }

        if (document && document.addEventListener) {
            document.addEventListener('click', function (event) {
                if (findActionTarget(event.target)) {
                    lastPosterPlayAt = Date.now();
                }
            }, true);
        }

        if (window && window.addEventListener) {
            window.addEventListener('unhandledrejection', function (event) {
                handleFailure(event && event.reason, event);
            });
        }

        if (window && window.playbackManager && typeof window.playbackManager.play === 'function' &&
            !window.playbackManager._mediarowWrapped) {
            var originalPlay = window.playbackManager.play;
            window.playbackManager._mediarowWrapped = true;
            window.playbackManager.play = function (options) {
                lastPosterPlayAt = Date.now();
                var result;
                try {
                    result = originalPlay.apply(this, arguments);
                } catch (error) {
                    if (!options || options.fullscreen !== false) {
                        handleFailure(error, null);
                    }
                    throw error;
                }
                if (result && typeof result.then === 'function') {
                    return result.then(function (value) {
                        return value;
                    }, function (error) {
                        if (!options || options.fullscreen !== false) {
                            handleFailure(error, null);
                        }
                        throw error;
                    });
                }
                return result;
            };
        }
    }

    try {
        watchNativePosterPlayErrors();
    } catch (error) {
        console.debug('Mediarow: poster play error guard unavailable', error);
    }

    function normalizeMenuText(value) {
        return String(value || '').replace(/\s+/g, ' ').trim().toLowerCase();
    }

    function findMenuTriggerTarget(element, stopAt) {
        while (element && element !== stopAt && element.getAttribute) {
            var action = element.getAttribute('data-action');
            var cls = element.classList;
            if (action === 'menu' ||
                (cls && (cls.contains('btnCardMenu') || cls.contains('btnCardOptions') || cls.contains('more_vert') || cls.contains('more_horiz')))) {
                return element;
            }
            element = element.parentNode;
        }
        return null;
    }

    function findCardForElement(element) {
        var card = findAncestor(element, 'card');
        if (card) {
            return card;
        }
        var mediarowCard = findAncestor(element, 'mediarowHomeCard');
        if (mediarowCard) {
            return mediarowCard;
        }
        while (element && element.getAttribute) {
            if (element.getAttribute('data-id') && findAncestor(element, 'itemsContainer')) {
                return element;
            }
            element = element.parentNode;
        }
        return null;
    }

    function findHomeSectionForCard(card) {
        var element = card ? card.parentNode : null;
        while (element) {
            var cls = element.classList;
            var name = String(element.className || '');
            if ((cls && (cls.contains('verticalSection') || cls.contains('homeSection') || cls.contains('section'))) ||
                /(?:^|\s)section\d+(?:\s|$)/.test(name)) {
                return element;
            }
            element = element.parentNode;
        }
        return null;
    }

    function extractCardItemId(card) {
        if (!card || !card.getAttribute) {
            return null;
        }
        var id = card.getAttribute('data-id') || card.getAttribute('data-itemid') || card.getAttribute('data-mediarow-item');
        if (id) {
            return id;
        }
        var inner = card.querySelector ? card.querySelector('[data-id], [data-itemid]') : null;
        return inner && inner.getAttribute ? (inner.getAttribute('data-id') || inner.getAttribute('data-itemid')) : null;
    }

    function extractCardTitle(card) {
        if (!card) {
            return '';
        }
        var firstText = card.querySelector ? card.querySelector('.cardText-first, .mediarowHomeCardTitle, .cardText') : null;
        var text = firstText && firstText.textContent ? String(firstText.textContent).trim() : '';
        if (text) {
            return text;
        }
        if (card.getAttribute) {
            return String(card.getAttribute('data-name') || card.getAttribute('title') || '').trim();
        }
        return '';
    }

    var HOME_SECTION_DEFAULTS = [
        'smalllibrarytiles', 'resume', 'resumeaudio', 'resumebook',
        'livetv', 'nextup', 'latestmedia', 'none'
    ];
    var HOME_SECTION_SLOTS = 10;
    var homeSectionPrefs = null;
    var homeSectionPrefsUserId = null;
    var homeSectionPrefsInFlight = false;

    function primeHomeSectionPrefs() {
        var apiClient = getApiClient();
        if (!apiClient || typeof apiClient.getDisplayPreferences !== 'function') {
            return;
        }
        var userId = getUserId(apiClient);
        if (!userId) {
            return;
        }
        if (homeSectionPrefsUserId === userId && (homeSectionPrefs || homeSectionPrefsInFlight)) {
            return;
        }

        homeSectionPrefsUserId = userId;
        homeSectionPrefs = null;
        homeSectionPrefsInFlight = true;
        Promise.resolve().then(function () {
            return apiClient.getDisplayPreferences('usersettings', userId, 'emby');
        }).then(function (prefs) {
            if (homeSectionPrefsUserId !== userId) {
                return;
            }
            homeSectionPrefs = (prefs && prefs.CustomPrefs) || {};
            homeSectionPrefsInFlight = false;
        }, function () {
            if (homeSectionPrefsUserId === userId) {
                homeSectionPrefsInFlight = false;
            }
        });
    }

    function getSectionSlotIndex(section) {
        if (!section) {
            return null;
        }
        var classes = String(section.className || '').trim().split(/\s+/);
        for (var i = 0; i < classes.length; i++) {
            var match = /^section(\d+)$/.exec(classes[i]);
            if (match) {
                return parseInt(match[1], 10);
            }
        }
        return null;
    }

    function nativeRowKindFromPreferences(section) {
        var container = findAncestor(section, 'homeSectionsContainer');
        if (!container) {
            return null;
        }
        var index = getSectionSlotIndex(section);
        if (index === null) {
            return null;
        }

        primeHomeSectionPrefs();
        if (!homeSectionPrefs) {
            return null;
        }

        var types = [];
        for (var i = 0; i < HOME_SECTION_SLOTS; i++) {
            var raw = homeSectionPrefs['homesection' + i] || HOME_SECTION_DEFAULTS[i] || '';
            if (raw === 'folders') {
                raw = HOME_SECTION_DEFAULTS[0];
            }
            types.push(String(raw).toLowerCase());
        }
        // TV layout prepends a library tiles slot (producing .section10) when none was configured.
        if (container.querySelector && container.querySelector('.section10') &&
            types.indexOf('smalllibrarytiles') === -1 && types.indexOf('librarybuttons') === -1) {
            types.unshift('smalllibrarytiles');
        }

        var type = types[index];
        if (!type || type === 'none') {
            return null;
        }
        if (type === 'resume' || type === 'resumeaudio' || type === 'resumebook') {
            return 'continueWatching';
        }
        if (type === 'nextup') {
            return 'nextUp';
        }
        return 'other';
    }

    function classifyCardSection(card) {
        if (!card) {
            return null;
        }
        var mediarowRow = findAncestor(card, 'mediarowHomeRow');
        if (mediarowRow && mediarowRow.getAttribute) {
            return mediarowRow.getAttribute('data-mediarow-section') === 'Mediarow_ContinueWatching'
                ? 'continueWatching'
                : null;
        }

        var section = findHomeSectionForCard(card);
        if (!section) {
            return null;
        }

        var titleEl = section.querySelector ? section.querySelector('.sectionTitle, h2, .headerText, .sectionTitle-sectionTitle') : null;
        var titleText = normalizeMenuText(titleEl && titleEl.textContent);
        var sectionLink = section.querySelector
            ? section.querySelector('a.sectionTitleTextButton, .sectionTitleContainer a[href]')
            : null;
        var linkHref = normalizeMenuText(sectionLink && sectionLink.getAttribute && sectionLink.getAttribute('href'));
        var sectionClasses = ' ' + String(section.className || '').toLowerCase() + ' ';
        var sectionAttr = normalizeMenuText(section.getAttribute && (section.getAttribute('data-section') || section.getAttribute('data-section-type')));
        var posTicks = parseInt(card.getAttribute && card.getAttribute('data-positionticks'), 10);
        var hasProgress = !!(card.querySelector && card.querySelector('.itemProgressBar'));

        if (sectionClasses.indexOf(' continuewatchingnextup ') !== -1) {
            return (posTicks > 0 || hasProgress) ? 'continueWatching' : 'nextUp';
        }

        if (sectionClasses.indexOf(' nextupsection ') !== -1 ||
            sectionClasses.indexOf(' nextup ') !== -1 ||
            sectionAttr === 'nextup') {
            return 'nextUp';
        }

        if (sectionClasses.indexOf(' resumesection ') !== -1 ||
            sectionClasses.indexOf(' continuewatching ') !== -1 ||
            sectionAttr === 'resume' ||
            sectionAttr === 'continuewatching') {
            return 'continueWatching';
        }

        // Home Screen Sections stamps data-page on all its rows including Recently Added;
        // do not fall through to native slot/monitor heuristics for those.
        if (section.getAttribute && section.getAttribute('data-page') !== null) {
            return null;
        }

        // Authoritative user homesection{N} config works across every UI language and TV layout.
        var configured = nativeRowKindFromPreferences(section);
        if (configured === 'continueWatching' || configured === 'nextUp') {
            return configured;
        }
        if (configured === 'other') {
            return null;
        }

        if (linkHref.indexOf('type=nextup') !== -1 ||
            linkHref.indexOf('/nextup') !== -1 ||
            titleText.indexOf('next up') !== -1) {
            return 'nextUp';
        }

        if (titleText.indexOf('continue watching') !== -1) {
            return 'continueWatching';
        }

        // Localized Jellyfin Web fallback: only Continue Watching and Next Up attach
        // data-monitor="videoplayback,markplayed" to their Home itemsContainer.
        // Per-card playback progress separates Continue Watching from Next Up (even on TV layouts without links).
        var itemsContainer = findAncestor(card, 'itemsContainer');
        var monitor = normalizeMenuText(itemsContainer && itemsContainer.getAttribute && itemsContainer.getAttribute('data-monitor'));
        if (monitor.indexOf('videoplayback') !== -1 && monitor.indexOf('markplayed') !== -1) {
            return (posTicks > 0 || hasProgress) ? 'continueWatching' : 'nextUp';
        }

        return null;
    }

    function continueWatchingHideUrl(apiClient, itemId) {
        return apiClient.getUrl('Mediarow/Home/ContinueWatching/Hide/' + encodeURIComponent(itemId) + '?userId=' + encodeURIComponent(getUserId(apiClient)));
    }

    function nextUpHideUrl(apiClient, itemId) {
        return apiClient.getUrl('Mediarow/Home/NextUp/Hide/' + encodeURIComponent(itemId) + '?userId=' + encodeURIComponent(getUserId(apiClient)));
    }

    function hideSectionIfEmpty(section) {
        if (!section || !section.querySelectorAll) {
            return;
        }
        var cards = Array.prototype.slice.call(section.querySelectorAll('.card'));
        var visibleCount = 0;
        cards.forEach(function (card) {
            if (!card) {
                return;
            }
            if (card.getAttribute && card.getAttribute('data-mediarow-hidden') === 'true') {
                return;
            }
            if (card.style && card.style.display === 'none') {
                return;
            }
            if (card.classList && card.classList.contains('hide')) {
                return;
            }
            visibleCount++;
        });
        if (visibleCount === 0) {
            if (section.style) {
                section.style.display = 'none';
            }
            if (section.classList && !section.classList.contains('hide')) {
                section.classList.add('hide');
            }
        }
    }

    function hideStockSectionCard(itemId, sourceCard, sectionKind) {
        var safeId = escapeAttrSelector(itemId);
        var targets = [];
        if (sourceCard && isAttached(sourceCard) && classifyCardSection(sourceCard) === sectionKind) {
            targets.push(sourceCard);
        }
        if (!targets.length && document && document.querySelectorAll) {
            Array.prototype.slice.call(document.querySelectorAll('.card[data-id="' + safeId + '"], .card[data-itemid="' + safeId + '"]')).forEach(function (card) {
                if (targets.indexOf(card) === -1 && classifyCardSection(card) === sectionKind) {
                    targets.push(card);
                }
            });
        }

        targets.forEach(function (card) {
            if (card.style) {
                card.style.display = 'none';
            }
            if (card.setAttribute) {
                card.setAttribute('data-mediarow-hidden', 'true');
            }
            if (card.classList) {
                card.classList.add('hide');
            }
            hideSectionIfEmpty(findHomeSectionForCard(card));
        });
        return targets;
    }

    function isQueryClientCandidate(obj) {
        return !!(obj &&
            typeof obj === 'object' &&
            typeof obj.removeQueries === 'function' &&
            typeof obj.invalidateQueries === 'function' &&
            typeof obj.getQueryCache === 'function');
    }

    function findJellyfinQueryClient() {
        try {
            var root = (document && document.getElementById && document.getElementById('reactRoot')) ||
                (document && document.body && document.body.firstElementChild);
            if (!root) {
                return null;
            }
            var fiber = null;
            var keys = Object.keys(root);
            for (var i = 0; i < keys.length; i++) {
                if (keys[i].indexOf('__reactContainer$') === 0 || keys[i].indexOf('__reactFiber$') === 0) {
                    fiber = root[keys[i]];
                    break;
                }
            }
            if (!fiber) {
                return null;
            }
            var queue = [fiber.current || fiber];
            var visited = 0;
            var maxNodes = 80;
            while (queue.length && visited < maxNodes) {
                var node = queue.shift();
                if (!node || typeof node !== 'object') {
                    continue;
                }
                visited++;
                var props = node.memoizedProps || node.pendingProps;
                if (props) {
                    if (isQueryClientCandidate(props.client)) {
                        return props.client;
                    }
                    if (isQueryClientCandidate(props.value)) {
                        return props.value;
                    }
                }
                if (node.child) {
                    queue.push(node.child);
                }
                if (node.sibling) {
                    queue.push(node.sibling);
                }
            }
        } catch (error) {
            // Ignore when React internals are unavailable.
        }
        return null;
    }

    function matchesHomeSurfaceQueryKey(queryKey, sectionKind) {
        if (!Array.isArray(queryKey)) {
            return false;
        }
        var targets = sectionKind === 'nextUp'
            ? ['NextUp', 'SuggestionSectionWithItems']
            : ['ResumeItems', 'SuggestionSectionWithItems'];
        for (var i = 0; i < queryKey.length; i++) {
            if (typeof queryKey[i] === 'string' && targets.indexOf(queryKey[i]) !== -1) {
                return true;
            }
        }
        return false;
    }

    // Jellyfin 12.x persists TanStack Query's 60-second staleTime cache to IndexedDB
    // (keyval-store/keyval/jellyfin-query-cache). Prune affected home rows immediately so
    // an instant browser refresh or SPA back-navigation fetches fresh filtered data.
    function pruneIndexedDbQueryCache(sectionKind) {
        try {
            var idb = (typeof window !== 'undefined' && window.indexedDB) ||
                (typeof indexedDB !== 'undefined' ? indexedDB : null);
            if (!idb || typeof idb.open !== 'function') {
                return Promise.resolve();
            }
            return new Promise(function (resolve) {
                var settled = false;
                var timer = setTimeout(function () {
                    done();
                }, 500);
                function done() {
                    if (settled) {
                        return;
                    }
                    settled = true;
                    clearTimeout(timer);
                    resolve();
                }

                var createdNew = false;
                var openReq;
                try {
                    openReq = idb.open('keyval-store');
                } catch (error) {
                    done();
                    return;
                }
                openReq.onupgradeneeded = function (event) {
                    // Do not create keyval-store on older Jellyfin Web builds that do not use it.
                    createdNew = true;
                    try {
                        if (event && event.target && event.target.transaction) {
                            event.target.transaction.abort();
                        }
                    } catch (e) {}
                };
                openReq.onerror = done;
                openReq.onblocked = done;
                openReq.onsuccess = function () {
                    var db = openReq.result;
                    if (createdNew || !db || !db.objectStoreNames || !db.objectStoreNames.contains('keyval')) {
                        if (db && typeof db.close === 'function') {
                            try { db.close(); } catch (e) {}
                        }
                        done();
                        return;
                    }
                    try {
                        var tx = db.transaction('keyval', 'readwrite');
                        var store = tx.objectStore('keyval');
                        var getReq = store.get('jellyfin-query-cache');
                        getReq.onsuccess = function () {
                            var record = getReq.result;
                            if (record && record.clientState && Array.isArray(record.clientState.queries)) {
                                var before = record.clientState.queries.length;
                                var filtered = record.clientState.queries.filter(function (entry) {
                                    return !(entry && matchesHomeSurfaceQueryKey(entry.queryKey, sectionKind));
                                });
                                if (filtered.length !== before) {
                                    record.clientState.queries = filtered;
                                    try {
                                        store.put(record, 'jellyfin-query-cache');
                                    } catch (e) {}
                                }
                            }
                        };
                        tx.oncomplete = function () {
                            try { db.close(); } catch (e) {}
                            done();
                        };
                        tx.onerror = tx.onabort = function () {
                            try { db.close(); } catch (e) {}
                            done();
                        };
                    } catch (error) {
                        try { db.close(); } catch (e) {}
                        done();
                    }
                };
            });
        } catch (error) {
            return Promise.resolve();
        }
    }

    function invalidateJellyfinHomeQueryCache(sectionKind) {
        try {
            var qc = findJellyfinQueryClient();
            if (qc) {
                qc.removeQueries({
                    predicate: function (query) {
                        return !!(query && matchesHomeSurfaceQueryKey(query.queryKey, sectionKind));
                    }
                });
            }
        } catch (error) {
            // Best-effort in-memory cache eviction.
        }
        return pruneIndexedDbQueryCache(sectionKind);
    }

    // Waits for server confirmation before hiding the card and showing the confirmation toast
    // so a failed request never claims the title was removed.
    function hideFromHomeSurface(apiClient, item, sourceCard, sectionKind, silent) {
        var isNextUp = sectionKind === 'nextUp';
        var surfaceLabel = isNextUp ? 'Next Up' : 'Continue Watching';
        var name = (item && item.Name) || 'This title';
        var url = isNextUp ? nextUpHideUrl(apiClient, item.Id) : continueWatchingHideUrl(apiClient, item.Id);
        return Promise.resolve(sendJson(apiClient, 'POST', url, {})).then(function () {
            hideStockSectionCard(item.Id, sourceCard, sectionKind);
            if (!isNextUp && typeof removeFromContinueWatchingRow === 'function') {
                removeFromContinueWatchingRow(apiClient, item.Id);
            }
            return invalidateJellyfinHomeQueryCache(sectionKind).then(function () {
                if (!silent) {
                    showToast('Removed ' + name + ' from ' + surfaceLabel + '.');
                }
                return true;
            });
        }, function (error) {
            console.warn('Mediarow could not remove from ' + surfaceLabel, error);
            if (!silent) {
                showToast('Could not remove ' + name + ' from ' + surfaceLabel + '. Try again.');
            }
            return false;
        });
    }

    function escapeHtmlAttr(value) {
        return String(value || '')
            .replace(/&/g, '&amp;')
            .replace(/"/g, '&quot;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;');
    }

    function isJellyfinEnhancedHandlingHomeRemoval(scroller) {
        var je = window && window.JellyfinEnhanced;
        if (je && je.currentSettings && je.currentSettings.removeContinueWatchingEnabled === true) {
            return true;
        }
        if (scroller && scroller.querySelector &&
            scroller.querySelector('[data-id="remove-continue-watching"], [data-id="je-multiselect-remove"]')) {
            return true;
        }
        return false;
    }

    // Safely dismisses an open action sheet via dialog.close() / Escape without ever yanking
    // .dialogContainer out of the DOM (which would orphan .dialogBackdropOpened and freeze all clicks).
    function closeActionSheetIfOpen(sheet) {
        if (!sheet || !isAttached(sheet)) {
            return;
        }
        try {
            if (typeof sheet.close === 'function' && sheet.open) {
                sheet.close();
                return;
            }
            if (document && document.querySelectorAll) {
                var openDialogs = Array.prototype.slice.call(document.querySelectorAll('dialog[open]'));
                for (var i = 0; i < openDialogs.length; i++) {
                    if (typeof openDialogs[i].close === 'function') {
                        openDialogs[i].close();
                        return;
                    }
                }
            }
            var closeButton = sheet.querySelector ? sheet.querySelector('.btnCloseActionSheet') : null;
            if (closeButton && typeof closeButton.click === 'function') {
                closeButton.click();
                return;
            }
            if (typeof sheet.dispatchEvent === 'function' && typeof KeyboardEvent === 'function') {
                sheet.dispatchEvent(new KeyboardEvent('keydown', {
                    key: 'Escape',
                    code: 'Escape',
                    keyCode: 27,
                    which: 27,
                    bubbles: true,
                    cancelable: true
                }));
            }
        } catch (error) {
            // Leave Jellyfin's dialog manager in control rather than stranding its backdrop.
        }
    }

    function createActionSheetRemoveItem(label, actionId, dataId, itemId, sectionKind, sampleItem, onClick) {
        var baseClass = (sampleItem && sampleItem.className)
            ? String(sampleItem.className).replace(/\bselected\b/g, '').replace(/\s+/g, ' ').trim()
            : 'listItem listItem-button actionSheetMenuItem emby-button';
        baseClass = baseClass || 'listItem listItem-button actionSheetMenuItem emby-button';

        // Parse via innerHTML when supported so Jellyfin's customized built-in <button is="emby-button">
        // upgrades natively with ripple; fall back to createElement in minimal test DOMs.
        var button = null;
        var tmp = document.createElement('div');
        if (tmp && typeof tmp.innerHTML !== 'undefined') {
            try {
                tmp.innerHTML =
                    '<button is="emby-button" type="button" class="' + escapeHtmlAttr(baseClass) + '" data-id="' + escapeHtmlAttr(dataId) + '">' +
                    '<span class="actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons remove_circle_outline" aria-hidden="true"></span>' +
                    '<div class="listItemBody actionsheetListItemBody"><div class="listItemBodyText actionSheetItemText"></div></div>' +
                    '</button>';
                button = tmp.firstElementChild || null;
            } catch (error) {
                button = null;
            }
        }

        if (button) {
            var parsedText = button.querySelector ? button.querySelector('.actionSheetItemText') : null;
            if (parsedText) {
                parsedText.textContent = label;
            }
        } else {
            button = document.createElement('button');
            button.type = 'button';
            button.setAttribute('is', 'emby-button');
            button.className = baseClass;
            button.setAttribute('data-id', dataId);

            var icon = document.createElement('span');
            icon.className = 'actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons remove_circle_outline';
            icon.setAttribute('aria-hidden', 'true');
            button.appendChild(icon);

            var body = document.createElement('div');
            body.className = 'listItemBody actionsheetListItemBody';
            var text = document.createElement('div');
            text.className = 'listItemBodyText actionSheetItemText';
            text.textContent = label;
            body.appendChild(text);
            button.appendChild(body);
        }

        button.setAttribute('data-mediarow-action', actionId);
        if (itemId) {
            button.setAttribute('data-mediarow-item-id', itemId);
        }
        if (sectionKind) {
            button.setAttribute('data-mediarow-surface', sectionKind);
        }

        button.addEventListener('click', function (event) {
            onClick(event);
        });
        return button;
    }

    function collectSelectedRemovableCards() {
        if (!document || !document.querySelectorAll) {
            return [];
        }
        var checks = Array.prototype.slice.call(document.querySelectorAll('.chkItemSelect'));
        var targets = [];
        var seen = {};
        for (var i = 0; i < checks.length; i++) {
            var chk = checks[i];
            if (!chk || !chk.checked) {
                continue;
            }
            var card = findCardForElement(chk);
            var itemId = extractCardItemId(card);
            if (!itemId || seen[itemId]) {
                continue;
            }
            var sectionKind = classifyCardSection(card);
            if (sectionKind === 'continueWatching' || sectionKind === 'nextUp') {
                seen[itemId] = true;
                targets.push({
                    itemId: itemId,
                    sectionKind: sectionKind,
                    card: card,
                    name: extractCardTitle(card) || 'This title'
                });
            }
        }
        return targets;
    }

    function exitSelectionMode() {
        try {
            var closeBtn = document && document.querySelector ? document.querySelector('.btnCloseSelectionPanel') : null;
            if (closeBtn && typeof closeBtn.click === 'function') {
                closeBtn.click();
            }
        } catch (error) {
            // Best effort only.
        }
    }

    var activeMultiRemoveClose = null;

    function confirmMultiRemove(targets) {
        return new Promise(function (resolve) {
            if (activeMultiRemoveClose) {
                activeMultiRemoveClose(false);
            }
            if (!document || !document.body) {
                resolve(true);
                return;
            }

            var overlay = document.createElement('div');
            overlay.className = 'mediarowMultiRemoveConfirm';
            overlay.style.cssText = 'position:fixed;inset:0;z-index:1000001;background:rgba(0,0,0,0.75);display:flex;align-items:center;justify-content:center;padding:16px;';

            var dialog = document.createElement('div');
            dialog.style.cssText = 'background:#1b1b1f;border:1px solid rgba(255,255,255,0.14);border-radius:10px;padding:22px;max-width:440px;width:100%;color:#fff;max-height:80vh;display:flex;flex-direction:column;';

            var title = document.createElement('h3');
            title.textContent = 'Remove ' + targets.length + ' items from Home?';
            title.style.cssText = 'margin:0 0 14px 0;font-size:18px;font-weight:600;';
            dialog.appendChild(title);

            var list = document.createElement('div');
            list.style.cssText = 'display:flex;flex-direction:column;gap:8px;margin:0 0 18px 0;overflow-y:auto;';
            for (var i = 0; i < targets.length; i++) {
                var row = document.createElement('div');
                row.style.cssText = 'display:flex;justify-content:space-between;align-items:center;gap:12px;font-size:14px;padding:8px 10px;background:rgba(255,255,255,0.06);border-radius:6px;';
                var nameSpan = document.createElement('span');
                nameSpan.textContent = targets[i].name;
                nameSpan.style.cssText = 'overflow:hidden;text-overflow:ellipsis;white-space:nowrap;';
                var badge = document.createElement('span');
                badge.textContent = targets[i].sectionKind === 'nextUp' ? 'Next Up' : 'Continue Watching';
                badge.style.cssText = 'flex:0 0 auto;font-size:12px;color:rgba(255,255,255,0.7);background:rgba(255,255,255,0.08);padding:2px 8px;border-radius:10px;white-space:nowrap;';
                row.appendChild(nameSpan);
                row.appendChild(badge);
                list.appendChild(row);
            }
            dialog.appendChild(list);

            var buttons = document.createElement('div');
            buttons.style.cssText = 'display:flex;justify-content:flex-end;gap:10px;';
            var cancelBtn = document.createElement('button');
            cancelBtn.type = 'button';
            cancelBtn.className = 'emby-button mediarowMultiRemoveCancel';
            cancelBtn.textContent = 'Cancel';
            cancelBtn.style.cssText = 'background:rgba(255,255,255,0.12);border:none;color:#fff;padding:8px 18px;border-radius:6px;cursor:pointer;';
            var okBtn = document.createElement('button');
            okBtn.type = 'button';
            okBtn.className = 'emby-button mediarowMultiRemoveOk';
            okBtn.textContent = 'Remove';
            okBtn.style.cssText = 'background:#c93b3b;border:none;color:#fff;padding:8px 18px;border-radius:6px;cursor:pointer;font-weight:600;';
            buttons.appendChild(cancelBtn);
            buttons.appendChild(okBtn);
            dialog.appendChild(buttons);

            function close(result) {
                if (activeMultiRemoveClose === close) {
                    activeMultiRemoveClose = null;
                }
                if (overlay.parentNode) {
                    overlay.parentNode.removeChild(overlay);
                }
                if (document.removeEventListener) {
                    document.removeEventListener('keydown', onKeyDown);
                }
                resolve(result);
            }

            function onKeyDown(event) {
                if (event && event.key === 'Escape') {
                    close(false);
                }
            }

            activeMultiRemoveClose = close;
            cancelBtn.addEventListener('click', function () { close(false); });
            okBtn.addEventListener('click', function () { close(true); });
            overlay.addEventListener('click', function (event) {
                if (event && event.target === overlay) {
                    close(false);
                }
            });
            if (document.addEventListener) {
                document.addEventListener('keydown', onKeyDown);
            }

            overlay.appendChild(dialog);
            document.body.appendChild(overlay);
            if (typeof okBtn.focus === 'function') {
                okBtn.focus();
            }
        });
    }

    function performMultiRemove(apiClient, targets) {
        var removedTargets = [];
        var chain = Promise.resolve();
        targets.forEach(function (target) {
            chain = chain.then(function () {
                return hideFromHomeSurface(apiClient, { Id: target.itemId, Name: target.name }, target.card, target.sectionKind, true)
                    .then(function (ok) {
                        if (ok) {
                            removedTargets.push(target);
                        }
                    });
            });
        });
        return chain.then(function () {
            if (removedTargets.length > 0) {
                exitSelectionMode();
                showToast(removedTargets.length === 1
                    ? 'Removed ' + removedTargets[0].name + ' from ' + (removedTargets[0].sectionKind === 'nextUp' ? 'Next Up' : 'Continue Watching') + '.'
                    : 'Removed ' + removedTargets.length + ' items.');
            } else {
                showToast('Could not remove selected items. Try again.');
            }
            return removedTargets.length;
        });
    }

    function fitActionSheetWidth(sheet) {
        try {
            if (!sheet || !sheet.style || !document || !document.documentElement) {
                return;
            }
            var viewportWidth = document.documentElement.clientWidth || (window && window.innerWidth) || 0;
            if (!viewportWidth) {
                return;
            }
            var left = parseFloat(sheet.style.left);
            if (!isFinite(left)) {
                return;
            }
            var width = sheet.offsetWidth || 0;
            if (width > 0 && width <= viewportWidth - 20 && (left + width) > (viewportWidth - 10)) {
                sheet.style.left = Math.max(10, viewportWidth - width - 10) + 'px';
            }
        } catch (error) {
            // Preserve Jellyfin Web's default positioning if layout metrics are unavailable.
        }
    }

    function isActionSheetVisible(sheet, scroller) {
        if (!sheet) {
            return false;
        }
        if (sheet.classList && sheet.classList.contains('hide')) {
            return false;
        }
        if (sheet.style && (sheet.style.display === 'none' || sheet.style.visibility === 'hidden')) {
            return false;
        }
        if (window && typeof window.getComputedStyle === 'function') {
            try {
                var computed = window.getComputedStyle(sheet);
                if (computed && (computed.display === 'none' || computed.visibility === 'hidden')) {
                    return false;
                }
            } catch (error) {
                // Ignore computed style errors in non-standard DOM environments.
            }
        }
        if (scroller && scroller !== sheet && typeof scroller.offsetParent !== 'undefined') {
            return scroller.offsetParent !== null;
        }
        if (typeof sheet.offsetParent !== 'undefined' && sheet.offsetParent === null) {
            if (window && typeof window.getComputedStyle === 'function') {
                try {
                    var sheetStyle = window.getComputedStyle(sheet);
                    if (sheetStyle && sheetStyle.position === 'fixed') {
                        return true;
                    }
                } catch (error) {
                    // Fall through to hidden verdict.
                }
            }
            return false;
        }
        return true;
    }

    function getActiveActionSheet() {
        if (!document || !document.querySelectorAll) {
            return null;
        }
        var sheets = Array.prototype.slice.call(document.querySelectorAll('.actionSheet, [role="menu"]'));
        if (!sheets.length) {
            return null;
        }
        for (var i = sheets.length - 1; i >= 0; i--) {
            var candidate = sheets[i];
            if (!candidate) {
                continue;
            }
            var candidateScroller = candidate.querySelector
                ? (candidate.querySelector('.actionSheetScroller') || candidate.querySelector('.actionSheetContent') || candidate)
                : candidate;
            if (isActionSheetVisible(candidate, candidateScroller)) {
                return candidate;
            }
        }
        return null;
    }

    function watchContinueWatchingActionSheet() {
        var MENU_CONTEXT_TTL_MS = 15000;
        var pendingMenuContext = null;
        var hasInjectedMenuItem = false;
        var rafScheduled = false;

        function captureFromCard(card) {
            var sectionKind = classifyCardSection(card);
            var itemId = extractCardItemId(card);
            if (!itemId) {
                pendingMenuContext = null;
                return;
            }
            var mediarowRow = findAncestor(card, 'mediarowHomeRow');
            pendingMenuContext = {
                itemId: itemId,
                name: extractCardTitle(card),
                card: card,
                isMediarowVirtualRow: !!(mediarowRow && mediarowRow.getAttribute && mediarowRow.getAttribute('data-mediarow-section') === 'Mediarow_ContinueWatching'),
                sectionKind: (sectionKind === 'continueWatching' || sectionKind === 'nextUp') ? sectionKind : null,
                capturedAt: Date.now()
            };
        }

        function scheduleRafEnhance() {
            if (rafScheduled) {
                return;
            }
            if (window && typeof window.requestAnimationFrame === 'function') {
                rafScheduled = true;
                window.requestAnimationFrame(function () {
                    rafScheduled = false;
                    enhanceOpenActionSheets();
                });
            } else {
                enhanceOpenActionSheets();
            }
        }

        function scheduleEnhanceChecks() {
            scheduleRafEnhance();
            setTimeout(enhanceOpenActionSheets, 60);
            setTimeout(enhanceOpenActionSheets, 250);
        }

        function removeExistingInjectedButtons(scroller) {
            if (!scroller || !scroller.querySelectorAll) {
                return;
            }
            var existingButtons = Array.prototype.slice.call(
                scroller.querySelectorAll('[data-mediarow-action="remove-continue-watching"], [data-mediarow-action="remove-next-up"], [data-mediarow-action="multiselect-remove"]')
            );
            existingButtons.forEach(function (button) {
                if (button && button.parentNode) {
                    button.parentNode.removeChild(button);
                }
            });
            hasInjectedMenuItem = false;
        }

        function multiSelectRemoveLabel(targets) {
            var hasCw = false;
            var hasNextUp = false;
            for (var i = 0; i < targets.length; i++) {
                if (targets[i].sectionKind === 'nextUp') {
                    hasNextUp = true;
                } else {
                    hasCw = true;
                }
            }
            if (hasCw && !hasNextUp) {
                return 'Remove from Continue Watching';
            }
            if (hasNextUp && !hasCw) {
                return 'Remove from Next Up';
            }
            return 'Remove from Home';
        }

        function enhanceMultiSelectSheet(sheet, scroller) {
            var singleExisting = scroller.querySelector(
                '[data-mediarow-action="remove-continue-watching"], [data-mediarow-action="remove-next-up"]'
            );
            if (singleExisting && singleExisting.parentNode) {
                singleExisting.parentNode.removeChild(singleExisting);
            }

            if (isJellyfinEnhancedHandlingHomeRemoval(scroller)) {
                removeExistingInjectedButtons(scroller);
                return false;
            }

            var targets = collectSelectedRemovableCards();
            if (!targets.length) {
                removeExistingInjectedButtons(scroller);
                return false;
            }

            var apiClient = getApiClient();
            if (!apiClient || !getUserId(apiClient)) {
                return false;
            }

            var existingMulti = scroller.querySelector('[data-mediarow-action="multiselect-remove"]');
            if (existingMulti) {
                var existingText = existingMulti.querySelector ? existingMulti.querySelector('.actionSheetItemText') : null;
                var updatedLabel = multiSelectRemoveLabel(targets);
                if (existingText && existingText.textContent !== updatedLabel) {
                    existingText.textContent = updatedLabel;
                    fitActionSheetWidth(sheet);
                }
                return true;
            }

            var sampleItem = scroller.querySelector('.actionSheetMenuItem, [role="menuitem"]');
            if (!sampleItem) {
                return false;
            }

            var multiBtn = createActionSheetRemoveItem(
                multiSelectRemoveLabel(targets),
                'multiselect-remove',
                'mediarow-multiselect-remove',
                '',
                '',
                sampleItem,
                function (event) {
                    var current = collectSelectedRemovableCards();
                    if (!current.length) {
                        exitSelectionMode();
                        return;
                    }
                    if (current.length > 1) {
                        if (event && typeof event.preventDefault === 'function') {
                            event.preventDefault();
                        }
                        if (event && typeof event.stopPropagation === 'function') {
                            event.stopPropagation();
                        }
                        closeActionSheetIfOpen(sheet);
                        confirmMultiRemove(current).then(function (confirmed) {
                            if (confirmed) {
                                performMultiRemove(apiClient, current);
                            }
                        });
                        return;
                    }
                    // Single item: let jellyfin-web's native actionSheet click handler close the sheet and backdrop.
                    performMultiRemove(apiClient, current);
                }
            );

            var anchor = scroller.querySelector('[data-id="refresh"], [data-id="markunplayed"], [data-id="markplayed"]');
            if (anchor && anchor.parentNode) {
                if (anchor.nextSibling) {
                    anchor.parentNode.insertBefore(multiBtn, anchor.nextSibling);
                } else {
                    anchor.parentNode.appendChild(multiBtn);
                }
            } else {
                scroller.appendChild(multiBtn);
            }
            fitActionSheetWidth(sheet);
            hasInjectedMenuItem = true;
            return true;
        }

        function enhanceOpenActionSheets() {
            var sheet = getActiveActionSheet();
            if (!sheet) {
                return false;
            }
            var scroller = sheet.querySelector
                ? (sheet.querySelector('.actionSheetScroller') || sheet.querySelector('.actionSheetContent') || sheet)
                : sheet;
            if (!scroller || !scroller.querySelector) {
                return false;
            }

            // Touch / long-press multi-select sheet exposes Select All.
            if (scroller.querySelector('[data-id="selectall"]')) {
                return enhanceMultiSelectSheet(sheet, scroller);
            }

            var mediaItemAction = scroller.querySelector(
                '[data-id="playallfromhere"], [data-id="resume"], [data-id="play"], [data-id="delete"]'
            );
            if (!mediaItemAction) {
                // Non-item sheet (sort menu, subtitle/audio picker, etc.): remove any leaked button.
                removeExistingInjectedButtons(scroller);
                return false;
            }

            if (!pendingMenuContext) {
                // If Jellyfin Enhanced injected its own button after ours, strip ours to avoid duplicates.
                if (hasInjectedMenuItem && isJellyfinEnhancedHandlingHomeRemoval(scroller)) {
                    var injected = scroller.querySelector('[data-mediarow-action="remove-continue-watching"], [data-mediarow-action="remove-next-up"]');
                    if (injected && injected.getAttribute && injected.getAttribute('data-mediarow-virtual') !== 'true') {
                        removeExistingInjectedButtons(scroller);
                    }
                }
                return false;
            }
            if ((Date.now() - pendingMenuContext.capturedAt) > MENU_CONTEXT_TTL_MS) {
                pendingMenuContext = null;
                return false;
            }

            var ctx = pendingMenuContext;
            if (!ctx.sectionKind) {
                // User opened a menu on a normal library card; clear any stale button from a reused sheet.
                removeExistingInjectedButtons(scroller);
                pendingMenuContext = null;
                return false;
            }

            // Let Jellyfin Enhanced own native home removal when it is enabled (keep Mediarow's own virtual row).
            if (!ctx.isMediarowVirtualRow && isJellyfinEnhancedHandlingHomeRemoval(scroller)) {
                removeExistingInjectedButtons(scroller);
                pendingMenuContext = null;
                return false;
            }

            var apiClient = getApiClient();
            if (!apiClient || !getUserId(apiClient)) {
                pendingMenuContext = null;
                return false;
            }

            var existing = scroller.querySelector(
                '[data-mediarow-action="remove-continue-watching"], [data-mediarow-action="remove-next-up"]'
            );
            if (existing) {
                if (existing.getAttribute &&
                    existing.getAttribute('data-mediarow-item-id') === ctx.itemId &&
                    existing.getAttribute('data-mediarow-surface') === ctx.sectionKind) {
                    pendingMenuContext = null;
                    return true;
                }
                removeExistingInjectedButtons(scroller);
            }

            var sampleItem = scroller.querySelector('.actionSheetMenuItem, [role="menuitem"]');
            if (!sampleItem) {
                return false;
            }

            pendingMenuContext = null;
            var sheetTitle = sheet.querySelector ? sheet.querySelector('.actionSheetTitle') : null;
            var displayName = ctx.name || (sheetTitle && sheetTitle.textContent ? String(sheetTitle.textContent).trim() : '') || 'This title';

            var isNextUp = ctx.sectionKind === 'nextUp';
            var label = isNextUp ? 'Remove from Next Up' : 'Remove from Continue Watching';
            var actionAttr = isNextUp ? 'remove-next-up' : 'remove-continue-watching';
            var dataId = isNextUp ? 'mediarow-remove-next-up' : 'mediarow-remove-continue-watching';

            var menuItem = createActionSheetRemoveItem(label, actionAttr, dataId, ctx.itemId, ctx.sectionKind, sampleItem, function () {
                // Let jellyfin-web's native .actionSheetMenuItem click handler close both the sheet and its backdrop.
                hideFromHomeSurface(apiClient, { Id: ctx.itemId, Name: displayName }, ctx.card, ctx.sectionKind);
            });
            if (ctx.isMediarowVirtualRow) {
                menuItem.setAttribute('data-mediarow-virtual', 'true');
            }

            var deleteItem = scroller.querySelector('.actionSheetMenuItem[data-id="delete"], [role="menuitem"][data-id="delete"]');
            if (deleteItem && deleteItem.parentNode) {
                deleteItem.parentNode.insertBefore(menuItem, deleteItem);
            } else if (sampleItem && sampleItem.parentNode) {
                sampleItem.parentNode.appendChild(menuItem);
            } else {
                scroller.appendChild(menuItem);
            }
            fitActionSheetWidth(sheet);
            hasInjectedMenuItem = true;
            return true;
        }

        function isInsideOpenMenu(element) {
            if (findAncestor(element, 'actionSheet')) {
                return true;
            }
            while (element && element.getAttribute) {
                if (element.getAttribute('role') === 'menu') {
                    return true;
                }
                element = element.parentNode;
            }
            return false;
        }

        if (document && document.addEventListener) {
            document.addEventListener('mousedown', function (event) {
                if (!event || isInsideOpenMenu(event.target)) {
                    return;
                }
                var card = findCardForElement(event.target);
                if (card && findMenuTriggerTarget(event.target, card.parentNode)) {
                    captureFromCard(card);
                }
            }, true);

            document.addEventListener('pointerdown', function (event) {
                if (!event || isInsideOpenMenu(event.target)) {
                    return;
                }
                var card = findCardForElement(event.target);
                if (card && (event.pointerType === 'touch' || findMenuTriggerTarget(event.target, card.parentNode))) {
                    captureFromCard(card);
                }
            }, true);

            document.addEventListener('click', function (event) {
                if (isInsideOpenMenu(event.target)) {
                    return;
                }
                var card = findCardForElement(event.target);
                if (card && findMenuTriggerTarget(event.target, card.parentNode)) {
                    captureFromCard(card);
                    scheduleEnhanceChecks();
                } else {
                    pendingMenuContext = null;
                }
            }, true);

            document.addEventListener('contextmenu', function (event) {
                var card = findCardForElement(event.target);
                if (card) {
                    captureFromCard(card);
                    scheduleEnhanceChecks();
                } else {
                    pendingMenuContext = null;
                }
            }, true);
        }

        if (window && window.MutationObserver && (document.documentElement || document.body)) {
            var sheetObserver = new window.MutationObserver(function () {
                if (!pendingMenuContext && !hasInjectedMenuItem &&
                    !(document.querySelector && document.querySelector('.chkItemSelect'))) {
                    return;
                }
                scheduleRafEnhance();
            });
            sheetObserver.observe(document.documentElement || document.body, {
                childList: true,
                subtree: true,
                attributes: true,
                attributeFilter: ['class']
            });
        }

        primeHomeSectionPrefs();

        return {
            enhanceOpenActionSheets: enhanceOpenActionSheets
        };
    }

    try {
        watchContinueWatchingActionSheet();
    } catch (error) {
        console.debug('Mediarow: Continue Watching menu integration unavailable', error);
    }
}());
