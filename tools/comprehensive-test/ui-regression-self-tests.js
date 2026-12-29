'use strict';
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const { test } = require('node:test');
const config = path.resolve(__dirname, '../../Jellyfin.Plugin.MediaDash/Configuration');
const html = fs.readFileSync(path.join(config, 'configPage.html'), 'utf8');
function source(name) {
    const file = path.join(config, 'scripts', name);
    return fs.existsSync(file) ? fs.readFileSync(file, 'utf8') : html;
}
function element() {
    const handlers = new Map();
    return {
        handlers,
        addEventListener(name, fn) { if (!handlers.has(name)) handlers.set(name, new Set()); handlers.get(name).add(fn); },
        removeEventListener(name, fn) { if (handlers.has(name)) handlers.get(name).delete(fn); },
        fire(name, ev) { for (const fn of handlers.get(name) || []) fn(ev); }
    };
}

test('History has no notification badge, while Issues and Errors retain theirs', () => {
    const history = html.match(/<button[^>]*data-tab="history"[^>]*>.*?<\/button>/s);
    assert.ok(history);
    assert.doesNotMatch(history[0], /mdBadge|mdHistoryBadge/);
    assert.match(html, /id="mdIssueBadge"/);
    assert.match(html, /id="mdErrorBadge"/);
    assert.doesNotMatch(source('tabs/overview-tab.js'), /mdHistoryBadge/);
    assert.doesNotMatch(fs.readFileSync(path.join(config, 'styles', 'tabs.css'), 'utf8'), /mdHistoryBadge/);
});

