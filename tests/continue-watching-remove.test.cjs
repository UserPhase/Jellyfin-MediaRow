const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '..', 'Jellyfin.Plugin.Mediarow',
    'Web', 'mediarow-home.js'), 'utf8');
const slice = (start, end) => source.slice(source.indexOf('    function ' + start + '('),
    source.indexOf(end));

function createRemoveHarness(deleteOutcome) {
    const calls = [];
    const toasts = [];
    const removedRows = [];
    let refreshes = 0;
    const context = vm.createContext({
        Promise,
        console: { warn() {} },
        getUserId: () => 'user-a',
        escapeAttrSelector: value => String(value),
        removeFromContinueWatchingRow: (_api, id) => removedRows.push(id),
        showToast: (message, label, action) => toasts.push({ message, label, action }),
        refreshHome: () => { refreshes++; },
        sendJson: (_api, method, url) => {
            calls.push(method + ' ' + url);
            return deleteOutcome === 'fail' ? Promise.reject(new Error('offline')) : Promise.resolve(null);
        }
    });
    vm.runInContext(
        slice('continueWatchingUrl', '    // Removes a title only from the Continue Watching row') +
        slice('removeFromContinueWatching', '    function dismissTitle('),
        context);
    const api = { getUrl: url => '/' + url };
    return {
        calls, toasts, removedRows,
        refreshes: () => refreshes,
        remove: () => context.removeFromContinueWatching(api, { Id: 'title-42', Name: 'Heat' })
    };
}

test('Remove from Continue Watching removes optimistically and calls user-scoped DELETE', async () => {
    const harness = createRemoveHarness('ok');
    const result = await harness.remove();
    assert.equal(result, true);
    assert.deepEqual(harness.removedRows, ['title-42']);
    assert.deepEqual(harness.calls, ['DELETE /Mediarow/Home/ContinueWatching/title-42?userId=user-a']);
    assert.match(harness.toasts[0].message, /Removed Heat from Continue Watching/);
    assert.equal(harness.refreshes(), 0);
});

test('Failed Continue Watching removal shows error toast and refreshes Home', async () => {
    const harness = createRemoveHarness('fail');
    const result = await harness.remove();
    assert.equal(result, false);
    assert.deepEqual(harness.removedRows, ['title-42']);
    assert.deepEqual(harness.calls, ['DELETE /Mediarow/Home/ContinueWatching/title-42?userId=user-a']);
    assert.ok(harness.toasts.some(toast => /Could not remove Heat from Continue Watching/.test(toast.message)));
    assert.equal(harness.refreshes(), 1);
});

test('removeFromContinueWatchingRow only mutates the Continue Watching row and leaves discovery rows intact', () => {
    const replaced = [];
    const removedNodes = [];
    const cwRow = {
        mediarowSection: { Id: 'Mediarow_ContinueWatching', DisplayTitle: 'Continue Watching' },
        mediarowItems: [{ Id: 'item-1', Name: 'Movie 1' }, { Id: 'item-2', Name: 'Movie 2' }],
        querySelector: sel => sel.includes('item-1') ? {} : null,
        parentNode: {
            replaceChild: (next, prev) => replaced.push({ next, prev }),
            removeChild: node => removedNodes.push(node)
        }
    };
    const singleItemCwRow = {
        mediarowSection: { Id: 'Mediarow_ContinueWatching', DisplayTitle: 'Continue Watching' },
        mediarowItems: [{ Id: 'item-only', Name: 'Only Movie' }],
        querySelector: sel => sel.includes('item-only') ? {} : null,
        parentNode: {
            replaceChild: (next, prev) => replaced.push({ next, prev }),
            removeChild: node => removedNodes.push(node)
        }
    };
    const selectorsQueried = [];
    const context = vm.createContext({
        escapeAttrSelector: value => String(value),
        document: {
            querySelectorAll: selector => {
                selectorsQueried.push(selector);
                return [cwRow, singleItemCwRow];
            }
        },
        createRow: (_api, section, result) => result.Items.length > 0 ? { section, items: result.Items } : null
    });
    vm.runInContext(slice('removeFromContinueWatchingRow', '    function removeFromContinueWatching('), context);

    context.removeFromContinueWatchingRow({}, 'item-1');
    assert.deepEqual(selectorsQueried, ['.mediarowHomeRow[data-mediarow-section="Mediarow_ContinueWatching"]']);
    assert.equal(replaced.length, 1);
    assert.deepEqual(replaced[0].next.items.map(i => i.Id), ['item-2']);
    assert.equal(removedNodes.length, 0);

    context.removeFromContinueWatchingRow({}, 'item-only');
    assert.equal(removedNodes.length, 1);
    assert.equal(removedNodes[0], singleItemCwRow);
});

