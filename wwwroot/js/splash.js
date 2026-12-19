// TaraQuiz loading screen.
// - First load of a tab: full screen (logo + bar). The bar follows the real page load.
// - Later page changes and form submits: a thin bar at the top of the page.
(function () {
    var root = document.documentElement;
    var MIN_MS = 600;            // so the screen never just flashes
    var started = Date.now();

    var first = true;
    try {
        first = !sessionStorage.getItem("tq_splash");
        sessionStorage.setItem("tq_splash", "1");
    } catch (e) { }

    // Runs in <head>, before the page is painted, so a returning tab never sees the big screen.
    if (!first) root.classList.add("tq-quick");

    function el(id) { return document.getElementById(id); }
    function width(node, p) { if (node) node.style.width = p + "%"; }

    // ---------- Big screen (first load) ----------
    function finishSplash() {
        var splash = el("tq-splash");
        if (!splash) return;
        var wait = Math.max(0, MIN_MS - (Date.now() - started));
        setTimeout(function () {
            width(el("tq-splash-fill"), 100);
            setTimeout(function () {
                splash.classList.add("hide");
                root.classList.add("tq-ready");
            }, 300);
        }, wait);
    }

    // ---------- Thin bar (page changes, form submits) ----------
    var creep = null, topPercent = 0;

    function topStart() {
        var bar = el("tq-top");
        if (!bar) return;
        clearInterval(creep);
        topPercent = 8;
        bar.classList.add("on");
        width(el("tq-top-fill"), topPercent);
        creep = setInterval(function () {
            topPercent += (90 - topPercent) * 0.08;
            width(el("tq-top-fill"), topPercent);
        }, 200);
    }

    function topEnd() {
        var bar = el("tq-top");
        if (!bar) return;
        clearInterval(creep);
        width(el("tq-top-fill"), 100);
        setTimeout(function () {
            bar.classList.remove("on");
            setTimeout(function () { width(el("tq-top-fill"), 0); }, 300);
        }, 200);
    }

    var blazorHooked = false;
    function hookBlazorNav() {
        if (blazorHooked) return true;
        if (window.Blazor && typeof Blazor.addEventListener === "function") {
            Blazor.addEventListener("enhancednavigationstart", topStart);
            Blazor.addEventListener("enhancednavigationend", topEnd);
            Blazor.addEventListener("enhancedload", topEnd);
            blazorHooked = true;
            return true;
        }
        return false;
    }

    document.addEventListener("DOMContentLoaded", function () {
        width(el("tq-splash-fill"), 60);

        // Retry hooking Blazor enhanced nav in case blazor.web.js initializes right after DOMContentLoaded.
        if (!hookBlazorNav()) {
            setTimeout(hookBlazorNav, 120);
            setTimeout(hookBlazorNav, 500);
        }

        // Normal links to our own pages.
        document.addEventListener("click", function (e) {
            if (e.defaultPrevented || e.button !== 0 || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey) return;
            var a = e.target.closest && e.target.closest("a[href]");
            if (!a || a.target === "_blank" || a.hasAttribute("download")) return;
            if (a.origin !== location.origin) return;
            if (a.pathname === location.pathname && a.search === location.search && a.hash) return;
            topStart();
        });

        // Forms (sign in, sign up, onboarding...).
        document.addEventListener("submit", function (e) {
            if (!e.defaultPrevented) topStart();
        });
    });

    // Back/forward cache: the page comes back already loaded.
    window.addEventListener("pageshow", function (e) { if (e.persisted) topEnd(); });

    // The page, its styles, scripts and fonts are really loaded.
    window.addEventListener("load", function () {
        var fonts = document.fonts && document.fonts.ready ? document.fonts.ready : Promise.resolve();
        fonts.then(finishSplash, finishSplash);
    });
})();