test('Fix order dialog keeps repairs before filename changes and folder moves, including saved orders', () => {
    const list = { innerHTML: '', attributes: {}, querySelectorAll: () => [], setAttribute(key, value) { this.attributes[key] = value; } };
    const warning = { innerHTML: '', style: {} };
    const ctx = { window: {}, deps: { STR: { types: {} }, FIXER_HARD_CONSTRAINTS: [],
        view: { querySelector: selector => selector === '#mdFixOrderList' ? list : warning } } };
    vm.runInNewContext(source('dom-helpers.js'), ctx);
    const overview = source('tabs/overview-tab.js');
    const start = overview.indexOf('function renderFixOrderList(');
    const end = overview.indexOf('function saveFixOrder()', start);
    vm.runInNewContext(overview.slice(start, end), ctx);
    ctx.renderFixOrderList(['Misplaced', 'FormatCompatibility', 'SubtitleFonts', 'Ungrouped', 'Quality'], []);
    assert.equal(list.attributes['data-order'], 'SubtitleFonts,FormatCompatibility,Quality,Misplaced,Ungrouped');
    const rows = list.innerHTML.split('<div class="mdOrderRow"').slice(1);
    assert.match(rows[0], /mdFixOrderDown" disabled/);
    assert.match(rows[1], /mdFixOrderUp" disabled/);
    assert.match(rows[2], /mdFixOrderDown" disabled/);
    assert.match(rows[3], /mdFixOrderUp" disabled/);
    assert.doesNotMatch(rows[3], /mdFixOrderDown" disabled/);
});

function issuesEnvironment(rescan = () => {}, configCache = null) {
    const nodes = new Map(), pending = [], posted = [], groupRequests = [], confirmations = [];
    const groups = [];
    let confirmed = false;
    const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, Object.assign(element(), {
            style: {}, dataset: {}, value: '', textContent: '', innerHTML: '', disabled: false,
            classList: { add() {}, remove() {} }, querySelector: node,
            querySelectorAll: selector => {
                if (selector === 'details[data-stale-show]') return groups.map(group => group.details);
                if (selector === '[data-stale-action]') return groups.flatMap(group => group.buttons);
                if ((selector === '.mdRecycleOccupied' && nodes.get('#mdIssueList').innerHTML.includes(' mdRecycleOccupied')) || selector === '.mdIssueRescan' || (selector === '.mdApprove' && (nodes.get('#mdIssueList').innerHTML || '').includes(' mdApprove"'))) return [node(selector)];
                return [];
            },
            getAttribute(key) { return this[key]; }, setAttribute(key, value) { this[key] = value; }, removeAttribute(key) { delete this[key]; }
        }));
        return nodes.get(selector);
    };
    const ctx = { window: { MediaDash: { esc: String }, confirm(message) { confirmations.push(message); return confirmed; } } };
    vm.runInNewContext(source('dom-helpers.js'), ctx);
    ctx.window.MediaDash.esc = String;
    vm.runInNewContext(source('tabs/issues-tab.js'), ctx);
    const controller = source('page-controller.js');
    const configStart = controller.indexOf('var ISSUE_DISPOSAL_KEY');
    const configEnd = controller.indexOf('// `scope`:', configStart);
    ctx.configCache = configCache;
    vm.runInNewContext(controller.slice(configStart, configEnd), ctx);
    const tab = ctx.window.MediaDash.createIssuesTab({
        root: { querySelector: node, querySelectorAll: () => [] },
        api: url => new Promise((resolve, reject) => pending.push({ url, resolve, reject })),
        post: url => { posted.push(url); return new Promise(() => {}); },
        bulkIssueAction(ids, action, seriesId) { groupRequests.push({ ids: Array.from(ids), action, seriesId }); return new Promise(() => {}); },
        strings: ctx.window.MediaDash.STR, getIssueDisposal: ctx.getIssueDisposal, getDryRun: ctx.getDryRun,
        lifetime: { current: () => 1 }, fmt: ctx.window.MediaDash.fmt, bytes: ctx.window.MediaDash.bytes,
        fileExtOf: () => 'mkv', mediaCategoryOf: () => 'video', updateTabBadge() {}, rescan
    });
    function group(id) {
        const content = { innerHTML: '', querySelectorAll: () => [] };
        const details = Object.assign(element(), { open: false,
            getAttribute: () => id, querySelector: () => content });
        const buttons = ['Approve', 'Dismiss'].map(action => Object.assign(element(), {
            disabled: false, getAttribute: key => key === 'data-series' ? id : action,
            closest: () => ({ querySelectorAll: () => buttons })
        }));
        const group = { content, details, buttons };
        groups.push(group);
        return group;
    }
    return { tab, node, pending, posted, group, groupRequests, confirmations, confirm: () => { confirmed = true; } };
}

test('Active scan fast polling avoids database and recycle queries between cold refreshes', () => {
    const code = source('page-controller.js');
    const start = code.indexOf('function refresh(silent)');
    const end = code.indexOf('// Shared config cache', start);
    assert(start >= 0 && end > start);
    const calls = [];
    const ctx = {
        _refreshTick: 0, _postUpgradeChecked: true, _postUpgradeAvailable: false,
        _backgroundStatus: null, _statusRefreshPending: false,
        overviewTab: { lastStatus: { IsScanning: true, IsFixing: false } },
        api: url => { calls.push(url); return new Promise(() => {}); },
        view: { querySelector: () => ({ style: {}, getAttribute: () => 'overview' }) }
    };
    vm.runInNewContext(code.slice(start, end), ctx);
    for (let tick = 0; tick < 4; tick++) ctx.refresh(true);
    assert.deepEqual(calls, Array(4).fill('Status/Progress'));
    ctx.refresh(true);
    assert.deepEqual(calls.slice(4), ['Status', 'Status/Progress', 'Errors/Count', 'RecycleBin']);
    ctx.refresh(true);
    assert.equal(calls.at(-1), 'Status/Progress');
});

test('Fix resource readings stay live while a slow full status finishes in the background', async () => {
    const code = source('page-controller.js');
    const start = code.indexOf('function refresh(silent)');
    const end = code.indexOf('// Shared config cache', start);
    const pending = [];
    const ctx = {
        _refreshTick: 4, _postUpgradeChecked: true, _postUpgradeAvailable: false,
        _backgroundStatus: null, _statusRefreshPending: false,
        overviewTab: { lastStatus: { IsFixing: true, OpenIssueTotal: 21, System: { CpuPercent: 1 } },
            renderStatus(status) { this.lastStatus = status; } },
        api: url => new Promise(resolve => pending.push({ url, resolve })),
        view: { querySelector: () => ({ style: {}, getAttribute: () => 'overview' }) }
    };
    vm.runInNewContext(code.slice(start, end), ctx);
    ctx.refresh(true);
    assert.equal(pending[0].url, 'Status');
    assert.equal(pending[1].url, 'Status/Progress');
    pending[1].resolve({ IsFixing: true, CurrentActivity: 'second episode', System: { CpuPercent: 55 } });
    await new Promise(setImmediate);
    assert.equal(ctx.overviewTab.lastStatus.System.CpuPercent, 55);
    pending[0].resolve({ IsFixing: false, CurrentActivity: 'old episode', OpenIssueTotal: 20, System: { CpuPercent: 2 } });
    await new Promise(setImmediate);
    ctx.refresh(true);
    pending.at(-1).resolve({ IsFixing: true, CurrentActivity: 'third episode', System: { CpuPercent: 70 } });
    await new Promise(setImmediate);
    assert.equal(ctx.overviewTab.lastStatus.OpenIssueTotal, 20);
    assert.equal(ctx.overviewTab.lastStatus.IsFixing, true);
    assert.equal(ctx.overviewTab.lastStatus.CurrentActivity, 'third episode');
    assert.equal(ctx.overviewTab.lastStatus.System.CpuPercent, 70);
});

test('Blocked detected and queued issues explain settings instead of promising a fix', async () => {
    const e = issuesEnvironment();
    const issue = { Id: 1, Type: 'Quality', Status: 'Detected', Path: '/movie.mkv', FileName: 'movie.mkv', DetailsJson: '{}', FixBlockedReason: 'Detect only is read-only. Choose Ask me first.', Warnings: [] };
    e.tab.activate(); e.pending[0].resolve([issue]); await new Promise(setImmediate);
    assert.match(e.node('#mdIssueList').innerHTML, /Detect only is read-only/);
    assert.match(e.node('#mdIssueList').innerHTML, /mdIssueSettings/);
    assert.doesNotMatch(e.node('#mdIssueList').innerHTML, /class="[^"]*mdApprove/);
    assert.equal(e.node('#mdApproveAll').style.display, 'none');
    assert.equal(e.tab.filteredIds(true).length, 0);
    e.tab.activate(); e.pending[1].resolve([{ ...issue, Status: 'Queued' }]); await new Promise(setImmediate);
    assert.doesNotMatch(e.node('#mdIssueList').innerHTML, /Queued for next fix run/);
    assert.match(e.node('#mdIssueList').innerHTML, /Detect only is read-only/);
    e.tab.activate(); e.pending[2].resolve([{ ...issue, FixBlockedReason: null }]); await new Promise(setImmediate);
    assert.match(e.node('#mdIssueList').innerHTML, /class="[^"]*mdApprove/);
    assert.deepEqual(Array.from(e.tab.filteredIds(true)), [1]);
});

test('Stale issues show Remove and Ignore, with the configured disposal and no bulk approval', async () => {
    for (const [config, hint] of [
        [{ StaleDisposal: 'RecycleBin' }, /move.*recycle bin/i],
        [{ StaleDisposal: 'Permanent' }, /permanently delete/i],
        [{ StaleDisposal: 'Permanent', DryRun: true }, /Dry-run: logged to History only/i]
    ]) {
        const e = issuesEnvironment(undefined, config);
        e.tab.activate();
        e.pending[0].resolve([{ Id: 57, Type: 'Stale', Status: 'Detected', Path: '/owned/film.mkv', FileName: 'film.mkv', DetailsJson: '{}' }]);
        await new Promise(setImmediate);
        const markup = e.node('#mdIssueList').innerHTML;
        assert.match(markup, /mdApprove[^>]*><span>Remove<\/span>/);
        assert.match(markup, /mdDismiss[^>]*><span>Ignore this<\/span>/);
        assert.match(markup, hint);
        assert.equal(e.tab.filteredIds(true).length, 0);
        assert.equal(e.node('#mdApproveAll').style.display, 'none');
        assert.deepEqual(e.posted, []);
        e.node('.mdApprove').setAttribute('data-id', '57');
        e.node('.mdApprove').fire('click');
        assert.deepEqual(e.posted, ['Issues/57/Approve']);
    }
});

test('Stale cards show the added date and latest play, and distinguish never played from missing data', async () => {
    const e = issuesEnvironment();
    const addedUtc = '2026-03-01T12:00:00.000Z';
    const lastPlayedUtc = '2026-04-02T12:00:00.000Z';
    const display = utc => new Date(utc).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
    const base = { Type: 'Stale', Status: 'Detected', Path: '/owned/film.mkv', FileName: 'film.mkv' };
    e.tab.activate();
    e.pending[0].resolve([
        { ...base, Id: 1, DetailsJson: JSON.stringify({ addedUtc, lastPlayedUtc, neverPlayed: false }) },
        { ...base, Id: 2, DetailsJson: JSON.stringify({ addedUtc, lastPlayedUtc: null, neverPlayed: true }) },
        { ...base, Id: 3, DetailsJson: JSON.stringify({ addedUtc: '<bad>', lastPlayedUtc: null }) },
        { ...base, Id: 4, DetailsJson: '{bad-json' }
    ]);
    await new Promise(setImmediate);
    const [played, never, missing, malformed] = e.node('#mdIssueList').innerHTML.split('<div class="mdCard').slice(1);
    assert(played.includes('Added:') && played.includes(display(addedUtc)));
    assert(played.includes('Last played:') && played.includes(display(lastPlayedUtc)));
    assert.match(never, /Never played/);
    for (const card of [missing, malformed]) {
        assert.equal((card.match(/Unknown/g) || []).length, 2);
        assert.doesNotMatch(card, /Never played|Invalid Date|<bad>/);
    }
});

test('Collapsed stale cards show series playback, not the stale episode date', async () => {
    const e = issuesEnvironment(undefined, { StaleDisposal: 'RecycleBin' });
    const last = '2026-12-21T12:00:00Z';
    const earlier = '2026-02-01T12:00:00Z';
    const episode = (id, series, details) => ({
        Id: id, Type: 'Stale', Status: 'Detected', StaleSeriesId: series.repeat(32),
        StaleSeriesName: 'Show ' + series, FileName: id + '.mkv', DetailsJson: JSON.stringify(details)
    });
    e.tab.activate();
    e.pending[0].resolve([
        episode(1, 'a', {lastPlayedUtc: earlier, seriesLastPlayedUtc: last}),
        episode(2, 'a', {seriesLastPlayedUtc: earlier}),
        episode(3, 'b', {seriesLastPlayedUtc: null}),
        episode(4, 'c', {lastPlayedUtc: earlier})
    ]);
    await new Promise(setImmediate);
    const [, watched, never, legacy] = e.node('#mdIssueList').innerHTML.split('<section class="mdCard mdStaleShow">');
    const display = value => new Date(value).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
    assert(watched.includes('Last played: ' + display(last)));
    assert(!watched.includes(display(earlier)));
    assert.match(never, /Never played/);
    assert.doesNotMatch(legacy, /Last played|Never played/);
});

test('Stale episodes group by Jellyfin series ID without mixing identically named shows', async () => {
    const e = issuesEnvironment(undefined, { StaleDisposal: 'RecycleBin' });
    const episode = (id, seriesId, name, status = 'Detected') => ({
        Id: id, Type: 'Stale', Status: status, StaleSeriesId: seriesId, StaleSeriesName: 'Same & Show',
        FileName: name, Path: '/owned/' + name, DetailsJson: '{"neverPlayed":true}'
    });
    const first = 'a'.repeat(32), second = 'b'.repeat(32);
    const groupA = e.group(first), groupB = e.group(second);
    e.tab.activate();
    e.pending[0].resolve([
        episode(1, first, 'one.mkv'), episode(2, second, 'other.mkv'),
        episode(3, first, 'three.mkv', 'Queued'),
        { Id: 4, Type: 'Stale', Status: 'Detected', FileName: 'film.mkv', Path: '/owned/film.mkv' }
    ]);
    await new Promise(setImmediate);
    const [outside, showA, showB] = e.node('#mdIssueList').innerHTML.split('<section class="mdCard mdStaleShow">');
    assert.doesNotMatch(outside, /one\.mkv/);
    assert.match(showA, /Stale episodes: 2/);
    assert.match(showA, /Remove 1/);
    assert.match(showA, /Ignore 2/);
    assert.match(showA, /<details[^>]*><summary>Episodes<\/summary>/);
    assert.doesNotMatch(showA, /one\.mkv/);
    assert.doesNotMatch(showB, /other\.mkv/);
    groupA.details.open = true;
    groupA.details.fire('toggle');
    const expanded = groupA.content.innerHTML;
    assert.match(expanded, /one\.mkv/);
    assert.match(expanded, /three\.mkv/);
    assert.match(expanded, /Never played/);
    assert.match(expanded, /data-issue="1"[\s\S]*?mdApprove/);
    assert.doesNotMatch(expanded, /other\.mkv|film\.mkv/);
    assert.equal(groupB.content.innerHTML, '');
    groupA.buttons[0].fire('click');
    assert.match(e.confirmations[0], /1 eligible.*Same & Show/);
    assert.deepEqual(e.groupRequests, []);
    e.confirm();
    groupA.buttons[0].fire('click');
    groupB.buttons[1].fire('click');
    assert.deepEqual(e.groupRequests, [
        { ids: [1], action: 'Approve', seriesId: first },
        { ids: [2], action: 'Dismiss', seriesId: second }
    ]);
    assert.equal(e.tab.filteredIds(true).length, 0);
    assert.deepEqual(Array.from(e.tab.clearableIds()), [1, 2, 4]);
});

test('A queued-only show explains why Remove is disabled and keeps the two themed controls', async () => {
    const e = issuesEnvironment();
    const seriesId = 'd'.repeat(32);
    e.tab.activate();
    e.pending[0].resolve([{ Id: 9, Type: 'Stale', Status: 'Queued', StaleSeriesId: seriesId, StaleSeriesName: 'Queued show' }]);
    await new Promise(setImmediate);
    const markup = e.node('#mdIssueList').innerHTML;
    assert.match(markup, /Queued for removal: 1/);
    assert.match(markup, /button-submit mdStaleRemove[^>]* disabled[^>]*>Remove<\/button>/);
    assert.match(markup, /raised mdStaleIgnore[^>]*>Ignore 1<\/button>/);
    assert.equal(e.node('#mdClearAllIssues').style.display, '');
    assert.deepEqual(Array.from(e.tab.clearableIds('Queued')), [9]);
    const css = fs.readFileSync(path.join(config, 'styles', 'issues.css'), 'utf8');
    assert.match(css, /\.mdIssueCard \.mdApprove,\s*#MediaDashConfigPage \.mdStaleShowButtons \.mdStaleRemove,/);
    assert.match(css, /\.mdIssueCard \.mdDismiss,\s*#MediaDashConfigPage \.mdStaleShowButtons \.mdStaleIgnore/);
});

test('A 335-episode show stays one card and filtering narrows group approval', async () => {
    const e = issuesEnvironment();
    const seriesId = 'c'.repeat(32);
    const show = e.group(seriesId);
    const episodes = Array.from({ length: 335 }, (_, index) => ({
        Id: index + 1, Type: 'Stale', Status: 'Detected', StaleSeriesId: seriesId, StaleSeriesName: 'Long Show',
        FileName: 'episode-' + (index + 1) + '.mkv', Path: '/owned/episodes/' + (index + 1) + '.mkv'
    }));
    e.tab.activate();
    e.pending[0].resolve(episodes);
    await new Promise(setImmediate);
    const list = e.node('#mdIssueList');
    assert.equal((list.innerHTML.match(/<section class="mdCard mdStaleShow">/g) || []).length, 1);
    assert.match(list.innerHTML, /Remove 335/);
    assert.equal(e.node('#mdIssuePager').style.display, 'none');
    assert(!list.innerHTML.includes('episode-335.mkv'));
    show.buttons.forEach(button => button.handlers.clear());
    show.details.handlers.clear();
    e.node('#mdIssueFilter').value = 'episode-335.mkv';
    e.tab.render();
    assert.match(list.innerHTML, /Remove 1/);
    e.confirm();
    show.buttons[0].fire('click');
    assert.deepEqual(e.groupRequests, [{ ids: [335], action: 'Approve', seriesId }]);
});

test('A post-clear reload ignores older issue data still in flight', async () => {
    const e = issuesEnvironment();
    e.tab.activate();
    e.tab.activate(true);
    assert.equal(e.pending.length, 2);
    e.pending[1].resolve([]);
    await new Promise(setImmediate);
    e.pending[0].resolve([{ Id: 1, Type: 'Stale', Status: 'Detected', FileName: 'cleared.mkv' }]);
    await new Promise(setImmediate);
    assert.doesNotMatch(e.node('#mdIssueList').innerHTML, /cleared\.mkv/);
    assert.equal(e.tab.clearableIds().length, 0);
});

test('Clear all includes queued fixes only after the confirmation names them', async () => {
    const code = source('page-controller.js');
    const start = code.indexOf("view.querySelector('#mdClearAllIssues').addEventListener");
    const end = code.indexOf("view.querySelector('#mdToggleIgnored').addEventListener", start);
    const calls = [];
    let onClick, ignored = false, confirmed = false;
    const prompts = [];
    const ctx = {
        view: { querySelector: () => ({ addEventListener: (_, handler) => { onClick = handler; } }) },
        issuesTab: { showingIgnored: () => ignored, clearableIds: status => status === 'Queued' ? [9, 10] : [], filteredIds: () => [2, 3], activate() {} },
        window: { confirm: msg => { prompts.push(msg); return confirmed; } },
        STR: { clearAllQueuedConfirm: 'Clear {0} and cancel {1} queued?', unignoreAllConfirm: 'Unignore {0}?' },
        fmt: (s, n, q) => s.replace('{0}', n).replace('{1}', q), refresh() {},
        bulkIssueAction(ids, action, series, queued) { calls.push({ ids: Array.from(ids), action, queued: Array.from(queued) }); return Promise.resolve(ids.length + queued.length); }
    };
    vm.runInNewContext(code.slice(start, end), ctx);
    onClick();
    assert.equal(prompts[0], 'Clear 2 and cancel 2 queued?');
    assert.deepEqual(calls, []);
    confirmed = true;
    onClick();
    ignored = true;
    onClick();
    await new Promise(setImmediate);
    assert.deepEqual(calls, [{ ids: [], action: 'Clear', queued: [9, 10] }, { ids: [2, 3], action: 'Revert', queued: [] }]);
});

test('Legacy move findings offer a scan instead of settings or approval', async () => {
    const scans = [];
    const e = issuesEnvironment(type => scans.push(type));
    e.tab.activate();
    e.pending[0].resolve([{ Id: 1, Type: 'Ungrouped', Status: 'Detected', Path: '/tv/show',
        FileName: 'show', DetailsJson: '{}', FixRequiresRescan: true,
        FixBlockedReason: 'Re-scan this item before approval so you can review its complete, current move preview.' }]);
    await new Promise(setImmediate);
    const markup = e.node('#mdIssueList').innerHTML;
    assert.match(markup, /id="mdIssueRescanReason-1">Re-scan this item before approval/);
    assert.match(markup, /mdIssueRescan[^>]+aria-describedby="mdIssueRescanReason-1"/);
    assert.match(markup, /Scan now/);
    assert.doesNotMatch(markup, /mdIssueSettings|class="[^"]*mdApprove/);
    assert.equal(e.tab.filteredIds(true).length, 0);
    e.node('.mdIssueRescan').setAttribute('data-type', 'Ungrouped');
    e.node('.mdIssueRescan').fire('click');
    assert.deepEqual(scans, ['Ungrouped']);
});

test('An occupied move confirms the incoming file and sends only the issue and plan revision', async () => {
    const e = issuesEnvironment();
    const reason = 'The destination is already occupied.';
    e.tab.activate();
    e.pending[0].resolve([{ Id: 7, Type: 'Ungrouped', Status: 'Detected', Path: '/incoming/folder',
        FileName: 'film', FixBlockedReason: reason, OccupiedRecyclePath: '/incoming/folder/film.mkv',
        OccupiedRecycleFingerprint: 'a'.repeat(64) },
    { Id: 8, Type: 'Ungrouped', Status: 'Detected', Path: '/other', FileName: 'other', FixBlockedReason: reason }]);
    await new Promise(setImmediate);
    const markup = e.node('#mdIssueList').innerHTML;
    assert.equal((markup.match(/Move to Recycle Bin/g) || []).length, 1);
    const button = e.node('.mdRecycleOccupied');
    button.setAttribute('data-id', '7');
    button.closest = () => null;
    button.fire('click');
    assert.deepEqual(e.posted, []);
    assert.match(e.confirmations[0], /incoming\/folder\/film\.mkv/);
    assert.match(e.confirmations[0], /destination stays untouched/);
    e.confirm();
    button.fire('click');
    assert.deepEqual(e.posted, ['Files/RecycleOccupied/7?fingerprint=' + 'a'.repeat(64)]);
});

test('Report-only orphan debris links to Files but never offers approval or settings', async () => {
    const e = issuesEnvironment();
    const reason = 'This folder contains files MediaDash cannot confirm are safe to remove. Review the folder in Files.';
    e.tab.activate();
    e.pending[0].resolve([{ Id: 1, Type: 'OrphanedDebris', Status: 'Detected', Path: '/tv/leftover',
        FileName: 'leftover', DetailsJson: '{}', ReportOnly: true, SuggestedFix: reason, FixBlockedReason: reason }]);
    await new Promise(setImmediate);
    const markup = e.node('#mdIssueList').innerHTML;
    assert.equal(markup.split(reason).length - 1, 1);
    assert.match(markup, /mdIssuePath.*data-path="\/tv\/leftover"/);
    assert.match(markup, /mdDismiss/);
    assert.doesNotMatch(markup, /mdIssueSettings|mdIssueRescan|class="[^"]*mdApprove/);
    assert.equal(e.tab.filteredIds(true).length, 0);
});

test('Issue rescan uses the existing scan flow and never cancels an active scan', () => {
    const code = source('page-controller.js');
    const start = code.indexOf('rescan: function (type) {');
    const end = code.indexOf('\n                        },', start);
    const calls = [];
    const ctx = { showTab: tab => calls.push(tab), requestScan: targeted => calls.push(targeted), overviewTab: { busy: {}, lastStatus: {} },
        view: { querySelector: () => ({ disabled: false }) } };
    const rescan = vm.runInNewContext('({' + code.slice(start, end) + '\n}}).rescan', ctx);
    rescan();
    assert.deepEqual(calls, ['overview', false]);
    calls.length = 0;
    rescan('Ungrouped');
    assert.deepEqual(calls, ['overview', true]);
    calls.length = 0;
    ctx.overviewTab.lastStatus.IsScanning = true;
    rescan();
    assert.deepEqual(calls, ['overview']);
    calls.length = 0;
    ctx.overviewTab.lastStatus.IsScanning = false;
    ctx.overviewTab.busy.scan = true;
    rescan();
    assert.deepEqual(calls, ['overview']);
});

test('Ungrouped rescans save dirty settings and use only the ungrouped endpoint', async () => {
    const code = source('page-controller.js');
    const start = code.indexOf('function requestScan(scope)');
    const end = code.indexOf('function schedulePoll()', start);
    assert(start >= 0 && end > start);
    const calls = [];
    let save;
    const ctx = { overviewTab: { busy: {}, setProgress() {} }, STR: { scanStarting: 'Scanning' },
        view: { querySelector: () => ({ textContent: '' }) },
        settingsTab: { mdSettingsDirty: true, saveSettingsAsync: () => new Promise(resolve => { save = resolve; }) },
        post: route => { calls.push(route); return Promise.resolve(); }, lifetime: { timeout() {} }, refresh() {} };
    vm.runInNewContext(code.slice(start, end), ctx);
    ctx.requestScan(true);
    assert.deepEqual(calls, []);
    save(); await new Promise(setImmediate);
    assert.deepEqual(calls, ['Scan/Ungrouped']);
    ctx.settingsTab.mdSettingsDirty = false;
    ctx.requestScan(false); await new Promise(setImmediate);
    assert.deepEqual(calls, ['Scan/Ungrouped', 'Scan']);
    ctx.settingsTab.mdSettingsDirty = true;
    ctx.settingsTab.saveSettingsAsync = () => Promise.reject(new Error('cancelled'));
    ctx.requestScan(true); await new Promise(setImmediate);
    assert.deepEqual(calls, ['Scan/Ungrouped', 'Scan']);
});

test('Scan picker runs only the ticked scans and reports a refused start', async () => {
    const code = source('page-controller.js');
    const start = code.indexOf('function requestScan(scope)');
    const end = code.indexOf('function schedulePoll()', start);
    assert(start >= 0 && end > start);
    const requests = [], ordinaryPosts = [];
    let reply = Promise.resolve();
    const state = { textContent: '' };
    const ctx = { overviewTab: { busy: {}, setProgress() {} }, STR: { scanStarting: 'Scanning' },
        view: { querySelector: sel => sel === '#mdScanState' ? state : { textContent: '' } },
        settingsTab: { mdSettingsDirty: false }, post: route => { ordinaryPosts.push(route); return Promise.resolve(); },
        api: { ajax: req => { requests.push(req); return reply; } }, ApiClient: { getUrl: p => '/' + p },
        errorMessage: () => 'A scan is already running.', lifetime: { timeout() {} }, refresh() {} };
    vm.runInNewContext(code.slice(start, end), ctx);
    ctx.requestScan(['Ungrouped', 'Duplicate']); await new Promise(setImmediate);
    assert.equal(requests.length, 1);
    assert.equal(requests[0].url, '/MediaDash/Scan/Selected');
    assert.deepEqual(JSON.parse(requests[0].data), { Types: ['Ungrouped', 'Duplicate'] });
    ctx.requestScan(false); await new Promise(setImmediate);
    assert.deepEqual(ordinaryPosts, ['Scan']);
    assert.equal(requests.length, 1);
    reply = Promise.reject(new Error('409'));
    ctx.requestScan(['Ungrouped']); await new Promise(setImmediate);
    assert.equal(ctx.overviewTab.busy.scan, false);
    assert.match(state.textContent, /Scan not started.*already running/);
});

test('Scan picker greys out scans switched off in Settings and remembers the last selection', () => {
    const code = source('page-controller.js');
    const start = code.indexOf('var scanPickSelection');
    const end = code.indexOf('function schedulePoll()', start);
    assert(start >= 0 && end > start);
    const nodes = {};
    const node = sel => nodes[sel] || (nodes[sel] = { style: {}, textContent: '', innerHTML: '', disabled: false, value: '',
        focus() {}, querySelector: () => null });
    let checked = [];
    let configAvailable = true;
    node('#mdModeStale').value = 'ManualApprove'; // Default before Settings opens.
    const scans = [];
    const ctx = { esc: s => String(s), PLUGIN_ID: 'x', STR: { types: { Ungrouped: { title: 'Ungrouped media' }, Duplicate: { title: 'Duplicates' } } },
        settingsTab: { mdSettingsDirty: false, FIX_TYPES: [{ key: 'Duplicate', mode: 'DuplicateFixMode' }, { key: 'Ungrouped', mode: 'UngroupedFixMode' }, { key: 'Stale', mode: 'StaleFixMode' }] },
        overviewTab: { busy: {}, lastStatus: {} }, requestScan: types => scans.push(types),
        api: { configuration: () => ({ then: (ok, reject) => configAvailable ? ok({ DuplicateFixMode: 'ManualApprove', UngroupedFixMode: 'ManualApprove', StaleFixMode: 0 }) : reject() }) },
        view: { querySelector: node, querySelectorAll: () => checked.map(value => ({ value })) } };
    vm.runInNewContext(code.slice(start, end) + ';this.api_ = { openScanPicker, runPickedScans };', ctx);
    ctx.api_.openScanPicker();
    const markup = node('#mdScanPickList').innerHTML;
    assert.equal(node('#mdScanPickDialog').style.display, 'flex');
    assert.doesNotMatch(markup, /checked/);
    assert.match(markup, /value="Stale" disabled/);
    assert.match(markup, /Off in Settings/);
    assert(markup.indexOf('Duplicates') < markup.indexOf('Ungrouped media') && markup.indexOf('Ungrouped media') < markup.indexOf('Stale'));
    assert.equal(node('#mdScanPickRun').disabled, true);
    checked = ['Ungrouped'];
    ctx.api_.runPickedScans();
    assert.equal(JSON.stringify(scans), '[["Ungrouped"]]');
    assert.equal(node('#mdScanPickDialog').style.display, '');
    ctx.api_.openScanPicker();
    assert.match(node('#mdScanPickList').innerHTML, /value="Ungrouped" checked/);
    ctx.settingsTab.mdSettingsDirty = true;
    node('#mdModeDuplicate').value = 'Off';
    ctx.api_.openScanPicker();
    assert.match(node('#mdScanPickList').innerHTML, /value="Duplicate" disabled/);
    assert.doesNotMatch(node('#mdScanPickList').innerHTML, /value="Stale" disabled/);
    ctx.settingsTab.mdSettingsDirty = false;
    configAvailable = false;
    node('#mdScanPickDialog').style.display = '';
    ctx.api_.openScanPicker();
    assert.equal(node('#mdScanPickDialog').style.display, '');
    assert.match(node('#mdScanState').textContent, /could not load.*settings/i);
    configAvailable = true;
    ctx.overviewTab.lastStatus.IsScanning = true;
    node('#mdScanPickDialog').style.display = '';
    ctx.api_.openScanPicker();
    assert.equal(node('#mdScanPickDialog').style.display, '');
});

test('Managed artwork shows the metadata path and opens its Jellyfin item instead of Files', async () => {
    const e = issuesEnvironment();
    e.tab.activate();
    e.pending[0].resolve([{ Id: 1, Type: 'CorruptArtwork', Status: 'Detected',
        Path: '/metadata/library/poster.jpg', FileName: 'poster.jpg', DetailsJson: '{"reason":"missing"}',
        SuggestedFix: 'Artwork is unreadable. Approve to delete this file.',
        ItemId: '3f382d12-db31-3a8f-a5c0-1c5236b31210', FixBlockedReason: 'Owner is disabled.' }]);
    await new Promise(setImmediate);
    const markup = e.node('#mdIssueList').innerHTML;
    assert.match(markup, /metadata\/library\/poster.jpg/);
    assert.doesNotMatch(markup, /class="fieldDescription mdIssuePath"/);
    assert.match(markup, /mdOpenInJellyfin.*Open item in Jellyfin/);
    assert.match(markup, /mdIssueTagChip">Missing artwork/);
    assert.match(markup, /the file was missing when MediaDash checked it/);
    assert.doesNotMatch(markup, /Approve to delete this file/);
    const row = e.node('#mdIssueList');
    e.tab.activate();
    e.pending[1].resolve([{ Id: 2, Type: 'CorruptArtwork', Status: 'Detected', FileName: 'poster.jpg',
        Path: '/metadata/library/poster.jpg', DetailsJson: '{"reason":"decode error"}' }]);
    await new Promise(setImmediate);
    assert.match(row.innerHTML, /mdIssueTagChip">Corrupt artwork/);
});

test('Bulk approval excludes blocked, queued and needs-review rows without changing dismissal selection', async () => {
    const e = issuesEnvironment();
    const issue = { Type: 'Quality', Status: 'Detected', Path: '/movie.mkv', FileName: 'movie.mkv', DetailsJson: '{}', Warnings: [] };
    e.tab.activate(); e.pending[0].resolve([
        { ...issue, Id: 1 }, { ...issue, Id: 2, FixBlockedReason: 'Disabled' },
        { ...issue, Id: 3, Status: 'Queued' }, { ...issue, Id: 4, Warnings: [{ blocking: true, message: 'Needs consent' }] }
    ]); await new Promise(setImmediate);
    assert.deepEqual(Array.from(e.tab.filteredIds(true)), [1]);
    assert.deepEqual(Array.from(e.tab.filteredIds()), [1, 2, 3, 4]);
    assert.match(e.node('.mdApproveAllLabel').textContent, /1/);
    assert.match(e.node('#mdIssueList').innerHTML, /Needs consent/);
});

test('Failed fix startup clears the busy state and displays the server explanation', async () => {
    const e = overviewEnvironment(), alerts = [];
    const ctx = { view: { querySelector: e.node }, overviewTab: e.tab, STR: { fixStartFailed: 'Could not start fixes.' },
        post: () => Promise.reject({ responseText: 'Task unavailable' }), errorMessage: err => err.responseText,
        Dashboard: { alert: item => alerts.push(item) }, lifetime: { timeout() {} }, refresh() {} };
    const code = source('page-controller.js');
    const start = code.indexOf("view.querySelector('#mdFixNow').addEventListener('click'");
    const end = code.indexOf('// Right-click (desktop)', start);
    assert(start >= 0 && end > start);
    vm.runInNewContext(code.slice(start, end), ctx);
    e.node('#mdFixNow').fire('click'); await new Promise(setImmediate);
    assert.equal(e.tab.busy.fix, false);
    assert.match(e.node('#mdScanState').textContent, /Task unavailable/);
    assert.equal(alerts[0].message, 'Task unavailable');
});

test('Rejected approval keeps the row detected and reports the error', async () => {
    const nodes = new Map();
    const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, { textContent: '', style: {}, getAttribute: () => '1', querySelector: node });
        return nodes.get(selector);
    };
    const ctx = { window: { MediaDash: {} } };
    vm.runInNewContext(source('tabs/issues-tab.js').replace('filteredIds: function', 'rowAction: rowAction, filteredIds: function'), ctx);
    const tab = ctx.window.MediaDash.createIssuesTab({
        root: { querySelector: node }, strings: { issueActionFailed: 'Could not update this issue.' },
        post: () => Promise.reject({ statusText: 'Settings changed' }), errorMessage: err => err.statusText
    });
    const button = { getAttribute: () => '1', closest: () => node('row') };
    tab.rowAction(button, 'Approve', 'Approved');
    assert.equal(button.disabled, true);
    await new Promise(setImmediate);
    assert.equal(button.disabled, false);
    assert.match(node('.mdRowMsg').textContent, /Settings changed/);
    assert.equal(node('row').style.opacity, undefined);
});

test('Fetch errors expose the server reason and suppress it if the page closes while reading', async () => {
    const ctx = { window: {} }; vm.createContext(ctx);
    vm.runInContext(source('page-lifetime.js'), ctx); vm.runInContext(source('api-client.js'), ctx);
    const life = ctx.window.MediaDash.createPageLifetime(); life.start();
    let finish;
    const response = { status: 409, statusText: 'Conflict', text() {}, clone() { return { text: () => new Promise(resolve => { finish = resolve; }) }; } };
    const api = ctx.window.MediaDash.createApi(life, { ajax: () => Promise.reject(response) });
    const request = api.ajax({}); await new Promise(setImmediate);
    finish('"Detect only is read-only"');
    await assert.rejects(request, error => error === response && error.responseText.includes('Detect only'));
    let rendered = false;
    api.ajax({}).catch(() => { rendered = true; }); await new Promise(setImmediate);
    life.stop(); finish('old failure'); await new Promise(setImmediate);
    assert.equal(rendered, false);
});

test('Fetch conflict bodies retain the structured replacement preview', async () => {
    const ctx = { window: {} }; vm.createContext(ctx);
    vm.runInContext(source('page-lifetime.js'), ctx); vm.runInContext(source('api-client.js'), ctx);
    const life = ctx.window.MediaDash.createPageLifetime(); life.start();
    const preview = { Fingerprint: 'b'.repeat(64), Paths: [], BlockingReasons: ['Changed destination'] };
    const response = { status: 409, text() {}, clone() { return { text: () => Promise.resolve(JSON.stringify(preview)) }; } };
    const api = ctx.window.MediaDash.createApi(life, { ajax: () => Promise.reject(response) });
    await assert.rejects(api.ajax({ dataType: 'json' }), error => error === response && error.responseJSON?.Fingerprint === preview.Fingerprint);
});

test('Failed playability repair offers Delete and Ignore with disposal explained', async () => {
    const e = issuesEnvironment();
    e.tab.activate();
    e.pending[0].resolve([{ Id: 7, Type: 'Playability', Status: 'Detected', Path: '/owned/movie.mkv', FileName: 'movie.mkv', DetailsJson: '{}', RepairFailed: true, SuggestedFix: 'Repair failed; deletion needs approval.', Warnings: [{ Blocking: true, Message: 'Repair failed.' }] }]);
    await new Promise(setImmediate);
    const rendered = e.node('#mdIssueList').innerHTML;
    assert.match(rendered, /mdApprove[^>]*><span>Delete<\/span>/);
    assert.match(rendered, /mdDismiss/);
    assert.match(rendered, /recycle bin after failed repair/);
});

test('Issues request failure is visible and Retry recovers without an empty-success message', async () => {
    const e = issuesEnvironment();
    e.tab.activate(); e.pending[0].reject(new Error('HTTP 500'));
    await new Promise(setImmediate);
    assert.equal(e.node('#mdIssueLoadError').style.display, '');
    assert.match(e.node('#mdIssueLoadErrorText').textContent, /load issues/i);
    assert.doesNotMatch(e.node('#mdIssueList').innerHTML, /No issues/);
    e.node('#mdIssueLoadRetry').onclick();
    assert.equal(e.pending.length, 2);
    e.pending[1].resolve([]); await new Promise(setImmediate);
    assert.equal(e.node('#mdIssueLoadError').style.display, 'none');
    assert.match(e.node('#mdIssueList').innerHTML, /No issues/);
});

test('A failed or malformed Issues refresh retains previously displayed rows', async () => {
    const e = issuesEnvironment();
    e.tab.activate();
    e.pending[0].resolve([{ Id: 7, Type: 'Quality', Status: 'Detected', Path: '/owned/movie.mkv', FileName: 'movie.mkv', DetailsJson: '{}', Warnings: [] }]);
    await new Promise(setImmediate);
    assert.match(e.node('#mdIssueList').innerHTML, /movie\.mkv/);
    const previous = e.node('#mdIssueList').innerHTML;
    e.tab.activate(); e.pending[1].reject(new Error('HTTP 500'));
    await new Promise(setImmediate);
    assert.equal(e.node('#mdIssueList').innerHTML, previous);
    assert.equal(e.tab.count(), 1);
    assert.equal(e.node('#mdIssueLoadError').style.display, '');
    e.node('#mdIssueLoadRetry').onclick(); e.pending[2].resolve({ wrong: 'shape' });
    await new Promise(setImmediate);
    assert.equal(e.tab.count(), 1);
    assert.equal(e.node('#mdIssueList').innerHTML, previous);
    assert.equal(e.node('#mdIssueLoadError').style.display, '');
});

test('A failure for the previous Issues view does not report failure in the new view', async () => {
    const e = issuesEnvironment();
    e.tab.activate(); e.tab.toggleShowIgnored();
    e.pending[0].reject(new Error('old open-view failure'));
    await new Promise(setImmediate);
    assert.equal(e.pending.length, 2);
    assert.equal(e.pending[1].url, 'Issues?status=Dismissed');
    assert.notEqual(e.node('#mdIssueLoadError').style.display, '');
    e.pending[1].resolve([]); await new Promise(setImmediate);
    assert.equal(e.node('#mdIssueLoadError').style.display, 'none');
});

test('A newer attempt message with the same timestamp replaces the displayed failure', async () => {
    const e = issuesEnvironment();
    const row = { Id: 7, Type: 'Quality', Status: 'Queued', Path: '/owned/movie.mkv', FileName: 'movie.mkv', DetailsJson: '{}', Warnings: [], LastAttemptSuccess: false, LastAttemptAtUtc: '2026-10-12T00:00:00Z', LastAttemptMessage: 'older attempt' };
    e.tab.activate(); e.pending[0].resolve([row]);
    await new Promise(setImmediate);
    assert.match(e.node('#mdIssueList').innerHTML, /older attempt/);
    e.tab.activate(); e.pending[1].resolve([Object.assign({}, row, { LastAttemptMessage: 'newer attempt' })]);
    await new Promise(setImmediate);
    assert.match(e.node('#mdIssueList').innerHTML, /newer attempt/);
});

function overviewEnvironment() {
    const nodes = new Map();
    const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, Object.assign(element(), {
            style: {}, textContent: '', innerHTML: '', classList: { toggle() {} },
            querySelector: node, querySelectorAll: () => []
        }));
        return nodes.get(selector);
    };
    const ctx = { window: { MediaDash: {} }, localStorage: { getItem: () => null } };
    vm.runInNewContext(source('dom-helpers.js'), ctx);
    vm.runInNewContext(source('tabs/overview-tab.js'), ctx);
    const tab = ctx.window.MediaDash.createOverviewTab({
        view: { querySelector: node, querySelectorAll: () => [] }, STR: ctx.window.MediaDash.STR,
        fmt: ctx.window.MediaDash.fmt, esc: String, bytes: String,
        updateTabBadge() {}, schedulePoll() {}, bannerDismissed: () => false
    });
    return { tab, node };
}