test('createRow uses continueWatching card action only for Mediarow_ContinueWatching', () => {
    assert.match(source, /section\.Id === 'Mediarow_ContinueWatching' \? 'continueWatching' : 'dismiss'/);
    assert.match(source, /data-mediarow-action', 'remove-continue-watching'/);
    assert.match(source, /Remove from Continue Watching/);
});

function createFakeDom() {
    class ClassList {
        constructor(el) { this.el = el; }
        _parts() { return String(this.el.className || '').trim().split(/\s+/).filter(Boolean); }
        contains(name) { return this._parts().includes(name); }
        add(name) {
            const parts = this._parts();
            if (!parts.includes(name)) { parts.push(name); this.el.className = parts.join(' '); }
        }
        remove(name) {
            this.el.className = this._parts().filter(p => p !== name).join(' ');
        }
    }

    class FakeElement {
        constructor(tag, className = '', attrs = {}, text = '') {
            this.tagName = String(tag || 'DIV').toUpperCase();
            this.className = className;
            this.classList = new ClassList(this);
            this.attrs = { ...attrs };
            this.textContent = text;
            this.style = {};
            this.children = [];
            this.parentNode = null;
            this.listeners = {};
        }
        get isConnected() {
            let cur = this;
            while (cur) {
                if (cur === doc.body || cur === doc.documentElement) return true;
                cur = cur.parentNode;
            }
            return false;
        }
        get nextSibling() {
            if (!this.parentNode) return null;
            const idx = this.parentNode.children.indexOf(this);
            return idx >= 0 && idx + 1 < this.parentNode.children.length ? this.parentNode.children[idx + 1] : null;
        }
        getAttribute(name) { return Object.prototype.hasOwnProperty.call(this.attrs, name) ? this.attrs[name] : null; }
        setAttribute(name, value) { this.attrs[name] = String(value); }
        appendChild(child) {
            if (child.parentNode) child.parentNode.removeChild(child);
            child.parentNode = this;
            this.children.push(child);
            return child;
        }
        insertBefore(child, ref) {
            if (child.parentNode) child.parentNode.removeChild(child);
            child.parentNode = this;
            const idx = ref ? this.children.indexOf(ref) : -1;
            if (idx === -1) this.children.push(child);
            else this.children.splice(idx, 0, child);
            return child;
        }
        removeChild(child) {
            const idx = this.children.indexOf(child);
            if (idx !== -1) {
                this.children.splice(idx, 1);
                child.parentNode = null;
            }
            return child;
        }
        addEventListener(type, fn) {
            (this.listeners[type] ||= []).push(fn);
        }
        dispatch(type, event = {}) {
            event.target = event.target || this;
            event.preventDefault = event.preventDefault || (() => {});
            event.stopPropagation = event.stopPropagation || (() => { event._stopped = true; });
            let cur = this;
            while (cur && !event._stopped) {
                for (const fn of (cur.listeners[type] || [])) fn(event);
                cur = cur.parentNode;
            }
        }
        click() { this.dispatch('click', {}); }
        _matchesSimple(selector) {
            const s = selector.trim();
            if (s === '.actionSheet') return this.classList.contains('actionSheet');
            if (s === '[role="menu"]') return this.getAttribute('role') === 'menu';
            if (s === '.actionSheetScroller') return this.classList.contains('actionSheetScroller');
            if (s === '.actionSheetContent') return this.classList.contains('actionSheetContent');
            if (s === '.actionSheetTitle') return this.classList.contains('actionSheetTitle');
            if (s === '.actionSheetItemText') return this.classList.contains('actionSheetItemText');
            if (s === '.actionSheetMenuItem') return this.classList.contains('actionSheetMenuItem');
            if (s === '[role="menuitem"]') return this.getAttribute('role') === 'menuitem';
            if (s === '.actionSheetMenuItem[data-id="delete"]') return this.classList.contains('actionSheetMenuItem') && this.getAttribute('data-id') === 'delete';
            if (s === '[role="menuitem"][data-id="delete"]') return this.getAttribute('role') === 'menuitem' && this.getAttribute('data-id') === 'delete';
            if (s === '[data-id="playallfromhere"]') return this.getAttribute('data-id') === 'playallfromhere';
            if (s === '[data-id="resume"]') return this.getAttribute('data-id') === 'resume';
            if (s === '[data-id="play"]') return this.getAttribute('data-id') === 'play';
            if (s === '[data-id="delete"]') return this.getAttribute('data-id') === 'delete';
            if (s === '[data-id="selectall"]') return this.getAttribute('data-id') === 'selectall';
            if (s === '[data-id="refresh"]') return this.getAttribute('data-id') === 'refresh';
            if (s === '[data-id="markunplayed"]') return this.getAttribute('data-id') === 'markunplayed';
            if (s === '[data-id="markplayed"]') return this.getAttribute('data-id') === 'markplayed';
            if (s === '[data-id="remove-continue-watching"]') return this.getAttribute('data-id') === 'remove-continue-watching';
            if (s === '[data-id="je-multiselect-remove"]') return this.getAttribute('data-id') === 'je-multiselect-remove';
            if (s === '[data-mediarow-action="remove-continue-watching"]') return this.getAttribute('data-mediarow-action') === 'remove-continue-watching';
            if (s === '[data-mediarow-action="remove-next-up"]') return this.getAttribute('data-mediarow-action') === 'remove-next-up';
            if (s === '[data-mediarow-action="multiselect-remove"]') return this.getAttribute('data-mediarow-action') === 'multiselect-remove';
            if (s === '.chkItemSelect') return this.classList.contains('chkItemSelect');
            if (s === '.btnCloseSelectionPanel') return this.classList.contains('btnCloseSelectionPanel');
            if (s === '.mediarowMultiRemoveConfirm') return this.classList.contains('mediarowMultiRemoveConfirm');
            if (s === '.mediarowMultiRemoveCancel') return this.classList.contains('mediarowMultiRemoveCancel');
            if (s === '.mediarowMultiRemoveOk') return this.classList.contains('mediarowMultiRemoveOk');
            if (s === '.section10') return this.classList.contains('section10');
            if (s === 'dialog[open]') return this.tagName === 'DIALOG' && this.open === true;
            if (s === '.sectionTitle') return this.classList.contains('sectionTitle');
            if (s === 'h2') return this.tagName === 'H2';
            if (s === '.headerText') return this.classList.contains('headerText');
            if (s === '.sectionTitle-sectionTitle') return this.classList.contains('sectionTitle-sectionTitle');
            if (s === '.itemProgressBar') return this.classList.contains('itemProgressBar');
            if (s === '.card') return this.classList.contains('card');
            if (s === '.btnCloseActionSheet') return this.classList.contains('btnCloseActionSheet');
            if (s === '.dialogBackdropOpened') return this.classList.contains('dialogBackdropOpened');
            if (s === '[data-id]') return this.getAttribute('data-id') !== null;
            if (s === '[data-itemid]') return this.getAttribute('data-itemid') !== null;
            if (s === 'a.sectionTitleTextButton') return this.tagName === 'A' && this.classList.contains('sectionTitleTextButton');
            if (s === '.sectionTitleContainer a[href]') return this.tagName === 'A' && this.getAttribute('href') !== null;
            if (s === '.cardText-first') return this.classList.contains('cardText-first');
            if (s === '.mediarowHomeCardTitle') return this.classList.contains('mediarowHomeCardTitle');
            if (s === '.cardText') return this.classList.contains('cardText');
            const directCardMatch = /^\.card\[data-(?:id|itemid)="(.+)"\]$/.exec(s);
            if (directCardMatch) {
                return this.classList.contains('card') &&
                    (this.getAttribute('data-id') === directCardMatch[1] || this.getAttribute('data-itemid') === directCardMatch[1]);
            }
            const cwCardMatch = /^\.verticalSection \.card\[data-id="(.+)"\]$/.exec(s);
            if (cwCardMatch) {
                let p = this.parentNode;
                let inSection = false;
                while (p) { if (p.classList.contains('verticalSection')) { inSection = true; break; } p = p.parentNode; }
                return inSection && this.classList.contains('card') && this.getAttribute('data-id') === cwCardMatch[1];
            }
            return false;
        }
        querySelectorAll(selector) {
            const parts = selector.split(',').map(p => p.trim());
            const out = [];
            const walk = node => {
                for (const child of node.children) {
                    if (parts.some(p => child._matchesSimple(p))) out.push(child);
                    walk(child);
                }
            };
            walk(this);
            return out;
        }
        querySelector(selector) { return this.querySelectorAll(selector)[0] || null; }
    }

    const docListeners = {};
    const doc = {
        documentElement: null,
        body: null,
        createElement: tag => new FakeElement(tag),
        addEventListener: (type, fn) => { (docListeners[type] ||= []).push(fn); },
        removeEventListener: (type, fn) => {
            if (!docListeners[type]) return;
            docListeners[type] = docListeners[type].filter(cb => cb !== fn);
        },
        emit: (type, event) => { for (const fn of (docListeners[type] || [])) fn(event); },
        querySelectorAll: selector => doc.body.querySelectorAll(selector),
        querySelector: selector => doc.body.querySelector(selector)
    };
    doc.documentElement = new FakeElement('html');
    doc.body = new FakeElement('body');
    doc.documentElement.appendChild(doc.body);
    return { doc, FakeElement };
}

function createActionSheetHarness(deleteOutcome = 'ok', options = {}) {
    const { doc, FakeElement } = createFakeDom();
    const observerCallbacks = [];
    const calls = [];
    const toasts = [];
    let homeRefreshes = 0;
    let rafCount = 0;
    const api = {
        getUrl: url => '/' + url,
        getCurrentUserId: () => 'user-a',
        ...(options.displayPrefs ? { getDisplayPreferences: () => Promise.resolve({ CustomPrefs: options.displayPrefs }) } : {})
    };

    class FakeMutationObserver {
        constructor(cb) { this.cb = cb; observerCallbacks.push(cb); }
        observe() {}
        disconnect() {}
    }

    const fakeWindow = {
        MutationObserver: FakeMutationObserver,
        ApiClient: api,
        requestAnimationFrame: fn => { rafCount++; fn(); },
        ...(options.jellyfinEnhanced ? { JellyfinEnhanced: options.jellyfinEnhanced } : {})
    };

    const context = vm.createContext({
        Promise,
        Date,
        setTimeout: fn => fn(),
        console: { warn() {}, debug() {} },
        document: doc,
        window: fakeWindow,
        getApiClient: () => api,
        getUserId: () => 'user-a',
        removeFromContinueWatchingRow: () => {},
        showToast: message => toasts.push(message),
        refreshHome: () => { homeRefreshes++; },
        sendJson: (_api, method, url) => {
            calls.push(method + ' ' + url);
            return deleteOutcome === 'fail' ? Promise.reject(new Error('network')) : Promise.resolve(null);
        }
    });

    const helperCode =
        source.slice(source.indexOf('    function isAttached('), source.indexOf('    function getApiClient(')) +
        slice('continueWatchingUrl', '    // Removes a title only from the Continue Watching row') +
        slice('removeFromContinueWatching', '    function dismissTitle(') +
        source.slice(source.indexOf('    function normalizeMenuText('), source.indexOf('    try {\r\n        watchContinueWatchingActionSheet(') !== -1
            ? source.indexOf('    try {\r\n        watchContinueWatchingActionSheet(')
            : source.indexOf('    try {\n        watchContinueWatchingActionSheet('));
    vm.runInContext(helperCode, context);
    const watcher = context.watchContinueWatchingActionSheet();

    function buildStockSection({ title, monitor, linkHref, sectionClass = 'verticalSection', cardId, cardTitle, posTicks }) {
        const section = new FakeElement('div', sectionClass);
        const header = new FakeElement('div', 'sectionTitleContainer');
        if (linkHref) {
            const link = new FakeElement('a', 'sectionTitleTextButton', { href: linkHref });
            link.appendChild(new FakeElement('h2', 'sectionTitle', {}, title));
            header.appendChild(link);
        } else {
            header.appendChild(new FakeElement('h2', 'sectionTitle', {}, title));
        }
        section.appendChild(header);
        const container = new FakeElement('div', 'itemsContainer', monitor ? { 'data-monitor': monitor } : {});
        const cardAttrs = { 'data-id': cardId };
        if (posTicks !== undefined) cardAttrs['data-positionticks'] = String(posTicks);
        const card = new FakeElement('div', 'card overflowBackdropCard', cardAttrs);
        card.appendChild(new FakeElement('div', 'cardText cardText-first', {}, cardTitle));
        if (posTicks > 0) card.appendChild(new FakeElement('div', 'itemProgressBar'));
        const menuBtn = new FakeElement('button', 'itemAction cardOverlayButton btnCardMenu', { 'data-action': 'menu' });
        card.appendChild(menuBtn);
        container.appendChild(card);
        section.appendChild(container);
        doc.body.appendChild(section);
        return { section, container, card, menuBtn };
    }

    function openStockActionSheet(sheetTitle) {
        const dialogContainer = new FakeElement('div', 'dialogContainer');
        const sheet = new FakeElement('div', 'focuscontainer dialog actionSheet opened');
        const content = new FakeElement('div', 'actionSheetContent');
        if (sheetTitle) content.appendChild(new FakeElement('h1', 'actionSheetTitle', {}, sheetTitle));
        const scroller = new FakeElement('div', 'actionSheetScroller');
        const playBtn = new FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'play' }, 'Play');
        const deleteBtn = new FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'delete' }, 'Delete');
        scroller.appendChild(playBtn);
        scroller.appendChild(deleteBtn);
        content.appendChild(scroller);
        sheet.appendChild(content);
        dialogContainer.appendChild(sheet);
        doc.body.appendChild(dialogContainer);
        let closedByJellyfin = false;
        sheet.addEventListener('click', e => {
            if (e.target && e.target.classList.contains('actionSheetMenuItem')) {
                closedByJellyfin = true;
                if (dialogContainer.parentNode) dialogContainer.parentNode.removeChild(dialogContainer);
            }
        });
        for (const cb of observerCallbacks) cb();
        return { dialogContainer, sheet, scroller, playBtn, deleteBtn, wasClosedByJellyfin: () => closedByJellyfin };
    }

    return {
        doc, FakeElement, fakeWindow, context, watcher, calls, toasts,
        homeRefreshes: () => homeRefreshes,
        rafCount: () => rafCount,
        buildStockSection, openStockActionSheet,
        triggerObserver: () => { for (const cb of observerCallbacks) cb(); }
    };
}

