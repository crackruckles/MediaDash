// MediaDash Recycle bin tab. Pure helpers were extracted in 06-D.7; the full-DOM
// factory createRecycleTab followed on 2026-09-23 (06-FOLLOWUP-1c). Same 06-D
// pattern: PluginAssetController serves it, configPage.html consumes via
// <script src>, self-tests load it via fs+vm.
//
// The factory body is byte-identical to the previously inline copy apart from:
//   - `esc`, `binProvenanceChipClass`, `binRestoreVariant` now resolved through
//     the shared window.MediaDash namespace via local aliases.
//   - Eight outer-IIFE closures (`fmt`, `bytes`, `describeRelativeAgo`,
//     `describeRetention`, `postJson`, `restoreMessage`, `errorMessage`,
//     `consolidateAllOtherBins`) are taken from deps at the call site.
//   - `ApiClient` (Jellyfin's global) is used unchanged.
(function () {
    'use strict';
    var ns = (typeof window !== 'undefined') ? window : globalThis;
    ns.MediaDash = ns.MediaDash || {};

    // Reason chip class for a recycle-bin row. Provenance is either the numeric enum
    // (0=Auto, 1=Manifest, 2=Orphan) or the string name (older payloads).
    ns.MediaDash.binProvenanceChipClass = function binProvenanceChipClass(f) {
        var p = f && f.Provenance;
        if (p === 1 || p === 'Manifest') return 'mdBinReasonChip mdBinReasonChip--manual';
        if (p === 2 || p === 'Orphan') return 'mdBinReasonChip mdBinReasonChip--orphan';
        return 'mdBinReasonChip';
    };

    // Pick the restore strategy for a recycle-bin row: HistoryId wins (a real history
    // record exists), else BinPath+OriginalPath means we can path-restore, else nothing.
    // HistoryId === 0 is treated as falsy — legacy rows without a real id used 0.
    ns.MediaDash.binRestoreVariant = function binRestoreVariant(f) {
        if (f && f.HistoryId) return { kind: 'history', historyId: f.HistoryId };
        if (f && f.BinPath && f.OriginalPath) return { kind: 'path', binPath: f.BinPath };
        return { kind: 'none' };
    };

    ns.MediaDash.restoreBinItems = async function (items, restore, progress, stopped, restoreBatch) {
        var result = { done: 0, successes: 0, failures: 0, skipped: 0, errors: [] };
        var handled = new Set();
        function record(item, error, skipped) {
            if (skipped) result.skipped++;
            else if (error) { result.failures++; result.errors.push({ BinPath: item.BinPath, Error: error }); }
            else result.successes++;
            result.done++;
            progress(result, items.length);
        }
        for (var i = 0; i < items.length && !stopped(); i++) {
            if (handled.has(i)) continue;
            var item = items[i];
            var kind = ns.MediaDash.binRestoreVariant(item).kind;
            if (kind === 'none') {
                record(item, null, true);
            } else if (kind === 'path' && restoreBatch) {
                // Share one filesystem listing for up to 50 legacy entries. History-backed
                // entries keep their authoritative history restore route.
                var batch = [];
                for (var j = i; j < items.length && batch.length < 50; j++) {
                    if (!handled.has(j) && ns.MediaDash.binRestoreVariant(items[j]).kind === 'path') {
                        batch.push(items[j]); handled.add(j);
                    }
                }
                try {
                    var response = await restoreBatch(batch);
                    batch.forEach(function (entry) {
                        var outcome = response.Results && response.Results.find(function (r) { return r.BinPath === entry.BinPath; });
                        record(entry, outcome && outcome.Success ? null : new Error(outcome && outcome.Error || 'No successful restore result was returned.'));
                    });
                } catch (batchError) {
                    batch.forEach(function (entry) { record(entry, batchError); });
                }
            } else {
                try {
                    await restore(item);
                    record(item, null);
                } catch (err) {
                    record(item, err);
                }
            }
        }
        return result;
    };

    ns.MediaDash.createRecycleTab = function createRecycleTab(deps) {
        var root = deps.root, api = deps.api, strings = deps.strings;
        var fmt = deps.fmt, bytes = deps.bytes;
        var describeRelativeAgo = deps.describeRelativeAgo, describeRetention = deps.describeRetention;
        var postJson = deps.postJson, restoreMessage = deps.restoreMessage, errorMessage = deps.errorMessage;
        var consolidateAllOtherBins = deps.consolidateAllOtherBins;
        var esc = ns.MediaDash.esc;
        var binProvenanceChipClass = ns.MediaDash.binProvenanceChipClass;
        var binRestoreVariant = ns.MediaDash.binRestoreVariant;
        // Requests use the page-lifetime API guard; bulk recovery also checks its starting
        // generation before sending the next mutation. Per-endpoint loadSeq
        // counters (infoSeq / listSeq / bannerSeq) layer latest-request-wins semantics on
        // top of that, so a slow older response cannot render over a fresher one within
        // the same page lifetime.
        var infoSeq = 0, listSeq = 0, bannerSeq = 0;
        var listedItems = [], selected = new Set(), recovering = false, disposed = false, recoveryToken;

        function recoveryStopped(token) {
            return disposed || (deps.lifetime && !deps.lifetime.accepts(token));
        }

        function restoreItem(item) {
            var variant = binRestoreVariant(item);
            return variant.kind === 'history' ? postJson('History/' + variant.historyId + '/Restore')
                : api.ajax({ type: 'POST', url: ApiClient.getUrl('MediaDash/RecycleBin/Items/Restore'),
                    dataType: 'json', contentType: 'application/json', data: JSON.stringify({ BinPath: variant.binPath }) });
        }

        function restoreManifestBatch(items) {
            if (items.length === 1) return restoreItem(items[0]).then(function () {
                return { Results: [{ BinPath: items[0].BinPath, Success: true }] };
            });
            return api.ajax({ type: 'POST', url: ApiClient.getUrl('MediaDash/RecycleBin/Items/Restore'),
                dataType: 'json', contentType: 'application/json', data: JSON.stringify({ BinPaths: items.map(function (f) { return f.BinPath; }) }) });
        }

        function lockRecoveryControls(locked) {
            root.querySelectorAll('#mdBinRestoreSelected, #mdBinRestoreAll, #mdBinEmpty, #mdBinRefresh, .mdBinRestore, .mdBinDelete, .mdBinSelect').forEach(function (button) {
                button.disabled = locked;
            });
        }

        async function recover(all) {
            if (recovering || disposed) return;
            var status = root.querySelector('#mdBinRecoveryStatus');
            var items = listedItems.filter(function (f) { return selected.has(f.BinPath); });
            if (!all && !items.length) { status.textContent = 'Select files to restore first.'; return; }
            if (!window.confirm(all
                ? 'Restore every recoverable entry in the recycle bin? Existing files are kept; collisions are restored alongside them. Entries without an origin are left for manual recovery.'
                : 'Restore ' + items.length + ' selected entries? Existing files are kept; collisions are restored alongside them.')) return;
            recovering = true;
            var token = recoveryToken = deps.lifetime ? deps.lifetime.current() : null;
            lockRecoveryControls(true);
            status.textContent = 'Preparing recovery…';
            try {
                if (all) items = await api('RecycleBin/Items?all=true');
                if (recoveryStopped(token)) return;
                var result = await ns.MediaDash.restoreBinItems(items, restoreItem, function (r, total) {
                    if (recoveryStopped(token)) return;
                    status.textContent = 'Recovering ' + r.done + ' of ' + total + ' entries — ' + r.successes + ' restored, ' + r.failures + ' failed, ' + r.skipped + ' without an origin.';
                }, function () { return recoveryStopped(token); }, restoreManifestBatch);
                if (recoveryStopped(token)) return;
                status.textContent = 'Recovery finished: ' + result.successes + ' restored, ' + result.failures + ' failed, ' + result.skipped + ' without an origin. Existing files were kept.';
                result.errors.forEach(function (failure) {
                    status.textContent += '\n' + failure.BinPath + ': ' + errorMessage(failure.Error);
                });
                if (result.skipped) status.textContent += '\nUse Open location on entries without an origin to inspect or download them for manual recovery.';
                selected.clear();
                refreshInfo();
                refreshList();
            } catch (err) {
                if (!recoveryStopped(token)) status.textContent = 'Recovery could not finish: ' + errorMessage(err);
            } finally {
                if (!recoveryStopped(token)) { recovering = false; lockRecoveryControls(false); }
            }
        }

        function ownClick(selector, handler) {
            var button = root.querySelector(selector);
            if (!button) return;
            button.addEventListener('click', handler);
            // Factories and view-DOM handlers persist across Jellyfin pagehide/pageshow.
        }
        ownClick('#mdBinRestoreAll', function () { recover(true); });
        ownClick('#mdBinRestoreSelected', function () { recover(false); });

        function renderInfo(b) {
            var infoEl = root.querySelector('#mdBinInfo');
            var emptyBtn = root.querySelector('#mdBinEmpty');
            if (infoEl) {
                infoEl.textContent = b.FileCount > 0
                    ? fmt(strings.binHolding, b.FileCount, bytes(b.SizeBytes))
                    : strings.binEmpty;
            }
            // Track state on the button for the click handler; do NOT set `disabled`. A
            // silently-disabled button looks clickable but no-ops on click, which is exactly
            // what users report as "nothing happens".
            if (emptyBtn) emptyBtn.dataset.fileCount = String(b.FileCount || 0);
        }

        function renderList(items) {
            listedItems = items;
            var listEl = root.querySelector('#mdBinList');
            if (!listEl) return;
            var html = '';
            if (items.length === 0) {
                html = '<div class="mdBinEmpty">' + esc(strings.binEmpty) + '</div>';
            } else {
                items.forEach(function (f) {
                    var hint = f.RestoreHint || 'Click Restore to put the file back.';
                    var variant = binRestoreVariant(f);
                    var restoreBtn;
                    if (variant.kind === 'history') {
                        restoreBtn = '<button is="emby-button" type="button" class="raised mdBinRestore" data-history-id="' + variant.historyId + '" title="' + esc(hint) + '"><span class="material-icons">restore</span><span>' + esc(strings.restore) + '</span></button>';
                    } else if (variant.kind === 'path') {
                        restoreBtn = '<button is="emby-button" type="button" class="raised mdBinRestore" data-bin-path="' + esc(variant.binPath) + '" title="' + esc(hint) + '"><span class="material-icons">restore</span><span>' + esc(strings.restore) + '</span></button>';
                    } else {
                        restoreBtn = '<span class="mdBinNoHistory" title="' + esc(hint) + '">no origin</span>';
                    }

                    var locationBtn = f.BinPath
                        ? '<button is="emby-button" type="button" class="raised mdBinLocation" data-bin-path="' + esc(f.BinPath) + '" title="Open the containing folder in Files to inspect or download files for manual recovery."><span class="material-icons">folder_open</span><span>Open location</span></button>' : '';
                    var selectBox = f.BinPath && variant.kind !== 'none'
                        ? '<input type="checkbox" class="mdBinSelect" aria-label="Select ' + esc(f.FileName) + ' for recovery" data-bin-path="' + esc(f.BinPath) + '"' + (selected.has(f.BinPath) ? ' checked' : '') + '>' : '';
                    var deleteBtn = f.BinPath
                        ? '<button is="emby-button" type="button" class="raised mdBinDelete" data-bin-path="' + esc(f.BinPath) + '" data-file-name="' + esc(f.FileName) + '" title="Permanently delete this file. Cannot be undone." style="margin-left:.4em;"><span class="material-icons">delete_forever</span><span>Delete</span></button>'
                        : '';

                    var fromPath = f.OriginalPath
                        ? '<div class="mdBinRowFrom" title="' + esc(f.OriginalPath) + '">from ' + esc(f.OriginalPath) + '</div>'
                        : '';

                    var chipClass = binProvenanceChipClass(f);
                    var reasonChip = f.Reason
                        ? '<span class="' + chipClass + '" title="' + esc(f.IssueType || '') + '">' + esc(f.Reason) + '</span>'
                        : '';

                    var recycledAt = new Date(f.RecycledAtUtc);
                    var recycledAgo = describeRelativeAgo(recycledAt);
                    var purge = describeRetention(f.AutoPurgesAtUtc);
                    var saved = f.LibraryBytesSaved;
                    var savingsLine = saved == null ? 'Library savings: not recorded'
                        : saved < 0 ? 'Library grew: ' + bytes(-saved)
                        : 'Library saved: ' + bytes(saved);

                    var actionLine = f.ActionText
                        ? '<div class="mdBinRowAction2" title="' + esc(f.ActionText) + '">' + esc(f.ActionText) + '</div>'
                        : '';
                    var helpBubble = f.RestoreHint
                        ? '<div class="mdBinRowHelp" title="' + esc(f.RestoreHint) + '">' +
                                '<span class="material-icons">help_outline</span>' +
                                '<span>How to recover</span>' +
                            '</div>'
                        : '';

                    // E2E audit E2E-10: mdBinRowMsg used to live inside mdBinRowAction (narrow
                    // button column). A long "Restored as X" success message wrapped vertically
                    // inside that column and overlapped the Delete button. Moved to a full-width
                    // footer row via mdBinRowFooter so long messages always have horizontal room
                    // and never obscure the row's controls. Styled .mdBinRowMsg with
                    // display:block in configPage.css to pick up the new container width.
                    html += '<div class="mdBinRow" title="' + esc(f.OriginalPath || f.FileName) + '">' +
                        '<div class="mdBinRowFile">' +
                            '<div class="mdBinRowName">' + selectBox + esc(f.FileName) + '</div>' +
                            fromPath +
                            '<div class="mdBinReasonRow">' +
                                reasonChip +
                                '<span>Recycled ' + esc(recycledAgo) + '</span>' +
                                (purge ? '<span>· ' + purge + '</span>' : '') +
                            '</div>' +
                            actionLine +
                            helpBubble +
                        '</div>' +
                        '<div class="mdBinRowSize"><div>In bin: ' + esc(bytes(f.SizeBytes)) + '</div>' +
                            '<div title="Change to library size from the fix. This original still occupies space in the bin.">' +
                                esc(savingsLine) + '</div></div>' +
                        '<div class="mdBinRowDate">' + esc(recycledAt.toLocaleDateString()) + '</div>' +
                        '<div class="mdBinRowAction">' + restoreBtn + locationBtn + deleteBtn + '</div>' +
                        '<div class="mdBinRowFooter"><span class="mdBinRowMsg"></span></div>' +
                        '</div>';
                });
            }
            listEl.innerHTML = html;
            listEl.style.display = '';
            wireRowHandlers(listEl);
            if (recovering) lockRecoveryControls(true);
        }

        // Row-button click handlers get re-attached on every renderList() but attach to the
        // fresh innerHTML nodes; the previous set dies with the replaced DOM, so no
        // lifetime.own bookkeeping is needed.
        function wireRowHandlers(listEl) {
            listEl.querySelectorAll('.mdBinSelect').forEach(function (box) {
                box.addEventListener('change', function () {
                    var path = box.getAttribute('data-bin-path');
                    if (box.checked) selected.add(path); else selected.delete(path);
                });
            });
            listEl.querySelectorAll('.mdBinLocation').forEach(function (button) {
                button.addEventListener('click', function () {
                    deps.openInFileBrowser(button.getAttribute('data-bin-path'));
                });
            });
            listEl.querySelectorAll('.mdBinRestore').forEach(function (rb) {
                rb.addEventListener('click', function () {
                    if (recovering) return;
                    var id = rb.getAttribute('data-history-id');
                    var binPath = rb.getAttribute('data-bin-path');
                    var row = rb.closest('.mdBinRow');
                    var msg = row.querySelector('.mdBinRowMsg');
                    rb.disabled = true;
                    msg.style.color = '#22c55e';
                    msg.textContent = strings.restoring;
                    var request = id
                        ? postJson('History/' + id + '/Restore')
                        : api.ajax({
                            type: 'POST',
                            url: ApiClient.getUrl('MediaDash/RecycleBin/Items/Restore'),
                            dataType: 'json',
                            data: JSON.stringify({ BinPath: binPath }),
                            contentType: 'application/json'
                        });
                    request.then(function (r) {
                        msg.textContent = restoreMessage(r);
                        rb.style.display = 'none';
                        refreshInfo();
                    }, function (err) {
                        msg.style.color = '#ef4444';
                        msg.textContent = fmt(strings.restoreFailed, errorMessage(err));
                        rb.disabled = false;
                    });
                });
            });
            listEl.querySelectorAll('.mdBinDelete').forEach(function (db) {
                db.addEventListener('click', function () {
                    if (recovering) return;
                    var binPath = db.getAttribute('data-bin-path');
                    var fileName = db.getAttribute('data-file-name') || 'this file';
                    if (!window.confirm('Permanently delete "' + fileName + '"?\n\nThis cannot be undone. The file will NOT be recoverable from the recycle bin or history.')) return;
                    var row = db.closest('.mdBinRow');
                    var rb = row.querySelector('.mdBinRestore');
                    var msg = row.querySelector('.mdBinRowMsg');
                    db.disabled = true;
                    if (rb) rb.disabled = true;
                    msg.style.color = '#ef4444';
                    msg.textContent = 'Deleting…';
                    api.ajax({
                        type: 'POST',
                        url: ApiClient.getUrl('MediaDash/RecycleBin/Items/Delete'),
                        data: JSON.stringify({ BinPath: binPath }),
                        contentType: 'application/json'
                    }).then(function () {
                        msg.textContent = 'Deleted.';
                        row.style.opacity = '0.5';
                        db.style.display = 'none';
                        if (rb) rb.style.display = 'none';
                        refreshInfo();
                    }, function (err) {
                        msg.textContent = 'Delete failed: ' + errorMessage(err);
                        db.disabled = false;
                        if (rb) rb.disabled = false;
                    });
                });
            });
        }

        function renderBanner(list) {
            var banner = root.querySelector('#mdBinConsolidateBanner');
            if (!banner) return;
            if (!Array.isArray(list) || list.length === 0) {
                banner.style.display = 'none';
                banner.innerHTML = '';
                return;
            }

            var totalBatches = list.reduce(function (a, o) { return a + (o.BatchCount || 0); }, 0);
            var totalBytes = list.reduce(function (a, o) { return a + (o.SizeBytes || 0); }, 0);
            var S = (window.MediaDash.STR && window.MediaDash.STR.banner) || {};
            var locationLines = list.map(function (o) {
                return '<div style="font:600 12.5px \'IBM Plex Mono\', monospace;margin-top:.35em;">' +
                        esc(o.RootPath) + ' <span style="opacity:.7;font-weight:400;">(' +
                        esc(fmt(S.consolidateLocation, o.BatchCount, bytes(o.SizeBytes || 0))) + ')</span>' +
                        '</div>';
            }).join('');
            banner.innerHTML =
                '<div class="mdCard mdFade" style="border-left:4px solid #f59e0b;padding:14px 18px;margin-bottom:14px;">' +
                    '<div style="display:flex;align-items:center;gap:12px;flex-wrap:wrap;">' +
                        '<span class="material-icons" style="color:var(--md-text-warn);font-size:1.6em;">move_to_inbox</span>' +
                        '<div style="flex:1;min-width:20em;">' +
                            '<div style="font-weight:700;font-size:14px;margin-bottom:.35em;">' +
                                esc(fmt(S.consolidateTitle, totalBatches, list.length, bytes(totalBytes))) +
                            '</div>' +
                            '<div class="fieldDescription">' + esc(S.consolidateBody) + '</div>' +
                            locationLines +
                        '</div>' +
                        '<button is="emby-button" type="button" id="mdBinConsolidateGo" class="raised" style="background:#f59e0b;color:#111;font-weight:700;">' +
                            '<span class="material-icons" style="font-size:1.1em;vertical-align:-3px;margin-right:.3em;">merge_type</span><span>' + esc(S.consolidateButton) + '</span>' +
                        '</button>' +
                    '</div>' +
                '</div>';
            banner.style.display = '';

            var goBtn = banner.querySelector('#mdBinConsolidateGo');
            if (!goBtn) return;
            goBtn.addEventListener('click', function () {
                var msg = fmt(S.consolidateConfirm, totalBatches, bytes(totalBytes));
                if (!window.confirm(msg)) return;
                goBtn.disabled = true;
                goBtn.innerHTML = '<span class="material-icons mdSpin" style="font-size:1.1em;vertical-align:-3px;margin-right:.3em;">progress_activity</span><span>' + esc(S.consolidating) + '</span>';
                consolidateAllOtherBins(list, goBtn);
            });
        }

        function refreshInfo() {
            var mySeq = ++infoSeq;
            api('RecycleBin').then(function (b) {
                if (mySeq !== infoSeq) return;
                renderInfo(b);
            });
        }

        function refreshList() {
            var mySeq = ++listSeq;
            api('RecycleBin/Items').then(function (items) {
                if (mySeq !== listSeq) return;
                renderList(items);
            });
        }

        function refreshBanner() {
            var mySeq = ++bannerSeq;
            api('RecycleBin/OtherBins').then(function (list) {
                if (mySeq !== bannerSeq) return;
                renderBanner(list);
            }, function () {
                if (mySeq !== bannerSeq) return;
                var banner = root.querySelector('#mdBinConsolidateBanner');
                if (banner) banner.style.display = 'none';
            });
        }

        function activate() {
            if (recovering && recoveryStopped(recoveryToken)) {
                recovering = false;
                lockRecoveryControls(false);
                var status = root.querySelector('#mdBinRecoveryStatus');
                if (status) status.textContent = 'Recovery stopped when you left the page. Refresh the bin before continuing.';
            }
            refreshInfo();
            refreshList();
            refreshBanner();
        }

        // dispose() intentionally does not tear down `wireSearchFilter('#mdBinSearch',
        // '#mdBinList', '.mdBinRowName')` — that shared search wiring is DOM-scoped and
        // survives pagehide correctly, same rationale as createHistoryTab. Reserved for
        // future per-tab cleanups when 06-D pulls the search helper into its own owned
        // lifecycle.
        function dispose() { disposed = true; }

        return {
            activate: activate,
            refreshInfo: refreshInfo,
            refreshList: refreshList,
            dispose: dispose
        };
    };
})();