test('Scan progress advances within a long scanner while retaining the completed-stage count', () => {
    const e = overviewEnvironment();
    e.tab.renderStatus({ IsScanning: true, ScanProgress: 73.6, ScanScannersDone: 1, ScanScannersTotal: 2 }, true);
    assert.match(e.node('#mdScanState').textContent, /74%/);
    assert.match(e.node('#mdScanState').textContent, /1 \/ 2 scanners done/);
    assert.equal(e.node('#mdProgressFill').style.width, '74%');
    e.tab.renderStatus({ IsScanning: true, ScanProgress: null, ScanScannersDone: 1, ScanScannersTotal: 2 }, true);
    assert.equal(e.node('#mdProgressFill').style.width, '50%');
});

test('Refreshing during a fix shows the server progress, not zero from a new queue baseline', () => {
    const before = overviewEnvironment();
    const initial = { IsFixing: true, FixProgress: 3, PendingFixCount: 200 };
    const running = { IsFixing: true, FixProgress: 21.67, PendingFixCount: 159, CurrentOperationProgress: 0.46 };
    before.tab.renderStatus(initial, true);
    before.tab.renderStatus(running, true);
    const reloaded = overviewEnvironment();
    reloaded.tab.renderStatus(running, true);
    const label = reloaded.node('#mdScanState').textContent;
    assert.match(label, /22%/);
    assert.match(label, /159 queued/);
    assert.match(label, /this file 46%/);
    assert.equal(label, before.node('#mdScanState').textContent);
    assert.equal(reloaded.node('#mdProgressFill').style.width, '22%');
    reloaded.tab.renderStatus({ IsFixing: true, FixProgress: null, PendingFixCount: 159 }, true);
    assert.doesNotMatch(reloaded.node('#mdScanState').textContent, /0%/);
    assert.equal(reloaded.node('#mdProgressWrap').style.display, 'none');
});