test('classifyCardSection distinguishes Continue Watching, Next Up, and normal library rows', () => {
    const h = createActionSheetHarness();
    const cwEn = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-1', cardTitle: 'Show', posTicks: 90000 });
    const cwLocalized = h.buildStockSection({ title: 'Weiterschauen', sectionClass: 'section1', monitor: 'videoplayback,markplayed', cardId: 'ep-2', cardTitle: 'Show', posTicks: 90000 });
    const nextUp = h.buildStockSection({ title: 'Next Up >', sectionClass: 'section2', monitor: 'videoplayback,markplayed', linkHref: '#/list?type=nextup', cardId: 'ep-3', cardTitle: 'Show' });
    const nextUpLocalized = h.buildStockSection({ title: 'Als Nächstes', monitor: 'videoplayback,markplayed', linkHref: '#/list?other=1', cardId: 'ep-4', cardTitle: 'Show' });
    const latest = h.buildStockSection({ title: 'Latest Movies', linkHref: '#/movies', cardId: 'mv-1', cardTitle: 'Movie', posTicks: 90000 });

    assert.equal(h.context.classifyCardSection(cwEn.card), 'continueWatching');
    assert.equal(h.context.classifyCardSection(cwLocalized.card), 'continueWatching');
    assert.equal(h.context.classifyCardSection(nextUp.card), 'nextUp');
    assert.equal(h.context.classifyCardSection(nextUpLocalized.card), 'nextUp');
    assert.equal(h.context.classifyCardSection(latest.card), null);
});

