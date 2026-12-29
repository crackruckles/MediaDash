'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const { test } = require('node:test');
const source = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Plugin.MediaDash/Configuration/scripts/tabs/recycle-tab.js'), 'utf8');
function helpers() {
    const context = { window: { MediaDash: {} } };
    vm.runInNewContext(source, context);
    return context.window.MediaDash;
}

test('Bulk recovery processes every entry beyond the visible 500 and continues after failure', async () => {
    const md = helpers(), calls = [], progress = [];
    const items = Array.from({ length: 1662 }, (_, i) => ({ BinPath: '/bin/' + i, OriginalPath: '/media/' + i, HistoryId: i + 1 }));
    items.push({ BinPath: '/bin/unknown' });
    const result = await md.restoreBinItems(items, async f => {
        calls.push(f.HistoryId);
        if (f.HistoryId === 7) throw new Error('locked');
        return { RestoredTo: f.OriginalPath };
    }, r => progress.push(r.done), () => false);
    assert.equal(calls.length, 1662);
    assert.equal(result.successes, 1661);
    assert.equal(result.failures, 1);
    assert.equal(result.skipped, 1);
    assert.equal(progress.at(-1), 1663);
    assert.equal(result.errors[0].BinPath, '/bin/6');
});

test('Leaving the page stops bulk recovery before the next mutation', async () => {
    const md = helpers();
    let disposed = false, calls = 0;
    const result = await md.restoreBinItems([{ HistoryId: 1 }, { HistoryId: 2 }], async () => {
        calls++; disposed = true;
    }, () => {}, () => disposed);
    assert.equal(calls, 1);
    assert.equal(result.done, 1);
});

test('Bulk recovery preserves history routing and supports manifest-only origins', () => {
    const md = helpers();
    assert.equal(md.binRestoreVariant({ HistoryId: 3, BinPath: '/bin/f', OriginalPath: '/media/f' }).kind, 'history');
    assert.equal(md.binRestoreVariant({ BinPath: '/bin/f', OriginalPath: '/media/f' }).kind, 'path');
    assert.equal(md.binRestoreVariant({ BinPath: '/bin/f' }).kind, 'none');
});

function environment(items) {
    const nodes = new Map(), requests = [], restored = [], opened = [];
    const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, {
            style: {}, dataset: {}, textContent: '', innerHTML: '', handlers: {}, disabled: false,
            addEventListener(event, callback) { this.handlers[event] = callback; },
            querySelectorAll() { return []; }
        });
        return nodes.get(selector);
    };
    const location = node('location');
    location.getAttribute = () => items[0].BinPath;
    node('#mdBinList').querySelectorAll = selector => selector === '.mdBinLocation' ? [location] : [];
    const api = endpoint => {
        requests.push(endpoint);
        return Promise.resolve(endpoint.startsWith('RecycleBin/Items') ? items : endpoint === 'RecycleBin/OtherBins' ? [] : { FileCount: items.length });
    };
    let generation = 1;
    const life = { current: () => generation, accepts: token => token === generation };
    const context = { window: { MediaDash: { esc: String }, confirm: () => true }, ApiClient: { getUrl: x => x } };
    vm.runInNewContext(source, context);
    const tab = context.window.MediaDash.createRecycleTab({
        root: { querySelector: node, querySelectorAll: () => [] }, api, lifetime: life,
        strings: {}, fmt: () => '', bytes: String, describeRelativeAgo: () => '', describeRetention: () => '',
        errorMessage: e => e.message, postJson: async route => { restored.push(route); return {}; },
        openInFileBrowser: path => opened.push(path)
    });
    return { tab, node, requests, restored, opened, leave: () => generation++ };
}
const settled = () => new Promise(resolve => setImmediate(resolve));

test('Recycle Bin lists retained size separately from recorded savings', async () => {
    const e = environment([
        { BinPath: '/bin/reencoded', FileName: 'reencoded', SizeBytes: 900, LibraryBytesSaved: 300 },
        { BinPath: '/bin/unchanged', FileName: 'unchanged', SizeBytes: 25, LibraryBytesSaved: 0 },
        { BinPath: '/bin/larger', FileName: 'larger', SizeBytes: 44, LibraryBytesSaved: -12 },
        { BinPath: '/bin/legacy', FileName: 'legacy', SizeBytes: 74 }
    ]);
    e.tab.activate();
    await settled();
    const html = e.node('#mdBinList').innerHTML;
    assert.match(html, /In bin: 900<[^]*Library saved: 300</);
    assert.match(html, /In bin: 25<[^]*Library saved: 0</);
    assert.match(html, /In bin: 44<[^]*Library grew: 12</);
    assert.match(html, /In bin: 74<[^]*Library savings: not recorded</);
});

test('Legacy restores use bounded batches and count failures inside HTTP200 results', async () => {
    const md = helpers(), sizes = [], singles = [];
    const items = Array.from({ length: 123 }, (_, i) => ({ BinPath: '/bin/' + i, OriginalPath: '/media/' + i }));
    items.splice(1, 0, { BinPath: '/bin/history', HistoryId: 9 });
    items.push({ BinPath: '/bin/unknown' });
    const result = await md.restoreBinItems(items, async item => singles.push(item.HistoryId), () => {}, () => false, async batch => {
        sizes.push(batch.length);
        return { Results: batch.map(item => ({ BinPath: item.BinPath, Success: item.BinPath !== '/bin/70', Error: 'locked' })) };
    });
    assert.deepEqual(sizes, [50, 50, 23]);
    assert.deepEqual(singles, [9]);
    assert.equal(result.successes, 123);
    assert.equal(result.failures, 1);
    assert.equal(result.skipped, 1);
    assert.equal(result.errors[0].BinPath, '/bin/70');
});