test('Grouping file activity stays visible while the overall scanner percentage is unchanged', () => {
    const e = overviewEnvironment();
    const status = { IsScanning: true, ScanProgress: 15, CurrentActivity: '/tv/Show/episode.mkv' };
    e.tab.renderStatus({ ...status, CurrentActivityLabel: 'Checking move files (1/10; 25% of file)' }, true);
    assert.match(e.node('#mdActivity').textContent, /25% of file.*episode.mkv/);
    e.tab.renderStatus({ ...status, CurrentActivityLabel: 'Checking move files (1/10; 50% of file)' }, true);
    assert.match(e.node('#mdActivity').textContent, /50% of file.*episode.mkv/);
    assert.equal(e.node('#mdProgressFill').style.width, '15%');
    e.tab.renderStatus({ IsScanning: false }, true);
    assert.equal(e.node('#mdActivity').textContent, '');
});

test('System performance displays disk rates next to GPU and distinguishes zero from unavailable', () => {
    const e = overviewEnvironment();
    e.tab.renderStatus({ System: { Platform: 'Linux', Disks: [{ Name: 'sda', ReadBytesPerSecond: 0, WriteBytesPerSecond: 1024 }] } }, true);
    assert.match(e.node('#mdSystem').innerHTML, /data-kind="gpu-0"[\s\S]*data-kind="disk-io-0"/);
    assert.match(e.node('[data-field="value"]').innerHTML, /Read 0\/s.*Write 1024\/s/);
    const title = index => e.node('.mdSysCell[data-kind="disk-io-' + index + '"] [data-field="title"]').textContent;
    assert.equal(title(0), 'Disk I/O · sda');
    e.tab.renderStatus({ System: { Platform: 'Linux', Disks: [{ Name: 'sda' }] } }, true);
    assert.match(e.node('[data-field="value"]').innerHTML, /Read .*N\/A.*Write .*N\/A/);
    e.tab.renderStatus({ System: { Platform: 'Windows', Disks: [{ Name: '0 C:' }, { Name: '1 D:' }] } }, true);
    assert.equal(title(0), 'Disk I/O · 0 C:');
    assert.equal(title(1), 'Disk I/O · 1 D:');
    const markup = e.node('#mdSystem').innerHTML;
    assert.match(markup, /aria-describedby="mdSysTip-disk-io-0"/);
    assert.match(markup, /aria-describedby="mdSysTip-disk-io-1"/);
    assert.equal((markup.match(/Network drive and NAS disk performance is unavailable/g) || []).length, 2);
});