test('actionSheet injects Remove from Continue Watching once, calls DELETE, closes menu, and hides empty section without touching normal cards', async () => {
    const h = createActionSheetHarness('ok');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-42', cardTitle: 'Breaking Bad', posTicks: 500000 });
    const library = h.buildStockSection({ title: 'Latest TV Shows', linkHref: '#/tv', cardId: 'ep-42', cardTitle: 'Breaking Bad', posTicks: 500000 });

    // Trigger stock three-dot menu on Continue Watching card.
    h.doc.emit('click', { target: cw.menuBtn });
    const menu = h.openStockActionSheet('Breaking Bad - S1:E2');
    // Repeated observer fires must not duplicate the injected button.
    h.triggerObserver();

    const injected = menu.scroller.querySelectorAll('[data-mediarow-action="remove-continue-watching"]');
    assert.equal(injected.length, 1);
    const btn = injected[0];
    assert.equal(btn.getAttribute('is'), 'emby-button');
    assert.equal(btn.className, 'listItem listItem-button actionSheetMenuItem emby-button');
    assert.equal(btn.children[1].children[0].textContent, 'Remove from Continue Watching');
    // Placed right before Delete, leaving stock Play/Delete intact.
    assert.equal(menu.scroller.children[0], menu.playBtn);
    assert.equal(menu.scroller.children[1], btn);
    assert.equal(menu.scroller.children[2], menu.deleteBtn);

    // Clicking the injected item calls user-scoped POST Hide, closes actionSheet, hides CW card & empty CW section, and preserves library card.
    btn.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.deepEqual(h.calls, ['POST /Mediarow/Home/ContinueWatching/Hide/ep-42?userId=user-a']);
    assert.equal(menu.wasClosedByJellyfin(), true);
    assert.equal(menu.dialogContainer.parentNode, null);
    assert.equal(cw.card.style.display, 'none');
    assert.equal(cw.card.getAttribute('data-mediarow-hidden'), 'true');
    assert.equal(cw.section.style.display, 'none');
    assert.equal(cw.section.classList.contains('hide'), true);
    assert.equal(library.card.style.display, undefined);
    assert.equal(library.card.parentNode, library.container);
    assert.ok(h.toasts.some(t => /Removed Breaking Bad from Continue Watching/.test(t)));
});

