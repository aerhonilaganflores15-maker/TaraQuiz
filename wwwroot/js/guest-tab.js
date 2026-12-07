// Guest data lives only as long as the tab. A new tab wipes any leftover guest session
// and immediately notifies any older guest tab so it exits automatically without manual refresh.
(function () {
    var TAB_KEY = "tq_tab";
    var CLEAR_KEY = "tq_guest_cleared";
    var CHANNEL_NAME = "tq_guest";
    var kicked = false;
    var channel = null;

    try {
        if (typeof BroadcastChannel !== "undefined") {
            channel = new BroadcastChannel(CHANNEL_NAME);
        }
    } catch (e) { }

    function isGuestPage() {
        return document.documentElement && document.documentElement.getAttribute("data-tq-guest") === "1";
    }

    var wasGuest = isGuestPage();

    function syncGuestFlag() {
        if (isGuestPage()) wasGuest = true;
    }

    function kickGuestTab() {
        if (kicked) return;
        kicked = true;
        location.reload();
    }

    function broadcastCleared(tabId) {
        try {
            if (channel) channel.postMessage({ type: "cleared", from: tabId });
        } catch (e) { }
        try {
            localStorage.setItem(CLEAR_KEY, tabId + ":" + Date.now());
        } catch (e) { }
    }

    function verifyAlive() {
        syncGuestFlag();
        if (!wasGuest || kicked) return;

        fetch("/guest/alive", { credentials: "same-origin", cache: "no-store" })
            .then(function (r) { return r.text(); })
            .then(function (alive) {
                if (alive === "0") {
                    kickGuestTab();
                }
            })
            .catch(function () { });
    }

    var tabId = null;
    var isNewTab = false;
    try {
        tabId = sessionStorage.getItem(TAB_KEY);
        if (!tabId) {
            isNewTab = true;
            tabId = Math.random().toString(36).slice(2) + Date.now().toString(36);
            sessionStorage.setItem(TAB_KEY, tabId);
        }
    } catch (e) {
        return;
    }

    if (channel) {
        channel.onmessage = function (ev) {
            syncGuestFlag();
            if (ev && ev.data && ev.data.type === "cleared" && ev.data.from !== tabId && wasGuest) {
                kickGuestTab();
            }
        };
    }

    window.addEventListener("storage", function (ev) {
        syncGuestFlag();
        if (ev.key === CLEAR_KEY && ev.newValue && wasGuest) {
            var fromTab = ev.newValue.split(":")[0];
            if (fromTab !== tabId) {
                kickGuestTab();
            }
        }
    });

    document.addEventListener("visibilitychange", function () {
        if (document.visibilityState === "visible") {
            verifyAlive();
        }
    });
    window.addEventListener("focus", verifyAlive);

    if (window.Blazor && typeof window.Blazor.addEventListener === "function") {
        window.Blazor.addEventListener("enhancedload", verifyAlive);
    } else {
        document.addEventListener("DOMContentLoaded", function () {
            if (window.Blazor && typeof window.Blazor.addEventListener === "function") {
                window.Blazor.addEventListener("enhancedload", verifyAlive);
            }
        });
    }

    if (isNewTab) {
        fetch("/guest/clear", { method: "POST", credentials: "same-origin" })
            .then(function (r) { return r.text(); })
            .then(function (had) {
                if (had === "1") {
                    broadcastCleared(tabId);
                    location.reload();
                }
            })
            .catch(function () { });
    }
})();