test('Disk semicircle compares read and write on a shared scale that retains peaks and handles missing rates', () => {
    const e = overviewEnvironment();
    const render = (read, write) => {
        e.tab.renderStatus({ System: { Platform: 'Linux', Disks: [{ Name: 'sda', ReadBytesPerSecond: read, WriteBytesPerSecond: write }] } }, true);
        return e.node('[data-field="value"]').innerHTML;
    };
    const arcs = markup => Array.from(markup.matchAll(/stroke-dasharray="([\d.]+) 100"/g), match => Number(match[1]));
    let markup = render(2097152, 1048576);
    assert.match(markup, /<svg[^>]*class="mdDiskGauge"/);
    assert.deepEqual(arcs(markup), [100, 50]);
    assert.match(markup, /mdDiskRead/);
    assert.match(markup, /mdDiskWrite/);
    assert.deepEqual(arcs(render(524288, 0)), [25, 0]);
    markup = render(null, -1);
    assert.deepEqual(arcs(markup), [0, 0]);
    assert.match(markup, /Read .*N\/A.*Write .*N\/A/);
    assert.doesNotMatch(markup, /NaN|Infinity/);
    assert.deepEqual(arcs(render(Infinity, NaN)), [0, 0]);
});

test('A fix completing between polls keeps its no-work explanation visible', () => {
    const e = overviewEnvironment();
    e.tab.renderStatus({ IsFixing: false }, true);
    e.tab.busy.fix = true;
    const status = { IsFixing: false, LastFixRun: { FinishedAtUtc: '2026-10-13T01:00:00Z', NoWorkReason: 'No fixes ran. Re-enable the fixer in Settings → Fix order.' } };
    status.FixPauseReason = status.LastFixRun.NoWorkReason;
    e.tab.renderStatus(status, true);
    assert.equal(e.node('#mdScanState').textContent, status.LastFixRun.NoWorkReason);
    for (let poll = 0; poll < 3; poll++) e.tab.renderStatus(status, true);
    assert.equal(e.node('#mdFixPauseNote').style.display, 'flex');
    assert.equal(e.node('#mdFixPauseText').textContent, status.LastFixRun.NoWorkReason);
    assert.equal(e.node('#mdFixIgnoreActivity').style.display, 'none');
    e.tab.renderStatus({ IsFixing: true, LastFixRun: status.LastFixRun }, true);
    assert.equal(e.node('#mdFixPauseNote').style.display, 'none');
    // A cancellation can leave the older summary intact, but the new run resets its current note.
    e.tab.renderStatus({ IsFixing: false, LastFixRun: status.LastFixRun }, true);
    assert.equal(e.node('#mdFixPauseNote').style.display, 'none');
    e.tab.renderStatus({ IsFixing: false, LastFixRun: { FinishedAtUtc: '2026-10-13T01:01:00Z', Attempted: 1, Succeeded: 1 } }, true);
    assert.equal(e.node('#mdFixPauseNote').style.display, 'none');
});

test('An early safety pause remains visible after the task returns', () => {
    const e = overviewEnvironment();
    e.tab.renderStatus({ IsFixing: false, FixPauseReason: 'Recycle bin is full.' }, true);
    assert.equal(e.node('#mdFixPauseText').textContent, 'Recycle bin is full.');
    assert.equal(e.node('#mdFixPauseNote').style.display, 'flex');
    assert.equal(e.node('#mdFixIgnoreActivity').style.display, 'none');
    e.tab.renderStatus({ IsFixing: true, FixPauseReason: 'Playback is active.' }, true);
    assert.equal(e.node('#mdFixIgnoreActivity').style.display, '');
});

test('Run fixes now asks the server for an explanation even with no pending fixes', async () => {
    const e = overviewEnvironment(), calls = [];
    const ctx = { view: { querySelector: e.node }, overviewTab: e.tab, STR: {},
        post: path => { calls.push(path); return Promise.resolve(); }, lifetime: { timeout() {} }, refresh() {} };
    e.tab.renderStatus({ PendingFixCount: 0 }, true);
    const code = source('page-controller.js');
    const start = code.indexOf("view.querySelector('#mdFixNow').addEventListener('click'");
    const end = code.indexOf('// Right-click (desktop)', start);
    assert(start >= 0 && end > start);
    vm.runInNewContext(code.slice(start, end), ctx);
    e.node('#mdFixNow').fire('click', {});
    await new Promise(setImmediate);
    assert.deepEqual(calls, ['Fix']);
    assert.equal(e.tab.busy.fix, true);
});

function filesMenuEnvironment() {
    const nodes = new Map(), requests = [], alerts = [], cleanups = [], timers = new Map();
    let timerId = 0;
    const node = selector => {
        if (!nodes.has(selector)) nodes.set(selector, Object.assign(element(), {
            style: { display: 'none' }, getBoundingClientRect: () => ({ left: 0, top: 0, width: 230, height: 80 }), textContent: '', value: '',
            focus() {}, contains: () => false, querySelector: node, querySelectorAll: () => [],
            click() { this.fire('click', { stopPropagation() {} }); }
        }));
        return nodes.get(selector);
    };
    const ctx = { window: { MediaDash: {}, innerWidth: 200, innerHeight: 150, alert: m => alerts.push(m) },
        document: element(), ApiClient: { getUrl: p => p },
        setTimeout(fn) { timers.set(++timerId, fn); return timerId; }, clearTimeout(id) { timers.delete(id); } };
    vm.runInNewContext(source('dom-helpers.js'), ctx);
    vm.runInNewContext(source('tabs/files-tab.js').replace('get currentFilePath()',
        'bindCtxMenu: bindCtxMenu, openCtxMenu: openCtxMenu, submitManualIssue: submitManualIssue, extractErrorMessage: extractErrorMessage, setListing: function(d) { currentFileListing = d; }, get currentFilePath()'), ctx);
    const api = () => new Promise(() => {});
    api.ajax = options => { requests.push(JSON.parse(options.data)); return Promise.resolve({ Id: 1 }); };
    const files = ctx.window.MediaDash.createFilesTab({ api, view: { querySelector: node },
        lifetime: { own: fn => cleanups.push(fn) }, ownGlobal(target, type, fn) {
            target.addEventListener(type, fn); cleanups.push(() => target.removeEventListener(type, fn));
        } });
    files.currentFilePath = 'C:\\A'; files.setListing({}); files.bindCtxMenu();
    return { files, node, ctx, requests, alerts, cleanups, timers };
}

test('Files menu captures the clicked path for manual add and protection', async () => {
    const e = filesMenuEnvironment();
    e.files.openCtxMenu(190, 140, 'one.mkv', false);
    assert.equal(e.node('#mdFileCtxMenu').style.left, '8px');
    e.files.currentFilePath = 'C:\\B'; e.files.submitManualIssue('Quality');
    assert.equal(e.requests[0].Path, 'C:\\A\\one.mkv');
    e.files.currentFilePath = 'C:\\A'; e.files.openCtxMenu(0, 0, 'folder', true);
    e.files.currentFilePath = 'C:\\B'; e.node('[data-ctx="protect"]').click();
    e.node('#mdProtectAccept').click(); e.node('#mdProtectAccept').click();
    assert.equal(e.requests.length, 2);
    assert.equal(e.requests[1].Target, 'C:\\A\\folder');
    assert.equal(e.requests[1].ScannersMask, '*'); assert.equal(e.requests[1].FixersMask, '*');
    await Promise.resolve(); assert.equal(e.node('#mdProtectAccept').disabled, false);
});

test('Files menu handles keyboard actions, touch clicks and page lifecycle', () => {
    const e = filesMenuEnvironment(), menu = e.node('#mdFileCtxMenu'), list = e.node('#mdFileList');
    let activated = 0;
    menu.fire('keydown', { key: 'Enter', target: { closest: () => ({ click() { activated++; } }) }, preventDefault() {} });
    assert.equal(activated, 1);
    const row = { getAttribute: key => key === 'data-name' ? 'one.mkv' : '0' };
    list.fire('touchstart', { target: { closest: () => row }, touches: [{ clientX: 1, clientY: 1 }] });
    for (const fn of e.timers.values()) fn();
    let prevented = false;
    list.fire('click', { preventDefault() { prevented = true; }, stopImmediatePropagation() {} });
    assert.equal(prevented, true);
    e.node('[data-ctx="protect"]').click();
    e.ctx.document.fire('keydown', { key: 'Escape' });
    assert.equal(e.node('#mdProtectDialog').style.display, 'none');
    e.files.openCtxMenu(0, 0, 'one.mkv', false);
    e.cleanups.splice(0).forEach(fn => fn());
    assert.equal(menu.style.display, 'none'); assert.equal(e.timers.size, 0);
    assert.equal(e.ctx.document.handlers.get('click').size, 0);
    e.files.activateFiles(); assert.equal(e.ctx.document.handlers.get('click').size, 1);
});

test('Files menu decodes fetch and XHR error messages', async () => {
    const { files } = filesMenuEnvironment();
    assert.equal(await files.extractErrorMessage({ text: () => Promise.resolve('{"Error":"Outside library"}') }), 'Outside library');
    assert.equal(await files.extractErrorMessage({ responseText: '"Run a Jellyfin scan first."' }), 'Run a Jellyfin scan first.');
    assert.equal(await files.extractErrorMessage({ text: () => Promise.reject(new Error()) }, 'Failed'), 'Failed');
});