test('actionSheet injects Remove from Next Up on Next Up cards and leaves normal library cards clean', async () => {
    const h = createActionSheetHarness('ok');
    const nextUp = h.buildStockSection({ title: 'Next Up >', sectionClass: 'section2', monitor: 'videoplayback,markplayed', linkHref: '#/list?type=nextup', cardId: 'ep-99', cardTitle: 'Dutton Ranch' });
    const latest = h.buildStockSection({ title: 'Latest Movies', linkHref: '#/movies', cardId: 'ep-99', cardTitle: 'Dutton Ranch', posTicks: 1000 });

    // Stale hidden sheet earlier in DOM must be ignored in favor of the active visible sheet.
    const staleSheet = h.openStockActionSheet('Old Closed Sheet');
    staleSheet.sheet.offsetParent = null;
    staleSheet.scroller.offsetParent = null;

    h.doc.emit('click', { target: nextUp.menuBtn });
    const nextUpMenu = h.openStockActionSheet('Dutton Ranch - S1:E2');
    // Real browsers report offsetParent === null on position:fixed .actionSheet,
    // while its child .actionSheetScroller has offsetParent === sheet when visible.
    nextUpMenu.sheet.offsetParent = null;
    nextUpMenu.scroller.offsetParent = nextUpMenu.sheet;
    h.triggerObserver();

    const injected = nextUpMenu.scroller.querySelectorAll('[data-mediarow-action="remove-next-up"]');
    assert.equal(injected.length, 1);
    assert.equal(nextUpMenu.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]'), null);
    assert.equal(injected[0].children[1].children[0].textContent, 'Remove from Next Up');

    injected[0].click();
    await new Promise(resolve => setImmediate(resolve));

    assert.deepEqual(h.calls, ['POST /Mediarow/Home/NextUp/Hide/ep-99?userId=user-a']);
    assert.equal(nextUp.card.style.display, 'none');
    assert.equal(nextUp.section.style.display, 'none');
    assert.equal(nextUp.section.classList.contains('hide'), true);
    assert.equal(latest.card.style.display, undefined);
    assert.equal(latest.card.parentNode, latest.container);
    assert.ok(h.toasts.some(t => /Removed Dutton Ranch from Next Up/.test(t)));

    // Normal library card injects neither action.
    h.doc.emit('click', { target: latest.menuBtn });
    const latestMenu = h.openStockActionSheet('Movie');
    assert.equal(latestMenu.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]'), null);
    assert.equal(latestMenu.scroller.querySelector('[data-mediarow-action="remove-next-up"]'), null);
});

test('reused actionSheet strips stale Remove button when opened on a normal library card', () => {
    const h = createActionSheetHarness('ok');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-10', cardTitle: 'Smallville', posTicks: 400000 });
    const latest = h.buildStockSection({ title: 'Latest Movies', linkHref: '#/movies', cardId: 'mv-10', cardTitle: 'Heat', posTicks: 400000 });

    h.doc.emit('click', { target: cw.menuBtn });
    const reusedSheet = h.openStockActionSheet('Smallville - S10E03');
    assert.ok(reusedSheet.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]'));

    // Simulate Jellyfin reusing the exact same .actionSheet DOM for a normal library card.
    h.doc.emit('click', { target: latest.menuBtn });
    h.triggerObserver();
    assert.equal(reusedSheet.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]'), null);
    assert.equal(reusedSheet.scroller.querySelector('[data-mediarow-action="remove-next-up"]'), null);
});

test('actionSheet right-click waits for server confirmation and never fakes Removed toast or hides card on failure', async () => {
    const h = createActionSheetHarness('fail');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-77', cardTitle: 'Dark', posTicks: 300000 });
    const nextUp = h.buildStockSection({ title: 'Next Up', monitor: 'videoplayback,markplayed', linkHref: '#/list?type=nextup', cardId: 'ep-78', cardTitle: 'Lost' });

    h.doc.emit('contextmenu', { target: cw.card });
    const menu = h.openStockActionSheet('Dark - S1:E1');
    const btn = menu.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]');
    assert.ok(btn);

    btn.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.deepEqual(h.calls, ['POST /Mediarow/Home/ContinueWatching/Hide/ep-77?userId=user-a']);
    assert.equal(cw.card.style.display, undefined);
    assert.equal(cw.section.classList.contains('hide'), false);
    assert.equal(h.toasts.some(t => /^Removed /.test(t)), false);
    assert.ok(h.toasts.some(t => /Could not remove Dark from Continue Watching/.test(t)));

    h.doc.emit('contextmenu', { target: nextUp.card });
    const nextUpMenu = h.openStockActionSheet('Lost - S1:E2');
    const nextUpBtn = nextUpMenu.scroller.querySelector('[data-mediarow-action="remove-next-up"]');
    assert.ok(nextUpBtn);

    nextUpBtn.click();
    await new Promise(resolve => setImmediate(resolve));

    assert.deepEqual(h.calls, [
        'POST /Mediarow/Home/ContinueWatching/Hide/ep-77?userId=user-a',
        'POST /Mediarow/Home/NextUp/Hide/ep-78?userId=user-a'
    ]);
    assert.equal(nextUp.card.style.display, undefined);
    assert.equal(nextUp.section.classList.contains('hide'), false);
    assert.equal(h.toasts.some(t => /^Removed /.test(t)), false);
    assert.ok(h.toasts.some(t => /Could not remove Lost from Next Up/.test(t)));
});

