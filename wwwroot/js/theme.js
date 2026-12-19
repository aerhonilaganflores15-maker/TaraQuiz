(function () {
    const mq = window.matchMedia ? window.matchMedia("(prefers-color-scheme: dark)") : null;

    function uid() {
        const u = document.documentElement.getAttribute("data-tq-uid");
        return u && u.trim() ? u.trim() : "guest";
    }

    function storageKey() {
        return "tq-theme:" + uid();
    }

    function resolve(pref) {
        if (pref === "dark" || pref === "light") return pref;
        return mq && mq.matches ? "dark" : "light";
    }

    function getPref() {
        // Server-rendered user preference from MySQL wins when authenticated
        const serverPref = document.documentElement.getAttribute("data-theme-pref");
        try {
            const cached = localStorage.getItem(storageKey());
            if (uid() !== "guest" && serverPref && (serverPref === "light" || serverPref === "dark" || serverPref === "system")) {
                localStorage.setItem(storageKey(), serverPref);
                return serverPref;
            }
            if (cached === "light" || cached === "dark" || cached === "system") return cached;
        } catch { }
        return serverPref || "system";
    }

    function apply(pref) {
        const clean = (pref === "light" || pref === "dark") ? pref : "system";
        const mode = resolve(clean);
        const root = document.documentElement;
        if (root.getAttribute("data-theme") !== mode) root.setAttribute("data-theme", mode);
        if (root.getAttribute("data-theme-pref") !== clean) root.setAttribute("data-theme-pref", clean);
        root.style.colorScheme = mode;
        return mode;
    }

    function setPref(pref) {
        const clean = (pref === "light" || pref === "dark") ? pref : "system";
        try { localStorage.setItem(storageKey(), clean); } catch { }
        return apply(clean);
    }

    window.tqTheme = { get: getPref, set: setPref, resolve, apply };

    // Apply immediately
    let activePref = getPref();
    apply(activePref);

    // Sync cache when user clicks a Theme button
    window.tqTheme.set = function (pref) {
        const clean = (pref === "light" || pref === "dark") ? pref : "system";
        activePref = clean;
        try { localStorage.setItem(storageKey(), clean); } catch { }
        return apply(clean);
    };

    // React to OS theme changes when preference is "system"
    if (mq && mq.addEventListener) {
        mq.addEventListener("change", () => {
            if (activePref === "system") apply("system");
        });
    }

    // Hook Blazor enhanced navigation properly so <html> NEVER reverts on route change
    function hookBlazor() {
        if (window.Blazor && typeof window.Blazor.addEventListener === "function") {
            const sync = () => {
                activePref = getPref();
                apply(activePref);
            };
            window.Blazor.addEventListener("enhancedload", sync);
            window.Blazor.addEventListener("enhancednavigationend", sync);
            return true;
        }
        return false;
    }
    window.tqBindReaderProgress = function (bodyId, fillId) {
        const body = document.getElementById(bodyId);
        const fill = document.getElementById(fillId);
        if (!body || !fill || body.dataset.tqProgBound === "1") return;
        body.dataset.tqProgBound = "1";
        const update = () => {
            const max = Math.max(1, body.scrollHeight - body.clientHeight);
            const pct = Math.min(100, Math.max(0, (body.scrollTop / max) * 100));
            fill.style.width = pct.toFixed(1) + "%";
        };
        body.addEventListener("scroll", update, { passive: true });
        update();
    };
    window.tqHomeAction = function (action, fileInputId) {
        if (action === "focus") {
            const el = document.querySelector(".hc-command .hc-input");
            if (el) {
                el.scrollIntoView({ behavior: "smooth", block: "center" });
                setTimeout(() => el.focus(), 60);
            }
        } else if (action === "upload" && fileInputId) {
            const fi = document.getElementById(fileInputId);
            if (fi) fi.click();
        }
    };

    if (!hookBlazor()) {
        document.addEventListener("DOMContentLoaded", () => {
            hookBlazor();
            setTimeout(hookBlazor, 150);
            setTimeout(hookBlazor, 600);
        });
    }
})();