test('Protect dialog keeps keyboard focus inside and restores the opener', () => {
    const e = filesMenuEnvironment();
    const opener = { focus() { e.ctx.document.activeElement = this; } };
    e.ctx.document.activeElement = opener;
    for (const id of ['#mdProtectNote', '#mdProtectCancel', '#mdProtectAccept']) {
        e.node(id).focus = function () { e.ctx.document.activeElement = this; };
    }
    e.files.openCtxMenu(0, 0, 'one.mkv', false);
    e.node('[data-ctx="protect"]').click();
    assert.equal(e.ctx.document.activeElement, e.node('#mdProtectNote'));
    e.node('#mdProtectDialog').fire('keydown', { key: 'Tab', shiftKey: true, preventDefault() {} });
    assert.equal(e.ctx.document.activeElement, e.node('#mdProtectAccept'));
    e.node('#mdProtectCancel').click();
    assert.equal(e.ctx.document.activeElement, opener);
});
function environment() {
    const system = element(), drives = element(), timers = new Map();
    let menus = 0, timerId = 0;
    const ctx = {
        view: { querySelector: s => s === '#mdSystem' ? system : drives },
        showSysPerfCtxMenu() { menus++; }, showSmartCtxMenu() { menus++; },
        setTimeout(fn) { timers.set(++timerId, fn); return timerId; },
        clearTimeout(id) { timers.delete(id); }
    };
    vm.createContext(ctx);
    vm.runInContext(source('page-lifetime.js'), ctx);
    ctx.lifetime = ctx.MediaDash.createPageLifetime();
    ctx.ownGlobal = (target, name, fn, options) => {
        target.addEventListener(name, fn, options);
        ctx.lifetime.own(() => target.removeEventListener(name, fn, options));
    };
    ctx.deps = ctx;
    return { ctx, system, drives, timers, menus: () => menus };
}
const event = { target: { closest: () => ({}) }, preventDefault() {}, clientX: 1, clientY: 1, touches: [{ clientX: 1, clientY: 1 }] };

function languagePicker(locale = 'sv-SE') {
    const ctx = { window: {} };
    vm.createContext(ctx);
    vm.runInContext(source('dom-helpers.js'), ctx);
    vm.runInContext(source('tabs/settings-tab.js'), ctx);
    const tab = ctx.window.MediaDash.createSettingsTab({
        STR: ctx.window.MediaDash.STR, view: { querySelector: () => null },
        esc: s => s, currentLocale: () => locale
    });
    tab.populateLanguageDatalist();
    const hidden = { value: 'eng', closest: () => null }, input = Object.assign(element(), { value: '' });
    const render = { innerHTML: '', querySelectorAll: () => [] };
    const chip = Object.assign(element(), {
        querySelector: s => s === 'input[type=hidden]' ? hidden : s === '.mdChipInputRender' ? render : input
    });
    tab.wireChipInput(chip);
    return { tab, hidden, input };
}

test('language picker saves Swedish as swe for names and real ISO codes', () => {
    for (const selected of ['Swedish', 'swe', 'sv']) {
        const { hidden, input } = languagePicker();
        input.value = selected; input.fire('input');
        assert.equal(hidden.value, 'eng, swe', selected);
    }
});

test('typing Swedish does not commit Swahili at the sw prefix', () => {
    const { hidden, input } = languagePicker();
    for (const partial of ['S', 'Sw']) {
        input.value = partial; input.fire('input');
        assert.equal(hidden.value, 'eng', partial);
    }
    input.value = 'Swedish'; input.fire('input');
    assert.equal(hidden.value, 'eng, swe');
});

test('language names save canonical codes and do not duplicate existing English', () => {
    for (const [selected, expected] of [['English', 'eng'], ['Spanish', 'eng, spa'], ['Filipino', 'eng, fil']]) {
        const { hidden, input } = languagePicker();
        input.value = selected; input.fire('change');
        assert.equal(hidden.value, expected);
    }
});

test('Original selection accepts its code and displayed name alongside English', () => {
    for (const value of ['orig', 'Original language']) {
        const { hidden, input } = languagePicker();
        input.value = value; input.fire('change');
        assert.equal(hidden.value, 'eng, orig');
        input.value = value; input.fire('blur');
        assert.equal(hidden.value, 'eng, orig');
    }
});

test('wizard locale mapping uses real language codes', () => {
    for (const [locale, expected] of [['sv-SE', 'swe'], ['es-ES', 'spa'], ['ja-JP', 'jpn'], ['sw', 'eng'], ['nb-NO', 'nor'], ['nn-NO', 'nor'], ['fil-PH', 'fil']]) {
        assert.equal(languagePicker(locale).tab.localeToIso3(), expected);
    }
});

test('typing complete language names and codes waits for confirmation', () => {
    for (const [text, code] of [['Filipino', 'fil'], ['fil', 'fil'], ['Slovak', 'slk'], ['slk', 'slk'], ['Swedish', 'swe']]) {
        const { hidden, input } = languagePicker();
        for (const char of text) {
            input.value += char;
            input.fire('input', { inputType: 'insertText' });
            assert.equal(hidden.value, 'eng', text);
        }
        input.fire('keydown', { key: 'Enter', preventDefault() {} });
        assert.equal(hidden.value, 'eng, ' + code, text);
        assert.equal(input.value, '');
    }
});

test('language picker supports dropdown replacement and blur without committing composition', () => {
    const { hidden, input } = languagePicker();
    input.value = 'fi'; input.fire('input', { inputType: 'insertCompositionText', isComposing: true });
    assert.equal(hidden.value, 'eng');
    input.value = 'fil'; input.fire('input', { inputType: 'insertReplacementText' });
    assert.equal(hidden.value, 'eng, fil');
    input.value = 'slk'; input.fire('blur');
    assert.equal(hidden.value, 'eng, fil, slk');
});

function bindMenus(ctx) {
    const code = source('tabs/overview-tab.js');
    const start = code.indexOf("var sysEl = ");
    const end = code.indexOf('// Global dismissal', start);
    assert(start >= 0 && end > start, 'context-menu wiring source found');
    vm.runInContext(code.slice(start, end), ctx);
}
test('base-path deployment does not request assets from origin root', () => {
    assert.equal([...html.matchAll(/(?:src|href)="(\/MediaDash\/Asset\/[^\"]+)"/g)].length, 0);
});
test('context-menu callbacks do not multiply on reopen', () => {
    const env = environment();
    for (let i = 0; i < 3; i++) { env.ctx.lifetime.start(); bindMenus(env.ctx); env.ctx.lifetime.stop(); }
    env.ctx.lifetime.start(); bindMenus(env.ctx);
    env.system.fire('contextmenu', event); env.drives.fire('contextmenu', event);
    assert.equal(env.menus(), 2);
});
test('pagehide cancels pending long presses', () => {
    const env = environment(); env.ctx.lifetime.start(); bindMenus(env.ctx);
    env.system.fire('touchstart', event); env.drives.fire('touchstart', event);
    env.ctx.lifetime.stop();
    assert.equal(env.timers.size, 0);
});
test('translation finishing after pagehide cannot initialize a hidden view', async () => {
    const env = environment(); let onShow, finish, initialized = 0;
    Object.assign(env.ctx, {
        window: { MediaDash: { bindDashboardTheme: () => () => {} } },
        document: { querySelector: () => ({ addEventListener: (_name, fn) => { onShow = fn; } }) },
        ApiClient: { getUrl: x => x }, populateLanguageDatalist() {}, populateGenreDatalist() {},
        settingsTab: { populateLanguageDatalist() {}, populateGenreDatalist() {} },
        loadI18n: () => new Promise(resolve => { finish = resolve; }),
        api: () => Promise.reject(new Error('probe unavailable')),
        STR: { tagline: 'test' }, initAfterI18n() { initialized++; }
    });
    const code = source('page-controller.js');
    const start = code.indexOf("document.querySelector('#MediaDashConfigPage').addEventListener('pageshow'");
    const end = code.indexOf('function initAfterI18n()', start);
    assert(start >= 0 && end > start);
    vm.runInContext(code.slice(start, end), env.ctx);
    onShow.call({ querySelector: () => ({ style: {} }), querySelectorAll: () => [] }); env.ctx.lifetime.stop(); finish();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(initialized, 0);
});

test('bootstrap uses server base path, orders scripts and mounts only after assets load', async () => {
    const loaded = []; let mounted = 0;
    const appendChild = el => { loaded.push(el.src || el.href); queueMicrotask(() => el.onload()); };
    const root = { appendChild };
    const ctx = { window: { MediaDash: { mountPage: actual => { assert.equal(actual, root); mounted++; } } },
        document: { createElement: () => ({ remove() {} }), head: { appendChild } } };
    vm.runInNewContext(source('bootstrap.js'), ctx);
    const pending = ctx.window.MediaDash.bootstrap(root, { getUrl: p => 'https://example.invalid/jellyfin/' + p });
    assert.equal(mounted, 0);
    await pending;
    assert.equal(mounted, 1);
    assert(loaded.every(url => url.startsWith('https://example.invalid/jellyfin/MediaDash/Asset/')));
    const scripts = loaded.filter(url => url.endsWith('.js')).map(url => url.split('/').pop());
    assert.equal(scripts[0], 'page-lifetime.js');
    assert.equal(scripts.at(-1), 'page-controller.js');
    for (const url of loaded) {
        const name = url.split('/').pop();
        const exists = fs.existsSync(path.join(config, name.endsWith('.css') ? 'styles' : 'scripts', name)) ||
            fs.existsSync(path.join(config, 'scripts/tabs', name));
        assert(exists, name + ' exists as an actual file');
    }
});

test('missing bootstrap asset rejects without mounting a partial interface', async () => {
    let mounted = false;
    const appendChild = el => queueMicrotask(() => el.onerror());
    const ctx = { window: { MediaDash: { mountPage() { mounted = true; } } },
        document: { createElement: () => ({ remove() {} }), head: { appendChild } } };
    vm.runInNewContext(source('bootstrap.js'), ctx);
    await assert.rejects(ctx.window.MediaDash.bootstrap({ appendChild }, { getUrl: p => '/' + p }), /Could not load MediaDash interface/);
    assert.equal(mounted, false);
});

test('Files ignores an older directory response arriving after newer navigation', async () => {
    const pending = [];
    const elements = new Map();
    const root = { querySelector(selector) {
        if (!elements.has(selector)) elements.set(selector, { style: {}, parentElement: { style: {} }, setAttribute() {} });
        return elements.get(selector);
    } };
    const ctx = { window: { MediaDash: {} }, Set };
    vm.runInNewContext(source('tabs/files-tab.js'), ctx);
    const files = ctx.window.MediaDash.createFilesTab({ view: root, api: () => new Promise(resolve => pending.push(resolve)) });
    files.loadFiles('/older'); files.loadFiles('/newer');
    pending[1]({ Path: '/newer', Entries: [] }); await Promise.resolve();
    pending[0]({ Path: '/older', Entries: [] }); await Promise.resolve();
    assert.equal(files.currentFilePath, '/newer');
    assert.equal(root.querySelector('#mdFileCrumbsText').textContent, '/newer');
});

test('API suppresses stale failures and configuration responses after hide', async () => {
    const ctx = { window: {} }; vm.createContext(ctx);
    vm.runInContext(source('page-lifetime.js'), ctx); vm.runInContext(source('api-client.js'), ctx);
    const life = ctx.window.MediaDash.createPageLifetime(); life.start();
    let reject, resolveConfig, callbacks = 0;
    const api = ctx.window.MediaDash.createApi(life, {
        getUrl: p => p, getJSON: () => new Promise((_resolve, fail) => { reject = fail; }),
        getPluginConfiguration: () => new Promise(resolve => { resolveConfig = resolve; })
    });
    api('Status').catch(() => callbacks++);
    life.stop(); reject(new Error('old failure'));
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(callbacks, 0, 'old failure cannot render into a reopened page');
    life.start(); api.configuration('plugin').then(() => callbacks++);
    life.stop(); resolveConfig({ DryRun: true });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(callbacks, 0);
});

test('settings global listeners detach on hide and reattach once per visit', () => {
    const ctx = { window: element(), document: element() }; ctx.window.MediaDash = {};
    vm.createContext(ctx); vm.runInContext(source('page-lifetime.js'), ctx);
    vm.runInContext(source('tabs/settings-tab.js'), ctx);
    const lifetime = ctx.window.MediaDash.createPageLifetime();
    const settings = ctx.window.MediaDash.createSettingsTab({ lifetime,
        ownGlobal(target, name, handler) { target.addEventListener(name, handler); lifetime.own(() => target.removeEventListener(name, handler)); }
    });
    for (let i = 0; i < 3; i++) {
        lifetime.start(); settings.activateSettings();
        assert.equal(ctx.window.handlers.get('beforeunload').size, 1);
        assert.equal(ctx.document.handlers.get('click').size, 1);
        lifetime.stop();
        assert.equal(ctx.window.handlers.get('beforeunload').size, 0);
        assert.equal(ctx.document.handlers.get('click').size, 0);
    }
});