test('classifyCardSection reads homesection{N} display prefs and classifies localized TV Next Up accurately', async () => {
    const h = createActionSheetHarness('ok', {
        displayPrefs: {
            homesection0: 'smalllibrarytiles',
            homesection1: 'nextup',
            homesection2: 'resume',
            homesection3: 'latestmedia'
        }
    });
    // Allow fire-and-forget primeHomeSectionPrefs promise to resolve.
    await new Promise(resolve => setImmediate(resolve));

    const homeContainer = new h.FakeElement('div', 'homeSectionsContainer');
    h.doc.body.appendChild(homeContainer);

    const makeSlot = (slotClass, heading, cardId, posTicks, monitor) => {
        const sec = new h.FakeElement('div', 'verticalSection ' + slotClass);
        sec.appendChild(new h.FakeElement('h2', 'sectionTitle', {}, heading));
        const items = new h.FakeElement('div', 'itemsContainer', monitor ? { 'data-monitor': monitor } : {});
        const attrs = { 'data-id': cardId };
        if (posTicks) attrs['data-positionticks'] = String(posTicks);
        const card = new h.FakeElement('div', 'card', attrs);
        if (posTicks) card.appendChild(new h.FakeElement('div', 'itemProgressBar'));
        items.appendChild(card);
        sec.appendChild(items);
        homeContainer.appendChild(sec);
        return card;
    };

    // Localized German TV layout (bare <h2>, no href links): homesection{N} is authoritative.
    const nextUpCard = makeSlot('section1', 'Als Nächstes', 'ep-tv-1', 0, 'videoplayback,markplayed');
    const resumeCard = makeSlot('section2', 'Weiterschauen', 'ep-tv-2', 120000, 'videoplayback,markplayed');
    const latestCard = makeSlot('section3', 'Neueste', 'mv-tv-3', 120000, 'videoplayback,markplayed');

    assert.equal(h.context.classifyCardSection(nextUpCard), 'nextUp');
    assert.equal(h.context.classifyCardSection(resumeCard), 'continueWatching');
    // Authoritative 'other' from homesection3 prevents false positive even with playback monitor.
    assert.equal(h.context.classifyCardSection(latestCard), null);

    // Without display preferences (fallback mode), a zero-progress TV Next Up card without a link still classifies as nextUp.
    const fallbackHarness = createActionSheetHarness('ok');
    const tvNextUp = fallbackHarness.buildStockSection({ title: 'Als Nächstes', monitor: 'videoplayback,markplayed', cardId: 'ep-tv-4', cardTitle: 'Dark' });
    assert.equal(fallbackHarness.context.classifyCardSection(tvNextUp.card), 'nextUp');
});

test('Mediarow defers native Remove menu items to Jellyfin Enhanced when enabled, while keeping its own virtual CW row', () => {
    const h = createActionSheetHarness('ok', {
        jellyfinEnhanced: { currentSettings: { removeContinueWatchingEnabled: true } }
    });
    const nativeCw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-je-1', cardTitle: 'Dark', posTicks: 300000 });

    h.doc.emit('click', { target: nativeCw.menuBtn });
    const nativeMenu = h.openStockActionSheet('Dark - S1:E1');
    assert.equal(nativeMenu.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]'), null);
    assert.ok(h.rafCount() >= 1);
    // Close first sheet before opening a new one on Mediarow's virtual row.
    nativeMenu.dialogContainer.parentNode.removeChild(nativeMenu.dialogContainer);

    // Mediarow's own virtual Mediarow_ContinueWatching row is still handled by Mediarow.
    const virtualRow = new h.FakeElement('div', 'mediarowHomeRow', { 'data-mediarow-section': 'Mediarow_ContinueWatching' });
    const virtualCard = new h.FakeElement('div', 'card mediarowHomeCard', { 'data-id': 'virt-1' });
    const virtualMenuBtn = new h.FakeElement('button', 'btnCardMenu', { 'data-action': 'menu' });
    virtualCard.appendChild(virtualMenuBtn);
    virtualRow.appendChild(virtualCard);
    h.doc.body.appendChild(virtualRow);

    h.doc.emit('click', { target: virtualMenuBtn });
    const virtualMenu = h.openStockActionSheet('Virtual Show');
    const injected = virtualMenu.scroller.querySelector('[data-mediarow-action="remove-continue-watching"]');
    assert.ok(injected);
    assert.equal(injected.getAttribute('data-mediarow-virtual'), 'true');
});