test('Leaving during a legacy batch prevents sending the next batch', async () => {
    const md = helpers();
    let left = false, batches = 0;
    const items = Array.from({ length: 101 }, (_, i) => ({ BinPath: '/bin/' + i, OriginalPath: '/media/' + i }));
    const result = await md.restoreBinItems(items, () => {}, () => {}, () => left, async batch => {
        batches++; left = true;
        return { Results: batch.map(item => ({ BinPath: item.BinPath, Success: true })) };
    });
    assert.equal(batches, 1);
    assert.equal(result.done, 50);
});

test('Restore all asks for the complete bin and location opens the actual recycled path', async () => {
    const items = Array.from({ length: 650 }, (_, i) => ({ HistoryId: i + 1, BinPath: '/bin/batch/' + i, FileName: String(i) }));
    const e = environment(items);
    e.tab.activate();
    await settled();
    e.node('location').handlers.click();
    assert.deepEqual(e.opened, ['/bin/batch/0']);
    e.node('#mdBinRestoreAll').handlers.click();
    await settled();
    assert.ok(e.requests.includes('RecycleBin/Items?all=true'));
    assert.equal(e.restored.length, 650);
    assert.equal(e.restored[0], 'History/1/Restore');
    assert.match(e.node('#mdBinRecoveryStatus').textContent, /650 restored, 0 failed/);
    assert.match(e.node('#mdBinList').innerHTML, /Open location/);
});

test('Recovery controls still work after leaving and reopening the same page', async () => {
    const e = environment([{ HistoryId: 1, BinPath: '/bin/1', FileName: 'one' }]);
    e.tab.activate(); await settled();
    e.leave(); e.tab.activate(); await settled();
    e.node('#mdBinRestoreAll').handlers.click(); await settled();
    assert.equal(e.restored.length, 1);
});

// Jellyfin keeps the same dashboard DOM when navigating away and back.
test('Reopening the dashboard with Recycle Bin selected reloads all bin data', async () => {
    const items = [{ BinPath: '/bin/old', FileName: 'old-backup' }];
    const e = environment(items);
    const code = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Plugin.MediaDash/Configuration/scripts/page-controller.js'), 'utf8');
    const start = code.lastIndexOf('\n                refresh();');
    const end = code.indexOf("\n            document.querySelector('#MediaDashConfigPage').addEventListener('pagehide'", start);
    assert.ok(start >= 0 && end > start);
    const finishInit = code.slice(start, end).trim().replace(/\}$/, '');
    let selected = 'recycle';
    const context = {
        view: { querySelector: selector => selector === '.mdTab.mdTabActive[data-tab="recycle"]' && selected === 'recycle' ? {} : null },
        recycleTab: e.tab, refresh() {}, overviewTab: { renderLibraryBreakdown() {}, activateOverview() {} }
    };
    e.tab.activate();
    await settled();
    e.leave();
    items[0] = { BinPath: '/bin/new', FileName: 'new-backup' };
    e.requests.length = 0;
    vm.runInNewContext(finishInit, context);
    await settled();
    assert.deepEqual(e.requests, ['RecycleBin', 'RecycleBin/Items', 'RecycleBin/OtherBins']);
    assert.match(e.node('#mdBinList').innerHTML, /new-backup/);
    assert.doesNotMatch(e.node('#mdBinList').innerHTML, /old-backup/);
    selected = 'overview';
    e.requests.length = 0;
    vm.runInNewContext(finishInit, context);
    assert.deepEqual(e.requests, []);
});

test('Selecting Recycle Bin again fetches a fresh list, totals and other locations', async () => {
    const items = [{ BinPath: '/bin/first', FileName: 'first-backup' }];
    const e = environment(items);
    const code = fs.readFileSync(path.join(__dirname, '../../Jellyfin.Plugin.MediaDash/Configuration/scripts/page-controller.js'), 'utf8');
    const start = code.indexOf('function showTab(name)');
    const end = code.indexOf('\n            }', start);
    assert.ok(start >= 0 && end > start);
    const context = {
        view: { querySelector: e.node, querySelectorAll: () => [] },
        recycleTab: e.tab, errorsTab: null
    };
    vm.runInNewContext(code.slice(start, end + '\n            }'.length), context);
    context.showTab('recycle');
    await settled();
    assert.match(e.node('#mdBinList').innerHTML, /first-backup/);
    context.showTab('errors');
    items[0] = { BinPath: '/bin/second', FileName: 'second-backup' };
    e.requests.length = 0;
    context.showTab('recycle');
    await settled();
    assert.deepEqual(e.requests, ['RecycleBin', 'RecycleBin/Items', 'RecycleBin/OtherBins']);
    assert.match(e.node('#mdBinList').innerHTML, /second-backup/);
    assert.doesNotMatch(e.node('#mdBinList').innerHTML, /first-backup/);
});
