'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

function environment(theme, osLight) {
    const listeners = new Map();
    const head = {
        addEventListener(type, fn) { listeners.set(type, fn); },
        removeEventListener(type) { listeners.delete(type); }
    };
    const links = theme ? [{ href: 'http://server/jellyfin/web/themes/' + theme + '/theme.css?v=1', disabled: false }] : [];
    const media = { matches: osLight, addEventListener(type, fn) { this.change = fn; }, removeEventListener() { this.change = null; } };
    const document = { head, querySelectorAll() { return links; } };
    let observer;
    const window = {
        matchMedia: () => media,
        MutationObserver: class {
            constructor(fn) { this.notify = fn; observer = this; }
            observe() { this.connected = true; }
            disconnect() { this.connected = false; }
        }
    };
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,
        '../../Jellyfin.Plugin.MediaDash/Configuration/scripts/page-lifetime.js'), 'utf8'), { window, document });
    const root = { dataset: {} };
    const stop = window.MediaDash.bindDashboardTheme(root);
    return { root, links, media, listeners, stop, get observer() { return observer; } };
}

test('Jellyfin dashboard theme wins over the opposite OS preference for every built-in theme', () => {
    for (const theme of ['light', 'dark', 'appletv', 'blueradiance', 'purplehaze', 'wmc']) {
        const light = theme === 'light' || theme === 'appletv';
        const e = environment(theme, !light);
        assert.equal(e.root.dataset.mdColorScheme, light ? 'light' : 'dark', theme);
        e.stop();
    }
});

test('theme replacement, disabled stylesheets and stylesheet loading update an open page', () => {
    const e = environment('light', false);
    e.links[0].disabled = true;
    e.links.push({ href: '/web/themes/dark/theme.css', disabled: false });
    e.observer.notify();
    assert.equal(e.root.dataset.mdColorScheme, 'dark');
    e.links[1].href = '/web/themes/light/theme.css';
    e.listeners.get('load')();
    assert.equal(e.root.dataset.mdColorScheme, 'light');
    e.stop();
    assert.equal(e.observer.connected, false);
    assert.equal(e.listeners.size, 0);
    assert.equal(e.media.change, null);
});

test('unknown or absent theme retains the OS fallback and follows preference changes', () => {
    for (const theme of [null, 'custom']) {
        const e = environment(theme, true);
        assert.equal(e.root.dataset.mdColorScheme, 'light');
        e.media.matches = false;
        e.media.change();
        assert.equal(e.root.dataset.mdColorScheme, 'dark');
        e.stop();
    }
});

test('context menus fit the visible viewport with a Jellyfin wrapper offset', () => {
    const window = { innerWidth: 320, innerHeight: 600 };
    vm.runInNewContext(fs.readFileSync(path.resolve(__dirname,
        '../../Jellyfin.Plugin.MediaDash/Configuration/scripts/dom-helpers.js'), 'utf8'), { window });
    const menu = {
        style: {},
        getBoundingClientRect() { return { left: 50, top: 24, width: 182, height: 158 }; }
    };
    window.MediaDash.positionContextMenu(menu, 310, 590);
    assert.deepEqual(menu.style, { left: '80px', top: '410px' });
    window.visualViewport = { offsetLeft: 10, offsetTop: 70, width: 220, height: 300 };
    window.MediaDash.positionContextMenu(menu, 220, 350);
    assert.deepEqual(menu.style, { left: '-10px', top: '180px' });
});