test('multi-select actionSheet injects Remove for selected CW/Next Up cards with bulk confirm dialog', async () => {
    const h = createActionSheetHarness('ok');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-m1', cardTitle: 'Severance', posTicks: 400000 });
    const nextUp = h.buildStockSection({ title: 'Next Up >', monitor: 'videoplayback,markplayed', linkHref: '#/list?type=nextup', cardId: 'ep-m2', cardTitle: 'Silo' });

    const cwChk = new h.FakeElement('input', 'chkItemSelect');
    cwChk.checked = true;
    cw.card.appendChild(cwChk);
    const nextUpChk = new h.FakeElement('input', 'chkItemSelect');
    nextUpChk.checked = true;
    nextUp.card.appendChild(nextUpChk);

    let exitedSelection = false;
    const closeSelectionBtn = new h.FakeElement('button', 'btnCloseSelectionPanel');
    closeSelectionBtn.addEventListener('click', () => { exitedSelection = true; });
    h.doc.body.appendChild(closeSelectionBtn);

    // Build Jellyfin's multi-select action sheet (contains data-id="selectall").
    const dlg = new h.FakeElement('div', 'dialogContainer');
    const sheet = new h.FakeElement('div', 'dialog actionSheet opened');
    const scroller = new h.FakeElement('div', 'actionSheetScroller');
    scroller.appendChild(new h.FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'selectall' }, 'Select All'));
    scroller.appendChild(new h.FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'markplayed' }, 'Mark played'));
    sheet.appendChild(scroller);
    dlg.appendChild(sheet);
    h.doc.body.appendChild(dlg);

    h.triggerObserver();
    const multiBtn = scroller.querySelector('[data-mediarow-action="multiselect-remove"]');
    assert.ok(multiBtn);
    assert.equal(multiBtn.children[1].children[0].textContent, 'Remove from Home');

    // Clicking opens confirmation modal; Cancel leaves cards and calls untouched.
    multiBtn.click();
    const confirmOverlay = h.doc.querySelector('.mediarowMultiRemoveConfirm');
    assert.ok(confirmOverlay);
    confirmOverlay.querySelector('.mediarowMultiRemoveCancel').click();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(h.calls.length, 0);
    assert.equal(exitedSelection, false);

    // Re-open and confirm removal of both items.
    multiBtn.click();
    const confirmOverlay2 = h.doc.querySelector('.mediarowMultiRemoveConfirm');
    confirmOverlay2.querySelector('.mediarowMultiRemoveOk').click();
    await new Promise(resolve => setImmediate(resolve));
    await new Promise(resolve => setImmediate(resolve));

    assert.deepEqual(h.calls, [
        'POST /Mediarow/Home/ContinueWatching/Hide/ep-m1?userId=user-a',
        'POST /Mediarow/Home/NextUp/Hide/ep-m2?userId=user-a'
    ]);
    assert.equal(cw.card.style.display, 'none');
    assert.equal(nextUp.card.style.display, 'none');
    assert.equal(exitedSelection, true);
    assert.ok(h.toasts.some(t => /Removed 2 items/.test(t)));

    // Reused multi-select sheet refreshes its label when selection changes (Next Up only).
    cwChk.checked = false;
    nextUpChk.checked = true;
    if (!dlg.parentNode) h.doc.body.appendChild(dlg);
    h.triggerObserver();
    assert.equal(multiBtn.querySelector('.actionSheetItemText').textContent, 'Remove from Next Up');
});

test('single-item Remove never yanks dialogContainer out of DOM mid-animation (prevents stuck backdrop)', async () => {
    const h = createActionSheetHarness('ok');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-anim', cardTitle: 'Slow Close', posTicks: 200000 });

    // Open a sheet whose Jellyfin close handler animates asynchronously instead of removing immediately.
    const dlgContainer = new h.FakeElement('div', 'dialogContainer');
    const sheet = new h.FakeElement('div', 'focuscontainer dialog actionSheet opened');
    const scroller = new h.FakeElement('div', 'actionSheetScroller');
    scroller.appendChild(new h.FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'play' }, 'Play'));
    scroller.appendChild(new h.FakeElement('button', 'listItem listItem-button actionSheetMenuItem emby-button', { 'data-id': 'delete' }, 'Delete'));
    sheet.appendChild(scroller);
    dlgContainer.appendChild(sheet);
    h.doc.body.appendChild(dlgContainer);

    h.doc.emit('click', { target: cw.menuBtn });
    h.triggerObserver();
    const btn = scroller.querySelector('[data-mediarow-action="remove-continue-watching"]');
    assert.ok(btn);

    btn.click();
    await new Promise(resolve => setImmediate(resolve));

    // Mediarow must NOT force-remove dialogContainer (which orphans .dialogBackdropOpened in Jellyfin Web).
    assert.equal(dlgContainer.parentNode, h.doc.body);
    assert.deepEqual(h.calls, ['POST /Mediarow/Home/ContinueWatching/Hide/ep-anim?userId=user-a']);
    assert.equal(cw.card.style.display, 'none');
});

test('performMultiRemove toasts the succeeding item name on partial failure', async () => {
    const h = createActionSheetHarness('ok');
    const cw = h.buildStockSection({ title: 'Continue Watching', monitor: 'videoplayback,markplayed', cardId: 'ep-p1', cardTitle: 'Failed Show', posTicks: 400000 });
    const nextUp = h.buildStockSection({ title: 'Next Up >', monitor: 'videoplayback,markplayed', linkHref: '#/list?type=nextup', cardId: 'ep-p2', cardTitle: 'Succeeded Show' });

    const calls = [];
    const toasts = [];
    const partialCtx = vm.createContext({
        Promise,
        console: { warn() {} },
        document: h.doc,
        getUserId: () => 'user-a',
        escapeAttrSelector: v => String(v),
        removeFromContinueWatchingRow: () => {},
        showToast: msg => toasts.push(msg),
        sendJson: (_api, _method, url) => {
            calls.push(url);
            return url.includes('ep-p1') ? Promise.reject(new Error('500')) : Promise.resolve(null);
        }
    });
    const fnCode =
        source.slice(source.indexOf('    function isAttached('), source.indexOf('    function getApiClient(')) +
        source.slice(source.indexOf('    function normalizeMenuText('), source.indexOf('    function fitActionSheetWidth('));
    vm.runInContext(fnCode, partialCtx);

    const api = { getUrl: url => '/' + url, getCurrentUserId: () => 'user-a' };
    const count = await partialCtx.performMultiRemove(api, [
        { itemId: 'ep-p1', name: 'Failed Show', card: cw.card, sectionKind: 'continueWatching' },
        { itemId: 'ep-p2', name: 'Succeeded Show', card: nextUp.card, sectionKind: 'nextUp' }
    ]);

    assert.equal(count, 1);
    assert.equal(calls.length, 2);
    assert.deepEqual(toasts, ['Removed Succeeded Show from Next Up.']);
});

