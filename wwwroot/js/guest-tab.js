// Guest data lives only as long as the tab. A new tab has an empty sessionStorage,
// so any leftover guest cookie from an old tab is wiped.
(function () {
    try {
        if (sessionStorage.getItem("tq_tab")) return;
        sessionStorage.setItem("tq_tab", "1");
    } catch (e) { return; }

    fetch("/guest/clear", { method: "POST", credentials: "same-origin" })
        .then(function (r) { return r.text(); })
        .then(function (had) { if (had === "1") location.reload(); })
        .catch(function () { });
})();