test('owned timers cannot fire after hide or survive duplicate start', () => {
    const timers = new Map(); let id = 0, fired = 0;
    const ctx = { window: {}, setTimeout(fn) { timers.set(++id, fn); return id; }, clearTimeout(key) { timers.delete(key); } };
    vm.runInNewContext(source('page-lifetime.js'), ctx);
    const life = ctx.window.MediaDash.createPageLifetime(); life.start();
    life.timeout(() => fired++, 100); life.stop();
    assert.equal(timers.size, 0); assert.equal(fired, 0);
    life.start(); life.timeout(() => fired++, 100); life.start();
    assert.equal(timers.size, 0);
});

test('bulk deletion keeps its approved source paths when navigation changes', async () => {
    const requests = [], pending = [];
    const api = () => new Promise(() => {});
    api.ajax = options => { requests.push(JSON.parse(options.data)); return new Promise(resolve => pending.push(resolve)); };
    const ctx = { window: { MediaDash: {}, confirm: () => true, alert() {} }, ApiClient: { getUrl: p => p } };
    // Expose private operations only in the test VM, without adding production API surface.
    vm.runInNewContext(source('tabs/files-tab.js').replace('get currentFilePath()',
        'bulkDelete: bulkDelete, fileSelection: fileSelection, get currentFilePath()'), ctx);
    const files = ctx.window.MediaDash.createFilesTab({ api, view: { querySelector: () => ({ style: {} }) } });
    files.currentFilePath = 'C:\\A'; files.fileSelection.add('one.mkv'); files.fileSelection.add('two.mkv');
    files.bulkDelete(); files.currentFilePath = 'C:\\B'; pending[0]();
    await Promise.resolve();
    assert.deepEqual(requests.map(r => r.Path), ['C:\\A\\one.mkv', 'C:\\A\\two.mkv']);
});

test('settings save stays blocked until both library controls finish hydrating', async () => {
    const code = source('tabs/settings-tab.js');
    const start = code.indexOf('function showSettingsLoadState(');
    const end = code.indexOf('// Renders one checkbox', start);
    const pending = [];
    let configRequest = () => Promise.resolve({ DuplicateFixMode: 'ManualApprove' });
    let token = 1;
    const retry = {};
    const form = { querySelectorAll: () => [] };
    const ctx = { mdConfigLoaded: false, mdSettingsDirty: false, mdFormHydrated: false, mdSettingsLoad: null, mdSettingsLoadToken: null,
        deps: { loadEnv: () => Promise.resolve({}), applySubtitleProviderHint() {},
            view: { querySelector: id => id === '#mdSettingsForm' ? form : id === '#mdSettingsLoadRetry' ? retry : null },
            api: { configuration: () => configRequest() }, lifetime: { timeout() {}, current: () => token } },
        populateLanguageDatalist() {}, populateGenreDatalist() {}, applyConfigToForm() {},
        syncSliderLabels() {}, initTaskCardsAfterLoad() {}, markSettingsClean() {},
        loadLibraries: () => new Promise(resolve => pending.push(resolve)),
        loadStaleExcludedLibraries: () => new Promise(resolve => pending.push(resolve)) };
    vm.createContext(ctx); vm.runInContext(code.slice(start, end), ctx);
    configRequest = () => new Promise(() => {}); // prior Jellyfin view dismissed mid-request
    ctx.loadSettings();
    assert.equal(form.inert, true);
    token++;
    configRequest = () => Promise.reject(new Error('request failed'));
    await ctx.loadSettings();
    assert.equal(form.inert, true);
    assert.equal(retry.hidden, false);
    configRequest = () => Promise.resolve({ DuplicateFixMode: 'ManualApprove' });
    ctx.loadSettings(); await new Promise(resolve => setImmediate(resolve));
    assert.equal(retry.hidden, true);
    assert.equal(ctx.mdConfigLoaded, false);
    pending[0](); await new Promise(resolve => setImmediate(resolve));
    assert.equal(ctx.mdConfigLoaded, false);
    pending[1](); await new Promise(resolve => setImmediate(resolve));
    assert.equal(ctx.mdConfigLoaded, true);
    assert.equal(form.inert, false);
});

test('bulk move captures selection before the picker and source before the batch', async () => {
    const requests = [], pending = [];
    const api = () => new Promise(() => {});
    api.ajax = options => { requests.push(JSON.parse(options.data)); return new Promise(resolve => pending.push(resolve)); };
    const ctx = { window: { MediaDash: {}, alert() {} }, document: { body: { style: {} } }, ApiClient: { getUrl: p => p } };
    vm.runInNewContext(source('tabs/files-tab.js').replace('get currentFilePath()',
        'bulkMove: bulkMove, picker: picker, fileSelection: fileSelection, get currentFilePath()'), ctx);
    const files = ctx.window.MediaDash.createFilesTab({ api, view: { querySelector: () => ({ style: {} }) } });
    files.currentFilePath = 'C:\\A'; files.fileSelection.add('one.mkv'); files.fileSelection.add('two.mkv');
    files.bulkMove(); files.fileSelection.clear(); files.currentFilePath = 'C:\\B';
    files.picker.onPick('C:\\target');
    assert.equal(requests.length, 1);
    assert.equal(requests[0].PreviewOnly, true);
    assert.deepEqual(requests[0].Selections.map(r => r.From), ['C:\\A\\one.mkv', 'C:\\A\\two.mkv']);
});