test('invalidateJellyfinHomeQueryCache evicts matching React Query keys and prunes IndexedDB jellyfin-query-cache', async () => {
    const queries = [
        { queryKey: ['User', 'user-a', 'ResumeItems', { mediaTypes: ['Video'] }] },
        { queryKey: ['User', 'user-a', 'NextUp', { enableResumable: false }] },
        { queryKey: ['SuggestionSectionWithItems', 'parent-1', {}] },
        { queryKey: ['User', 'user-a', 'Views', {}] },
        { queryKey: ['User', 'user-a', 'LatestMedia', {}] }
    ];
    const keyLabel = q => (typeof q.queryKey[2] === 'string' ? q.queryKey[2] : q.queryKey[0]);
    let removedByQc = [];
    const fakeQueryClient = {
        getQueryCache: () => ({ getAll: () => queries }),
        invalidateQueries: () => {},
        removeQueries: ({ predicate }) => {
            removedByQc = queries.filter(predicate).map(keyLabel);
        }
    };

    const reactRoot = {
        __reactContainer$test: {
            child: {
                memoizedProps: { client: fakeQueryClient }
            }
        }
    };

    let storedRecord = {
        buster: '12.4',
        timestamp: Date.now(),
        clientState: {
            queries: queries.map(q => ({ queryKey: q.queryKey, state: { data: { Items: [] } } }))
        }
    };
    let closedDb = false;
    const fakeIndexedDB = {
        open(name) {
            assert.equal(name, 'keyval-store');
            const req = {};
            setImmediate(() => {
                req.result = {
                    objectStoreNames: { contains: store => store === 'keyval' },
                    close() { closedDb = true; },
                    transaction(storeName, mode) {
                        assert.equal(storeName, 'keyval');
                        assert.equal(mode, 'readwrite');
                        const tx = {
                            objectStore() {
                                return {
                                    get(key) {
                                        assert.equal(key, 'jellyfin-query-cache');
                                        const getReq = { result: storedRecord };
                                        setImmediate(() => {
                                            if (getReq.onsuccess) getReq.onsuccess();
                                            setImmediate(() => { if (tx.oncomplete) tx.oncomplete(); });
                                        });
                                        return getReq;
                                    },
                                    put(val, key) {
                                        assert.equal(key, 'jellyfin-query-cache');
                                        storedRecord = val;
                                    }
                                };
                            }
                        };
                        return tx;
                    }
                };
                if (req.onsuccess) req.onsuccess();
            });
            return req;
        }
    };

    const ctx = vm.createContext({
        Promise,
        setTimeout,
        clearTimeout,
        document: {
            getElementById: id => (id === 'reactRoot' ? reactRoot : null)
        },
        window: { indexedDB: fakeIndexedDB }
    });
    const fnCode = source.slice(
        source.indexOf('    function isQueryClientCandidate('),
        source.indexOf('    // Waits for server confirmation before hiding the card')
    );
    vm.runInContext(fnCode, ctx);

    await ctx.invalidateJellyfinHomeQueryCache('continueWatching');

    assert.deepEqual(removedByQc, ['ResumeItems', 'SuggestionSectionWithItems']);
    assert.equal(closedDb, true);
    assert.deepEqual(
        storedRecord.clientState.queries.map(keyLabel),
        ['NextUp', 'Views', 'LatestMedia']
    );

    // Next Up invalidation removes NextUp without disturbing Views/LatestMedia.
    removedByQc = [];
    await ctx.invalidateJellyfinHomeQueryCache('nextUp');
    assert.deepEqual(removedByQc, ['NextUp', 'SuggestionSectionWithItems']);
    assert.deepEqual(
        storedRecord.clientState.queries.map(keyLabel),
        ['Views', 'LatestMedia']
    );
});

test('pruneIndexedDbQueryCache aborts cleanly when keyval-store does not exist (older Jellyfin Web)', async () => {
    let aborted = false;
    const fakeIndexedDB = {
        open() {
            const req = {};
            setImmediate(() => {
                if (req.onupgradeneeded) {
                    req.onupgradeneeded({
                        target: {
                            transaction: {
                                abort() {
                                    aborted = true;
                                    if (req.onerror) req.onerror();
                                }
                            }
                        }
                    });
                }
            });
            return req;
        }
    };

    const ctx = vm.createContext({
        Promise,
        setTimeout,
        clearTimeout,
        document: { getElementById: () => null },
        window: { indexedDB: fakeIndexedDB }
    });
    const fnCode = source.slice(
        source.indexOf('    function isQueryClientCandidate('),
        source.indexOf('    // Waits for server confirmation before hiding the card')
    );
    vm.runInContext(fnCode, ctx);

    await ctx.invalidateJellyfinHomeQueryCache('continueWatching');
    assert.equal(aborted, true);
});
