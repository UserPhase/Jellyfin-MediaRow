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
