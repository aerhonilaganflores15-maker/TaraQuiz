// TaraQuiz Guest Tab Manager:
// 1. Guest data is preserved in this tab across browsing and navigation.
// 2. Opening TaraQuiz in a second tab evicts the guest session, and this tab refreshes after 15 seconds.
// 3. Opening external/blank tabs (Facebook, Google, etc.) does NOT affect the guest session.
// 4. Closing the guest tab, or staying inactive for 1 hour, clears the guest data.
(function () {
    var TAB_KEY = "tq_tab_id";
    var GUEST_OWNER_KEY = "tq_guest_owner";
    var ADOPTING_KEY = "tq_adopting_guest";
    var ACTIVE_TAB_KEY = "tq_active_guest_tab";
    var ACTIVE_GUEST_KEY = "tq_active_guest_token";
    var HEARTBEAT_PREFIX = "tq_hb_";
    var EVICT_EVENT_KEY = "tq_guest_evict_ev";
    var CHANNEL_NAME = "tq_guest_channel";

    var EVICTION_COUNTDOWN_SEC = 15;
    var INACTIVITY_LIMIT_MS = 60 * 60 * 1000; // 1 hour

    var channel = null;
    try {
        if (typeof BroadcastChannel !== "undefined") {
            channel = new BroadcastChannel(CHANNEL_NAME);
        }
    } catch (e) { }

    var tabId = null;
    try {
        tabId = sessionStorage.getItem(TAB_KEY);
        if (!tabId) {
            tabId = "tq_" + Math.random().toString(36).slice(2) + Date.now().toString(36);
            sessionStorage.setItem(TAB_KEY, tabId);
        }
    } catch (e) {
        return;
    }

    function getPageGuestToken() {
        return (document.documentElement && document.documentElement.getAttribute("data-tq-guest")) || "";
    }

    var countdownTimer = null;
    var countdownSec = EVICTION_COUNTDOWN_SEC;

    function showEvictionBanner(secondsRemaining) {
        var banner = document.getElementById("tq-evict-banner");
        if (!banner) {
            banner = document.createElement("div");
            banner.id = "tq-evict-banner";
            banner.style.position = "fixed";
            banner.style.top = "16px";
            banner.style.left = "50%";
            banner.style.transform = "translateX(-50%)";
            banner.style.zIndex = "9999";
            banner.style.backgroundColor = "#fff7ed";
            banner.style.border = "1.5px solid #fdba74";
            banner.style.color = "#9a3412";
            banner.style.padding = "12px 22px";
            banner.style.borderRadius = "14px";
            banner.style.fontWeight = "700";
            banner.style.fontSize = "0.92rem";
            banner.style.boxShadow = "0 10px 25px rgba(154, 52, 18, 0.18)";
            banner.style.display = "flex";
            banner.style.alignItems = "center";
            banner.style.gap = "10px";
            banner.style.transition = "all 0.2s ease";
            document.body.appendChild(banner);
        }

        var isPh = document.documentElement.lang === "ph" || (document.cookie.indexOf("tq_lang=ph") !== -1);
        var text = isPh
            ? "⚠️ Bukas ang TaraQuiz sa ibang tab. Magre-refresh ang tab na ito sa loob ng " + secondsRemaining + " segundo..."
            : "⚠️ TaraQuiz was opened in another tab. This tab will refresh in " + secondsRemaining + " seconds...";

        banner.innerHTML = "<span>" + text + "</span>";
    }

    function startEvictionCountdown() {
        if (countdownTimer) return;
        countdownSec = EVICTION_COUNTDOWN_SEC;
        showEvictionBanner(countdownSec);

        countdownTimer = setInterval(function () {
            countdownSec--;
            if (countdownSec <= 0) {
                clearInterval(countdownTimer);
                countdownTimer = null;
                try {
                    sessionStorage.removeItem(GUEST_OWNER_KEY);
                } catch (e) { }
                location.reload();
            } else {
                showEvictionBanner(countdownSec);
            }
        }, 1000);
    }

    function sendHeartbeat() {
        try {
            localStorage.setItem(HEARTBEAT_PREFIX + tabId, Date.now().toString());
        } catch (e) { }
    }

    function removeHeartbeat() {
        try {
            localStorage.removeItem(HEARTBEAT_PREFIX + tabId);
        } catch (e) { }
    }

    function isTabAlive(otherTabId) {
        if (!otherTabId) return false;
        try {
            var raw = localStorage.getItem(HEARTBEAT_PREFIX + otherTabId);
            if (!raw) return false;
            var time = parseInt(raw, 10);
            return (Date.now() - time) < 4500;
        } catch (e) {
            return false;
        }
    }

    function broadcastEviction(guestToken) {
        var payload = { type: "EVICT_GUEST", guest: guestToken, from: tabId, at: Date.now() };
        try {
            if (channel) channel.postMessage(payload);
        } catch (e) { }
        try {
            localStorage.setItem(EVICT_EVENT_KEY, JSON.stringify(payload));
        } catch (e) { }
    }

    function clearServerGuestAndReload() {
        fetch("/guest/clear", { method: "POST", credentials: "same-origin" })
            .then(function () {
                try {
                    localStorage.removeItem(ACTIVE_TAB_KEY);
                    localStorage.removeItem(ACTIVE_GUEST_KEY);
                    sessionStorage.removeItem(GUEST_OWNER_KEY);
                } catch (e) { }
                location.reload();
            })
            .catch(function () {
                location.reload();
            });
    }

    // ---------- Activity & 1-Hour Inactivity Timer ----------
    var lastActiveTime = Date.now();
    try {
        var storedLast = sessionStorage.getItem("tq_last_active");
        if (storedLast) lastActiveTime = parseInt(storedLast, 10) || Date.now();
    } catch (e) { }

    function recordActivity() {
        var now = Date.now();
        if (now - lastActiveTime > 2000) {
            lastActiveTime = now;
            try {
                sessionStorage.setItem("tq_last_active", now.toString());
            } catch (e) { }
        }
    }

    var activityEvents = ["mousedown", "keydown", "scroll", "touchstart", "click"];
    for (var i = 0; i < activityEvents.length; i++) {
        window.addEventListener(activityEvents[i], recordActivity, { passive: true });
    }

    function checkInactivity() {
        var idle = Date.now() - lastActiveTime;
        if (idle >= INACTIVITY_LIMIT_MS) {
            clearServerGuestAndReload();
        }
    }

    // ---------- Main Tab State Flow ----------
    function initTab() {
        var pageGuest = getPageGuestToken();
        if (!pageGuest) {
            // Not a guest account. Do nothing.
            return;
        }

        sendHeartbeat();

        var ownGuest = "";
        var adopting = "";
        try {
            ownGuest = sessionStorage.getItem(GUEST_OWNER_KEY) || "";
            adopting = sessionStorage.getItem(ADOPTING_KEY) || "";
        } catch (e) { }

        var activeTab = "";
        try {
            activeTab = localStorage.getItem(ACTIVE_TAB_KEY) || "";
        } catch (e) { }

        // Scenario 1: This tab just finished onboarding or was explicitly granted ownership
        if (adopting === "1" || !activeTab || activeTab === tabId) {
            try {
                sessionStorage.setItem(GUEST_OWNER_KEY, pageGuest);
                sessionStorage.removeItem(ADOPTING_KEY);
                localStorage.setItem(ACTIVE_TAB_KEY, tabId);
                localStorage.setItem(ACTIVE_GUEST_KEY, pageGuest);
            } catch (e) { }
            return;
        }

        // Scenario 2: This tab already owns this guest account and is navigating inside it
        if (ownGuest === pageGuest) {
            try {
                localStorage.setItem(ACTIVE_TAB_KEY, tabId);
                localStorage.setItem(ACTIVE_GUEST_KEY, pageGuest);
            } catch (e) { }
            return;
        }

        // Scenario 3: TaraQuiz was opened in a second tab!
        if (isTabAlive(activeTab)) {
            // Tab 1 is currently open! Evict Tab 1, clear guest on server, and reload Tab 2 cleanly.
            broadcastEviction(pageGuest);
            clearServerGuestAndReload();
            return;
        }

        // Scenario 4: Tab 1 was closed earlier! Clear leftover guest cookie and start fresh.
        clearServerGuestAndReload();
    }

    // Listen to eviction broadcast from 2nd tab
    if (channel) {
        channel.onmessage = function (ev) {
            if (ev && ev.data && ev.data.type === "EVICT_GUEST" && ev.data.from !== tabId) {
                var ownGuest = "";
                try { ownGuest = sessionStorage.getItem(GUEST_OWNER_KEY) || ""; } catch (e) { }
                if (ownGuest) {
                    startEvictionCountdown();
                }
            }
        };
    }

    window.addEventListener("storage", function (ev) {
        if (ev.key === EVICT_EVENT_KEY && ev.newValue) {
            try {
                var data = JSON.parse(ev.newValue);
                if (data && data.from !== tabId) {
                    var ownGuest = sessionStorage.getItem(GUEST_OWNER_KEY) || "";
                    if (ownGuest) {
                        startEvictionCountdown();
                    }
                }
            } catch (e) { }
        }
    });

    // Mark adopting when submitting /welcome/complete
    document.addEventListener("submit", function (ev) {
        var form = ev.target;
        if (form && form.action && form.action.toLowerCase().indexOf("/welcome/complete") !== -1) {
            try {
                sessionStorage.setItem(ADOPTING_KEY, "1");
            } catch (e) { }
        }
    });

    setInterval(sendHeartbeat, 2000);
    setInterval(checkInactivity, 5000);

    window.addEventListener("pagehide", removeHeartbeat);
    window.addEventListener("beforeunload", removeHeartbeat);

    document.addEventListener("visibilitychange", function () {
        if (document.visibilityState === "visible") {
            checkInactivity();
            sendHeartbeat();
        }
    });
    window.addEventListener("focus", function () {
        checkInactivity();
        sendHeartbeat();
    });

    if (window.Blazor && typeof window.Blazor.addEventListener === "function") {
        window.Blazor.addEventListener("enhancedload", initTab);
    } else {
        document.addEventListener("DOMContentLoaded", function () {
            if (window.Blazor && typeof window.Blazor.addEventListener === "function") {
                window.Blazor.addEventListener("enhancedload", initTab);
            }
        });
    }

    initTab();
})();