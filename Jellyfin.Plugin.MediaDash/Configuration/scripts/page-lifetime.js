// Owns the active page generation, timers and detachable listeners.
(function () {
    'use strict';
    var ns = (typeof window !== 'undefined') ? window : globalThis;
    ns.MediaDash = ns.MediaDash || {};

    // Dashboard themes are independent of the OS preference (and of Jellyfin's
    // main browsing theme). Use the active dashboard stylesheet on both web ABIs.
    ns.MediaDash.bindDashboardTheme = function (root) {
        var media = ns.matchMedia ? ns.matchMedia('(prefers-color-scheme: light)') : null;
        function sync() {
            var scheme = media && media.matches ? 'light' : 'dark';
            document.querySelectorAll('link[rel="stylesheet"]').forEach(function (link) {
                if (link.disabled) return;
                var theme = /\/themes\/(light|dark|appletv|blueradiance|purplehaze|wmc)\/theme\.css(?:[?#]|$)/i.exec(link.href);
                // Jellyfin's Apple TV theme is a light theme ($dark: false in jellyfin-web).
                if (theme) scheme = /^(light|appletv)$/i.test(theme[1]) ? 'light' : 'dark';
            });
            root.dataset.mdColorScheme = scheme;
        }
        sync();
        var observer = ns.MutationObserver ? new ns.MutationObserver(sync) : null;
        if (observer) observer.observe(document.head, {
            childList: true, subtree: true, attributes: true, attributeFilter: ['href', 'disabled', 'rel']
        });
        document.head.addEventListener('load', sync, true);
        if (media) {
            if (media.addEventListener) media.addEventListener('change', sync);
            else if (media.addListener) media.addListener(sync);
        }
        return function () {
            if (observer) observer.disconnect();
            document.head.removeEventListener('load', sync, true);
            if (media) {
                if (media.removeEventListener) media.removeEventListener('change', sync);
                else if (media.removeListener) media.removeListener(sync);
            }
        };
    };

    // Page lifetime: hide/reopen invalidates in-flight responses (via `api`) and disposes
    // owned cleanups. Wired to pageshow/pagehide by the consumer.
    ns.MediaDash.createPageLifetime = function createPageLifetime() {
        var active = false, generation = 0, cleanups = [];
        var timers = new Map();
        var life = {
            start: function () { if (active) life.stop(); active = true; generation++; return generation; },
            current: function () { return generation; },
            accepts: function (token) { return active && token === generation; },
            own: function (cleanup) { cleanups.push(cleanup); },
            timeout: function (callback, delay) {
                if (!active) return null;
                var token = generation;
                var id = setTimeout(function () {
                    timers.delete(id);
                    if (life.accepts(token)) callback();
                }, delay);
                timers.set(id, clearTimeout);
                return id;
            },
            interval: function (callback, delay) {
                if (!active) return null;
                var token = generation;
                var id = setInterval(function () { if (life.accepts(token)) callback(); }, delay);
                timers.set(id, clearInterval);
                return id;
            },
            clearTimer: function (id) {
                var clear = timers.get(id);
                if (clear) clear(id);
                timers.delete(id);
            },
            stop: function () {
                active = false; generation++;
                timers.forEach(function (clear, id) { clear(id); });
                timers.clear();
                var pending = cleanups; cleanups = [];
                pending.forEach(function (fn) { try { fn(); } catch (e) { /* keep disposing */ } });
            }
        };
        return life;
    };
})();