test('uploads retain the selected destination throughout the batch', () => {
    const requests = [];
    const ctx = { window: { MediaDash: {} }, ApiClient: { getUrl: p => p, accessToken: () => 'test-only' },
        XMLHttpRequest: function () { this.upload = {}; this.status = 200; this.open = (_method, url) => { this.url = url; };
            this.setRequestHeader = () => {}; this.send = () => requests.push(this); } };
    vm.runInNewContext(source('tabs/files-tab.js').replace('get currentFilePath()', 'uploadFiles: uploadFiles, get currentFilePath()'), ctx);
    const files = ctx.window.MediaDash.createFilesTab({ view: { querySelector: () => ({}) } });
    files.currentFilePath = 'C:\\A'; files.uploadFiles([{ name: 'one.mkv' }, { name: 'two.mkv' }]);
    files.currentFilePath = 'C:\\B'; requests[0].onload();
    assert.equal(requests.length, 2);
    assert(requests.every(r => new URL(r.url, 'http://test').searchParams.get('path') === 'C:\\A'));
});
test('Settings jump links follow section order before and after filtering', () => {
    const code = source('tabs/settings-tab.js');
    const taskOrder = vm.runInNewContext(code.match(/var TASK_ORDER = (\[[^\n]+\]);/)[1]);
    const sections = [...html.matchAll(/(?:<section id="(mdSet-[^"]+)"|<div class="mdTaskList" id="(mdFixTypeRows)")/g)]
        .flatMap(match => match[1] ? [match[1]] : taskOrder.map(key => 'mdSet-task-' + key));
    assert.equal(sections[0], 'mdSet-libraries');
    assert.ok(sections.includes('mdSet-task-Misplaced'));
    const bar = { innerHTML: '' }, groups = { innerHTML: '' };
    let rows;
    const ctx = {
        TASK_ORDER: taskOrder, jumpCurrentSection: null, shortTaskLabel: key => key,
        jumpRowHtml: row => '<a href="' + row.href + '"></a>',
        updateNavChipStates() {}, wireJumpControl(value) { rows = value; },
        deps: { STR: { types: {} }, esc: text => text, view: {
            querySelector: selector => selector === '#mdJumpBar' ? bar : groups,
            querySelectorAll: () => sections.map(id => ({ id }))
        } }
    };
    vm.runInNewContext(code.slice(code.indexOf('var JUMP_SECTIONS ='), code.indexOf('function jumpRowHtml(')), ctx);
    const links = () => [...groups.innerHTML.matchAll(/href="#([^"]+)"/g)].map(match => match[1]);
    ctx.buildNavChips();
    assert.deepEqual(links(), sections);
    assert.match(bar.innerHTML, /mdJumpCurrent.*Libraries/);
    ctx.renderJumpRows(rows, 'a');
    const matches = new Set(Array.from(rows).filter(row => row.label.toLowerCase().includes('a')).map(row => row.href.slice(1)));
    assert.deepEqual(links(), sections.filter(id => matches.has(id)));
});

test('saved Settings mode is highlighted on hydration without clicking', () => {
    const code = source('tabs/settings-tab.js');
    const field = { value: '' };
    const buttons = ['Off', 'ManualApprove', 'Automatic'].map(mode => ({
        mode, attrs: {}, classList: { toggle(name, value) { this[name] = value; } },
        getAttribute() { return mode; },
        setAttribute(name, value) { this.attrs[name] = value; }
    }));
    const view = { querySelector: () => field, querySelectorAll: () => buttons };
    const context = { deps: { view }, FIX_TYPES: [{ key: 'Quality', mode: 'QualityFixMode' }] };
    vm.runInNewContext(code.slice(code.indexOf('function syncModeSegments('), code.indexOf('function applyTaskState(')) +
        code.slice(code.indexOf('function hydrateTaskModes('), code.indexOf('function applyConfigToForm(')), context);
    for (const [value, selected] of [['ManualApprove', 'ManualApprove'], ['Automatic', 'Automatic'], ['Off', 'Off'], [3, 'Automatic'], [0, 'Off'], ['DetectOnly', 'ManualApprove']]) {
        context.hydrateTaskModes(view, { QualityFixMode: value });
        assert.equal(field.value, selected);
        assert.deepEqual(buttons.filter(b => b.classList.mdTaskModeActive).map(b => b.mode), [selected]);
        assert.deepEqual(buttons.filter(b => b.attrs['aria-pressed'] === 'true').map(b => b.mode), [selected]);
    }
    assert.match(code, /function applyConfigToForm\(view, c\)\s*\{\s*hydrateTaskModes\(view, c\)/);
    const css = fs.readFileSync(path.join(config, 'styles', 'settings.css'), 'utf8');
    assert.match(css, /button\.mdTaskModeActive\s*\{[^}]*background: var\(--md-primary\)/);
    assert.doesNotMatch(css, /mdTaskModeActive\[data-mode="Off"\]/);
});

test('suspicious-file UI explains the flag is not a malware verdict', () => {
    assert.match(html, /mdMaintVirusScan[^>]+title="[^"]*not an antivirus scan[^"]*"[^>]*>.*Check for suspicious files/);
    assert.match(html, /A flag does not mean a file contains malware/);
    assert.doesNotMatch(source('page-controller.js'), /Virus scan failed/);
    assert.doesNotMatch(source('tabs/settings-tab.js'), /almost always malware/);
});

test('Jellyfin mount events do not make Settings look edited', () => {
    const code = source('tabs/settings-tab.js');
    const events = {};
    let edits = 0;
    const context = { deps: { view: { querySelector: () => ({
        addEventListener(name, listener) { events[name] = listener; }
    }) } }, mdFormHydrated: false, markSettingsDirty() { edits++; } };
    vm.runInNewContext(code.slice(code.indexOf('function installUnsavedGuardOnce('), code.indexOf('function activateSettings(')), context);
    context.installUnsavedGuardOnce();
    events.change({ isTrusted: false });
    events.input({ isTrusted: true });
    assert.equal(edits, 0);
    context.mdFormHydrated = true;
    events.input({ isTrusted: false });
    events.change({ isTrusted: true });
    events.input({ isTrusted: true });
    assert.equal(edits, 2);
    assert.match(code, /input\.value = btn\.getAttribute\('data-path'\);\s*markSettingsDirty\(\)/);
});
test('optional TVDb key is discoverable in setup and the Duplicate scanner, and wizard saves or clears it', () => {
    assert.match(html, /data-step="2"[\s\S]*?id="mdWizTvdbApiKey" type="password"[\s\S]*?can improve duplicate detection and folder grouping/);
    const settings = source('tabs/settings-tab.js');
    assert.match(settings, /function taskBody\(key\)\s*\{\s*if \(key === 'Duplicate'\)[\s\S]*?id="mdTvdbApiKey" type="password"/);
    assert.equal((settings.match(/id="mdTvdbApiKey"/g) || []).length, 1);
    assert.match(settings, /c\.TvdbApiKey = view\.querySelector\('#mdTvdbApiKey'\)\.value\.trim\(\)/);
    assert.doesNotMatch(settings, /built-in MediaDash key/);
    const wizard = source('wizard.js');
    const start = wizard.indexOf('function wizApplyStepToConfig(');
    const end = wizard.indexOf('            function applyAnalyticsToggle(', start + 10);
    assert.ok(start >= 0 && end > start);
    const fields = { '#mdWizDupMode': { value: 'ManualApprove' }, '#mdWizDupDisp': { value: 'RecycleBin' }, '#mdWizDupKeeper': { value: 'quality' }, '#mdWizTvdbApiKey': { value: '  test-only-key  ' } };
    const ctx = { deps: { view: { querySelector: selector => fields[selector] }, KEEPER_PRESETS: { quality: [] } } };
    vm.runInNewContext(wizard.slice(start, end), ctx);
    const cfg = {};
    ctx.wizApplyStepToConfig(2, cfg);
    assert.equal(cfg.TvdbApiKey, 'test-only-key');
    fields['#mdWizTvdbApiKey'].value = '   ';
    ctx.wizApplyStepToConfig(2, cfg);
    assert.equal(cfg.TvdbApiKey, '');
});

test('setup explains thorough checks, defaults HDR protection on, and distinguishes planned video support', () => {
    function step(n) {
        return html.split('data-step="' + n + '"')[1].split('<div class="mdWizStep"')[0];
    }
    assert.match(step(3), /When on adds full multi-track audio and interleave checks\. When off samples video and all audio tracks in short windows\. Sampled checks can miss damage between windows but dramatically speed up the check\./);
    assert.match(step(4), /id="mdWizSkipHdr"[^>]* checked/);
    const hydrate = source('wizard.js').match(/deps\.view\.querySelector\('#mdWizSkipHdr'\)\.checked = c\.SkipHdrContent !== false;/)[0];
    for (const [saved, expected] of [[undefined, true], [true, true], [false, false]]) {
        const field = {};
        vm.runInNewContext(hydrate, {c: {SkipHdrContent: saved}, deps: {view: {querySelector: () => field}}});
        assert.equal(field.checked, expected);
    }
    assert.match(step(9), /TVDb v4 project key[\s\S]*improve duplicate detection and folder grouping[\s\S]*not required for the sorter/);
    assert.match(step(15), /Video conversion today:[\s\S]*RMVB[\s\S]*MKV[\s\S]*Broader conversion[\s\S]*planned, not available here yet/);
});

test('wizard language labels target visible chip entry fields, not hidden values', () => {
    for (const id of ['mdWizAudioLangs', 'mdWizSubLangs']) {
        assert(html.includes('for="' + id + 'Text"'));
        assert(html.includes('id="' + id + 'Text" type="text"'));
        assert(html.includes('type="hidden" id="' + id + '"'));
        assert(!html.includes('for="' + id + '"'));
    }
});

test('Recycle bin bulk restore buttons share the refresh pill styling', () => {
    const css = fs.readFileSync(path.join(config, 'styles/errors.css'), 'utf8');
    const selectors = css.match(/([^{}]+)\{\s*background: var\(--md-neutral\)/g)
        .find(rule => rule.includes('#mdBinRefresh'));
    for (const id of ['mdBinRestoreSelected', 'mdBinRestoreAll']) {
        assert.ok(selectors.includes('#' + id), id);
    }
});

test('Settings checks selected library permissions in one request and shows pass or fail', async () => {
    const js = source('wizard.js');
    const start = js.indexOf('function bindRecycleAccess(');
    assert.ok(start >= 0);
    const nodes = new Map();
    function node(key) {
        if (!nodes.has(key)) nodes.set(key, Object.assign(element(), { style: {}, children: [], disabled: false, textContent: '',
            replaceChildren() { this.children = []; }, appendChild(child) { this.children.push(child); } }));
        return nodes.get(key);
    }
    const calls = [];
    const api = Object.assign(() => Promise.resolve([]), { ajax(request) {
        calls.push(request);
        return Promise.resolve([
            { Name: 'Movies', Path: '/media/a', CanRead: true, CanWrite: true },
            { Name: 'Movies', Path: '/media/b', CanRead: true, CanWrite: false, Error: 'Permission denied' }
        ]);
    } });
    const context = {
        ApiClient: { getUrl: String }, document: { createElement: () => ({ textContent: '' }) },
        deps: { view: { querySelector: node, querySelectorAll: key => key.includes('.mdLib:checked')
            ? [{ getAttribute: () => 'movies-id' }] : [] }, api }
    };
    vm.runInNewContext(js.slice(start, js.indexOf("bindRecycleAccess('#mdBinAccessTest", start)), context);
    node('#mdLibAccessTest').fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(calls.length, 1);
    assert.equal(calls[0].type, 'POST');
    assert.equal(calls[0].url, 'MediaDash/LibraryAccessCheck/Selected');
    assert.equal(calls[0].data, '["movies-id"]');
    const rows = node('#mdLibAccessSummary').children.map(row => row.textContent);
    assert.match(rows[0], /Read PASS.*Write PASS/);
    assert.match(rows[1], /Read PASS.*Write FAIL.*Permission denied/);
    assert.equal(node('#mdLibAccessTest').disabled, false);
});

test('Library scan holds are information rather than errors and do not raise the badge', async () => {
    const list = { innerHTML: '', attrs: {}, getAttribute(key) { return this.attrs[key]; }, setAttribute(key, value) { this.attrs[key] = value; }, querySelectorAll: () => [] };
    const context = { window: { MediaDash: { esc: String } } };
    vm.runInNewContext(source('tabs/errors-tab.js'), context);
    let badge;
    const entries = [
        { Source: 'LibraryScanHold.Deferred', Severity: 'Information', Message: 'No action is needed.' },
        { Source: 'ScanTask.PlaybackDeferred', Severity: 'Information', Message: 'Previous results are unchanged.' },
        { Source: 'FixTask.PlaybackDeferred', Severity: 'Information', Message: 'Remaining fixes are still queued.' },
        { Source: 'FixTask.LowImpactHint', Severity: 'Information', Message: 'Playback active. Low impact mode is optional.' },
        { Source: 'Scanner.Playability.Unverified', Severity: 'Warning', Message: 'This does not mean the file is damaged.' },
        { Source: 'LibraryScanHold.RestartFailed', Severity: 'Error', Message: 'Run Scan Media Library.' }
    ];
    const tab = context.window.MediaDash.createErrorsTab({
        root: { querySelector: selector => selector === '#mdErrorList' ? list : null },
        api: route => Promise.resolve(route === 'Errors/Count' ? { Total: 6, AttentionTotal: 2 } : entries),
        strings: {}, errorMeta: source => ({ title: source, icon: 'error' }), updateErrorBadge: count => { badge = count; }
    });
    tab.activate();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(badge, 2);
    assert.match(list.innerHTML, /md-text-info[^]*Information[^]*Library scan deferred/);
    assert.match(list.innerHTML, /Information<\/span>Scan deferred for playback/);
    assert.match(list.innerHTML, /Information<\/span>Fix run deferred for playback/);
    assert.match(list.innerHTML, /Information<\/span>Fix run paused for playback/);
    assert.match(list.innerHTML, /md-text-warn[^]*Warning[^]*Playability: could not verify file/);
    assert.match(list.innerHTML, /md-text-danger[^]*Jellyfin library scan could not restart/);
});

test('Recycle Bin settings runs one read/write check and reports the result without another button', async () => {
    const js = source('wizard.js');
    const start = js.indexOf('function bindRecycleAccess(');
    const binding = js.indexOf("bindRecycleAccess('#mdBinAccessTest", start);
    assert.ok(start >= 0 && binding > start);
    const nodes = new Map();
    const node = key => {
        if (!nodes.has(key)) nodes.set(key, Object.assign(element(), { style: {}, children: [], disabled: false, textContent: '',
            replaceChildren() { this.children = []; }, appendChild(child) { this.children.push(child); } }));
        return nodes.get(key);
    };
    const requests = [];
    let writable = true;
    const response = () => ({ Name: 'Recycle bin', Path: '/media/.mediadash-recycle', CanRead: true, CanWrite: writable,
        Error: writable ? null : 'Permission denied' });
    const api = Object.assign(endpoint => { requests.push({ type: 'GET', url: endpoint }); return Promise.resolve(response()); },
        { ajax(request) { requests.push(request); return Promise.resolve(response()); } });
    vm.runInNewContext(js.slice(start, js.indexOf(';', binding) + 1), {
        ApiClient: { getUrl: String }, document: { createElement: type => Object.assign(node('element:' + type), { type }) },
        deps: { view: { querySelector: node }, api }
    });
    const button = node('#mdBinAccessTest'), result = node('#mdBinAccessResults');
    button.fire('click');
    assert.equal(button.disabled, true);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(requests.length, 1);
    assert.equal(requests[0].type, 'POST');
    assert.equal(requests[0].url, 'MediaDash/RecycleBinAccessCheck');
    assert.match(result.textContent, /Read PASS \/ Write PASS/);
    assert.equal(result.children.length, 0);
    assert.equal(button.disabled, false);
    writable = false;
    button.fire('click');
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(requests.length, 2);
    assert.match(result.textContent, /Read PASS \/ Write FAIL.*Permission denied/);
});

test('Recycle Bin Open location uses the same row styling as Restore', () => {
    const css = fs.readFileSync(path.join(config, 'styles/recycle.css'), 'utf8');
    const neutralRules = css.split('}').filter(rule => /[.]mdBinRestore(?:[ :]|,)/.test(rule));
    assert.equal(neutralRules.length, 3);
    for (const rule of neutralRules) {
        const selectors = rule.split('{')[0].trim().split(',').map(selector => selector.trim());
        const restoreSelector = selectors.find(selector => selector.includes('.mdBinRestore'));
        assert.ok(selectors.includes(restoreSelector.replace('.mdBinRestore', '.mdBinLocation')), restoreSelector);
    }
});

test('Errors tab updates a retained move entry when the same event becomes resolved', async () => {
    const list = { innerHTML: '', attrs: {}, getAttribute(key) { return this.attrs[key]; }, setAttribute(key, value) { this.attrs[key] = value; }, querySelectorAll: () => [] };
    const context = { window: { MediaDash: { esc: String } } };
    vm.runInNewContext(source('tabs/errors-tab.js'), context);
    let badge;
    const entry = { Source: 'MediaMove.Refused', Severity: 'Error', Count: 1, AtUtc: '2026-12-29T07:00:00Z', Message: 'File changed after approval.' };
    const tab = context.window.MediaDash.createErrorsTab({
        root: { querySelector: selector => selector === '#mdErrorList' ? list : null },
        api: route => Promise.resolve(route === 'Errors/Count' ? { Total: 1, AttentionTotal: entry.Resolved ? 0 : 1 } : [entry]),
        strings: {}, errorMeta: source => ({ title: source, icon: 'error' }), updateErrorBadge: count => { badge = count; }
    });
    tab.activate();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(badge, 1);
    assert.doesNotMatch(list.innerHTML, /Move completed on a later attempt/);
    Object.assign(entry, { Resolved: true, Severity: 'Information' });
    tab.activate();
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(badge, 0);
    assert.match(list.innerHTML, /Resolved<\/span>Move completed on a later attempt/);
    assert.match(list.innerHTML, /Original message: File changed after approval/);
});
