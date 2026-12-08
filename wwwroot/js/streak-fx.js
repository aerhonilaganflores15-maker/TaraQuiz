window.taraStreakFx = {
    flyFlameToTopPill: function (originId, targetId, updatedText) {
        const origin = document.getElementById(originId);
        const target = document.getElementById(targetId);

        const setPill = (text, isActive) => {
            if (!target) return;
            const cleanText = (text || "").replace(/🔥/g, "").trim();
            const textNode = target.querySelector(".tz-streak-text");
            if (textNode && cleanText) {
                textNode.textContent = cleanText;
            } else if (text) {
                target.textContent = text;
            }
            if (isActive) {
                target.classList.remove("tz-streak-idle");
                target.classList.add("tz-streak-active");
            }
        };

        if (!origin || !target) {
            setPill(updatedText, true);
            return;
        }

        const oRect = origin.getBoundingClientRect();
        const tRect = target.getBoundingClientRect();

        const flyer = document.createElement("div");
        flyer.textContent = "🔥";
        flyer.style.position = "fixed";
        flyer.style.left = (oRect.left + oRect.width / 2 - 22) + "px";
        flyer.style.top = (oRect.top + oRect.height / 2 - 22) + "px";
        flyer.style.width = "44px";
        flyer.style.height = "44px";
        flyer.style.display = "flex";
        flyer.style.alignItems = "center";
        flyer.style.justifyContent = "center";
        flyer.style.fontSize = "2.5rem";
        flyer.style.zIndex = "99999";
        flyer.style.pointerEvents = "none";
        flyer.style.willChange = "transform, opacity";
        flyer.style.filter = "drop-shadow(0 0 18px rgba(249, 115, 22, 0.9))";
        document.body.appendChild(flyer);

        const dx = (tRect.left + 18) - (oRect.left + oRect.width / 2);
        const dy = (tRect.top + tRect.height / 2) - (oRect.top + oRect.height / 2);

        const anim = flyer.animate([
            { transform: "translate3d(0px, 0px, 0) scale(1.25) rotate(-8deg)", opacity: 1 },
            { transform: `translate3d(${dx * 0.45}px, ${dy * 0.55 - 42}px, 0) scale(1.05) rotate(10deg)`, opacity: 1, offset: 0.5 },
            { transform: `translate3d(${dx}px, ${dy}px, 0) scale(0.55) rotate(0deg)`, opacity: 0.95 }
        ], {
            duration: 720,
            easing: "cubic-bezier(0.22, 1, 0.36, 1)",
            fill: "forwards"
        });

        anim.onfinish = function () {
            flyer.remove();
            setPill(updatedText, true);
            target.classList.remove("tz-streak-landed");
            void target.offsetWidth;
            target.classList.add("tz-streak-landed");
        };
    },

    updatePillState: function (targetId, updatedText, isActive) {
        const target = document.getElementById(targetId);
        if (!target) return;
        const cleanText = (updatedText || "").replace(/🔥/g, "").trim();
        const textNode = target.querySelector(".tz-streak-text");
        if (textNode && cleanText) {
            textNode.textContent = cleanText;
        } else if (updatedText) {
            target.textContent = updatedText;
        }
        target.classList.toggle("tz-streak-active", !!isActive);
        target.classList.toggle("tz-streak-idle", !isActive);
    },

    playShortcutLoading: function (subtitle, durationMs) {
        const ms = Math.max(450, Number(durationMs) || 650);
        const splash = document.getElementById("tq-splash");
        const fill = document.getElementById("tq-splash-fill");
        if (!splash) return;

        const sub = splash.querySelector(".tq-splash-sub");
        if (sub && subtitle) {
            sub.textContent = subtitle;
        }

        window._tqShortcutToken = (window._tqShortcutToken || 0) + 1;
        const token = window._tqShortcutToken;

        if (window._tqShortcutTimers) {
            clearTimeout(window._tqShortcutTimers.fallback);
            clearTimeout(window._tqShortcutTimers.fade);
            clearTimeout(window._tqShortcutTimers.hide);
        }
        window._tqShortcutTimers = {};

        splash.classList.remove("hide");
        splash.style.animation = "none";
        splash.style.zIndex = "10050";
        splash.style.opacity = "1";
        splash.style.visibility = "visible";
        splash.style.pointerEvents = "auto";

        if (fill) {
            fill.style.transition = "none";
            fill.style.width = "10%";
            void fill.offsetWidth;
            requestAnimationFrame(function () {
                if (window._tqShortcutToken !== token) return;
                fill.style.transition = "width " + Math.max(300, ms - 80) + "ms cubic-bezier(0.22, 1, 0.36, 1)";
                fill.style.width = "92%";
            });
        }

        let hidden = false;
        const finishLoading = function () {
            if (hidden || window._tqShortcutToken !== token) return;
            hidden = true;
            clearTimeout(window._tqShortcutTimers.fallback);

            if (fill) {
                fill.style.transition = "width 160ms ease";
                fill.style.width = "100%";
            }

            window._tqShortcutTimers.fade = setTimeout(function () {
                if (window._tqShortcutToken !== token) return;
                splash.style.opacity = "0";
                splash.style.pointerEvents = "none";
                window._tqShortcutTimers.hide = setTimeout(function () {
                    if (window._tqShortcutToken !== token) return;
                    splash.style.visibility = "hidden";
                    splash.classList.add("hide");
                }, 320);
            }, 150);
        };

        if (window.Blazor && Blazor.addEventListener && !window._tqShortcutNavHooked) {
            window._tqShortcutNavHooked = true;
            Blazor.addEventListener("enhancednavigationend", function () {
                if (window._tqShortcutFinish) {
                    setTimeout(window._tqShortcutFinish, 70);
                }
            });
        }
        window._tqShortcutFinish = finishLoading;

        window._tqShortcutTimers.fallback = setTimeout(finishLoading, ms + 550);
    },

    registerStreakModal: function (dotNetRef) {
        window.taraStreakModal = {
            open: function () {
                if (dotNetRef) {
                    dotNetRef.invokeMethodAsync("OpenFromJs").catch(function () {
                        location.href = "/home?openStreak=1";
                    });
                } else {
                    location.href = "/home?openStreak=1";
                }
            }
        };
    },

    unregisterStreakModal: function () {
        delete window.taraStreakModal;
    }
};