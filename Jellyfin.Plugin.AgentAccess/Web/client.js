'use strict';

/*
 * Agent Access: shows administrators how many proposals are waiting.
 *
 * - A small numbered badge on the bottom-right of the avatar button.
 * - An "Agent Access (N waiting)" entry in the profile menu, just above Dashboard, that opens the approval page.
 *
 * Other plugins badge the same avatar (for example a red dot in its top-right corner) and add entries to the same menu.
 * This script uses only its own class names, never removes or changes anything it didn't add, takes the bottom-right
 * corner, and writes to the page only when something is missing or out of date, so two scripts watching the toolbar
 * don't keep re-triggering each other.
 */
(function () {
    var MENU_ID = 'app-user-menu';
    var BUTTON_SELECTORS = ['button[aria-controls="' + MENU_ID + '"]', 'button[aria-label="User Menu"]', '.headerUserButton'];
    var DASHBOARD_SELECTOR = 'a[href$="/dashboard"]';
    var PAGE_HREF = '#/configurationpage?name=Agent%20Access';
    var BADGE = 'agentAccessWaitingBadge';
    var HOST = 'agentAccessWaitingBadgeHost';
    var ITEM = 'agentAccessWaitingItem';

    var POLL_MS = 60000;
    var MIN_GAP_MS = 15000;

    var count = 0;
    var admin = null;
    var userId = null;
    var lastFetch = 0;
    var timer = null;
    var observer = null;
    var scheduled = false;
    var styled = false;

    function client() { return typeof ApiClient !== 'undefined' && ApiClient ? ApiClient : null; }

    function currentUserId() {
        var c = client();
        try { return (c && c.getCurrentUserId && c.getCurrentUserId()) || null; } catch (e) { return null; }
    }

    function injectStyle() {
        if (styled) { return; }
        styled = true;
        var s = document.createElement('style');
        s.textContent =
            '.' + HOST + '{position:relative}' +
            '.' + BADGE + '{position:absolute;right:-2px;bottom:-2px;min-width:16px;height:16px;padding:0 4px;box-sizing:border-box;' +
            'border-radius:8px;background:#cc3333;color:#fff;font:700 10px/16px sans-serif;text-align:center;' +
            'box-shadow:0 0 0 2px rgba(0,0,0,.35);pointer-events:none;z-index:1}' +
            '.' + ITEM + ' .' + BADGE + '{position:static;display:inline-block;min-width:0;width:10px;height:10px;padding:0;margin-left:8px;border-radius:50%;box-shadow:none;vertical-align:middle;font-size:0}';
        document.head.appendChild(s);
    }

    function label() { return count > 99 ? '99+' : String(count); }

    function findButton() {
        for (var i = 0; i < BUTTON_SELECTORS.length; i++) {
            var list = document.querySelectorAll(BUTTON_SELECTORS[i]);
            for (var j = 0; j < list.length; j++) {
                if (list[j].offsetParent !== null) { return list[j]; }
            }
        }
        return null;
    }

    function makeBadge() {
        var b = document.createElement('span');
        b.className = BADGE;
        b.setAttribute('aria-hidden', 'true');
        b.textContent = label();
        return b;
    }

    function syncBadge() {
        // Remove ours from any button that isn't the current one (layouts switch between phone and desktop).
        var button = count > 0 ? findButton() : null;
        var all = document.querySelectorAll('.' + BADGE);
        for (var i = 0; i < all.length; i++) {
            var host = all[i].parentNode;
            if (host !== button && !all[i].closest('.' + ITEM)) {
                host.classList.remove(HOST);
                all[i].remove();
            }
        }
        if (!button) { return; }
        var mine = button.querySelector(':scope > .' + BADGE);
        if (!mine) {
            injectStyle();
            button.classList.add(HOST);
            button.appendChild(makeBadge());
        } else if (mine.textContent !== label()) {
            mine.textContent = label();
        }
    }

    function syncMenu() {
        var menu = document.getElementById(MENU_ID);
        if (!menu) { return; }
        var existing = menu.querySelector('.' + ITEM);
        if (count <= 0) {
            if (existing) { existing.remove(); }
            return;
        }
        var text = 'Agent Access (' + count + ' waiting)';
        if (existing) {
            var l = existing.querySelector('[data-aa-label]');
            if (l && l.textContent !== text) { l.textContent = text; }
            return;
        }
        var dashboard = menu.querySelector(DASHBOARD_SELECTOR);
        if (!dashboard) { return; }
        injectStyle();

        var item = document.createElement('a');
        // Copy a real menu item's classes so it looks native; they're generated at build time.
        item.className = dashboard.className + ' ' + ITEM;
        item.setAttribute('role', 'menuitem');
        item.setAttribute('tabindex', '-1');
        item.href = PAGE_HREF;

        var iconWrap = document.createElement('div');
        var srcIcon = dashboard.querySelector('.MuiListItemIcon-root');
        if (srcIcon) { iconWrap.className = srcIcon.className; }
        var icon = document.createElement('span');
        icon.className = 'material-icons';
        icon.setAttribute('aria-hidden', 'true');
        icon.textContent = 'smart_toy';
        iconWrap.appendChild(icon);

        var textWrap = document.createElement('div');
        var srcText = dashboard.querySelector('.MuiListItemText-root');
        if (srcText) { textWrap.className = srcText.className; }
        var span = document.createElement('span');
        var srcLabel = dashboard.querySelector('.MuiListItemText-primary');
        if (srcLabel) { span.className = srcLabel.className; }
        span.setAttribute('data-aa-label', '');
        span.textContent = text;
        textWrap.appendChild(span);

        item.appendChild(iconWrap);
        item.appendChild(textWrap);
        var dot = makeBadge();
        dot.textContent = '';
        item.appendChild(dot);
        item.addEventListener('click', function () {
            var backdrop = document.querySelector('#' + MENU_ID + ' .MuiBackdrop-root');
            if (backdrop) { backdrop.click(); }
        });
        dashboard.parentNode.insertBefore(item, dashboard);
    }

    function sync() {
        if (observer) { observer.disconnect(); }
        try {
            syncBadge();
            syncMenu();
        } finally {
            if (observer) { observer.observe(document.body, { childList: true, subtree: true }); }
        }
    }

    function scheduleSync() {
        if (scheduled) { return; }
        scheduled = true;
        setTimeout(function () {
            scheduled = false;
            if (currentUserId() !== userId) { start(); return; }
            sync();
        }, 250);
    }

    // The toolbar is re-rendered by React, which drops added nodes; watch only while there's something to show.
    function setObserving(on) {
        if (on && !observer) {
            observer = new MutationObserver(scheduleSync);
            observer.observe(document.body, { childList: true, subtree: true });
        } else if (!on && observer) {
            observer.disconnect();
            observer = null;
        }
    }

    function apply(n) {
        count = n > 0 ? n : 0;
        setObserving(count > 0);
        sync();
    }

    function fetchCount() {
        var c = client();
        if (!c || !admin || document.hidden) { return; }
        lastFetch = Date.now();
        c.getJSON(c.getUrl('AgentAccess/Admin/Waiting')).then(function (r) {
            apply((r && (r.Count !== undefined ? r.Count : r.count)) || 0);
        }, function () { apply(0); });
    }

    function schedule() {
        if (timer) { clearInterval(timer); }
        timer = setInterval(function () {
            if (currentUserId() !== userId) { start(); return; }
            fetchCount();
        }, POLL_MS);
    }

    function start() {
        var id = currentUserId();
        userId = id;
        admin = null;
        apply(0);
        if (!id) {
            if (timer) { clearInterval(timer); timer = null; }
            setTimeout(start, 5000);
            return;
        }
        var c = client();
        c.getCurrentUser().then(function (u) {
            if (currentUserId() !== id) { return; }
            admin = !!(u && u.Policy && u.Policy.IsAdministrator);
            if (!admin) { if (timer) { clearInterval(timer); timer = null; } return; }
            fetchCount();
            schedule();
        }, function () { setTimeout(start, 15000); });
    }

    // The Agent Access page calls this after a decision, so the badge updates at once.
    window.AgentAccessRefreshBadge = function () { if (admin) { fetchCount(); } };

    document.addEventListener('visibilitychange', function () {
        if (!document.hidden && admin && Date.now() - lastFetch > MIN_GAP_MS) { fetchCount(); }
    });
    window.addEventListener('hashchange', function () {
        if (currentUserId() !== userId) { start(); return; }
        // Back from approving on the Agent Access page: refresh soon after.
        if (admin && Date.now() - lastFetch > MIN_GAP_MS) { fetchCount(); }
    });

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', function () { setTimeout(start, 1500); });
    } else {
        setTimeout(start, 1500);
    }
})();
